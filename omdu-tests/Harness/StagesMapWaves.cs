using System.Linq;
using NetworkProtocols;

// GameMap.NumWaves, every place the final client (build 2.7) reads it:
//   UICampaignMapDetailsView.MapNumWaves  "Waves: {0}" label. In the final client's play page (level8, MapView1/MapView2)
//                                         the NumWaves GameObject is inactive and no code or animation enables it: the
//                                         wave count is NOT shown on the Survival / Endless / Sabotage details panel
//                                         (the older patch showed it under the stars; the "Expand Info" button
//                                         (ShowMapInfo -> ShowMapInfoPopup -> UIGameInfoPopupPanel) took that row and
//                                         its popup lists enemies / conditions / hero victories, no wave count).
//   UIWeeklyChallengeTab.MapWaveLabel     active "WaveLabel" under the challenge name: "Waves: {NumWaves}".
//   MapSummaryData.MaxWaves               post-game "Wave X/Y" (UIPostGameRewardPanel2 logs an error if 0 on a
//                                         non-Endless map; Endless shows "Wave X" only).
//   Chaos Trials                          a key's MapGUID is a Survival map; its post-game uses that map's NumWaves.
public static partial class Program
{
    static void MapWaveCounts()
    {
        int n = 0;
        foreach (var m in DB.LobbyService.MapList)
        {
            string what = $"{m.GameType} map {m.ID} ({m.DisplayName})";
            switch (m.GameType)
            {
                case eMapGameType.MapGameType_Survival:
                case eMapGameType.MapGameType_Sabotage:
                case eMapGameType.MapGameType_Challenge:
                    n++;
                    Checks.Expect(m.NumWaves > 0 && m.NumWaves <= 20, "waves", $"{what}: NumWaves {m.NumWaves} (weekly tab 'Waves: N' / post-game 'Wave X/{m.NumWaves}')");
                    break;
                case eMapGameType.MapGameType_Rift:
                    n++;
                    Checks.Expect(m.NumWaves == 0, "waves", $"{what}: Endless map with NumWaves {m.NumWaves} (Endless has no final wave)");
                    break;
            }
        }
        Checks.Expect(n > 100, "waves", $"only {n} maps with a wave count checked");
        foreach (var k in Acct?.KeystoneInstanceList ?? new())
        {
            if (k.MapGUID == 0) continue;
            var map = DB.LobbyService.MapList.FirstOrDefault(m => m.ID == k.MapGUID);
            if (!Checks.Expect(map != null, "waves", $"Chaos Trial key {k.ID}: map {k.MapGUID} not in the map list")) continue;
            Checks.Expect(map.GameType == eMapGameType.MapGameType_Survival && map.NumWaves > 0, "waves",
                $"Chaos Trial key {k.ID}: map {map.DisplayName} is {map.GameType} with {map.NumWaves} waves (want a Survival map with a final wave)");
        }
    }
}
