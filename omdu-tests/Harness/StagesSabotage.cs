using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetworkProtocols;
using Spitfire.Services.Lobby;

// Sabotage (HeadToHead): the campaign Sabotage tab's "Create Game" (UICampaignSabotageTab: CreateDirectLobby
// DirectSabotage, isPrivate:false) -> team select -> lock teams -> hero select -> launch -> two linked worlds -> results.
// Live ran one game world per team, linked by the game's RCrossServerDataManager (server MatchSabotage.cs). run-tests.sh
// sets SabotageOpponent=Manual: the server does not start the other team's world itself, so this stage plays that
// world's hook: /match/config?side=2, /match/listening?side=2, and its result POST.
public static partial class Program
{
    static void SabotageGame()
    {
        var map = DB.LobbyService.MapList.Where(m => m.GameType == eMapGameType.MapGameType_Sabotage).OrderBy(m => m.SuggestedLevel).FirstOrDefault();
        if (!Checks.Expect(map != null, "sabotage", "no Sabotage map in the map list")) return;
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");

        // ---- Sabotage tab "Create Game": a public custom game, in team select.
        int ev = MenuClient.EvMark();
        DB.LobbyService.CreateDirectLobby(Acct.Name, "Sabotage", eGameType.DirectSabotage, false, eBotDifficulty.BotDifficulty_None, map.ID,
            (r, a, m) => MenuClient.Record("Lobby.cb", new object[] { r }));
        var cb = MenuClient.WaitEvent("Lobby.cb", ev);
        if (cb == null || !Checks.Expect((eLobbyRequestResult)cb.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "sabotage", $"create Sabotage lobby {cb?.Args[0]}")) return;
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() != null, 10, "Sabotage lobby joined")) return;
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        Checks.Expect(lobby.Type == eGameType.DirectSabotage, "sabotage", $"lobby type {lobby.Type}");
        Checks.Expect(lobby.State == eLobbyState.LobbyState_Game_SelectTeam, "sabotage", $"lobby state {lobby.State}, expected SelectTeam (custom game)");

        // ---- team select "Launch" (RequestLobbyLockTeams) -> hero select; bots fill both teams.
        ev = MenuClient.EvMark();
        DB.LobbyService.LockTeams((r, a, m) => MenuClient.Record("LockTeams.cb", new object[] { r }));
        var lt = MenuClient.WaitEvent("LockTeams.cb", ev);
        if (lt == null || !Checks.Expect((eLobbyRequestResult)lt.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "sabotage", $"LockTeams {lt?.Args[0]}")) { LeaveLobby(); return; }
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.State == eLobbyState.LobbyState_Game_SelectCharacters, 10, "Sabotage hero select")) { LeaveLobby(); return; }
        lobby = DB.LobbyService.GetCurrentGameLobby();
        var seats = lobby.PlayerList;
        uint myTeam = (uint)seats.First(p => p.AccountSUID == Acct.SUID).PlayerTeam;
        uint otherTeam = myTeam == 1 ? 2u : 1u;
        Checks.Expect(seats.Count(p => p.PlayerTeam == 1) == 3 && seats.Count(p => p.PlayerTeam == 2) == 3, "sabotage",
            $"teams {seats.Count(p => p.PlayerTeam == 1)} v {seats.Count(p => p.PlayerTeam == 2)}: the game's HeadToHead data holds 3 players per side");

        // ---- the other team's world (Manual mode): its hook asks for its side once the match is registered, then listens.
        string otherConfig = null, matchId = null;
        bool otherListening = false;
        var other = Task.Run(() =>
        {
            if (string.IsNullOrEmpty(results)) return;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var end = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < end)
            {
                try
                {
                    using var act = JsonDocument.Parse(http.GetStringAsync($"{results}/match/active").Result);
                    var m = act.RootElement.EnumerateArray().FirstOrDefault(x => x.GetProperty("gameType").GetString() == "DirectSabotage"
                        && x.TryGetProperty("sabotage", out var s) && s.GetProperty("linked").GetBoolean());
                    if (m.ValueKind == JsonValueKind.Object)
                    {
                        string id = matchId = m.GetProperty("matchId").GetString();
                        otherConfig = http.GetStringAsync($"{results}/match/config?match={id}&key=0&side={otherTeam}").Result;
                        http.GetStringAsync($"{results}/match/alive?match={id}&key=0&side={otherTeam}").Wait();
                        otherListening = http.GetAsync($"{results}/match/listening?match={id}&key=0&side={otherTeam}").Result.IsSuccessStatusCode;
                        return;
                    }
                }
                catch { }
                Thread.Sleep(200);
            }
        });

        var target = LaunchFromHeroSelect(null, map.ID, eGameType.DirectSabotage, skipCreate: true);
        other.Wait(TimeSpan.FromSeconds(35));
        if (target == null) { LeaveLobby(); return; }
        if (string.IsNullOrEmpty(results)) { Checks.Note("OMDU_RESULTS not set: Sabotage world checks skipped"); LeaveLobby(); return; }
        Checks.Expect(otherListening, "sabotage", "the other team's world never got its /match/listening through");
        Checks.Expect(target.AdditionalGameLaunchParams.Contains("-omduh2h=OMDUH2H") && target.AdditionalGameLaunchParams.Contains($"-omduside={myTeam}"),
            "sabotage", "host launch line has no -omduh2h/-omduside (the hook would not link the worlds): " + target.AdditionalGameLaunchParams);

        // ---- each world's /match/config: its own team's bots, everyone as team 1 in-game, the Sabotage level and consumables.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string mine = null;
        try { mine = http.GetStringAsync($"{results}/match/config?key={target.PlayerJoinKey}&side={myTeam}").Result; }
        catch (Exception ex) { Checks.Fail("sabotage", "/match/config (my side): " + ex.GetBaseException().Message); }
        CheckSabotageWorld(mine, "my world", myTeam, 2, 1, map.SuggestedLevel, target.PlayerJoinKey);
        CheckSabotageWorld(otherConfig, "other world", otherTeam, 3, 0, map.SuggestedLevel, 0);

        string root = Environment.GetEnvironmentVariable("OMDU_GAME_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            string gt = File.ReadAllText(Path.Combine(root, "SpitfireGame", "Config", "DefaultGame.ini"));
            Checks.Expect(gt.Contains($"DefaultOfflineHeadToHeadLevel={Math.Max(1, map.SuggestedLevel)}"), "sabotage", "DefaultGame.ini has no DefaultOfflineHeadToHeadLevel for the host's world");
            string chars = File.ReadAllText(Path.Combine(root, "SpitfireGame", "Config", "DefaultCharacterData.ini"));
            Checks.Expect(chars.Contains("HeadToHeadConsumableList="), "sabotage", "DefaultCharacterData.ini has no HeadToHeadConsumableList (nothing to send at the other team)");
        }

        // ---- both worlds report (the game ends both through TriggerHeadToHeadEndGame): my team won.
        int mark = TestHooks.Mark();
        string Report(uint side, bool won, int key) =>
            $"{{\"MatchId\":\"{matchId}\",\"JoinKey\":{key},\"SabotageSide\":{side},\"Victory\":{(won ? "true" : "false")},\"Cancelled\":false,\"Wave\":7,\"Score\":5000,\"DurationSeconds\":900," +
            (key != 0 ? $"\"Players\":[{{\"JoinKey\":{key},\"Name\":\"{Acct.Name}\",\"Kills\":90,\"Deaths\":2,\"Score\":5000}}]}}" : "\"Players\":[]}");
        try
        {
            var r1 = http.PostAsync($"{results}/match/result", new StringContent(Report(otherTeam, false, 0), Encoding.UTF8, "application/json")).Result;
            Checks.Expect(r1.IsSuccessStatusCode, "sabotage", $"other world's result -> {(int)r1.StatusCode}");
            var r2 = http.PostAsync($"{results}/match/result", new StringContent(Report(myTeam, true, target.PlayerJoinKey), Encoding.UTF8, "application/json")).Result;
            Checks.Expect(r2.IsSuccessStatusCode, "sabotage", $"my world's result -> {(int)r2.StatusCode}");
        }
        catch (Exception ex) { Checks.Fail("sabotage", "result POST: " + ex.GetBaseException().Message); }

        var res = MenuClient.WaitMsg<DataGameResults>(mark, 15);
        var award = MenuClient.WaitMsg<PlayerAwardNotification>(mark, 15);
        if (res == null || award == null) { Checks.Fail("sabotage", "post-game page never opens after a Sabotage match"); LeaveLobby(); return; }
        Checks.Expect(res.GameType == eGameType.DirectSabotage && res.Winner && !res.GameWasCancelled, "sabotage",
            $"DataGameResults type {res.GameType} winner {res.Winner} cancelled {res.GameWasCancelled}");
        ValidateAward(award, "Sabotage post-game award");
        var chests = award.Items.OfType<GameResultsAward>().SelectMany(i => i.Awards).OfType<ChestAward>().Select(c => c.EventChestGUID).ToList();
        Checks.Expect(chests.Any(c => c >= 5011 && c <= 5018 && c % 2 == 0), "sabotage", $"won Sabotage game without a Sabotage win chest (5012..5018): [{string.Join(",", chests)}]");
        Checks.Note($"Sabotage {map.DisplayName} level {map.SuggestedLevel}: team {myTeam} won, chests [{string.Join(",", chests)}]");
        MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.State == eLobbyState.LobbyState_Game_PostGame, 5, "Sabotage lobby PostGame", fail: false);
        LeaveLobby();
    }

    static void CheckSabotageWorld(string body, string what, uint side, int bots, int humans, int level, int myKey)
    {
        if (!Checks.Expect(!string.IsNullOrEmpty(body), "sabotage", $"{what}: no /match/config")) return;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var sab = r.GetProperty("sabotage");
            Checks.Expect(sab.GetProperty("side").GetUInt32() == side && sab.GetProperty("linked").GetBoolean(), "sabotage", $"{what}: sabotage {sab}");
            Checks.Expect(sab.GetProperty("name").GetString()?.StartsWith("OMDUH2H") == true, "sabotage", $"{what}: no shared-memory name");
            Checks.Expect(sab.GetProperty("headToHeadLevel").GetInt32() == Math.Max(1, level), "sabotage", $"{what}: headToHeadLevel {sab.GetProperty("headToHeadLevel")}, map level {level}");
            var wb = r.GetProperty("worldBots").EnumerateArray().Select(x => x.GetInt32()).ToList();
            var players = r.GetProperty("players").EnumerateArray().ToList();
            Checks.Expect(wb.Count == bots, "sabotage", $"{what}: {wb.Count} bot(s), expected {bots}");
            Checks.Expect(wb.All(k => players.Any(p => p.GetProperty("joinKey").GetInt32() == k && p.GetProperty("team").GetInt32() == side && p.GetProperty("isBot").GetBoolean())),
                "sabotage", $"{what}: worldBots are not this team's bots");
            Checks.Expect(r.GetProperty("worldHumans").GetInt32() == humans, "sabotage", $"{what}: worldHumans {r.GetProperty("worldHumans")}, expected {humans}");
            if (myKey != 0)
            {
                var me = players.First(p => p.GetProperty("joinKey").GetInt32() == myKey);
                var lines = me.GetProperty("characterData").EnumerateArray().Select(kv => (k: kv[0].GetString(), v: kv[1].GetString())).ToList();
                Checks.Expect(lines.Any(l => l.k == "Team" && l.v == "1"), "sabotage", $"{what}: my seat is not team 1 in its world");
                var h2h = lines.Where(l => l.k == "HeadToHeadConsumableList").ToList();
                Checks.Expect(h2h.Count > 0 && h2h.All(l => l.v.Contains("ItemTemplateName=") && l.v.Contains("ItemCount=") && l.v.Contains("VIP=")), "sabotage",
                    $"{what}: HeadToHeadConsumableList missing or malformed ({h2h.Count} line(s))");
                Checks.Note($"sabotage consumables: {h2h.Count} ({string.Join(" | ", h2h.Take(3).Select(l => l.v))} ...)");
            }
        }
        catch (Exception ex) { Checks.Fail("sabotage", $"{what}: /match/config JSON: {ex.Message}"); }
    }
}
