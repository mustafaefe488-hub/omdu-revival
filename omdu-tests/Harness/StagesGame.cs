using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using NetworkProtocols;
using Spitfire.Services.Lobby;

// A second, minimal player: the client's real RDBSocket (framing/crypto) driven by hand, enough to log in and
// take part in party / lobby flows. Its packets get the round-trip check only (see TestHooks.Secondary).
public sealed class SecondClient : IDisposable
{
    public readonly RDBSocket Sock = new RDBSocket();
    public readonly List<BotNetMessage> Got = new();
    public ulong Suid;
    public string Name;
    private Thread _thread;
    private volatile bool _stop;

    public SecondClient(string host, int port)
    {
        lock (TestHooks.Lock) TestHooks.Secondary.Add(Sock);
        Sock.Connect(host, port);
        _thread = new Thread(Loop) { IsBackground = true, Name = "SecondClient" };
        _thread.Start();
    }

    private void Loop()
    {
        while (!_stop)
        {
            try
            {
                while (Sock.RecvPacket(out var p))
                {
                    if (p is ResponseSecurityHandshake) { Sock.RequestClientHandshake(); Sock.SendPacket(new ClientPingRequest()); }
                    else if (p is ResponseClientHandshake) Sock.SetHandshakeComplete();
                    lock (Got) Got.Add(p);
                }
                Sock.Update();
            }
            catch (Exception ex) { Checks.Fail("2nd-client", "socket loop: " + ex.Message); return; }
            Thread.Sleep(1);
        }
    }

    public int Mark() { lock (Got) return Got.Count; }

    public T Wait<T>(int mark, double seconds = 10, Func<T, bool> pred = null) where T : BotNetMessage
    {
        var end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            lock (Got)
                for (int i = mark; i < Got.Count; i++)
                    if (Got[i] is T t && (pred == null || pred(t))) return t;
            MenuClient.Pump();
            Thread.Sleep(5);
        }
        Checks.Fail("2nd-client", $"timed out waiting for {typeof(T).Name}");
        return null;
    }

    public void Send(BotNetMessage m) => Sock.SendPacket(m);

    public bool Login(ulong steamId, string nick)
    {
        var end = DateTime.Now.AddSeconds(10);
        while (!Sock.IsHandshakeComplete && DateTime.Now < end) Thread.Sleep(10);
        if (!Checks.Expect(Sock.IsHandshakeComplete, "2nd-client", "handshake did not complete")) return false;
        string ticket = "14000000" + Convert.ToHexString(RandomNumberGenerator.GetBytes(64)).ToLowerInvariant();
        int mark = Mark();
        Send(new SteamLoginRequest { AuthToken = ticket, SteamID = steamId });
        var r = Wait<SteamLoginResponse>(mark);
        if (r == null) return false;
        if (r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_NeedUsername)
        {
            mark = Mark();
            Send(new RequestValidateAccountForSteam { AuthToken = ticket, SteamID = steamId, Username = "", Password = new List<byte>(Sock.EncryptPayload(Array.Empty<byte>())), Nickname = nick });
            Wait<ResponseValidateAccountForSteam>(mark);
            mark = Mark();
            Send(new SteamLoginRequest { AuthToken = ticket, SteamID = steamId });
            r = Wait<SteamLoginResponse>(mark);
            if (r == null) return false;
        }
        if (!Checks.Expect(r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_Success, "2nd-client", $"login {r.Status}")) return false;
        Suid = r.AccountSUID; Name = r.Username;
        // The server registers the player as online after its login pushes: let them finish, or an invite sent
        // right away can find the player "offline".
        Program.Settle(this);
        return true;
    }

    public void Dispose()
    {
        _stop = true;
        try { Sock.Disconnect(); } catch { }
        _thread?.Join(2000);
        lock (TestHooks.Lock) TestHooks.Secondary.Remove(Sock);
    }
}

public static partial class Program
{
    static string GameHost => Environment.GetEnvironmentVariable("OMDU_GAME_HOST") ?? "127.0.0.1";
    static int GamePort => DB.mServerConnectPort;

    // ---- party (UIPartyPanel / RServiceParty) -------------------------------------------------------------------

    static void Party()
    {
        using var friend = new SecondClient(GameHost, GamePort);
        ulong sid = 76561190000000000UL + (ulong)Random.Shared.Next(10000, 99999);
        if (!friend.Login(sid, "Friend" + sid % 100000)) return;

        int ev = MenuClient.EvMark();
        int fm = friend.Mark();
        DB.PartyService.InviteToParty(friend.Suid, friend.Name);
        var ack = MenuClient.WaitEvent("PartyService.OnServerAckInviteToParty", ev);
        if (ack == null || !Checks.Expect((ePartyOperationStatus)ack.Args[2] == ePartyOperationStatus.Success, "party", $"ServerAckInviteToParty {ack?.Args[2]}")) return;
        ulong partyId = (ulong)ack.Args[0];
        Checks.Expect(partyId != 0, "party", "ServerAckInviteToParty.PartyID is 0");
        var inv = friend.Wait<RecipientRequestInviteToParty>(fm);
        if (inv == null) return;
        Checks.Expect(inv.PartyID == partyId, "party", "invite PartyID mismatch");
        Checks.Expect(inv.Leader != null && !string.IsNullOrEmpty(inv.Leader.PlayerName) && inv.Leader.AccountSUID == Acct.SUID, "party", "invite Leader missing/wrong (alert shows leader name)");

        ev = MenuClient.EvMark();
        fm = friend.Mark();
        friend.Send(new ResponseServerInviteToParty { PartyID = partyId, DidJoin = true });
        var fack = friend.Wait<ResponseServerAckInviteToParty>(fm);
        if (fack != null) Checks.Expect(fack.Status == ePartyOperationStatus.Success, "party", $"accept ack {fack.Status}");
        var joined = MenuClient.WaitEvent("PartyService.OnPlayerJoinedParty", ev);
        MenuClient.PumpFor(0.3);
        var psv = DB.PartyService;
        Checks.Expect(psv.PartyState == RPartyState.Formed && psv.PartyID == partyId && psv.PartyCache.Count == 2, "party",
            $"leader's party after join: state {psv.PartyState} id {psv.PartyID} members {psv.PartyCache?.Count}");

        ev = MenuClient.EvMark();
        DB.PartyService.RequestPartyStatus(partyId);
        var st = MenuClient.WaitEvent("PartyService.OnResponsePartyStatus", ev);
        if (st != null) Checks.Expect(((List<NetworkPartyMember>)st.Args[1]).Count == 2, "party", "ResponsePartyStatus member count != 2");

        // Party survival lobby: leader creates, both should be seated.
        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival);
        if (map != null)
        {
            ev = MenuClient.EvMark();
            fm = friend.Mark();
            DB.LobbyService.CreateDirectLobbyForParty(partyId, "Party Game", eGameType.PVEDirectSurvival, map.ID, (r, a, m) => MenuClient.Record("PartyLobby.cb", new object[] { r }));
            var cb = MenuClient.WaitEvent("PartyLobby.cb", ev);
            if (cb != null && Checks.Expect((eLobbyRequestResult)cb.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "party", $"CreateDirectLobbyForParty {cb.Args[0]}"))
            {
                MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.PlayerList?.Count(p => p.AccountSUID != 0) >= 2, 10, "party lobby has both players");
                var fl = friend.Wait<DataLobbyDetail>(fm);
                if (fl != null) Checks.Expect(fl.Members?.Any(x => x.AccountSUID == friend.Suid) == true, "party", "friend got DataLobbyDetail without itself in it");
                LeaveLobby();
            }
        }

        ev = MenuClient.EvMark();
        fm = friend.Mark();
        friend.Send(new ServerLeaveParty { PartyID = partyId });
        friend.Wait<ServerAckLeaveParty>(fm);
        MenuClient.WaitUntil(() => MenuClient.FindEvent("PartyService.OnPlayerLeftParty", ev) != null || MenuClient.FindEvent("PartyService.OnPartyClosed", ev) != null, 10, "leader told friend left");
        MenuClient.PumpFor(0.3);
        Checks.Expect(DB.PartyService.PartyState != RPartyState.Formed || DB.PartyService.PartyCache.Count <= 1, "party", "leader still sees friend in the party");
        if (DB.PartyService.PartyState == RPartyState.Formed) { DB.PartyService.LeaveParty(partyId); MenuClient.PumpFor(0.5); }
    }

    // ---- solo game: campaign map list -> hero select -> launch -> results -> post-game ---------------------------

    static void LeaveLobby()
    {
        var l = DB.LobbyService.GetCurrentGameLobby();
        if (l == null) return;
        int ev = MenuClient.EvMark();
        DB.LobbyService.LeaveCurrentLobby();
        MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() == null, 10, $"left lobby {l.LobbyID} (DataLobbyEvent LobbyLeft)");
    }

    static void SoloGame(eGameType type) => SoloGame(type, false);

    static void SoloGame(eGameType type, bool cancel)
    {
        var mapType = type == eGameType.Challenge ? eMapGameType.MapGameType_Challenge : eMapGameType.MapGameType_Survival;
        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == mapType && m.ID != 444048);
        if (!Checks.Expect(map != null, "lobby", $"no {mapType} map in the map list")) return;
        bool isPrivate = type != eGameType.Challenge;
        HeroSelectAndPlay(() => DB.LobbyService.CreateDirectLobby(Acct.Name, "CampaignSolo", type, isPrivate, eBotDifficulty.BotDifficulty_None, map.ID, (r, a, m) => MenuClient.Record("Lobby.cb", new object[] { r })),
            map.ID, type, victory: !cancel, cancel: cancel);
    }

    static void ChallengeGame()
    {
        // Weekly challenge page (isPrivate:false); the game is quit early: cancelled result, no rewards.
        SoloGame(eGameType.Challenge, cancel: true);
    }

    static string LastLaunchLine;

    static void HeroSelectAndPlay(Action create, ulong mapId, eGameType type, bool victory, bool cancel = false, bool skipCreate = false)
    {
        var target = LaunchFromHeroSelect(create, mapId, type, skipCreate);
        if (target == null) return;
        ReportAndCheckPostGame(target, mapId, type, victory, cancel);
    }

    // Lobby -> hero select -> launch; returns the GameTarget the menu would launch SpitfireGame.exe with (null on failure).
    static GameTarget LaunchFromHeroSelect(Action create, ulong mapId, eGameType type, bool skipCreate = false)
    {
        int ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        if (!skipCreate)
        {
            create();
            var cb = MenuClient.WaitEvent("Lobby.cb", ev);
            if (cb == null || !Checks.Expect((eLobbyRequestResult)cb.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "lobby", $"create lobby {cb?.Args[0]}")) return null;
        }
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() != null, 10, "OnLobbyJoin")) return null;
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        Checks.Expect(lobby.Type == type, "lobby", $"lobby type {lobby.Type}, expected {type}");
        Checks.Expect(lobby.GameMapGUID == mapId, "lobby", $"lobby map {lobby.GameMapGUID}, expected {mapId}");
        Checks.Expect(lobby.State == eLobbyState.LobbyState_Game_SelectCharacters, "lobby",
            $"lobby state {lobby.State}: RNavPanel2 only opens hero select for SelectCharacters");
        Checks.Expect(lobby.PlayerList.Any(p => p.AccountSUID == Acct.SUID), "lobby", "own seat missing from lobby PlayerList");
        // Hero select (UISelectPlayerSlot.SetPlayer) and the in-game display resolve each seat's nameplate through the
        // DataMap; an unknown id (0) logs "Failed to find portrait/background for ID" (RDebugLog.Error -> client-error).
        foreach (var seat in lobby.PlayerList)
        {
            RDBPlayerAcct.GetPortraitString(seat.AvatarID);
            RDBPlayerAcct.GetBackgroundSprite(seat.BackgroundID);
        }
        var mySeat = lobby.PlayerList.FirstOrDefault(p => p.AccountSUID == Acct.SUID);
        if (mySeat != null && Acct.PlayerBoosts?.Any(b => b.IsActive && b.Expiration > DateTime.UtcNow) == true)
            Checks.Expect(mySeat.IsBoostActive(), "lobby", "account has an active Battle Pass but its lobby seat has no PlayerBoosts (hero select boost icon)");

        // RHeroSelectPageMgr3.Initialize: deck list, then default deck + hero (playerConfig.MostRecent... or first).
        ev = MenuClient.EvMark();
        DB.LobbyService.SendRequestLobbyDeckList(lobby.LobbyID);
        var dl = MenuClient.WaitEvent("LobbyService.OnResponseLobbyDeckList", ev);
        if (dl == null) return null;
        var decks = (List<DeckEntry>)dl.Args[0];
        if (!Checks.Expect(decks != null && decks.Count > 0, "heroselect", "empty lobby deck list: hero select indexes deck[0] and throws")) return null;
        MenuClient.WaitUntil(() => MenuClient.FindEvent("LobbyService.OnLobbyUpdate", ev) != null, 5, "lobby update after deck list (MyDeckContentsReady)");

        ev = MenuClient.EvMark();
        DB.LobbyService.SetDeck(decks[0].DeckGUID, (r, a, m) => MenuClient.Record("SetDeck.cb", new object[] { r }));
        var sd = MenuClient.WaitEvent("SetDeck.cb", ev);
        if (sd != null) Checks.Expect((eLobbyRequestResult)sd.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "heroselect", $"SetDeck {sd.Args[0]}");

        // Hero: an owned hero card, sent as its ItemGUID (RHeroSelectPageMgr3.CurrentSelectedHero).
        var hero = DB.DataMap.PlayerCharacters.FirstOrDefault(h => Acct.FindItemInInventory(h.GUID)?.DoesOwn == true);
        if (!Checks.Expect(hero != null, "heroselect", "player owns no hero")) return null;
        ev = MenuClient.EvMark();
        DB.LobbyService.SetCharacter(hero.GUID, (r, a, m) => MenuClient.Record("SetCharacter.cb", new object[] { r }));
        var sc = MenuClient.WaitEvent("SetCharacter.cb", ev);
        if (sc != null) Checks.Expect((eLobbyRequestResult)sc.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "heroselect", $"SetCharacter {sc.Args[0]}");
        MenuClient.PumpFor(0.2);
        var me = DB.LobbyService.GetCurrentGameLobby().PlayerList.First(p => p.AccountSUID == Acct.SUID);
        Checks.Expect(me.HeroID == hero.GUID, "heroselect", $"lobby seat hero {me.HeroID}, expected {hero.GUID}");

        ev = MenuClient.EvMark();
        DB.LobbyService.SetReady(true, false, (r, a, m) => MenuClient.Record("SetReady.cb", new object[] { r }));
        MenuClient.WaitEvent("SetReady.cb", ev);
        MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby().PlayerList.First(p => p.AccountSUID == Acct.SUID).isReady, 5, "seat shows ready");

        // Launch -> DataStartGame -> GameClient.LaunchGame(GetGameTarget()).
        ev = MenuClient.EvMark();
        mark = TestHooks.Mark();
        DB.LobbyService.LaunchGame((r, a, m) => MenuClient.Record("Launch.cb", new object[] { r }));
        var lc = MenuClient.WaitEvent("Launch.cb", ev);
        if (lc != null) Checks.Expect((eLobbyRequestResult)lc.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "launch", $"LaunchGame {lc.Args[0]}");
        var ready = MenuClient.WaitEvent("LobbyService.OnGameReadyToJoin", ev, 15);
        if (ready == null) return null;
        MenuClient.PumpFor(0.3);
        var target = DB.LobbyService.GetGameTarget();
        if (!Checks.Expect(target != null, "launch", $"GetGameTarget() null after DataStartGame (lobby state {DB.LobbyService.GetCurrentGameLobby()?.State}): game never starts")) return null;
        string ip = new IPAddress((long)target.TargetIP).ToString();
        LastLaunchLine = $"{ip}:{target.Port}?PlayerGUID={target.PlayerJoinKey} -seekfreeloadingpcconsole -writepid -PatchIsGo -Language=INT {target.AdditionalGameLaunchParams}";
        Checks.Note($"[{type}] SpitfireGame.exe {LastLaunchLine}");
        Checks.Expect(ip != "0.0.0.0" && target.Port > 0 && target.PlayerJoinKey != 0, "launch", "bad game target " + LastLaunchLine);
        Checks.Expect(DB.LobbyService.GetCurrentGameLobby().State == eLobbyState.LobbyState_Game_InGame, "launch", "lobby not InGame after launch");

        return target;
    }

    static void ReportAndCheckPostGame(GameTarget target, ulong mapId, eGameType type, bool victory, bool cancel)
    {
        int ev, mark;
        // Hook reports the result.
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
        if (string.IsNullOrEmpty(results)) { Checks.Note("OMDU_RESULTS not set: result POST skipped"); return; }
        int key = target.PlayerJoinKey;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            var cfg = http.GetAsync($"{results}/match/config?key={key}").Result;
            Checks.Expect(cfg.IsSuccessStatusCode, "results-http", $"/match/config?key={key} -> {(int)cfg.StatusCode}");
            string body = cfg.Content.ReadAsStringAsync().Result;
            Checks.Expect(body.Contains(key.ToString()), "results-http", "/match/config does not list my join key");
            CheckLoadout(body, key, mine: true);
            CheckWaves(body, mapId, type);
        }
        catch (Exception ex) { Checks.Fail("results-http", "/match/config: " + ex.Message); }

        ev = MenuClient.EvMark();
        mark = TestHooks.Mark();
        uint xpBefore = Acct.ExperiencePoints, goldBefore = Acct.SoftCurrency;
        // Hook JSON; player name deliberately non-ASCII (Steam names often are).
        string json = $"{{\"JoinKey\":{key},\"Victory\":{(victory ? "true" : "false")},\"Cancelled\":{(cancel ? "true" : "false")},\"Wave\":{(victory ? 10 : 3)},\"Score\":12345,\"Stars\":3,\"DurationSeconds\":600," +
                      $"\"Players\":[{{\"JoinKey\":{key},\"Name\":\"{Acct.Name}\",\"Kills\":150,\"Deaths\":1,\"Score\":12345,\"TrapKills\":120,\"CoinEarned\":3000}},{{\"JoinKey\":1,\"Name\":\"Zoë Gnôme\",\"Kills\":1}}]}}";
        try
        {
            var resp = http.PostAsync($"{results}/match/result", new StringContent(json, Encoding.UTF8, "application/json")).Result;
            Checks.Expect(resp.IsSuccessStatusCode, "results-http", $"POST /match/result -> {(int)resp.StatusCode} {resp.Content.ReadAsStringAsync().Result}");
        }
        catch (Exception ex) { Checks.Fail("results-http", "POST /match/result with a non-ASCII player name: " + (ex.InnerException?.Message ?? ex.Message)); }

        var res = MenuClient.WaitMsg<DataGameResults>(mark, 10);
        var award = MenuClient.WaitMsg<PlayerAwardNotification>(mark, 10);
        if (res == null || award == null) { Checks.Fail("postgame", "post-game page never opens (needs DataGameResults AND PlayerAwardNotification)"); LeaveLobby(); return; }
        Checks.Expect(res.GameMapID == mapId && res.GameType == type, "postgame", $"DataGameResults map/type {res.GameMapID}/{res.GameType}");
        Checks.Expect(res.GameWasCancelled == cancel, "postgame", "GameWasCancelled mismatch");
        if (!cancel) Checks.Expect(res.Winner == victory, "postgame", "Winner mismatch");
        var mine = res.TeamStats?.SelectMany(t => t.PlayerStats ?? new List<DataPlayerStats>()).FirstOrDefault(p => !p.IsBot && p.Name == Acct.Name);
        Checks.Expect(mine != null, "postgame", "DataGameResults has no stats row for me (stats page lists TeamStats[].PlayerStats)");
        if (mine != null && victory) Checks.Expect(mine.PlayerKills + mine.MinionKills > 0, "postgame", "hook-reported kills not in my stats row");
        Checks.Expect(award.GameStateID != Guid.Empty, "postgame", "PlayerAwardNotification.GameStateID empty");
        ValidateAward(award, $"{type} post-game award");
        if (!cancel && victory)
        {
            MenuClient.PumpFor(0.5);
            Checks.Expect(award.EndingLevel >= award.StartingLevel, "postgame", "EndingLevel < StartingLevel");
            Checks.Expect(Acct.ExperiencePoints != xpBefore || Acct.Level > award.StartingLevel || Acct.SoftCurrency != goldBefore, "postgame",
                $"victory gave neither XP nor gold (xp {xpBefore}->{Acct.ExperiencePoints}, gold {goldBefore}->{Acct.SoftCurrency}; award xp {award.StartingXP}->{award.EndingXP})");
            // Live: every finished game pays skulls (Battle Pass "double Skulls from games"); the summary sums Skulls entries.
            var gameSkulls = award.Items.OfType<GameResultsAward>().SelectMany(i => i.Awards).Where(e => e.HardAwardType == HardAwardTypes.Skulls).Sum(e => (long)e.Quantity);
            var gameXp = award.Items.OfType<GameResultsAward>().SelectMany(i => i.Awards).Where(e => e.HardAwardType == HardAwardTypes.XP).Sum(e => (long)e.Quantity);
            Checks.Expect(gameSkulls > 0, "postgame", "a won game paid no skulls (GameResultsAward has no Skulls entry)");
            Checks.Expect(gameXp > 0, "postgame", "a won game paid no XP (GameResultsAward has no XP entry)");
            Checks.Note($"{type} win (wave 10, 3 stars): {gameXp} XP, {gameSkulls} skulls, level {award.StartingLevel}->{award.EndingLevel}");
            if (award.EndingLevel >= 8 && award.StartingLevel < 8)
                Checks.Expect(award.Items.OfType<BucketUnlockAward>().Any(b => b.BucketID == 2), "postgame", "reaching level 8 did not show the War Mage unlock (BucketUnlockAward)");
        }
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.State == eLobbyState.LobbyState_Game_PostGame, 5, "lobby PostGame after results", fail: false))
            Checks.Fail("postgame", $"lobby state {DB.LobbyService.GetCurrentGameLobby()?.State} after results, expected PostGame");

        // Post-game reward page -> stats page -> "Continue" leaves the lobby; home page refreshes.
        LeaveLobby();
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerAccount();
        DB.AccountService.RequestPlayerStats();
        MenuClient.WaitEvent("AccountService.OnRequestPlayerStatsUpdate", ev);
    }

    // The hook writes these lines into [RCharacterData_<key> RCharacterData]; check the seat's loadout is complete.
    // The wave setup the hook hands the game (DefaultOffline* in DefaultGame.ini) and the final wave it checks the game
    // against. Live values: ROnslaught*01 GameEndingWaves (re/uc), e.g. The Baths at Apprentice (enemy level 1) = 6 waves.
    static void CheckWaves(string body, ulong mapId, eGameType type)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            var map = DB.LobbyService.MapList.FirstOrDefault(m => m.ID == mapId);
            if (!Checks.Expect(map != null, "waves", $"map {mapId} not in the map list")) return;
            System.Text.Json.JsonElement gew = default, wcEl = default;
            if (!Checks.Expect(root.TryGetProperty("gameEndingWave", out gew) && root.TryGetProperty("weeklyChallenge", out wcEl), "waves",
                    "/match/config has no gameEndingWave / weeklyChallenge (the hook needs them for DefaultOfflineWeeklyChallenge and its wave check)")) return;
            int wave = gew.GetInt32();
            string wc = wcEl.GetString() ?? "";
            int level = root.GetProperty("suggestedLevel").GetInt32();
            int mode = root.GetProperty("gameModeId").GetInt32();
            Checks.Expect(level == map.SuggestedLevel, "waves", $"suggestedLevel {level}, the map list says enemy level {map.SuggestedLevel}");
            switch (map.GameType)
            {
                case eMapGameType.MapGameType_Survival:
                    Checks.Expect(mode == 1, "waves", $"survival gameModeId {mode} (DefaultOfflineDifficulty 5 would make the game run Endless)");
                    Checks.Expect(wc == "", "waves", $"survival map with weekly challenge code '{wc}'");
                    Checks.Expect(wave > 0 && wave == map.NumWaves, "waves", $"survival gameEndingWave {wave}, map list NumWaves {map.NumWaves}");
                    if (map.Name == "PvE_Baths.umap" && map.SuggestedLevel == 1)
                        Checks.Expect(wave == 6, "waves", $"The Baths at Apprentice (level 1): {wave} waves, live had 6 (ROnslaughtBaths01 GameEndingWaves LevelMax=10 -> 6)");
                    break;
                case eMapGameType.MapGameType_Challenge:
                    Checks.Expect(wc.StartsWith("WC"), "waves", $"weekly challenge without its WC code ('{wc}'): the game would load the survival wave block");
                    Checks.Expect(wave > 0 && wave == map.NumWaves, "waves", $"challenge gameEndingWave {wave}, map list NumWaves {map.NumWaves}");
                    break;
                case eMapGameType.MapGameType_Rift:
                    Checks.Expect(mode == 5 && wave == 0, "waves", $"endless: gameModeId {mode} (want 5), gameEndingWave {wave} (want 0: no final wave)");
                    break;
            }
            Checks.Note($"waves: {map.DisplayName} ({map.GameType}) level {level} mode {mode} final wave {wave} challenge '{wc}'");

            // ServerManager parity: the hook calls GRI.SetStarRatingInfo(false, parTimeSeconds, endlessWaveRatingThresholds) after
            // PreMatch, as Robot's ServerManager did (offline the game would use a 300 s par time and Endless thresholds of 0).
            System.Text.Json.JsonElement parEl = default, thEl = default;
            if (Checks.Expect(root.TryGetProperty("parTimeSeconds", out parEl) && root.TryGetProperty("endlessWaveRatingThresholds", out thEl),
                    "stars", "/match/config has no parTimeSeconds / endlessWaveRatingThresholds (the hook's SetStarRatingInfo)"))
            {
                long par = parEl.GetInt64();
                var th = thEl.EnumerateArray().Select(t => t.GetInt32()).ToList();
                long mapPar = (long)map.ParCompletionTime.TotalSeconds;
                Checks.Expect(par == mapPar, "stars", $"parTimeSeconds {par}, the map list's par time {mapPar}");
                if (map.GameType == eMapGameType.MapGameType_Survival)
                    Checks.Expect(par > 0, "stars", "survival map without a par time: the game's par-time star would use the offline 300 s");
                if (map.GameType == eMapGameType.MapGameType_Rift)
                    Checks.Expect(th.Count == 5 && th.SequenceEqual(map.EndlessWaveRatingThresholds ?? new List<int>()), "stars",
                        $"endless thresholds [{string.Join(",", th)}], map list [{string.Join(",", map.EndlessWaveRatingThresholds ?? new List<int>())}]");
                Checks.Note($"stars: par {par}s, endless thresholds [{string.Join(",", th)}]");
            }
        }
        catch (Exception ex) { Checks.Fail("waves", "/match/config JSON: " + ex.Message); }
    }

    static void CheckLoadout(string body, int key, bool mine = false)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(body);
            var root = doc.RootElement;
            Checks.Expect(root.TryGetProperty("playerLevel", out _), "loadout", "/match/config has no playerLevel");
            var me = root.GetProperty("players").EnumerateArray().FirstOrDefault(p => p.GetProperty("joinKey").GetInt32() == key);
            if (!Checks.Expect(me.ValueKind == System.Text.Json.JsonValueKind.Object, "loadout", "my seat missing")) return;
            Checks.Expect(me.TryGetProperty("playerLevel", out var seatLevel), "loadout", "seat has no playerLevel");
            var lines = me.GetProperty("characterData").EnumerateArray().Select(kv => (k: kv[0].GetString(), v: kv[1].GetString())).ToList();
            string Get(string k) => lines.FirstOrDefault(l => l.k == k).v;
            // Hero damage scaling inputs (RPawnPlayer LevelScalingDamageBonus): RCharacterData.Level -> PRI.Level -> pawn
            // AccountLevel (1.014^(level-1)), and the PvE team: GetPlayerCountPVEDamageBonus counts team 1 only.
            Checks.Expect(Get("Level") != null && seatLevel.ValueKind == System.Text.Json.JsonValueKind.Number && Get("Level") == seatLevel.GetUInt32().ToString(),
                "scaling", $"character Level '{Get("Level")}' is not the account level {seatLevel}");
            if (me.TryGetProperty("team", out var teamEl) && !string.Equals(root.GetProperty("gameType").GetString(), "MatchmadeSabotage") &&
                !string.Equals(root.GetProperty("gameType").GetString(), "DirectSabotage"))
                Checks.Expect(teamEl.GetUInt32() == 1 && Get("Team") == "1", "scaling",
                    $"PvE seat on team {teamEl} / Team={Get("Team")}: the solo/co-op damage bonus (team 1 count) would not see this player");
            Checks.Expect(Get("PawnTemplateName")?.Contains('.') == true, "loadout", "no PawnTemplateName");
            Checks.Expect(Get("HeroicDyeIdx") != null, "loadout", "no HeroicDyeIdx");
            Checks.Expect(lines.Count(l => l.k == "PassiveUpgrades") == 8, "loadout", "PassiveUpgrades must have 8 entries");
            var traps = lines.Where(l => l.k == "EquippableInventory" && l.v.Contains("RItemTrap")).ToList();
            Checks.Expect(traps.Count > 0, "loadout", "no traps in the loadout (DataMap.xml not read?)");
            Checks.Expect(traps.All(t => t.v.Contains("Strength=")), "loadout", "trap without Strength");
            Checks.Expect(!lines.Any(l => l.k == "PassiveUpgrades" && l.v == "Trait.Upgrades"), "loadout", "4-part trait path cut short");
            CheckSeatLines(lines, key, "loadout");
            if (mine)
            {
                // Fresh account: its level, its id, the starter Battle Pass, every trap at the tier it owns (Strength = tier - 1).
                Checks.Expect(Get("Level") == Math.Max(1u, Acct.Level).ToString(), "loadout", $"Level={Get("Level")}, account level {Acct.Level}");
                Checks.Expect(Get("AccountSUID") == Acct.SUID.ToString(), "loadout", $"AccountSUID={Get("AccountSUID")}, account {Acct.SUID}");
                bool pass = Acct.PlayerBoosts?.Any(b => b.BoostType == ePlayerBoostType.SurvivalBonus && b.IsActive && b.Expiration > DateTime.UtcNow) == true;
                Checks.Expect((Get("SurvivalPassActive") == "True") == pass, "loadout", $"SurvivalPassActive={Get("SurvivalPassActive")}, account Battle Pass active={pass}");
                if (Acct.Inventory.OfType<UpgradableInventoryListEntry>().All(t => t.Strength == 0))
                    Checks.Expect(traps.All(t => t.v.Contains("Strength=0")), "loadout", "account owns no upgraded trap, but the loadout has Strength != 0");
            }
            Checks.Note($"loadout: {string.Join(" | ", lines.Where(l => l.k is "PawnTemplateName" or "EquippableInventory" or "PassiveUpgrades" && !string.IsNullOrEmpty(l.v)).Select(l => l.v))}");
        }
        catch (Exception ex) { Checks.Fail("loadout", "/match/config JSON: " + ex.Message); }
    }

    static void Matchmaking()
    {
        int ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        Checks.Expect(DB.MatchmakingService.StartMatchmaking(eMatchmakingType.Tier1), "matchmaking", "StartMatchmaking returned false");
        var found = MenuClient.WaitEvent("MatchmakingService.OnPushMatchmakingGameFound", ev, 20);
        if (found == null) { DB.MatchmakingService.StopMatchmaking(); MenuClient.PumpFor(0.5); return; }
        ulong gameId = (ulong)found.Args[0];
        var players = (List<MatchmakingGamePlayer>)found.Args[1];
        Checks.Expect(players.Any(p => p.AccountSUID == Acct.SUID), "matchmaking", "game found list does not contain me");
        ev = MenuClient.EvMark();
        DB.MatchmakingService.RequestMatchmakingGameFoundSetReady(gameId);
        MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() != null, 15, "matchmade lobby joined after ready");
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        if (lobby != null)
        {
            Checks.Note($"matchmade lobby {lobby.Type} map {lobby.GameMapGUID} state {lobby.State} players {lobby.PlayerList.Count}");
            Checks.Expect(lobby.State == eLobbyState.LobbyState_Game_SelectCharacters, "matchmaking", $"matchmade lobby state {lobby.State}");
            LeaveLobby();
        }
        MenuClient.PumpFor(0.5);
        Checks.Expect(!DB.MatchmakingService.IsMatchmaking(), "matchmaking", "client still thinks it is matchmaking after joining a lobby");
    }

    // Prologue page (RProloguePageMgr): StartCampaignMission -> lobby -> LaunchGame immediately (no hero select).
    static void PrologueMission()
    {
        var camp = DB.ConfigService.CampaignDefinitions?.CampaignProtos?.FirstOrDefault();
        if (camp == null) { Checks.Note("no campaign config"); return; }
        var mission = camp.SequentialMissions?.FirstOrDefault();
        if (mission == null) { Checks.Note("campaign has no missions"); return; }
        int ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        DB.LobbyService.StartCampaignMission(camp.CampaignID, mission.MissionID, (r, a, m) => MenuClient.Record("Campaign.cb", new object[] { r }));
        var rs = MenuClient.WaitEvent("LobbyService.OnResponseStartCampaignMission", ev);
        if (rs != null) Checks.Expect((eCampaignOperationStatus)rs.Args[0] == eCampaignOperationStatus.Success, "campaign", $"ResponseStartCampaignMission {rs.Args[0]}");
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() != null, 10, "campaign lobby joined")) return;
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        Checks.Expect(lobby.Type == eGameType.PVECampaign, "campaign", $"campaign lobby type {lobby.Type}");
        ev = MenuClient.EvMark();
        DB.LobbyService.LaunchGame((r, a, m) => MenuClient.Record("Launch.cb", new object[] { r }));
        var ready = MenuClient.WaitEvent("LobbyService.OnGameReadyToJoin", ev, 15);
        if (ready != null)
        {
            MenuClient.PumpFor(0.3);
            Checks.Expect(DB.LobbyService.GetGameTarget() != null, "campaign", "no game target for campaign mission");
            string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
            var t = DB.LobbyService.GetGameTarget();
            if (!string.IsNullOrEmpty(results) && t != null)
            {
                mark = TestHooks.Mark();
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                try { http.GetAsync($"{results}/match/finish?result=victory&wave=5&key={t.PlayerJoinKey}").Wait(); }
                catch (Exception ex) { Checks.Fail("results-http", "/match/finish: " + ex.Message); }
                var res = MenuClient.WaitMsg<DataGameResults>(mark);
                var aw = MenuClient.WaitMsg<PlayerAwardNotification>(mark);
                if (aw != null) ValidateAward(aw, "campaign award");
                MenuClient.PumpFor(0.5);
                DB.AccountService.RequestPlayerAccount();
                MenuClient.PumpFor(0.3);
            }
        }
        LeaveLobby();
    }
}
