using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NetworkProtocols;

// The map select screens (Survival / Endless / Sabotage / Weekly Challenge / Custom Games, Chaos Trials, post-game).
// Every name the server sends must be one the client has: the asset list is data/client-assets/map-display-assets.txt
// next to the server (generated from the menu's resources.assets and Dashboard_en.txt by tools/maps/gen_map_display.py).
//   UIMapItem.InitMapItem           tile sprite "{SplashImage}_camp_sm" (NGUI atlas lookup: exact case), tile text
//                                   SubBucketSuggestedLevel
//   MapSummaryData / overview tile  Resources "MapImages/{SplashImage}_camp_med" (Unity Resources: any case)
//   UICampaignMapDetailsView        Resources "MiniMaps/MiniMap_{MinimapImage}", Description, Mobs -> FindCardByMobGUID ->
//                                   card -> sprite "Ico_{CardPrefab}", special condition flags
public static partial class Program
{
    static void MapDisplay()
    {
        string dir = Environment.GetEnvironmentVariable("OMDU_SERVER_DIR") ?? ".";
        string path = Path.Combine(dir, "data", "client-assets", "map-display-assets.txt");
        if (!File.Exists(path)) { Checks.Fail("maps", $"client asset list missing: {path}"); return; }
        var sprites = new HashSet<string>(StringComparer.Ordinal);
        var textures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var locKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(path))
        {
            if (line.StartsWith("#")) continue;
            var p = line.Split(' ', 2);
            if (p.Length < 2) continue;
            if (p[0] == "sprite") sprites.Add(p[1]);
            else if (p[0] == "texture") textures.Add(p[1]);
            else if (p[0] == "loc") locKeys.Add(p[1]);
        }
        Checks.Expect(sprites.Count > 100 && textures.Count > 90 && locKeys.Count > 50, "maps", "client asset list looks truncated");
        var shown = new[] { eMapGameType.MapGameType_Survival, eMapGameType.MapGameType_Rift, eMapGameType.MapGameType_Sabotage, eMapGameType.MapGameType_Challenge };
        int checkedMaps = 0, mobs = 0;
        foreach (var m in DB.LobbyService.MapList.Where(m => shown.Contains(m.GameType)))
        {
            checkedMaps++;
            string what = $"{m.GameType} map {m.ID} ({m.DisplayName})";
            // Art.
            if (!Checks.Expect(!string.IsNullOrEmpty(m.SplashImage), "maps", $"{what}: no SplashImage, the tile and post-game image are blank")) continue;
            Checks.Expect(textures.Contains($"MapImages/{m.SplashImage}_camp_med"), "maps", $"{what}: texture MapImages/{m.SplashImage}_camp_med does not exist");
            if (!sprites.Contains($"{m.SplashImage}_camp_sm"))
            {
                // Archmage Library / Riftmaker's Temple art exists only as the _camp_med texture (weekly challenge tile).
                bool anyCase = sprites.Any(s => string.Equals(s, $"{m.SplashImage}_camp_sm", StringComparison.OrdinalIgnoreCase));
                if (anyCase || m.GameType != eMapGameType.MapGameType_Challenge)
                    Checks.Fail("maps", $"{what}: atlas sprite {m.SplashImage}_camp_sm does not exist (case-sensitive), the map tile is blank");
                else Checks.Note($"{what}: no tile sprite exists for {m.SplashImage} (client has only the _camp_med texture)");
            }
            Checks.Expect(textures.Contains($"MiniMaps/MiniMap_{m.MinimapImage}"), "maps", $"{what}: no minimap texture MiniMaps/MiniMap_{m.MinimapImage}");
            // Texts (the test client's Localization.Get returns the key itself).
            Checks.Expect(!string.IsNullOrWhiteSpace(m.SubBucketSuggestedLevel), "maps", $"{what}: empty level range text");
            if (m.SubBucketSuggestedLevel.StartsWith("MapSubBucketSuggestedLevelRange."))
                Checks.Expect(locKeys.Contains(m.SubBucketSuggestedLevel), "maps", $"{what}: level range key {m.SubBucketSuggestedLevel} is not in the client's table");
            Checks.Expect(!string.IsNullOrWhiteSpace(m.Description), "maps", $"{what}: empty description");
            if (m.Description.StartsWith("MapDescriptions."))
                Checks.Expect(locKeys.Contains(m.Description), "maps", $"{what}: description key {m.Description} is not in the client's table");
            // Notable enemies: what UICampaignMapDetailsView.PopulateMinionDisplay does with each GUID.
            if (m.Mobs.Count == 0)
            {
                if (m.GameType == eMapGameType.MapGameType_Sabotage) Checks.Note($"{what}: no notable enemies (its onslaught has no wave block at this Sabotage level)");
                else Checks.Fail("maps", $"{what}: NOTABLE ENEMIES is empty");
            }
            // One row: the panel's MinionDisplayGrid is a UIGrid with maxPerLine 7 and the Special Conditions block starts
            // one row below it (level8 prefab), so an 8th icon wraps onto the Special Conditions heading.
            Checks.Expect(m.Mobs.Count <= 7, "maps", $"{what}: {m.Mobs.Count} notable enemies, more than one row (7)");
            foreach (var g in m.Mobs)
            {
                mobs++;
                var obj = DB.DataMap.FindCardByMobGUID(g);
                if (!Checks.Expect(obj != null, "maps", $"{what}: mob {g} has no DataMap entry with a card (tile shows 'Missing GUID')")) continue;
                var card = DB.CardDatabase.FindCard(obj.CardGUID);
                if (!Checks.Expect(card != null, "maps", $"{what}: mob {g} card {obj.CardGUID} not in CardDatabase")) continue;
                Checks.Expect(sprites.Contains($"Ico_{card.CardPrefab}"), "maps", $"{what}: mob {g} icon Ico_{card.CardPrefab} is not an atlas sprite");
            }
            Checks.Expect(m.Mobs.Distinct().Count() == m.Mobs.Count, "maps", $"{what}: duplicate notable enemies");
            // Special conditions: every battleground names its enemy faction (Survival / Weekly also show the par time).
            if (m.Mobs.Count > 0)
                Checks.Expect(m.SpecialConditionFlags != RDBGameMap.MapSpecialConditions.None, "maps", $"{what}: no special condition (enemy faction) icon");
        }
        Checks.Expect(checkedMaps > 100, "maps", $"only {checkedMaps} maps checked");
        // Live (1.6-era let's-play frame, Play > Battlegrounds > Apprentice > Eventide Ramparts): NOTABLE ENEMIES shows
        // exactly two icons, Gnoll Hunters (blue frame) then Bulgod the Armored Ogre (red boss frame); none of the line
        // troops its waves also send (Light / Medium / Heavy / Crossbow Orcs, Ogres, Kobold Runners).
        var eventide = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID / 10000 == 1
                                                                   && m.DisplayName == "Eventide Ramparts");
        if (Checks.Expect(eventide != null, "maps", "no Apprentice Eventide Ramparts battleground"))
        {
            var names = new List<string>();
            foreach (var g in eventide.Mobs)
            {
                var o = DB.DataMap.FindCardByMobGUID(g);
                var c = o == null ? null : DB.CardDatabase.FindCard(o.CardGUID);
                names.Add(c == null ? $"? {g}" : $"{c.CardDisplayName}{(c.ItemType == CardType.eCardType_Boss ? " [boss]" : "")}");
            }
            Checks.Expect(eventide.Mobs.SequenceEqual(new ulong[] { 100280, 100285 }), "maps",
                $"Apprentice Eventide Ramparts notable enemies: {string.Join(", ", names)}; live: Gnoll Hunters, Bulgod the Armored Ogre [boss]");
        }
        // Live: each Survival battleground in one difficulty shows its own sub-range, not the difficulty's whole range.
        var loc = LoadClientLoc(out _);
        if (loc != null)
        {
            var apprentice = DB.LobbyService.MapList.Where(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID / 10000 == 1)
                                                    .Select(m => loc.TryGetValue(m.SubBucketSuggestedLevel, out var t) ? t : m.SubBucketSuggestedLevel)
                                                    .Distinct().OrderBy(t => t).ToList();
            Checks.Expect(string.Join(", ", apprentice) == "Level Range (1-3), Level Range (4-6), Level Range (7-10)", "maps",
                $"Apprentice Survival tiles show {string.Join(", ", apprentice)}; live: Level Range (1-3), (4-6), (7-10)");
        }
        Checks.Note($"map display: {checkedMaps} maps, {mobs} notable enemy icons checked against {sprites.Count} sprites / {textures.Count} textures");
    }
}
