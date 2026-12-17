using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using NetworkProtocols;

// Text the player reads. The menu resolves most server strings with Localization.Get(x), which returns x itself when
// its table (StreamingAssets/Localization/<lang>/Dashboard_<lang>.txt) has no such key; store offer names are shown
// with no lookup at all; quest and achievement names are keys the CLIENT builds from GUIDs
// ("Quests.Quest_{GUID}_Name" RDBQuest.Localize, "Achievements.Achievement_{GUID}_Name" RDBAchievement.Localize).
// The client's real English table (Dashboard_en.txt from the game install, copied by run-tests.sh into the scratch
// game install) must be found, and every quest / achievement GUID the server sends (active quests, the Feats tab, reward
// messages in the inbox) must have its _Name and _Desc line in it.
public static partial class Program
{
    static readonly Regex RawKey = new(@"^[A-Za-z][A-Za-z0-9]*([._][A-Za-z0-9{}]+)+$");

    static Dictionary<string, string> LoadClientLoc(out string source)
    {
        source = null;
        var candidates = new List<string>();
        string dir = Environment.GetEnvironmentVariable("OMDU_SERVER_DIR") ?? ".";
        string gameRoot = Environment.GetEnvironmentVariable("OMDU_GAME_ROOT");
        if (!string.IsNullOrEmpty(gameRoot))
            candidates.Add(Path.Combine(gameRoot, "Dashboard", "Bin", "SpitfireDashboard_Data", "StreamingAssets", "Localization", "en", "Dashboard_en.txt"));
        candidates.Add(Path.Combine(dir, "data", "loc", "Dashboard_en.txt"));
        try
        {
            var cfg = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, "match-config.json")));
            if (cfg.RootElement.TryGetProperty("DataMapFile", out var dm) && !string.IsNullOrEmpty(dm.GetString()))
                candidates.Add(Path.Combine(Path.GetDirectoryName(dm.GetString()), "..", "StreamingAssets", "Localization", "en", "Dashboard_en.txt"));
        }
        catch { }
        string path = candidates.FirstOrDefault(File.Exists);
        if (path == null) return null;
        source = path;
        // NGUI ByteReader.ReadDictionary, keys case-insensitive (Localization.Set).
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadAllText(path).Split('\n', '\r'))
        {
            string line = raw.TrimStart(Enumerable.Range(0, 32).Select(i => (char)i).ToArray());
            if (line.Length == 0 || line.StartsWith("//")) continue;
            var p = line.Split(new[] { '=' }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 2) d[p[0].Trim()] = p[1].Trim();
        }
        return d;
    }

    static void TextShown()
    {
        var loc = LoadClientLoc(out var src);
        if (loc == null) Checks.Fail("text", "client localization table (Dashboard_en.txt from the game install) not found: quest/achievement keys unchecked");
        else Checks.Note($"client localization: {loc.Count} keys ({src})");

        // Names that go through Localization.Get: a raw key is only acceptable if the client's table has it.
        void Resolved(string s, string what)
        {
            if (string.IsNullOrEmpty(s) || !RawKey.IsMatch(s)) return;
            if (loc == null) Checks.Note($"{what} is a loc key '{s}' (no table to check it)");
            else if (!loc.ContainsKey(s)) Checks.Fail("text", $"{what} '{s}' is a raw key the client cannot resolve");
        }
        // Names shown with no lookup at all.
        void Verbatim(string s, string what)
        {
            if (string.IsNullOrEmpty(s)) Checks.Fail("text", $"{what} is empty");
            else if (RawKey.IsMatch(s)) Checks.Fail("text", $"{what} '{s}' is shown verbatim and looks like a raw key");
        }

        foreach (var m in DB.LobbyService.MapList)
        {
            Resolved(m.DisplayName, $"map {m.ID} name");
            Resolved(m.Description, $"map {m.ID} description");
            if (m.GameType == eMapGameType.MapGameType_Challenge)
                Checks.Expect(!string.IsNullOrWhiteSpace(m.Description), "text",
                    $"weekly challenge map {m.ID} ({m.DisplayName}) has no description: UIWeeklyChallengeTab shows an empty box");
        }
        var ch = DB.ConfigService.ChallengeData;
        if (ch != null)
        {
            var cm = DB.LobbyService.MapList.Find(m => m.ID == ch.GameMapID);
            Checks.Expect(cm != null && !string.IsNullOrWhiteSpace(cm.Description), "text", $"active weekly challenge (map {ch.GameMapID}) has no description");
        }
        foreach (var b in DB.ConfigService.BucketDefinitions.Buckets.Where(b => b.BucketID != 0))   // 0: client-made prologue
        {
            Resolved(b.BucketName, $"bucket {b.BucketID} name");
            Resolved(b.BucketDescription, $"bucket {b.BucketID} description");
        }
        var offers = DB.StoreService.CurrentStore?.Offers ?? new List<RDBOffer>();
        foreach (var o in offers) Verbatim(o.Name, $"store offer {o.OfferID} name");

        var quests = DB.QuestService.Quests ?? new List<RDBQuest>();
        Checks.Expect(quests.Count > 0, "text", "no active quests to check");
        foreach (var q in quests) QuestTextResolves(loc, q.GUID, "quest");
        var feats = DB.AchievementService.Achievements ?? new List<RDBAchievement>();
        Checks.Expect(feats.Count > 0, "text", "no achievements to check");
        foreach (var a in feats) AchievementTextResolves(loc, a.GUID, "achievement");
        RewardMessageTextResolves(loc);
        Checks.Note($"text: {quests.Count} quests and {feats.Count} achievements checked against the live table");
    }

    // The client builds these keys itself (RDBQuest / RDBAchievement.Localize, the reward messages' titles).
    static void QuestTextResolves(Dictionary<string, string> loc, ulong guid, string what)
    {
        if (loc == null) return;
        foreach (var part in new[] { "Name", "Desc" })
        {
            string key = $"Quests.Quest_{guid}_{part}";
            Checks.Expect(loc.TryGetValue(key, out var v) && v.Length > 0, "text", $"{what} {guid} has no client text: the menu shows '{key}'");
        }
    }

    static void AchievementTextResolves(Dictionary<string, string> loc, ulong guid, string what)
    {
        if (loc == null) return;
        foreach (var part in new[] { "Name", "Desc" })
        {
            string key = $"Achievements.Achievement_{guid}_{part}";
            Checks.Expect(loc.TryGetValue(key, out var v) && v.Length > 0, "text", $"{what} {guid} has no client text: the menu shows '{key}'");
        }
    }

    // Quest / achievement reward messages in the inbox name their quest / achievement by GUID too.
    static void RewardMessageTextResolves(Dictionary<string, string> loc)
    {
        foreach (var m in Acct.PlayerMessages.OfType<RDBQuestRewardMessage>()) QuestTextResolves(loc, m.QuestGUID, "quest reward message:");
        foreach (var m in Acct.PlayerMessages.OfType<RDBAchievementRewardMessage>()) AchievementTextResolves(loc, m.AchievementGUID, "achievement reward message:");
    }
}
