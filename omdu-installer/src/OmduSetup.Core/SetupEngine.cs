using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmduSetup.Core;

public sealed class SetupException : Exception
{
    public SetupException(string message) : base(message) { }
}

public enum InstallState
{
    NoGame,         // folder is not an OMDU install
    NotInstalled,   // original files, no backup
    Installed,      // patched with the current server key
    NeedsRepair,    // backup exists but the game files were reset (e.g. Steam "verify files") or the key changed
    UnknownBuild,   // not build 11118 and not patched by us
}

public sealed class InstallOptions
{
    public required string GameRoot { get; init; }
    public required string InstallDir { get; init; }
    public byte[]? ServerExe { get; init; }
    public IReadOnlyList<(string name, byte[] data)> HookFiles { get; init; } = Array.Empty<(string, byte[])>();
    public bool ForceUnknownBuild { get; init; }
    // Set = "join a friend": point the menu at the friend's server and use its key; no server is installed here.
    public FriendLink? Friend { get; init; }
    // Own server: true = friends on the LAN/VPN may connect (Bind 0.0.0.0), false = this PC only, null = keep setting.
    public bool? AllowFriends { get; init; }
    public Action<string> Log { get; init; } = _ => { };
}

public sealed class UninstallResult
{
    public List<string> Restored { get; } = new();
    public List<string> Problems { get; } = new();
    public bool Ok => Problems.Count == 0;
}

// All file work of the installer. No Windows APIs here so it is unit-tested on Linux.
// Layout of InstallDir: OmduServer.exe, server_key.xml, match-config.json, accounts\, social.json, account-backups\, server.log,
//                       progress-mod.json and accounts-mod\ (mod mode, see ProgressMod),
//                       backup\manifest.json, backup\files\<relative game path>, friend.json ("join a friend" mode)
public static class SetupEngine
{
    public const string ServerExeName = "OmduServer.exe";
    public const string MatchConfigName = "match-config.json";
    // Player data and the player's own settings: kept by "keep data" uninstall and never touched by install/repair.
    // account-backups\ holds the server's rolling account backups (the backup\ folder is the installer's game-file backup,
    // removed once the originals are restored).
    public static readonly string[] DataNames =
    {
        "accounts", "account-backups", "social.json", "social.json.bak", ServerKey.FileName, MatchConfigName, "match-templates.json",
        "community_events.json", "community_progress.json", "community_progress.json.bak", "scene_content.json", "cdn",
        ProgressMod.AccountsDirName, ProgressMod.FileName, ProgressMod.DamagedFileName,
    };

    // Number of player accounts in an install folder, original and mod mode (for the uninstall question).
    public static int CountAccounts(string installDir) => CountAccountsIn(installDir, "accounts") + CountAccountsIn(installDir, ProgressMod.AccountsDirName);

    private static int CountAccountsIn(string installDir, string folder)
    {
        try
        {
            string dir = Path.Combine(installDir, folder);
            return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.json").Count(f => Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase)) : 0;
        }
        catch { return 0; }
    }

    public static string BackupDir(string installDir) => Path.Combine(installDir, "backup");

    public static InstallState Status(string gameRoot, string installDir)
    {
        if (!GameLayout.LooksLikeGameRoot(gameRoot)) return InstallState.NoGame;
        var manifest = BackupManifest.Load(BackupDir(installDir));
        string dllPath = GameLayout.ToLocal(gameRoot, GameLayout.AssemblyRel);
        string h = Hashing.Sha256File(dllPath);
        bool ours = manifest != null && SameRoot(manifest.GameRoot, gameRoot);
        if (ours)
        {
            var e = manifest!.Find(GameLayout.AssemblyRel);
            var friend = FriendLink.Load(installDir);
            string? mod = friend != null ? friend.Modulus : ServerKey.TryReadModulus(Path.Combine(installDir, ServerKey.FileName), out _);
            if (e != null && e.WrittenSha256.Contains(h) && mod != null &&
                AssemblyPatcher.CountModulus(File.ReadAllBytes(dllPath), mod) == KnownBuild.ModulusOccurrences &&
                ConfigPatcher.IsPatched(File.ReadAllBytes(GameLayout.ToLocal(gameRoot, GameLayout.ConfigRel)), friend?.Host))
                return InstallState.Installed;
            return h == KnownBuild.OriginalAssemblySha256 || (e != null && e.WrittenSha256.Contains(h))
                ? InstallState.NeedsRepair : InstallState.UnknownBuild;
        }
        return h == KnownBuild.OriginalAssemblySha256 ? InstallState.NotInstalled : InstallState.UnknownBuild;
    }

    public static void Install(InstallOptions o)
    {
        var log = o.Log;
        string root = o.GameRoot;
        if (!GameLayout.LooksLikeGameRoot(root))
            throw new SetupException("Bu klasör bir OMDU kurulumu değil / This folder is not an OMDU install: " + root);

        string backupDir = BackupDir(o.InstallDir);
        Directory.CreateDirectory(o.InstallDir);
        var manifest = BackupManifest.Load(backupDir);
        if (manifest != null && manifest.Files.Count > 0 && !SameRoot(manifest.GameRoot, root))
        {
            if (GameLayout.LooksLikeGameRoot(manifest.GameRoot))
                throw new SetupException("Başka bir oyun klasörü zaten yamalı. Önce 'Kaldır' ile geri yükleyin. / " +
                                         "Another game folder is already patched; uninstall it first: " + manifest.GameRoot);
            // The old folder is gone (game moved or deleted): keep its backup aside and start over.
            string aside = backupDir + "-old-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            Directory.Move(backupDir, aside);
            log("Eski yedek kenara alındı / Old backup moved aside: " + aside);
            manifest = null;
        }
        manifest ??= new BackupManifest { GameRoot = root };
        manifest.GameRoot = root;

        // ---- 1. Work out the original bytes of every file we touch, refusing unknown builds.
        string build = GameLayout.ReadBuild(root) ?? "?";
        manifest.Build ??= build;
        string dllPath = GameLayout.ToLocal(root, GameLayout.AssemblyRel);
        byte[] dllNow = File.ReadAllBytes(dllPath);
        string dllNowHash = Hashing.Sha256(dllNow);
        var dllEntry = manifest.Find(GameLayout.AssemblyRel);
        byte[] dllOriginal;
        if (dllNowHash == KnownBuild.OriginalAssemblySha256)
        {
            if (build != KnownBuild.Build && !o.ForceUnknownBuild)
                throw new SetupException($"Desteklenmeyen sürüm / Unsupported build: {build} (gerekli / required {KnownBuild.Build})");
            dllOriginal = dllNow;
            log($"Oyun sürümü {KnownBuild.Build} doğrulandı / Game build {KnownBuild.Build} verified");
        }
        else if (dllEntry != null && dllEntry.WrittenSha256.Contains(dllNowHash))
        {
            dllOriginal = ReadBackup(backupDir, dllEntry);
            log("Daha önce yamalanmış, yeniden uygulanıyor / Already patched, re-applying");
        }
        else if (o.ForceUnknownBuild && dllEntry == null && AssemblyPatcher.CountModulus(dllNow, KnownBuild.OriginalModulus) == KnownBuild.ModulusOccurrences)
        {
            dllOriginal = dllNow;
            log("UYARI: bilinmeyen dosya, zorla devam / WARNING: unknown file, forced");
        }
        else
        {
            throw new SetupException(
                "Assembly-CSharp.dll tanınmadı (oyun sürümü " + build + "). Sadece 11118 desteklenir. Steam'de " +
                "'Oyun dosyalarının bütünlüğünü doğrula' yapıp tekrar deneyin. / Assembly-CSharp.dll not recognised " +
                "(build " + build + "); only 11118 is supported. Verify the game files in Steam and retry.");
        }

        string cfgPath = GameLayout.ToLocal(root, GameLayout.ConfigRel);
        byte[] cfgNow = File.ReadAllBytes(cfgPath);
        var cfgEntry = manifest.Find(GameLayout.ConfigRel);
        byte[] cfgOriginal = cfgEntry != null && cfgEntry.WrittenSha256.Contains(Hashing.Sha256(cfgNow))
            ? ReadBackup(backupDir, cfgEntry) : cfgNow;
        if (cfgEntry == null && Hashing.Sha256(cfgOriginal) != KnownBuild.OriginalConfigSha256)
            log("Not: DashboardConfig.xml orijinalden farklı, yine de yedeklenip yamalanıyor / Note: DashboardConfig.xml differs from stock; backing it up and patching anyway");

        // ---- 2. Key and patched contents (computed before anything is written).
        string modulus;
        string hostPort = GameLayout.LocalServerHost;
        if (o.Friend != null)
        {
            AssemblyPatcher.ValidateModulus(o.Friend.Modulus);
            modulus = o.Friend.Modulus;
            hostPort = o.Friend.Host;
            log("Arkadaş modu: sunucu " + hostPort + " / Join-a-friend mode: server " + hostPort);
        }
        else modulus = ServerKey.LoadOrCreate(Path.Combine(o.InstallDir, ServerKey.FileName), log);
        byte[] dllPatched = AssemblyPatcher.Patch(dllOriginal, modulus);
        byte[] cfgPatched = ConfigPatcher.Patch(cfgOriginal, hostPort);

        // ---- 3. Back up originals (once) and save the manifest before touching the game.
        EnsureBackup(manifest, backupDir, root, GameLayout.AssemblyRel, BackupKind.Patched, dllOriginal, log);
        EnsureBackup(manifest, backupDir, root, GameLayout.ConfigRel, BackupKind.Patched, cfgOriginal, log);
        foreach (string ini in GameLayout.RuntimeIniRels)
        {
            string p = GameLayout.ToLocal(root, ini);
            if (manifest.Find(ini) == null && File.Exists(p))
                EnsureBackup(manifest, backupDir, root, ini, BackupKind.Runtime, File.ReadAllBytes(p), log);
        }
        var hookWrites = new List<(string rel, byte[] data)>();
        foreach (var (name, data) in o.HookFiles)
        {
            if (name.Contains('/') || name.Contains('\\') || name.Contains(".."))
                throw new SetupException("Bad hook file name: " + name);
            string rel = GameLayout.HookDirRel + "/" + name;
            string p = GameLayout.ToLocal(root, rel);
            var e = manifest.Find(rel);
            if (e == null)
            {
                if (File.Exists(p))
                {
                    byte[] cur = File.ReadAllBytes(p);
                    if (Hashing.Sha256(cur) != Hashing.Sha256(data))
                        EnsureBackup(manifest, backupDir, root, rel, BackupKind.Added, cur, log);
                    else
                        manifest.Files.Add(new BackupEntry { RelPath = rel, Kind = BackupKind.Added, ExistedBefore = false, BackedUpUtc = DateTime.UtcNow });
                }
                else manifest.Files.Add(new BackupEntry { RelPath = rel, Kind = BackupKind.Added, ExistedBefore = false, BackedUpUtc = DateTime.UtcNow });
            }
            hookWrites.Add((rel, data));
        }
        manifest.Save(backupDir);

        // ---- 4. Write. Record each hash before writing so a crash mid-way still leaves a restorable state.
        var writes = new List<(string rel, byte[] data)> { (GameLayout.AssemblyRel, dllPatched), (GameLayout.ConfigRel, cfgPatched) };
        writes.AddRange(hookWrites);
        var done = new List<(string rel, byte[]? before)>();
        try
        {
            foreach (var (rel, data) in writes)
            {
                string p = GameLayout.ToLocal(root, rel);
                byte[]? before = File.Exists(p) ? File.ReadAllBytes(p) : null;
                string h = Hashing.Sha256(data);
                var e = manifest.Find(rel)!;
                if (!e.WrittenSha256.Contains(h)) { e.WrittenSha256.Add(h); manifest.Save(backupDir); }
                if (before != null && Hashing.Sha256(before) == h) { log("Zaten güncel / Already up to date: " + rel); continue; }
                AtomicFile.WriteAllBytes(p, data);
                done.Add((rel, before));
                if (Hashing.Sha256File(p) != h) throw new SetupException("Yazma doğrulanamadı / Write verification failed: " + rel);
                log("Yamalandı / Patched: " + rel);
            }
        }
        catch
        {
            foreach (var (rel, before) in Enumerable.Reverse(done))
            {
                try
                {
                    string p = GameLayout.ToLocal(root, rel);
                    if (before != null) AtomicFile.WriteAllBytes(p, before); else File.Delete(p);
                }
                catch { /* best effort; backup folder still has the originals */ }
            }
            log("Hata: değişiklikler geri alındı / Error: changes rolled back");
            throw;
        }

        // ---- 5. Final verification against what the menu will load.
        byte[] dllFinal = File.ReadAllBytes(dllPath);
        if (AssemblyPatcher.CountModulus(dllFinal, modulus) != KnownBuild.ModulusOccurrences ||
            AssemblyPatcher.CountModulus(dllFinal, KnownBuild.OriginalModulus) != 0)
            throw new SetupException("Son doğrulama başarısız / Final verification failed (Assembly-CSharp.dll)");
        if (!ConfigPatcher.IsPatched(File.ReadAllBytes(cfgPath), hostPort))
            throw new SetupException("Son doğrulama başarısız / Final verification failed (DashboardConfig.xml)");
        log($"Anahtar 2 yerde doğrulandı, adresler {hostPort} / Key verified in both places, URLs point to {hostPort}");

        // ---- 6. Mode marker and server files.
        if (o.Friend != null)
        {
            new FriendLink { Host = hostPort, Modulus = modulus }.Save(o.InstallDir);
            return;   // the friend's server does the rest (no server, no match-config here)
        }
        FriendLink.Delete(o.InstallDir);
        if (o.ServerExe != null)
        {
            string exe = Path.Combine(o.InstallDir, ServerExeName);
            if (!File.Exists(exe) || Hashing.Sha256File(exe) != Hashing.Sha256(o.ServerExe))
            {
                AtomicFile.WriteAllBytes(exe, o.ServerExe);
                log("Sunucu kuruldu / Server installed: " + exe);
            }
        }
        WriteMatchConfig(Path.Combine(o.InstallDir, MatchConfigName), root, o.AllowFriends);
        if (o.AllowFriends == true)
            log("Arkadaşlar bağlanabilir: sunucu tüm ağlarda dinler (TCP 2302, 8080, 8081) / Friends may connect: the server listens on all networks");
    }

    // True when match-config.json lets friends connect (Bind 0.0.0.0).
    public static bool AllowsFriends(string installDir)
    {
        try
        {
            string p = Path.Combine(installDir, MatchConfigName);
            if (!File.Exists(p)) return false;
            var obj = JsonNode.Parse(File.ReadAllText(p), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            var bind = obj?.FirstOrDefault(kv => kv.Key.Equals("Bind", StringComparison.OrdinalIgnoreCase)).Value?.ToString();
            return bind is "0.0.0.0" or "::";
        }
        catch { return false; }
    }

    // Keeps any existing settings; sets GameRoot (the server reads DataMap.xml there and writes loadout ini files at
    // match start) and, when given, Bind ("0.0.0.0" = friends on the LAN/VPN may connect, "127.0.0.1" = this PC only).
    public static void WriteMatchConfig(string path, string gameRoot, bool? allowFriends = null)
    {
        JsonObject obj;
        try { obj = File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject ?? new JsonObject()) : new JsonObject(); }
        catch { obj = new JsonObject(); }
        // Remove differently-cased duplicates (the server reads case-insensitively).
        void Set(string key, string value)
        {
            foreach (var k in obj.Select(kv => kv.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList()) obj.Remove(k);
            obj[key] = value;
        }
        Set("GameRoot", gameRoot);
        if (allowFriends.HasValue) Set("Bind", allowFriends.Value ? "0.0.0.0" : "127.0.0.1");
        AtomicFile.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    }

    public static UninstallResult Uninstall(string installDir, Action<string> log, string? gameRootOverride = null)
    {
        var r = new UninstallResult();
        string backupDir = BackupDir(installDir);
        var manifest = BackupManifest.Load(backupDir);
        if (manifest == null) { log("Yedek bulunamadı, geri yüklenecek dosya yok / No backup found, nothing to restore"); return r; }
        string root = gameRootOverride ?? manifest.GameRoot;
        if (!Directory.Exists(root))
        {
            log("Oyun klasörü yok, sadece sunucu kaldırılıyor / Game folder missing, removing server only: " + root);
            return r;
        }
        // Pre-flight: every backup must be present and intact before anything is restored (all or nothing).
        var originals = new Dictionary<BackupEntry, byte[]>();
        foreach (var e in manifest.Files.Where(f => f.ExistedBefore))
        {
            try { originals[e] = ReadBackup(backupDir, e); }
            catch (Exception ex) { r.Problems.Add(e.RelPath + ": " + ex.Message); }
        }
        if (!r.Ok)
        {
            log("Yedek eksik/bozuk, hiçbir şey değiştirilmedi. Steam'de 'Oyun dosyalarının bütünlüğünü doğrula' kullanın. / " +
                "Backup missing or corrupt, nothing was changed. Use Steam's 'Verify integrity of game files'.");
            return r;
        }
        foreach (var e in manifest.Files)
        {
            string p = GameLayout.ToLocal(root, e.RelPath);
            try
            {
                if (!e.ExistedBefore)
                {
                    if (!File.Exists(p)) continue;
                    if (e.WrittenSha256.Contains(Hashing.Sha256File(p))) { File.Delete(p); log("Silindi / Removed: " + e.RelPath); r.Restored.Add(e.RelPath); }
                    else { r.Problems.Add("Değişmiş, silinmedi / Changed by someone else, left in place: " + e.RelPath); }
                    continue;
                }
                byte[] orig = originals[e];
                if (File.Exists(p) && Hashing.Sha256File(p) == e.OriginalSha256) { r.Restored.Add(e.RelPath); }
                else
                {
                    if (e.Kind == BackupKind.Patched && File.Exists(p) && !e.WrittenSha256.Contains(Hashing.Sha256File(p)))
                        log("Not: dosya bizden sonra değişmiş, yine de orijinali geri yükleniyor / Note: file changed after us, restoring original anyway: " + e.RelPath);
                    AtomicFile.WriteAllBytes(p, orig);
                    if (Hashing.Sha256File(p) != e.OriginalSha256) throw new SetupException("hash mismatch after restore");
                    r.Restored.Add(e.RelPath);
                    log("Geri yüklendi / Restored: " + e.RelPath);
                }
                if (e.Kind == BackupKind.Runtime)
                {
                    string side = p + GameLayout.RuntimeIniServerBackupSuffix;
                    if (File.Exists(side) && Hashing.Sha256File(side) == e.OriginalSha256) File.Delete(side);
                }
            }
            catch (Exception ex)
            {
                r.Problems.Add(e.RelPath + ": " + ex.Message);
            }
        }
        if (r.Ok)
        {
            // Everything is back and verified against the recorded hashes: the backup is no longer needed.
            Directory.Delete(backupDir, recursive: true);
            log("Tüm orijinal dosyalar geri yüklendi ve doğrulandı / All original files restored and verified");
        }
        else
        {
            log("Bazı dosyalar geri yüklenemedi, yedek saklandı / Some files could not be restored; backup kept in " + backupDir);
        }
        return r;
    }

    // Deletes the server files. keepData keeps accounts and the key (a later reinstall reuses them).
    public static void RemoveInstallFiles(string installDir, bool keepData, string? skipFile, Action<string> log)
    {
        if (!Directory.Exists(installDir)) return;
        foreach (string entry in Directory.EnumerateFileSystemEntries(installDir))
        {
            string name = Path.GetFileName(entry);
            if (keepData && (DataNames.Contains(name, StringComparer.OrdinalIgnoreCase) || name.StartsWith("social.json", StringComparison.OrdinalIgnoreCase))) continue;
            if (name.Equals("backup", StringComparison.OrdinalIgnoreCase) && Directory.Exists(entry) && BackupManifest.Load(entry) != null) continue;
            if (skipFile != null && Path.GetFullPath(entry).Equals(Path.GetFullPath(skipFile), StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry);
            }
            catch (Exception ex) { log("Silinemedi / Could not delete " + name + ": " + ex.Message); }
        }
    }

    private static void EnsureBackup(BackupManifest m, string backupDir, string root, string rel, BackupKind kind, byte[] original, Action<string> log)
    {
        if (m.Find(rel) != null) return;
        string bf = "files/" + rel;
        string dest = GameLayout.ToLocal(backupDir, bf);
        AtomicFile.WriteAllBytes(dest, original);
        string h = Hashing.Sha256(original);
        if (Hashing.Sha256File(dest) != h) throw new SetupException("Yedek doğrulanamadı / Backup verification failed: " + rel);
        m.Files.Add(new BackupEntry
        {
            RelPath = rel, Kind = kind, ExistedBefore = true, OriginalSha256 = h, OriginalSize = original.Length,
            BackupFile = bf, BackedUpUtc = DateTime.UtcNow,
        });
        log("Yedeklendi / Backed up: " + rel + " (sha256 " + h[..12] + "…)");
    }

    private static byte[] ReadBackup(string backupDir, BackupEntry e)
    {
        string p = GameLayout.ToLocal(backupDir, e.BackupFile ?? throw new SetupException("No backup file for " + e.RelPath));
        if (!File.Exists(p)) throw new SetupException("Yedek dosyası eksik / Backup file missing: " + p);
        byte[] b = File.ReadAllBytes(p);
        if (Hashing.Sha256(b) != e.OriginalSha256) throw new SetupException("Yedek bozuk / Backup corrupt: " + p);
        return b;
    }

    private static bool SameRoot(string a, string b) =>
        string.Equals(Path.GetFullPath(a).Replace('\\', '/').TrimEnd('/'), Path.GetFullPath(b).Replace('\\', '/').TrimEnd('/'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
