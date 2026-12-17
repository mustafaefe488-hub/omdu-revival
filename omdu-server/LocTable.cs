using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OmduServer;

// The menu's own localization table, read the way the client reads it (RGameMgr.Awake, Localization, NGUI
// ByteReader.ReadDictionary): <SpitfireDashboard_Data>/StreamingAssets/Localization/<lang>/Dashboard_<lang>.txt,
// "key = value" lines, "//" comments, "\n" escapes, keys case-insensitive, Get(missing) returns the key itself.
//
// The server never ships this text. It only reads the player's own copy (or data/loc/ in a dev checkout) to check what
// it sends: quest and achievement names are built by the CLIENT from GUIDs ("Quests.Quest_{GUID}_Name",
// "Achievements.Achievement_{GUID}_Name" [client RDBQuest/RDBAchievement.Localize]), so only GUIDs that have a line
// in this table show real text. Everything else the server sends (map, bucket, chest, offer names) goes through
// Localization.Get, which falls back to the literal string, so plain English is shown as is.
public static class LocTable
{
    public const string DefaultLanguage = "en";
    private static readonly object Lock = new();
    private static Dictionary<string, string> _table;
    private static string _source;

    public static string Source { get { Ensure(); return _source; } }
    public static bool Loaded { get { Ensure(); return _table.Count > 0; } }

    public static bool Has(string key) { Ensure(); return key != null && _table.ContainsKey(key); }

    public static string Get(string key) { Ensure(); return key != null && _table.TryGetValue(key, out var v) ? v : key; }

    // The client's text for key, or fallback when the table is missing or lacks the key.
    public static string Text(string key, string fallback) { Ensure(); return key != null && _table.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback; }

    public static IEnumerable<string> Keys { get { Ensure(); return _table.Keys; } }

    public static string QuestNameKey(ulong guid) => $"Quests.Quest_{guid}_Name";
    public static string QuestDescKey(ulong guid) => $"Quests.Quest_{guid}_Desc";
    public static string AchievementNameKey(ulong guid) => $"Achievements.Achievement_{guid}_Name";

    // Candidate files, first existing wins: data/loc next to the server (dev), the game install (GameRoot), the
    // Dashboard data folder that holds the configured DataMap.xml (Resources/../StreamingAssets).
    public static IEnumerable<string> Candidates(string lang = DefaultLanguage)
    {
        string rel = Path.Combine("Localization", lang, $"Dashboard_{lang}.txt");
        yield return Path.Combine(AppContext.BaseDirectory, "data", "loc", $"Dashboard_{lang}.txt");
        var cfg = MatchConfig.Current;
        if (cfg.HasGameRoot)
            yield return Path.Combine(cfg.GameRoot, "Dashboard", "Bin", "SpitfireDashboard_Data", "StreamingAssets", rel);
        string dm = cfg.ResolveDataMap();
        string res = string.IsNullOrEmpty(dm) ? null : Path.GetDirectoryName(dm);
        if (!string.IsNullOrEmpty(res))
            yield return Path.Combine(res, "..", "StreamingAssets", rel);
    }

    public static Dictionary<string, string> Parse(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n', '\r'))
        {
            string line = raw.TrimStart(Enumerable.Range(0, 32).Select(i => (char)i).ToArray());
            if (line.Length == 0 || line.StartsWith("//")) continue;
            var parts = line.Split(new[] { '=' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2) d[parts[0].Trim()] = parts[1].Trim().Replace("\\n", "\n");
        }
        return d;
    }

    private static void Ensure()
    {
        if (_table != null) return;
        lock (Lock)
        {
            if (_table != null) return;
            var t = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string path = Candidates().FirstOrDefault(File.Exists);
                if (path != null)
                {
                    t = Parse(File.ReadAllText(path));
                    _source = Path.GetFullPath(path);
                }
            }
            catch (Exception ex) { Log.Warn($"[loc] could not read the client localization: {ex.Message}"); }
            _table = t;
        }
    }

    // Startup report: which client-built keys (quests, achievements) have no text in the player's table.
    public static void ReportMissing()
    {
        if (!Loaded)
        {
            Log.Info("[loc] client localization table not found (StreamingAssets/Localization/en/Dashboard_en.txt); quest and achievement names cannot be checked");
            return;
        }
        Log.Info($"[loc] client localization: {_table.Count} keys from {_source}");
        var quests = AccountQuests.Templates.Select(t => t.Guid).Where(g => !Has(QuestNameKey(g)) || !Has(QuestDescKey(g))).ToList();
        if (quests.Count > 0) Log.Warn($"[loc] quest GUIDs without client text (shown as raw keys): {string.Join(", ", quests)}");
        var ach = ConfigData.BuildAchievements().Select(a => a.AchievementGUID)
            .Where(g => !Has(AchievementNameKey(g)) || !Has($"Achievements.Achievement_{g}_Desc")).ToList();
        if (ach.Count > 0) Log.Warn($"[loc] achievement GUIDs without client text (shown as raw keys): {string.Join(", ", ach)}");
    }
}
