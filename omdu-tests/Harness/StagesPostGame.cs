using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using NetworkProtocols;
using Spitfire.Services.Lobby;

// End of a Survival match as the original menu sees it, driven the way the game hook drives it:
//   POST /match/result (hook, from RGameReplicationInfo.GameOverManGameOver)  or  GET /match/alive stops (host gone)
//   -> DataGameResults + PlayerAwardNotification (RHeroSelectPageMgr3.GotoPostGameifReady needs both)
//   -> PostGameRewardPage: RPostGameRewardDataSource builds its panels (the client's own classes, ClientSrc/PostGame)
//   -> PostGameStatsPage: TeamStats[0/1], own row by name, LeaveCurrentLobby.
public static partial class Program
{
    static ulong PostGameMapId;
    static int PostGameMapStars;

    // A survival map without stars yet when there is one: the first win there earns new stars (star rewards on the map
    // summary) and a first hero victory (hero chest), the two things that drive MapSummaryAnimation's reward steps.
    static RDBGameMap PostGameMap()
    {
        bool Rated(RDBGameMap m) => m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048 && m.NumWaves > 0 && m.ParCompletionTime.TotalSeconds > 0;
        return DB.LobbyService.MapList.FirstOrDefault(m => Rated(m) && Acct.GetStarsEarnedForMap(m.ID) == 0)
            ?? DB.LobbyService.MapList.FirstOrDefault(Rated)
            ?? DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048);
    }

    static GameTarget LaunchSurvival(RDBGameMap map) =>
        LaunchFromHeroSelect(() => DB.LobbyService.CreateDirectLobby(Acct.Name, "CampaignSolo", eGameType.PVEDirectSurvival, true, eBotDifficulty.BotDifficulty_None, map.ID,
            (r, a, m) => MenuClient.Record("Lobby.cb", new object[] { r })), map.ID, eGameType.PVEDirectSurvival);

    static string MatchIdOf(GameTarget t) => Regex.Match(t.AdditionalGameLaunchParams ?? "", @"-omdumatch=(\w+)").Groups[1].Value;

    static System.Net.HttpStatusCode Http(string method, string pathAndQuery, string body = null)
    {
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var req = new HttpRequestMessage(new HttpMethod(method), results + pathAndQuery);
        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return http.Send(req).StatusCode;
    }

    // Exactly what omdu-hook results.cpp ToJson() sends (field names, order, extra player fields, non-ASCII bot name).
    static string HookJson(GameTarget t, bool victory, long wave, long stars, long rift, long startRift, long seconds, long parTime, long endingWave, long firstWave = 0)
    {
        string me = Acct.Name.Replace("\\", "\\\\").Replace("\"", "\\\"");
        return "{" +
               $"\"matchId\":\"{MatchIdOf(t)}\",\"joinKey\":{t.PlayerJoinKey}," +
               $"\"victory\":{(victory ? "true" : "false")},\"cancelled\":false,\"wave\":{wave},\"score\":{(victory ? 48211 : 9120)},\"stars\":{stars},\"durationSeconds\":{seconds}," +
               $"\"riftPoints\":{rift},\"startingRiftPoints\":{startRift},\"parTimeSeconds\":{parTime},\"gameEndingWave\":{endingWave},\"firstWaveSeconds\":{firstWave}," +
               "\"players\":[" +
               $"{{\"joinKey\":{t.PlayerJoinKey},\"kills\":412,\"deaths\":2,\"score\":3810,\"trapKills\":350,\"coinEarned\":9100,\"damageDealt\":120345,\"bestCombo\":37,\"name\":\"{me}\"," +
               "\"assists\":4,\"trapDamage\":98000,\"combos\":61,\"comboCoinEarned\":1220,\"trapsBuilt\":44,\"trapsSold\":3,\"peakTraps\":41,\"shotsFired\":900,\"shotsHit\":610," +
               "\"healingDone\":5000,\"damageTaken\":7300,\"primaryAbilityUses\":120,\"secondaryAbilityUses\":30}," +
               "{\"joinKey\":-5,\"kills\":-1,\"deaths\":0,\"score\":-12,\"trapKills\":0,\"coinEarned\":0,\"damageDealt\":0,\"bestCombo\":0,\"name\":\"Zoë Gnôme\"}" +
               "],\"source\":\"hook\"}";
    }

    // Stars the way the game rates them (GetSurvivalStarRating): rift-point thresholds + par time; 0 on a loss.
    static int GameStars(bool victory, long rift, long startRift, long seconds, RDBGameMap map)
    {
        if (!victory || rift <= 0) return 0;
        double f = (double)rift / startRift;
        int s = 1 + (f >= 0.4 ? 1 : 0) + (f >= 0.75 ? 1 : 0) + (f >= 1 ? 1 : 0);
        if (seconds <= map.ParCompletionTime.TotalSeconds) s++;
        return s;
    }

    static void PostGameWon() => PostGameSurvival(victory: true);
    static void PostGameLost() => PostGameSurvival(victory: false);

    static void PostGameSurvival(bool victory)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMDU_RESULTS"))) { Checks.Note("OMDU_RESULTS not set"); return; }
        var map = PostGameMap();
        if (!Checks.Expect(map != null, "postgame", "no survival map")) return;
        var t = LaunchSurvival(map);
        if (t == null) return;
        if (!Checks.Expect(MatchIdOf(t).Length == 32, "postgame", "no -omdumatch=<id> on the launch line (the hook reports with it)")) { LeaveLobby(); return; }

        // The host hook's heartbeat runs while the game does.
        Checks.Expect(Http("GET", $"/match/alive?match={MatchIdOf(t)}&key={t.PlayerJoinKey}") == System.Net.HttpStatusCode.OK, "postgame", "/match/alive for the running match is not 200");

        long par = (long)map.ParCompletionTime.TotalSeconds;
        // The par-time clock starts at the first wave (hook: BeginWaveAssembly(startOfGame)); the build break before
        // it (here 75 s) is in the whole-match duration only. Under the map's par from the first wave, over it in all.
        long seconds = victory ? Math.Max(60, par - 30) : 420;
        long wholeMatch = seconds + 75;
        long start = 20, rift = victory ? 20 : 0;
        long wave = victory ? map.NumWaves : Math.Max(1, map.NumWaves / 2);
        int stars = GameStars(victory, rift, start, seconds, map);
        // What the game itself rates offline: RGameState sets SetStarRatingInfo(false, 300, ..) without a ServerManager,
        // so its par star uses 300 s whatever the map's par. The server must rate like the menu's rows instead.
        long gameStars = victory && rift > 0 ? GameStars(true, rift, start, seconds, map) - (seconds <= par ? 1 : 0) + (seconds <= 300 ? 1 : 0) : 0;

        uint xpBefore = Acct.ExperiencePoints, levelBefore = Acct.Level, skullsBefore = Acct.SoftCurrency;
        s_starsBefore = Acct.GetStarsEarnedForMap(map.ID);
        int mark = TestHooks.Mark();
        var st = Http("POST", "/match/result", HookJson(t, victory, wave, gameStars, rift, start, wholeMatch, 300, map.NumWaves, seconds));
        Checks.Expect(st == System.Net.HttpStatusCode.OK, "results-http", $"hook POST /match/result -> {(int)st}");

        var res = MenuClient.WaitMsg<DataGameResults>(mark, 10);
        var award = MenuClient.WaitMsg<PlayerAwardNotification>(mark, 10);
        if (res == null || award == null) { Checks.Fail("postgame", "menu stays on 'game running': needs DataGameResults AND PlayerAwardNotification"); LeaveLobby(); return; }
        MenuClient.PumpFor(0.5);   // account / inventory / quest pushes that follow

        // DataGameResults as the reward and stats pages read it.
        Checks.Expect(res.Winner == victory && !res.GameWasCancelled, "postgame", $"Winner {res.Winner} cancelled {res.GameWasCancelled}");
        Checks.Expect(res.GameMapID == map.ID && res.GameType == eGameType.PVEDirectSurvival, "postgame", $"map/type {res.GameMapID}/{res.GameType}");
        Checks.Expect(res.PVEMaxWaveReached == wave, "postgame", $"PVEMaxWaveReached {res.PVEMaxWaveReached}, hook said {wave}");
        Checks.Expect(res.StarsEarned == stars, "postgame", $"StarsEarned {res.StarsEarned}, the summary rows give {stars} (game's own offline rating {gameStars})");
        Checks.Expect(res.StartingRiftPoints == start, "postgame", $"StartingRiftPoints {res.StartingRiftPoints} (MapSummary rift rows divide by it)");
        Checks.Expect(res.GameLengthInSeconds == (ulong)seconds, "postgame", $"GameLengthInSeconds {res.GameLengthInSeconds}, expected the first-wave clock {seconds} (whole match {wholeMatch})");
        Checks.Expect(res.DisplayStarResults, "postgame", "DisplayStarResults false: no map summary panel after a survival match");
        Checks.Expect(res.TeamStats?.Count == 2, "postgame", "TeamStats must have 2 entries (pages index [0] and [1])");
        var mine = res.TeamStats?.SelectMany(x => x.PlayerStats).FirstOrDefault(p => p.Name == Acct.Name && !p.IsBot);
        if (Checks.Expect(mine != null, "postgame", "no stats row with my name"))
        {
            Checks.Expect(mine.MinionKills == 412 && mine.TrapKills == 350 && mine.PlayerDeaths == 2 && mine.CoinEarned == 9100 && mine.PlayerBestCombo == 37,
                "postgame", $"hook stats not in my row: kills {mine.MinionKills} traps {mine.TrapKills} deaths {mine.PlayerDeaths} coin {mine.CoinEarned} combo {mine.PlayerBestCombo}");
            Checks.Expect(mine.TrapsBuilt == 44 && mine.ShotsFired == 900 && mine.PlayerCombos == 61 && mine.Assists == 4, "postgame", "extra hook stats (traps built, shots, combos, assists) lost");
            Checks.Expect(mine.ExperiencePointsGained > 0, "postgame", "ExperiencePointsGained 0 in my row");
            Checks.Expect(mine.PlayerBoosts != null && mine.CharacterGUID != 0, "postgame", "row without hero / boosts list");
            Checks.Expect(res.TeamStats[0].PlayerStats.Contains(mine), "postgame", "my row not in TeamStats[0]");
            Checks.Expect(res.TeamStats[0].RemainingRiftPoints == rift, "postgame", $"my team RemainingRiftPoints {res.TeamStats[0].RemainingRiftPoints}, expected {rift}");
            Checks.Expect(res.TeamStats[0].IsWinner == victory, "postgame", "team IsWinner disagrees with Winner (client warns)");
        }

        // PlayerAwardNotification and the account it describes.
        Checks.Expect(award.GameStateID != Guid.Empty && award.ShowPostGameRewards, "postgame", $"award GameStateID {award.GameStateID} ShowPostGameRewards {award.ShowPostGameRewards}");
        Checks.Expect(award.StartingLevel == levelBefore && award.StartingXP == xpBefore, "postgame", $"award start {award.StartingLevel}/{award.StartingXP}, account was {levelBefore}/{xpBefore}");
        Checks.Expect(award.EndingLevel == Acct.Level && award.EndingXP == Acct.ExperiencePoints, "postgame", $"award end {award.EndingLevel}/{award.EndingXP}, account now {Acct.Level}/{Acct.ExperiencePoints}");
        Checks.Expect(Acct.Level > levelBefore || Acct.ExperiencePoints > xpBefore, "postgame", "no account XP for a finished match");
        ValidateAward(award, (victory ? "won" : "lost") + " survival award");

        bool firstStars = victory && s_starsBefore < stars;
        SimulatePostGamePages(res, award, map, victory, stars, (long)Acct.SoftCurrency - skullsBefore, firstStars);

        if (victory)
        {
            Checks.Expect(Acct.SoftCurrency > skullsBefore, "postgame", $"victory gave no skulls ({skullsBefore} -> {Acct.SoftCurrency})");
            MenuClient.WaitUntil(() => Acct.GetStarsEarnedForMap(map.ID) >= stars, 5, $"map {map.ID} shows {stars} stars (PushStarAwardEarnedEntry)");
            PostGameMapId = map.ID;
            PostGameMapStars = Acct.GetStarsEarnedForMap(map.ID);
        }
        Checks.Expect(DB.LobbyService.GetCurrentGameLobby()?.State == eLobbyState.LobbyState_Game_PostGame, "postgame", $"lobby state {DB.LobbyService.GetCurrentGameLobby()?.State}, expected PostGame");

        // A second report for the same match (hook retry) changes nothing.
        int mark2 = TestHooks.Mark();
        var again = Http("POST", "/match/result", HookJson(t, victory, wave, stars, rift, start, seconds, par, map.NumWaves));
        Checks.Expect(again == System.Net.HttpStatusCode.NotFound, "results-http", $"repeated report -> {(int)again}, expected 404");
        MenuClient.PumpFor(0.5);
        Checks.Expect(TestHooks.ReceivedSince<DataGameResults>(mark2).Count == 0, "postgame", "repeated report sent the results again");

        // Stats page Start(): LeaveCurrentLobby; Continue -> play screen with no lobby.
        LeaveLobby();
        Checks.Expect(DB.LobbyService.GetCurrentGameLobby() == null, "postgame", "lobby not reset after the stats page");
    }

    // The host game disappears without a result (quit mid-match, crash, Alt-F4): the hook's heartbeat stops.
    static void PostGameAbandoned()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OMDU_RESULTS"))) return;
        var map = PostGameMap();
        var t = map == null ? null : LaunchSurvival(map);
        if (t == null) return;
        uint xpBefore = Acct.ExperiencePoints;
        int mark = TestHooks.Mark();
        for (int i = 0; i < 2; i++) { Http("GET", $"/match/alive?match={MatchIdOf(t)}&key={t.PlayerJoinKey}"); MenuClient.PumpFor(1); }
        // ...then nothing (the process is gone). The menu re-checks 15 s after the game exits; results must come first.
        var res = MenuClient.WaitMsg<DataGameResults>(mark, 14);
        var award = MenuClient.WaitMsg<PlayerAwardNotification>(mark, 2);
        if (res == null || award == null)
        {
            Checks.Fail("postgame", "host gone without a result: no DataGameResults/PlayerAwardNotification within 15 s (menu offers to 'rejoin' a dead game)");
            LeaveLobby();
            return;
        }
        Checks.Expect(res.GameWasCancelled && !res.Winner && !res.DisplayStarResults, "postgame", $"abandoned match: cancelled {res.GameWasCancelled} winner {res.Winner}");
        Checks.Expect(!award.ShowPostGameRewards, "postgame", "abandoned match shows reward panels");
        MenuClient.PumpFor(0.3);
        Checks.Expect(Acct.ExperiencePoints == xpBefore, "postgame", "abandoned match changed XP");
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        Checks.Expect(lobby?.State == eLobbyState.LobbyState_Game_PostGame, "postgame", $"lobby {lobby?.State} after an abandoned match: CanJoinGame() must be false");
        SimulatePostGamePages(res, award, map, false, 0, 0, false);
        // The hook's late report (or a stray retry) is refused, never applied to some other match.
        Checks.Expect(Http("GET", $"/match/alive?match={MatchIdOf(t)}") == System.Net.HttpStatusCode.NotFound, "results-http", "heartbeat for a finished match not 404 (hook would keep calling)");
        LeaveLobby();
    }

    // RPostGameRewardsPageMgr2 + RPostGameRewardDataSource + every RewardData panel + RPostGameStatsPage2Mgr.Start,
    // using the client's own classes. Any RDebugLog.Error they log fails the run (Program.Main).
    static int s_starsBefore;

    // MapSummaryAnimation (client) reveals the star rows and ends the panel only through its event chain:
    // StarAwardsIntroFinished -> [RewardsEarned > 0: cumulative reward -> each chest flies to the inventory]
    // -> [HeroRewards: "new hero victory" -> waits for a chest's AwardAddedToInventory] -> ShowSummary.
    // A hero reward without a chest never gets that event: the panel stays half-drawn and Next does nothing.
    static string MapSummaryStall(MapSummaryData ms)
    {
        foreach (var h in ms.HeroRewards)
            if (!h.Awards.Any(x => x is RDBChestAward)) return "hero victory reward without a chest (MapSummaryAnimation waits for AwardAddedToInventory forever)";
        return null;
    }

    static void SimulatePostGamePages(DataGameResults res, PlayerAwardNotification award, RDBGameMap map, bool victory, int stars, long skullsGained, bool firstStars)
    {
        RGameMgr.GetInstance().CurrentUserName = Acct.Name;
        int warn0;
        lock (RDebugLog.Lock) warn0 = RDebugLog.Warnings.Count;
        var ds = new RPostGameRewardDataSource();
        try
        {
            ds.PostGameState = new RPostGameState { GameResults = res, Awards = award };   // GetPlayerStats + CalculateRequiredRewardPanels
        }
        catch (Exception ex) { Checks.Fail("postgame-ui", $"RPostGameRewardDataSource threw: {ex.GetType().Name} {ex.Message}"); return; }
        Checks.Expect(ds.PlayerStats != null && ds.PlayerStats.Name == Acct.Name, "postgame-ui", "data source did not find my stats row");
        Checks.Expect(ds.IsWinner == victory, "postgame-ui", "data source IsWinner");

        var panels = new List<UIPostGameRewardPanel2.eType>();
        for (int i = 0; i < ds.EnumerablePanelCount; i++)
        {
            var type = ds.PanelTypeAtEnumerableIndex(i);
            panels.Add(type);
            RewardData data = null;
            try { data = ds.RewardDataAtEnumerableIndex(i); }
            catch (Exception ex) { Checks.Fail("postgame-ui", $"panel {type} threw: {ex.GetType().Name} {ex.Message}"); continue; }
            if (!award.ShowPostGameRewards) continue;   // RPostGameRewardsPageMgr2 goes straight to the stats page
            switch (data)
            {
                case MapSummaryData ms:
                    Checks.Expect(ms.StarsEarned == stars && ms.MaxWaves == map.NumWaves && ms.NumStartingRiftPoints == res.StartingRiftPoints, "postgame-ui",
                        $"map summary: stars {ms.StarsEarned} waves {ms.WaveReached}/{ms.MaxWaves} rift {ms.NumRiftPointsRemaining}/{ms.NumStartingRiftPoints}");
                    Checks.Expect(ms.StarSummaryRows.Count(r => r.Value) == stars, "postgame-ui",
                        $"map summary ticks {ms.StarSummaryRows.Count(r => r.Value)} of {ms.StarSummaryRows.Count} star rows, but {stars} stars earned");
                    Checks.Expect(ms.StarSummaryRows.Count == 5, "postgame-ui", $"map summary has {ms.StarSummaryRows.Count} star rows, expected 5 (won, 40%, 75%, all rift points, par)");
                    // "RIFT POINTS REMAINING: n" next to the stars: what the team kept, never 0 on a rated win.
                    Checks.Expect(ms.NumRiftPointsRemaining == res.TeamStats[0].RemainingRiftPoints && (!victory || stars <= 1 || ms.NumRiftPointsRemaining > 0), "postgame-ui",
                        $"map summary RIFT POINTS REMAINING {ms.NumRiftPointsRemaining} with {stars} stars");
                    Checks.Expect(ms.CompletionTime.TotalSeconds == res.GameLengthInSeconds, "postgame-ui", $"completion time {ms.CompletionTime}");
                    if (MapSummaryStall(ms) is string stall) Checks.Fail("postgame-ui", "map summary animation stalls: " + stall);
                    if (firstStars)
                        Checks.Expect(ms.HeroRewards.Count == 1, "postgame-ui", $"first win on a fresh map: {ms.HeroRewards.Count} hero victory rewards (expected the hero chest)");
                    if (firstStars)
                    {
                        // New stars on this map: one StarAwards per new star with its skulls/chest, shown under that star.
                        Checks.Expect(ms.RewardsEarned > 0 && ms.CumulativeReward != null && ms.CumulativeReward.Awards.Count > 0, "postgame-ui",
                            $"first stars on the map but no star rewards on the summary (RewardsEarned {ms.RewardsEarned})");
                        Checks.Expect(ms.StarRewards.Keys.All(k => k >= 1 && k <= stars), "postgame-ui", $"star rewards under stars {string.Join(",", ms.StarRewards.Keys)} of {stars}");
                    }
                    break;
                case GameSummaryData gs:
                    Checks.Expect(gs.TotalXPValue > 0, "postgame-ui", "game summary shows 0 XP");
                    Checks.Expect(gs.StartingLevel == award.StartingLevel && gs.EndingLevel == award.EndingLevel, "postgame-ui", "game summary levels");
                    Checks.Expect(gs.LeveledUp == (award.EndingLevel > award.StartingLevel), "postgame-ui", "level-up panel disagrees with the levels");
                    if (victory) Checks.Expect(gs.TotalSkulls > 0, "postgame-ui", "game summary shows 0 skulls for a victory");
                    // The skulls counter on the game summary is what the account actually got (incl. star milestones).
                    Checks.Expect(gs.TotalSkulls == skullsGained, "postgame-ui", $"game summary shows {gs.TotalSkulls} skulls, the account got {skullsGained}");
                    break;
            }
        }
        Checks.Note($"post-game panels ({(victory ? "won" : res.GameWasCancelled ? "abandoned" : "lost")}): {string.Join(", ", panels)}{(award.ShowPostGameRewards ? "" : " (skipped: ShowPostGameRewards=false)")}");
        if (award.ShowPostGameRewards)
        {
            Checks.Expect(panels.Contains(UIPostGameRewardPanel2.eType.GameSummary), "postgame-ui", "no game summary (XP) panel");
            Checks.Expect(panels.Contains(UIPostGameRewardPanel2.eType.MapSummary), "postgame-ui", "no map summary panel");
        }
        lock (RDebugLog.Lock)
            foreach (var w in RDebugLog.Warnings.Skip(warn0).Where(w => w != null && (w.Contains("ATTENTION") || w.Contains("disagree") || w.Contains("Could not find"))))
                Checks.Fail("postgame-ui", "client warning: " + w);

        // RPostGameStatsPage2Mgr.Start: own row by name in TeamStats[0] or [1], then PlayerStats[0][index] swap.
        try
        {
            var gr = res;
            int team = 0, index = 0;
            for (int k = 0; k < 2; k++)
                for (int i = 0; i < gr.TeamStats[k].PlayerStats.Count; i++)
                    if (gr.TeamStats[k].PlayerStats[i].Name == Acct.Name) { team = k; index = i; }
            var ts = team == 0 ? gr.TeamStats[0] : gr.TeamStats[1];
            var dummy = ts.PlayerStats[index];
            Checks.Expect(map.ParCompletionTime.TotalSeconds >= 0 && gr.GameLengthInSeconds / 60 < 1000, "postgame-ui", "stats page game time");
        }
        catch (Exception ex) { Checks.Fail("postgame-ui", $"stats page would throw: {ex.GetType().Name} {ex.Message}"); }
    }
}
