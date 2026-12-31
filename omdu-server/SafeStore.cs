using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace OmduServer;

// Crash-safe file writes for everything the player keeps (accounts\*.json, social.json).
//   write <file>.tmp -> flush to disk -> replace <file>, keeping the previous version as <file>.bak
// A crash or power cut at any moment leaves either the old or the new complete file (and the .bak). Readers try
// <file>, then <file>.bak, then the newest copy in account-backups\ (DailyBackup), and never treat "could not read"
// (file locked by an antivirus, disk error) like "the file is broken".
public static class SafeFile
{
    public static readonly UTF8Encoding Utf8NoBom = new(false);

    public static void WriteAllTextAtomic(string path, string content)
    {
        if (content == null) throw new ArgumentNullException(nameof(content));
        byte[] data = Utf8NoBom.GetBytes(content);
        string tmp = path + ".tmp";
        string bak = path + ".bak";
        Exception last = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (attempt > 0) Thread.Sleep(50 * attempt);   // antivirus / indexer holding the file for a moment
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
                var cur = new FileInfo(path);
                if (cur.Exists && cur.Length > 0)
                {
                    // Atomic swap; the old file becomes .bak. An empty old file is not worth keeping over a good .bak.
                    try { File.Replace(tmp, path, bak, ignoreMetadataErrors: true); }
                    catch (PlatformNotSupportedException) { File.Copy(path, bak, true); File.Move(tmp, path, true); }
                }
                else File.Move(tmp, path, true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                last = ex;
            }
        }
        throw new IOException($"could not write {path}: {last?.Message}", last);
    }

    // Reads the first candidate that exists, is readable and passes `parse` (which returns null for invalid content).
    // ioFailure: a candidate existed but could not be read at all (locked / access denied / disk error); reading stops
    // there (null) and the caller must then not overwrite anything. corrupt: candidates that were read but did not parse.
    public static T ReadFirstValid<T>(IEnumerable<string> candidates, Func<string, T> parse, out string usedPath,
        out bool ioFailure, out List<string> corrupt) where T : class
    {
        usedPath = null;
        ioFailure = false;
        corrupt = new List<string>();
        foreach (string p in candidates)
        {
            if (p == null || !File.Exists(p)) continue;
            string text = null;
            for (int attempt = 0; attempt < 5 && text == null; attempt++)
            {
                try { text = File.ReadAllText(p, Encoding.UTF8); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 4) { ioFailure = true; Log.Warn($"[save] cannot read {p}: {ex.Message}"); }
                    else Thread.Sleep(100 * (attempt + 1));
                }
            }
            // Exists but unreadable: do not fall back to an older copy (.bak, rolling backup), the caller would load stale
            // progress and save it over this newer file once it is readable again.
            if (text == null) return null;
            T value = null;
            try { if (!string.IsNullOrWhiteSpace(text) && text.IndexOf('\0') < 0) value = parse(text); }
            catch (Exception ex) { Log.Warn($"[save] {p} is damaged: {ex.Message}"); }
            if (value != null) { usedPath = p; return value; }
            corrupt.Add(p);
        }
        return null;
    }

    // Keeps a damaged file for later rescue (never deleted by the server).
    public static void SetAside(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            string aside = path + ".damaged-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(path, aside, true);
            Log.Warn($"[save] damaged file kept as {Path.GetFileName(aside)}");
        }
        catch (Exception ex) { Log.Warn($"[save] could not keep a copy of {path}: {ex.Message}"); }
    }
}

// Rolling backups of accounts\*.json, accounts-mod\*.json (mod mode) and social.json in <server>\account-backups\<yyyy-MM-dd_HHmmss>\.
// One at every server start (before anyone logs in) and one a day while it runs. Kept: the 3 newest, plus the newest
// of each of the last 7 days that have one. Only files that parse are copied, so a backup is never a broken file.
// (The installer's own backup\ folder holds original game files and is removed on uninstall; this one is not.)
public static class DailyBackup
{
    public const string FolderName = "account-backups";
    private const int KeepNewest = 3, KeepDays = 7;
    private static string _baseDir, _accountsDir, _root;
    private static readonly object _lock = new();

    public static string Root => _root;

    public static void Init(string baseDir, string accountsDir)
    {
        _baseDir = baseDir;
        _accountsDir = accountsDir;
        _root = Path.Combine(baseDir, FolderName);
    }

    // Backup folders, newest first.
    public static List<string> Folders()
    {
        try
        {
            if (_root == null || !Directory.Exists(_root)) return new List<string>();
            return Directory.GetDirectories(_root).Where(d => Stamp(d) != null).OrderByDescending(d => Stamp(d).Value).ToList();
        }
        catch { return new List<string>(); }
    }

    // Newest backed-up copy of a file: rel is "accounts/<id>.json", "accounts-mod/<id>.json" or "social.json".
    public static IEnumerable<string> CopiesOf(string rel) =>
        Folders().Select(d => Path.Combine(d, rel.Replace('/', Path.DirectorySeparatorChar))).Where(File.Exists);

    public static void RunIfDue(bool atStartup)
    {
        try
        {
            lock (_lock)
            {
                if (_root == null) return;
                var newest = Folders().Select(Stamp).FirstOrDefault();
                if (!atStartup && newest != null && DateTime.Now - newest.Value < TimeSpan.FromHours(24)) return;
                MakeBackup();
                Prune();
            }
        }
        catch (Exception ex) { Log.Warn($"[backup] failed: {ex.Message}"); }
    }

    private static void MakeBackup()
    {
        var files = new List<(string src, string rel)>();
        foreach (string dir in new[] { _accountsDir, Path.Combine(_baseDir, ProgressMod.AccountsFolder) }.Where(Directory.Exists))
            foreach (string f in Directory.GetFiles(dir, "*.json"))
                if (Path.GetExtension(f).Equals(".json", StringComparison.OrdinalIgnoreCase)) files.Add((f, Path.Combine(Path.GetFileName(dir), Path.GetFileName(f))));
        string social = Path.Combine(_baseDir, "social.json");
        if (File.Exists(social)) files.Add((social, "social.json"));
        if (files.Count == 0) return;

        string name = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
        string dest = Path.Combine(_root, name);
        if (Directory.Exists(dest)) return;
        string work = dest + ".partial";
        if (Directory.Exists(work)) Directory.Delete(work, true);
        foreach (var (_, rel) in files) Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, rel)));
        int copied = 0;
        foreach (var (src, rel) in files)
        {
            try
            {
                string text = File.ReadAllText(src, Encoding.UTF8);
                using (JsonDocument.Parse(text)) { }   // only good files go into a backup
                File.WriteAllText(Path.Combine(work, rel), text, SafeFile.Utf8NoBom);
                copied++;
            }
            catch (Exception ex) { Log.Warn($"[backup] skipped {rel}: {ex.Message}"); }
        }
        Directory.Move(work, dest);   // a half-made backup never looks like a finished one
        Log.Info($"[backup] {copied} file(s) saved in {FolderName}\\{name}");
    }

    private static void Prune()
    {
        var all = Folders();
        var keep = new HashSet<string>(all.Take(KeepNewest));
        foreach (var day in all.GroupBy(d => Stamp(d).Value.Date).OrderByDescending(g => g.Key).Take(KeepDays))
            keep.Add(day.First());
        foreach (string d in all.Where(d => !keep.Contains(d)))
        {
            try { Directory.Delete(d, true); } catch (Exception ex) { Log.Warn($"[backup] could not remove old {d}: {ex.Message}"); }
        }
        // Leftovers of a backup interrupted by a crash.
        try { foreach (string d in Directory.GetDirectories(_root, "*.partial")) Directory.Delete(d, true); } catch { }
    }

    private static DateTime? Stamp(string dir) =>
        DateTime.TryParseExact(Path.GetFileName(dir), "yyyy-MM-dd_HHmmss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var t) ? t : null;
}
