using System.Text;
using System.Text.Json.Nodes;
using OmduSetup.Core;
using Xunit;

namespace OmduSetup.Tests;

public class EngineTests
{
    private static readonly byte[] HookDll = Encoding.ASCII.GetBytes("MZ fake hook dll v1");

    private static InstallOptions Opts(string game, string inst, List<string>? log = null, IReadOnlyList<(string, byte[])>? hooks = null, bool force = false) => new()
    {
        GameRoot = game,
        InstallDir = inst,
        ServerExe = Encoding.ASCII.GetBytes("MZ fake server"),
        HookFiles = hooks ?? Array.Empty<(string, byte[])>(),
        ForceUnknownBuild = force,
        Log = s => log?.Add(s),
    };

    private static void PreKey(string inst)
    {
        Directory.CreateDirectory(inst);
        File.WriteAllText(Path.Combine(inst, ServerKey.FileName), Staged.KeyXml);
    }

    [Fact]
    public void FullInstallUninstallRestoresEveryFileExactly()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        PreKey(inst);
        // A pre-existing file with the hook's name must be backed up and restored.
        string preHook = GameLayout.ToLocal(game, GameLayout.HookDirRel + "/x3daudio1_7.dll");
        File.WriteAllText(preHook, "someone else's dll");
        var before = Staged.Snapshot(game);

        Assert.Equal(InstallState.NotInstalled, SetupEngine.Status(game, inst));
        var log = new List<string>();
        var hooks = new List<(string, byte[])> { ("x3daudio1_7.dll", HookDll), ("omdu_hook.dll", HookDll) };
        SetupEngine.Install(Opts(game, inst, log, hooks));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));

        string mod = Staged.Modulus(Staged.KeyXml);
        byte[] dll = File.ReadAllBytes(GameLayout.ToLocal(game, GameLayout.AssemblyRel));
        Assert.Equal(2, AssemblyPatcher.CountModulus(dll, mod));
        Assert.True(ConfigPatcher.IsPatched(File.ReadAllBytes(GameLayout.ToLocal(game, GameLayout.ConfigRel))));
        Assert.Equal(HookDll, File.ReadAllBytes(preHook));
        Assert.True(File.Exists(Path.Combine(inst, SetupEngine.ServerExeName)));
        var mc = JsonNode.Parse(File.ReadAllText(Path.Combine(inst, SetupEngine.MatchConfigName)))!;
        Assert.Equal(game, (string)mc["GameRoot"]!);

        var manifest = BackupManifest.Load(SetupEngine.BackupDir(inst))!;
        Assert.Equal(KnownBuild.OriginalAssemblySha256, manifest.Find(GameLayout.AssemblyRel)!.OriginalSha256);
        Assert.Equal(6, manifest.Files.Count); // dll, cfg, 2 ini, 2 hooks
        Assert.False(manifest.Find(GameLayout.HookDirRel + "/omdu_hook.dll")!.ExistedBefore);
        Assert.True(manifest.Find(GameLayout.HookDirRel + "/x3daudio1_7.dll")!.ExistedBefore);

        // Re-running is a no-op on the game files and does not re-backup.
        var afterFirst = Staged.Snapshot(game);
        SetupEngine.Install(Opts(game, inst, null, hooks));
        Assert.Equal(afterFirst, Staged.Snapshot(game));
        Assert.Equal(6, BackupManifest.Load(SetupEngine.BackupDir(inst))!.Files.Count);

        // The server rewrites ini files at match start and leaves "<file>.omdu-orig".
        string ini = GameLayout.ToLocal(game, GameLayout.RuntimeIniRels[0]);
        File.Copy(ini, ini + GameLayout.RuntimeIniServerBackupSuffix);
        File.AppendAllText(ini, "\r\n[SpitfireGame.RGameReplicationInfo]\r\nPlayerCountOverride=1\r\n");

        var r = SetupEngine.Uninstall(inst, s => log.Add(s));
        Assert.True(r.Ok, string.Join("\n", r.Problems));
        Assert.Equal(before, Staged.Snapshot(game));
        Assert.False(Directory.Exists(SetupEngine.BackupDir(inst)));

        SetupEngine.RemoveInstallFiles(inst, keepData: true, skipFile: null, _ => { });
        Assert.True(File.Exists(Path.Combine(inst, ServerKey.FileName)));
        Assert.False(File.Exists(Path.Combine(inst, SetupEngine.ServerExeName)));
        SetupEngine.RemoveInstallFiles(inst, keepData: false, skipFile: null, _ => { });
        Assert.Empty(Directory.EnumerateFileSystemEntries(inst));
    }

    // Weeks of progress live next to the server: repair/update must not touch them, and "keep data" uninstall keeps
    // every file of them (accounts, .bak copies, social.json with friends/guilds, the server's rolling backups).
    [Fact]
    public void PlayerDataSurvivesRepairAndKeepDataUninstall()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        PreKey(inst);
        var data = new Dictionary<string, string>
        {
            ["accounts/76561190000000001.json"] = "{\"Level\":42}",
            ["accounts/76561190000000001.json.bak"] = "{\"Level\":41}",
            ["social.json"] = "{\"Guilds\":{}}",
            ["social.json.bak"] = "{}",
            ["account-backups/2026-12-14_101500/accounts/76561190000000001.json"] = "{\"Level\":40}",
            ["community_events.json"] = "[]",
            ["accounts-mod/76561190000000001.json"] = "{\"Level\":60}",
            ["progress-mod.json"] = "{\"Enabled\":true,\"XpFactor\":2}",
        };
        foreach (var (rel, text) in data)
        {
            string p = Path.Combine(inst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, text);
        }
        void AssertKept()
        {
            foreach (var (rel, text) in data) Assert.Equal(text, File.ReadAllText(Path.Combine(inst, rel)));
        }

        SetupEngine.Install(Opts(game, inst));
        AssertKept();
        SetupEngine.Install(Opts(game, inst));   // "Onar / Güncelle"
        AssertKept();
        Assert.Equal(2, SetupEngine.CountAccounts(inst));

        Assert.True(SetupEngine.Uninstall(inst, _ => { }).Ok);
        SetupEngine.RemoveInstallFiles(inst, keepData: true, skipFile: null, _ => { });
        AssertKept();
        Assert.False(File.Exists(Path.Combine(inst, SetupEngine.ServerExeName)));
    }

    [Fact]
    public void SteamVerifyResetIsRepairedAndKeyChangeRepatches()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        SetupEngine.Install(Opts(game, inst)); // generates its own key
        string dllPath = GameLayout.ToLocal(game, GameLayout.AssemblyRel);

        // Steam "verify integrity" puts the original back.
        File.Copy(GameLayout.ToLocal(Staged.Root, GameLayout.AssemblyRel), dllPath, true);
        File.SetAttributes(dllPath, FileAttributes.Normal);
        Assert.Equal(InstallState.NeedsRepair, SetupEngine.Status(game, inst));
        SetupEngine.Install(Opts(game, inst));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));

        // Key deleted -> a new key is generated and the DLL is re-patched from the backup.
        File.Delete(Path.Combine(inst, ServerKey.FileName));
        Assert.Equal(InstallState.NeedsRepair, SetupEngine.Status(game, inst));
        SetupEngine.Install(Opts(game, inst));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));
        string mod = ServerKey.TryReadModulus(Path.Combine(inst, ServerKey.FileName), out _)!;
        Assert.Equal(2, AssemblyPatcher.CountModulus(File.ReadAllBytes(dllPath), mod));

        Assert.True(SetupEngine.Uninstall(inst, _ => { }).Ok);
        Assert.Equal(KnownBuild.OriginalAssemblySha256, Hashing.Sha256File(dllPath));
    }

    [Fact]
    public void RefusesUnknownDllWithoutTouchingAnything()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        string dllPath = GameLayout.ToLocal(game, GameLayout.AssemblyRel);
        byte[] b = File.ReadAllBytes(dllPath); b[1000] ^= 0xFF; File.WriteAllBytes(dllPath, b);
        var before = Staged.Snapshot(game);
        Assert.Equal(InstallState.UnknownBuild, SetupEngine.Status(game, inst));
        Assert.Throws<SetupException>(() => SetupEngine.Install(Opts(game, inst)));
        Assert.Equal(before, Staged.Snapshot(game));
        Assert.Null(BackupManifest.Load(SetupEngine.BackupDir(inst)));
        // --force-unknown-build patches it (modulus is still there twice) and uninstall restores the modified file.
        SetupEngine.Install(Opts(game, inst, force: true));
        Assert.True(SetupEngine.Uninstall(inst, _ => { }).Ok);
        Assert.Equal(before, Staged.Snapshot(game));
    }

    [Fact]
    public void RefusesOtherBuildNumber()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        File.WriteAllText(GameLayout.ToLocal(game, GameLayout.VersionRel), "11200");
        var before = Staged.Snapshot(game);
        Assert.Throws<SetupException>(() => SetupEngine.Install(Opts(game, t.Sub("inst"))));
        Assert.Equal(before, Staged.Snapshot(game));
    }

    [Fact]
    public void RollsBackWhenASecondWriteFails()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        PreKey(inst);
        var before = Staged.Snapshot(game);
        // Block the temp file AtomicFile uses for the config so the second write throws.
        string cfg = GameLayout.ToLocal(game, GameLayout.ConfigRel);
        string blocker = Path.Combine(Path.GetDirectoryName(cfg)!, "." + Path.GetFileName(cfg) + ".omdu-tmp");
        Directory.CreateDirectory(blocker);
        Assert.ThrowsAny<Exception>(() => SetupEngine.Install(Opts(game, inst)));
        Directory.Delete(blocker);
        Assert.Equal(before, Staged.Snapshot(game));
        // The manifest exists (backups were made) and the next install works.
        SetupEngine.Install(Opts(game, inst));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));
        Assert.True(SetupEngine.Uninstall(inst, _ => { }).Ok);
        Assert.Equal(before, Staged.Snapshot(game));
    }

    [Fact]
    public void RefusesSecondGameFolderWhileFirstIsPatched()
    {
        using var t = new TempDir();
        string g1 = Staged.MakeGameCopy(t.Sub("g1"));
        string g2 = Staged.MakeGameCopy(t.Sub("g2"));
        string inst = t.Sub("inst");
        PreKey(inst);
        SetupEngine.Install(Opts(g1, inst));
        Assert.Throws<SetupException>(() => SetupEngine.Install(Opts(g2, inst)));
        // First folder deleted (game moved): the old backup is set aside and the new folder installs.
        Directory.Delete(g1, true);
        SetupEngine.Install(Opts(g2, inst));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(g2, inst));
    }

    [Fact]
    public void UninstallReportsCorruptBackupAndKeepsIt()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        PreKey(inst);
        SetupEngine.Install(Opts(game, inst));
        string bf = GameLayout.ToLocal(SetupEngine.BackupDir(inst), "files/" + GameLayout.AssemblyRel);
        File.AppendAllText(bf, "x");
        var r = SetupEngine.Uninstall(inst, _ => { });
        Assert.False(r.Ok);
        Assert.True(Directory.Exists(SetupEngine.BackupDir(inst)));
        // The patched DLL was not overwritten with garbage.
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));
    }

    [Fact]
    public void MatchConfigKeepsOtherSettings()
    {
        using var t = new TempDir();
        string p = Path.Combine(t.Path, "match-config.json");
        File.WriteAllText(p, "{ // comment\n \"HostMode\": \"Dedicated\", \"gameroot\": \"old\", }");
        SetupEngine.WriteMatchConfig(p, @"D:\SteamLibrary\steamapps\common\OrcsMustDieUnchained");
        var o = JsonNode.Parse(File.ReadAllText(p))!.AsObject();
        Assert.Equal("Dedicated", (string)o["HostMode"]!);
        Assert.Equal(@"D:\SteamLibrary\steamapps\common\OrcsMustDieUnchained", (string)o["GameRoot"]!);
        Assert.Equal(2, o.Count);

        SetupEngine.WriteMatchConfig(p, "G", allowFriends: true);
        Assert.True(SetupEngine.AllowsFriends(t.Path));
        SetupEngine.WriteMatchConfig(p, "G");            // null keeps the setting
        Assert.True(SetupEngine.AllowsFriends(t.Path));
        SetupEngine.WriteMatchConfig(p, "G", allowFriends: false);
        Assert.False(SetupEngine.AllowsFriends(t.Path));
        Assert.Equal("127.0.0.1", (string)JsonNode.Parse(File.ReadAllText(p))!["Bind"]!);
    }

    [Fact]
    public void JoinFriendPatchesFriendKeyAndHostThenSwitchesBack()
    {
        using var t = new TempDir();
        string game = Staged.MakeGameCopy(t.Sub("game"));
        string inst = t.Sub("inst");
        var before = Staged.Snapshot(game);
        string friendMod = Staged.Modulus(Staged.KeyXml);   // stands in for the friend's server key
        var friend = new FriendLink { Host = FriendLink.NormalizeHost("26.1.2.3"), Modulus = friendMod };
        Assert.Equal("26.1.2.3:8080", friend.Host);

        SetupEngine.Install(new InstallOptions { GameRoot = game, InstallDir = inst, Friend = friend, HookFiles = new List<(string, byte[])> { ("x3daudio1_7.dll", HookDll) } });
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));
        Assert.Equal(2, AssemblyPatcher.CountModulus(File.ReadAllBytes(GameLayout.ToLocal(game, GameLayout.AssemblyRel)), friendMod));
        string cfg = Encoding.UTF8.GetString(File.ReadAllBytes(GameLayout.ToLocal(game, GameLayout.ConfigRel)));
        Assert.Contains("<ServerConfigURL>http://26.1.2.3:8080/router/pc/{0}</ServerConfigURL>", cfg);
        Assert.False(File.Exists(Path.Combine(inst, SetupEngine.ServerExeName)));
        Assert.False(File.Exists(Path.Combine(inst, ServerKey.FileName)));
        Assert.Equal("26.1.2.3:8080", FriendLink.Load(inst)!.Host);
        Assert.True(File.Exists(GameLayout.ToLocal(game, GameLayout.HookDirRel + "/x3daudio1_7.dll")));

        // Back to a server on this PC: own key, 127.0.0.1, friend.json gone.
        PreKey(inst);
        SetupEngine.Install(Opts(game, inst));
        Assert.Null(FriendLink.Load(inst));
        Assert.Equal(InstallState.Installed, SetupEngine.Status(game, inst));
        Assert.True(ConfigPatcher.IsPatched(File.ReadAllBytes(GameLayout.ToLocal(game, GameLayout.ConfigRel))));

        Assert.True(SetupEngine.Uninstall(inst, _ => { }).Ok);
        Assert.Equal(before, Staged.Snapshot(game));
    }

    [Theory]
    [InlineData("26.10.20.30", "26.10.20.30:8080")]
    [InlineData(" 192.168.1.5:9000 ", "192.168.1.5:9000")]
    [InlineData("http://myhost.example:8080/", "myhost.example:8080")]
    public void NormalizesFriendHost(string input, string expected) => Assert.Equal(expected, FriendLink.NormalizeHost(input));

    [Theory]
    [InlineData("")]
    [InlineData("127.0.0.1")]
    [InlineData("1.2.3.4:99999")]
    [InlineData("a b")]
    public void RejectsBadFriendHost(string input) => Assert.Throws<SetupException>(() => FriendLink.NormalizeHost(input));
}

public class SteamLocatorTests
{
    [Fact]
    public void PrefersLibraryWithAppManifestOverLeftover()
    {
        using var t = new TempDir();
        string steam = t.Sub("Steam");
        string lib = t.Sub("SteamLibrary");
        // Leftover copy (like the old Rechained folder) under the main Steam folder, without appmanifest.
        Staged.MakeGameCopy(Path.Combine(steam, "steamapps", "common", "OrcsMustDieUnchained"));
        // Active install in a second library, with appmanifest and listed under "apps".
        Staged.MakeGameCopy(Path.Combine(lib, "steamapps", "common", "OrcsMustDieUnchained"));
        File.WriteAllText(Path.Combine(lib, "steamapps", "appmanifest_427270.acf"),
            "\"AppState\"\n{\n\t\"appid\"\t\t\"427270\"\n\t\"installdir\"\t\t\"OrcsMustDieUnchained\"\n}\n");
        string libEsc = lib.Replace("\\", "\\\\");
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"" + steam.Replace("\\", "\\\\") + "\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"228980\"\t\t\"1\"\n\t\t}\n\t}\n" +
            "\t\"1\"\n\t{\n\t\t\"path\"\t\t\"" + libEsc + "\"\n\t\t\"label\"\t\t\"\"\n\t\t\"apps\"\n\t\t{\n\t\t\t\"427270\"\t\t\"21474836480\"\n\t\t}\n\t}\n}\n");

        var c = SteamLocator.FindCandidates(new[] { steam });
        Assert.Equal(2, c.Count);
        Assert.Equal(Path.Combine(lib, "steamapps", "common", "OrcsMustDieUnchained"), c[0].Path);
        Assert.True(c[0].HasAppManifest && c[0].ListedInLibrary);
        Assert.False(c[1].HasAppManifest);
    }

    [Fact]
    public void ParsesEscapedWindowsPaths()
    {
        var kv = SteamLocator.ParseVdf("\"libraryfolders\" { \"1\" { \"path\" \"D:\\\\SteamLibrary\" } }");
        var lf = (Dictionary<string, object>)kv["libraryfolders"];
        Assert.Equal(@"D:\SteamLibrary", ((Dictionary<string, object>)lf["1"])["path"]);
    }
}
