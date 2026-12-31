using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using NetworkProtocols;

// Mod mode (omdu-server/ProgressMod.cs, docs/progress-mod.md). MOD=1 ./run-tests.sh runs every other stage against a
// server in mod mode; this stage then checks the rewards of the games they played, the menu's Progress+ page and the
// account copy. In an original-mode run it checks that nothing of the mod shows.
public static partial class Program
{
    static bool ModRun => Environment.GetEnvironmentVariable("OMDU_MOD") == "1";
    const ulong ModEvent = 9_100_000, ModBoost = 9_100_200;   // + 0 reward, 1 party, 2 streak, 3 first win

    static string GetText(string path)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        return http.GetStringAsync(MenuClient.HttpBase.TrimEnd('/') + path).Result;
    }

    static JsonObject AccountFile(ulong steamId) => JsonNode.Parse(File.ReadAllText(Path.Combine(AccountsDir, steamId + ".json")))!.AsObject();
    static uint ModValue(JsonObject account, string field) => (uint)account["Mod"]![field]!;

    static void ProgressModStage()
    {
        var page = RCommunityEventMgr.GetInstance()?.FindEventByID(ModEvent);
        if (!ModRun)
        {
            Checks.Expect(GetText("/omdu/mode") == "original", "mod", "original run: /omdu/mode is not 'original'");
            Checks.Expect(page == null, "mod", "original run: the Progress+ page is in the menu");
            Checks.Expect(!TestHooks.All.Select(r => r.Msg).OfType<PlayerAwardNotification>().Any(n => ModBoosts(n).Count > 0), "mod", "original run: a game paid mod bonuses");
            MenuClient.PumpFor(0.5);
            if (!string.IsNullOrEmpty(ServerDir) && File.Exists(Path.Combine(AccountsDir, SteamId + ".json")))
                Checks.Expect(AccountFile(SteamId)["Mod"] == null, "mod", "original run: account file has a Mod section");
            return;
        }
        Checks.Expect(GetText("/omdu/mode") == "mod", "mod", "/omdu/mode is not 'mod'");
        PlayedGames();
        if (Checks.Expect(page != null, "mod", "Progress+ page not known to the client")) ProgressPage(page);
        Veteran();
    }

    static Dictionary<ulong, uint> ModBoosts(PlayerAwardNotification n) => n.Items.Where(i => i?.Awards != null).SelectMany(i => i.Awards)
        .OfType<CommunityEventXPBoostAward>().Where(b => b.EventBoostID >= ModBoost && b.EventBoostID < ModBoost + 10)
        .ToDictionary(b => b.EventBoostID - ModBoost, b => b.Quantity);

    // The bonuses of one game against its own XP and skulls. Percent 0 = that bonus must be missing.
    static void ExpectBonuses(PlayerAwardNotification n, string what, uint party, uint streak, uint firstWin, uint firstWinSkulls)
    {
        var a = n.Items.OfType<GameResultsAward>().FirstOrDefault()?.Awards;
        if (!Checks.Expect(a != null, "mod", what + ": no GameResultsAward")) return;
        long xp = a.OfType<BaseXP>().Sum(x => (long)x.Quantity) + a.OfType<WinningXP>().Sum(x => (long)x.Quantity) + a.OfType<BonusXP>().Sum(x => (long)x.Quantity);
        var got = ModBoosts(n);
        foreach (var (kind, percent) in new[] { (0ul, 50u), (1ul, party), (2ul, streak), (3ul, firstWin) })
        {
            got.TryGetValue(kind, out uint have);
            Checks.Expect(have == xp * percent / 100, "mod", $"{what}: bonus {kind} paid {have} XP, expected {percent}% of {xp}");
        }
        var skulls = a.OfType<BonusSkulls>().Select(s => (long)s.Quantity).ToList();
        long game = skulls.FirstOrDefault(), want = game + game * party / 100 + game * streak / 100 + firstWinSkulls;
        Checks.Expect(skulls.Count == 2 && skulls[1] == want, "mod", $"{what}: skull entries [{string.Join(", ", skulls)}], expected {game} and {want}");
    }

    static bool GameWonBy(PlayerAwardNotification n) => n.Items.OfType<GameResultsAward>().Any(g => g.Awards.OfType<WinningXP>().Any());

    // The first games of the run, in order: co-op win (first win of the day), solo win, solo win, solo defeat.
    static void PlayedGames()
    {
        var games = TestHooks.All.Select(r => r.Msg).OfType<PlayerAwardNotification>().Where(n => n.ShowPostGameRewards && n.Items.OfType<GameResultsAward>().Any())
            .GroupBy(n => n.GameStateID).Select(g => g.First()).ToList();
        if (!Checks.Expect(games.Count >= 4 && GameWonBy(games[0]) && GameWonBy(games[1]) && GameWonBy(games[2]) && !GameWonBy(games[3]), "mod",
            $"expected win, win, win, defeat first, got {string.Join(", ", games.Select(g => GameWonBy(g) ? "win" : "defeat"))}")) return;
        ExpectBonuses(games[0], "co-op win, first of the day", party: 20, streak: 0, firstWin: 100, firstWinSkulls: 150);
        ExpectBonuses(games[1], "second win in a row", party: 0, streak: 5, firstWin: 0, firstWinSkulls: 0);
        ExpectBonuses(games[2], "third win in a row", party: 0, streak: 10, firstWin: 0, firstWinSkulls: 0);
        ExpectBonuses(games[3], "defeat", party: 0, streak: 0, firstWin: 0, firstWinSkulls: 0);
        foreach (var n in games.Skip(4).Where(GameWonBy).Take(1)) ExpectBonuses(n, "win after a defeat", party: 0, streak: 0, firstWin: 0, firstWinSkulls: 0);
        // The reward page names a boost after the event that holds it.
        foreach (ulong kind in new ulong[] { 0, 1, 2, 3 })
            Checks.Expect(RCommunityEventMgr.GetInstance().FindEventByID(9_100_100 + kind)?.Boosts.Any(b => b.GUID == ModBoost + kind) == true, "mod", $"the client cannot name bonus {kind}");
    }

    static void ProgressPage(RDBCommunityEvent page)
    {
        Checks.Expect(page.Goals.Count == 5, "mod", $"Progress+ has {page.Goals.Count} goals, expected 5");
        Checks.Expect(!page.IsPrimaryEvent, "mod", "Progress+ took the home page box from the event in community_events.json");
        foreach (var g in page.Goals)
            Checks.Expect(g.State != null && g.TargetCount > 0, "mod", $"goal {g.Name} has no progress state (empty bar)");
        var file = AccountFile(SteamId);
        Checks.Expect(page.FindGoal(ModEvent + 1).State?.IsSuccessfull == true, "mod", "first win was paid but its goal is not done");
        Checks.Expect(page.FindGoal(ModEvent + 3).State?.CurrentProgress == ModValue(file, "SeasonWins"), "mod",
            $"season bar {page.FindGoal(ModEvent + 3).State?.CurrentProgress}, account has {ModValue(file, "SeasonWins")} wins");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Checks.Expect(http.GetAsync(MenuClient.HttpBase.TrimEnd('/') + "/cdn/Mod/progress.png").Result.IsSuccessStatusCode, "mod", "the page's picture is not on the CDN");
        var json = JsonNode.Parse(GetText("/omdu/progress"))!;
        var me = json["players"]!.AsArray().FirstOrDefault(p => (string)p!["name"] == Acct.Name);
        Checks.Expect((string)json["mode"] == "mod" && me != null && (uint)me["seasonWins"]! == ModValue(file, "SeasonWins") && me["mastery"]!.AsArray().Count == 4, "mod", "/omdu/progress: " + json.ToJsonString());
    }

    // A long-time player: level cap and every Apprentice star, known only from the original accounts\ folder.
    static void Veteran()
    {
        if (string.IsNullOrEmpty(ServerDir)) { Checks.Note("OMDU_SERVER_DIR not set: account copy not checked"); return; }
        ulong id = NewSteamId();
        var seed = JsonNode.Parse(AccountJson(Path.Combine(AccountsDir, SteamId + ".json"), id, "Veteran" + id % 1000, 100))!.AsObject();
        seed.Remove("Mod");
        seed["Xp"] = 0;
        seed["Messages"] = new JsonArray();
        var stars = new JsonObject();
        var apprentice = DB.BattlegroundBucketData.Buckets.First(b => b.BucketID == 1).MapList;
        var maps = DB.LobbyService.MapList.Where(m => apprentice.Contains(m.ID) && m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048).ToList();
        foreach (var m in maps) stars[m.ID.ToString()] = 5;
        seed["StarsByMap"] = stars;
        string originals = Path.Combine(ServerDir, "accounts"), original = Path.Combine(originals, id + ".json");
        Directory.CreateDirectory(originals);
        File.WriteAllText(original, seed.ToJsonString());
        byte[] before = File.ReadAllBytes(original);

        using (var c = new SecondClient(GameHost, GamePort))
        {
            if (!c.Login(id, "x")) return;
            Checks.Expect(c.Name == "Veteran" + id % 1000, "mod", $"logged in as '{c.Name}', not with the copied account");
            // Two mastery steps were reached before mod mode: paid when the menu loads, 1 + 3 chests.
            int mark = c.Mark();
            c.Send(new RequestPostLoginPackets());
            c.Wait<PlayerCommunityEventsUpdatePush>(mark);
            Settle(c);
            var file = AccountFile(id);
            Checks.Expect(ModChests(file).Count == 4 && (uint)file["Gold"]! == (uint)seed["Gold"]!, "mod", $"{ModChests(file).Count} mastery chests at login, expected 4 (unclaimed)");
            // Five wins: first win of the day, the first season step and at least one prestige level.
            for (int n = 1; n <= 5; n++) WinSolo(c, maps[0].ID, n);
            mark = c.Mark();
            c.Send(new RequestPlayerMessages());
            var inbox = c.Wait<ResponsePlayerMessages>(mark);
            Settle(c);
            file = AccountFile(id);
            Checks.Expect(file["Mod"]!["MasteryPaid"]!.AsArray().Select(x => (string)x).OrderBy(x => x).SequenceEqual(new[] { "1:full", "1:half" }), "mod", "Apprentice mastery not paid: " + file["Mod"]!.ToJsonString());
            Checks.Expect(ModValue(file, "Prestige") > 0, "mod", "XP past the level cap gave no prestige");
            Checks.Expect((uint)file["Level"]! == 100, "mod", "level changed at the cap");
            var chests = ModChests(file);
            Checks.Expect(ModValue(file, "SeasonTiersPaid") == 1 && ModValue(file, "SeasonWins") == 5, "mod", "season step after 5 wins: " + file["Mod"]!.ToJsonString());
            Checks.Expect(chests.Count == 6 + ModValue(file, "Prestige"), "mod",
                $"{chests.Count} mod chests in the inbox, expected 4 for mastery, 1 for the first win, 1 for the season, {ModValue(file, "Prestige")} for prestige");
            Checks.Expect(inbox != null, "mod", "inbox did not open");
            // Opening them: never three card chests in a row without a rare card.
            foreach (var m in chests)
            {
                mark = c.Mark();
                c.Send(new RequestClaimMessageItems { PlayerMessageID = (ulong)m!["Id"]! });
                var r = c.Wait<ResponseClaimMessageItems>(mark);
                Checks.Expect(r?.Status == eClaimMessageItemsStatus.Success, "mod", $"claim: {r?.Status}");
                MenuClient.PumpFor(0.2);
                Checks.Expect(ModValue(AccountFile(id), "ChestsSinceRare") <= 2, "mod", "three chests without a rare card");
            }
        }
        Checks.Expect(File.ReadAllBytes(original).SequenceEqual(before) && Directory.GetFiles(originals).Length == 1, "mod", "mod mode wrote to the original accounts folder");
    }

    static List<JsonNode> ModChests(JsonObject account) =>
        account["Messages"]!.AsArray().Where(m => (string)m!["Kind"] == "CommunityGoal" && (ulong)m["RefId"]! == ModEvent).ToList();

    static void WinSolo(SecondClient c, ulong map, int n)
    {
        int mark = c.Mark();
        c.Send(new RequestDirectLobbyCreate { PlayerName = c.Name, LobbyName = "CampaignSolo", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, BotDifficulty = eBotDifficulty.BotDifficulty_None, MapGUID = map });
        var made = c.Wait<ResponseLobbyRequest>(mark);
        if (made == null || !Checks.Expect(made.Result == eLobbyRequestResult.LobbyRequest_Succeeded, "mod", $"veteran's lobby: {made.Result}")) return;
        mark = c.Mark();
        c.Send(new RequestLobbySelectCharacter { LobbyID = made.LobbyID, SelectedCharacter = 100001, IsCharacterSelected = true });
        c.Wait<ResponseLobbyRequest>(mark);
        mark = c.Mark();
        c.Send(new RequestLobbySelectReady { LobbyID = made.LobbyID, Ready = true });
        c.Wait<ResponseLobbyRequest>(mark);
        mark = c.Mark();
        c.Send(new RequestLobbyStartGame { LobbyID = made.LobbyID });
        var start = c.Wait<DataStartGame>(mark, 15);
        if (start == null) return;
        var code = Http("POST", "/match/result", $"{{\"matchId\":\"{start.GameStateID:N}\",\"joinKey\":{start.PlayerJoinKey},\"victory\":true,\"cancelled\":false,\"wave\":6,\"stars\":3,\"durationSeconds\":500,\"source\":\"hook\",\"players\":[{{\"joinKey\":{start.PlayerJoinKey},\"name\":\"{c.Name}\",\"kills\":80}}]}}");
        Checks.Expect(code == System.Net.HttpStatusCode.OK, "mod", $"veteran's result -> {(int)code}");
        var note = c.Wait<PlayerAwardNotification>(mark, 10, x => x.GameStateID == start.GameStateID);
        if (note != null) ExpectBonuses(note, $"veteran's win {n}", party: 0, streak: (uint)Math.Min(25, 5 * (n - 1)), firstWin: n == 1 ? 100u : 0, firstWinSkulls: n == 1 ? 150u : 0);
        mark = c.Mark();
        c.Send(new RequestLobbyLeave { LobbyID = made.LobbyID });
        c.Wait<ResponseLobbyRequest>(mark, 5);
        Settle(c);
    }
}
