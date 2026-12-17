using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using NetworkProtocols;

// Two-player co-op over a network, as two friends would play it: the host runs the server and plays on the same PC
// (this simulated menu, on 127.0.0.1); the guest is a second account on "another PC" (a second client that reaches
// the server through a non-loopback address, like a Radmin VPN / ZeroTier / LAN IP). Friend request -> accept ->
// party invite -> party Survival lobby -> both pick a hero and ready -> host starts -> each gets its own launch line.
public static partial class Program
{
    // A non-loopback IPv4 address of this machine: the guest connects through it so the server sees a remote player.
    static string GuestRouteAddress()
    {
        string env = Environment.GetEnvironmentVariable("OMDU_GUEST_VIA");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address)) return ua.Address.ToString();
            }
        }
        catch { }
        return null;
    }

    static string LaunchLine(DataStartGame sg) =>
        $"{new IPAddress((long)sg.TargetIP)}:{sg.Port}?PlayerGUID={sg.PlayerJoinKey} {sg.AdditionaGameLaunchParams}";

    static string Switch(string line, string name)
    {
        foreach (string t in (line ?? "").Split(' '))
            if (t.StartsWith(name + "=", StringComparison.Ordinal)) return t[(name.Length + 1)..];
        return null;
    }

    static void Coop()
    {
        string via = GuestRouteAddress();
        if (via == null) { Checks.Note("no non-loopback IPv4 address on this machine: co-op stage skipped"); return; }
        int httpPort = new Uri(MenuClient.HttpBase).Port;

        // ---- guest PC: the patched menu asks /router on the address the friend typed into the setup.
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
        {
            string router = null;
            try { router = http.GetStringAsync($"http://{via}:{httpPort}/router/pc/{ProtocolVersionHelper.GetBuildVersion()}").Result; }
            catch (Exception ex) { Checks.Fail("coop", $"guest cannot reach the server's HTTP port on {via} (is it bound to 0.0.0.0?): {ex.GetBaseException().Message}"); return; }
            Checks.Expect(router.Contains($"<ServerIPAddr>{via}</ServerIPAddr>"), "coop", $"router tells the guest to connect to something other than the address it used ({via}): {router}");
            try
            {
                string info = http.GetStringAsync($"http://{via}:{httpPort}/omdu/info").Result;
                Checks.Expect(info.Contains("\"protocol\""), "coop", "/omdu/info has no protocol version: " + info);
            }
            catch (Exception ex) { Checks.Fail("coop", "/omdu/info (setup's version check): " + ex.GetBaseException().Message); }
        }

        using var guest = new SecondClient(via, GamePort);
        ulong sid = 76561190000000000UL + (ulong)Random.Shared.Next(100000, 999999);
        if (!guest.Login(sid, "Guest" + sid % 100000)) return;
        // A player on another PC gets the big config packets deflated (ResponseLevelUnlocks is ~330 KB raw). The guest's
        // socket inflates them with the client's own code and round-trips every message (TestHooks, 2nd client).
        int before = TestHooks.SecondaryCompressed, pdm = guest.Mark();
        guest.Send(new RequestServerProtoData());
        guest.Wait<PlayerCommunityEventsUpdatePush>(pdm);
        Checks.Expect(TestHooks.SecondaryCompressed > before, "wire", "no compressed packet reached the remote guest (big packets go uncompressed over LAN/VPN)");

        // ---- friend request: the guest adds the host by name, the host accepts in its friends panel.
        int ev = MenuClient.EvMark();
        int gm = guest.Mark();
        guest.Send(new RequestCreateFriendRequestByName { PlayerName = Acct.Name });
        var cr = guest.Wait<ResponseCreateFriendRequestByName>(gm);
        if (cr == null || !Checks.Expect(cr.Status == eCreateFriendRequestStatus.CreateFriendRequestStatus_Success, "coop", $"friend request by name: {cr?.Status}")) return;
        var rec = MenuClient.WaitEvent("SocialService.OnFriendRequestReceived", ev);
        if (rec == null) return;
        Checks.Expect((ulong)rec.Args[0] == guest.Suid, "coop", "friend request shows the wrong sender");
        ev = MenuClient.EvMark();
        gm = guest.Mark();
        DB.SocialService.AcceptFriendRequest(guest.Suid);
        var acc = MenuClient.WaitEvent("SocialService.OnAcceptFriendResponse", ev);
        if (acc != null) Checks.Expect((eAcceptFriendRequestStatus)acc.Args[0] == eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success, "coop", $"accept friend request: {acc.Args[0]}");
        guest.Wait<FriendRequestAccepted>(gm);
        MenuClient.WaitUntil(() => DB.SocialService.FriendsList.Any(f => f.AccountSUID == guest.Suid), 5, "guest in the host's friends list");
        var fi = DB.SocialService.FriendsList.FirstOrDefault(f => f.AccountSUID == guest.Suid);
        if (fi != null) Checks.Expect(fi.Presence != ePlayerPresence.PlayerPresence_Offline, "coop", "guest shows as offline in the host's friends list (no invite button)");

        // ---- party: host invites the friend from the friends list.
        ev = MenuClient.EvMark();
        gm = guest.Mark();
        DB.PartyService.InviteToParty(guest.Suid, guest.Name);
        var ack = MenuClient.WaitEvent("PartyService.OnServerAckInviteToParty", ev);
        if (ack == null || !Checks.Expect((ePartyOperationStatus)ack.Args[2] == ePartyOperationStatus.Success, "coop", $"party invite: {ack?.Args[2]}")) return;
        ulong partyId = (ulong)ack.Args[0];
        if (guest.Wait<RecipientRequestInviteToParty>(gm) == null) return;
        gm = guest.Mark();
        guest.Send(new ResponseServerInviteToParty { PartyID = partyId, DidJoin = true });
        guest.Wait<ResponseServerAckInviteToParty>(gm);
        MenuClient.WaitUntil(() => DB.PartyService.PartyState == RPartyState.Formed && DB.PartyService.PartyCache.Count == 2, 10, "party of two formed");

        try
        {
            CoopMatch(guest, partyId, via);
            CoopFriendLeads(guest, partyId, via);
        }
        finally
        {
            // Leave everything so later stages start clean.
            LeaveLobby();
            gm = guest.Mark();
            guest.Send(new ServerLeaveParty { PartyID = partyId });
            guest.Wait<ServerAckLeaveParty>(gm, 5);
            MenuClient.PumpFor(0.5);
            if (DB.PartyService.PartyState == RPartyState.Formed) { DB.PartyService.LeaveParty(partyId); MenuClient.PumpFor(0.5); }
        }
    }

    static void CoopMatch(SecondClient guest, ulong partyId, string via)
    {
        // ---- the party leader picks a Survival map: both are seated in a party lobby.
        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048);
        if (!Checks.Expect(map != null, "coop", "no survival map")) return;
        int ev = MenuClient.EvMark();
        int gm = guest.Mark();
        DB.LobbyService.CreateDirectLobbyForParty(partyId, "CampaignParty", eGameType.PVEDirectSurvival, map.ID, (r, a, m) => MenuClient.Record("CoopLobby.cb", new object[] { r }));
        var cb = MenuClient.WaitEvent("CoopLobby.cb", ev);
        if (cb == null || !Checks.Expect((eLobbyRequestResult)cb.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "coop", $"party lobby: {cb.Args[0]}")) return;
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.PlayerList?.Count(p => p.AccountSUID == guest.Suid) == 1, 10, "guest seated in the host's lobby")) return;
        var lobby = DB.LobbyService.GetCurrentGameLobby();
        Checks.Expect(lobby.State == eLobbyState.LobbyState_Game_SelectCharacters, "coop", $"party lobby state {lobby.State}");
        var gl = guest.Wait<DataLobbyDetail>(gm, 10, d => d.Members.Any(x => x.AccountSUID == guest.Suid));
        if (gl == null) return;
        ulong lobbyId = gl.LobbyID;
        Checks.Expect(lobbyId == lobby.LobbyID, "coop", "guest and host are in different lobbies");

        // ---- guest's hero select: deck list, hero, lock in.
        gm = guest.Mark();
        guest.Send(new RequestLobbyDeckList { LobbyID = lobbyId });
        var gdecks = guest.Wait<ResponseLobbyDeckList>(gm);
        if (gdecks != null) Checks.Expect(gdecks.Decks.Count > 0, "coop", "guest's lobby deck list is empty");
        gm = guest.Mark();
        guest.Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100001, IsCharacterSelected = true });
        guest.Wait<ResponseLobbyRequest>(gm);
        gm = guest.Mark();
        guest.Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true });
        guest.Wait<ResponseLobbyRequest>(gm);

        // ---- host's hero select (the real client service code).
        ev = MenuClient.EvMark();
        DB.LobbyService.SendRequestLobbyDeckList(lobbyId);
        var dl = MenuClient.WaitEvent("LobbyService.OnResponseLobbyDeckList", ev);
        if (dl == null) return;
        var decks = (List<DeckEntry>)dl.Args[0];
        ev = MenuClient.EvMark();
        DB.LobbyService.SetDeck(decks[0].DeckGUID, (r, a, m) => MenuClient.Record("CoopSetDeck.cb", new object[] { r }));
        MenuClient.WaitEvent("CoopSetDeck.cb", ev);
        var hero = DB.DataMap.PlayerCharacters.FirstOrDefault(h => Acct.FindItemInInventory(h.GUID)?.DoesOwn == true);
        if (!Checks.Expect(hero != null, "coop", "host owns no hero")) return;
        ev = MenuClient.EvMark();
        DB.LobbyService.SetCharacter(hero.GUID, (r, a, m) => MenuClient.Record("CoopSetCharacter.cb", new object[] { r }));
        MenuClient.WaitEvent("CoopSetCharacter.cb", ev);
        ev = MenuClient.EvMark();
        DB.LobbyService.SetReady(true, false, (r, a, m) => MenuClient.Record("CoopSetReady.cb", new object[] { r }));
        MenuClient.WaitEvent("CoopSetReady.cb", ev);
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.PlayerList?.Where(p => p.AccountSUID != 0 && p.AccountSUID < 0xB07_0000_0000ul).All(p => p.isReady) == true, 5, "both seats ready (Launch button enabled)")) return;

        // ---- host presses Launch: each PC gets its own launch line.
        ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        gm = guest.Mark();
        DB.LobbyService.LaunchGame((r, a, m) => MenuClient.Record("CoopLaunch.cb", new object[] { r }));
        var lc = MenuClient.WaitEvent("CoopLaunch.cb", ev);
        if (lc == null || !Checks.Expect((eLobbyRequestResult)lc.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "coop", $"launch: {lc.Args[0]}")) return;
        var hs = MenuClient.WaitMsg<DataStartGame>(mark, 10);
        if (hs == null) return;
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        if (!string.IsNullOrEmpty(results))
        {
            // The host's hook starts up (fetches its match config) but its game is still loading the map: the friend's
            // game must not be told to connect yet. Then the hook reports "listening" and the friend's game starts.
            try { http.GetStringAsync($"{results}/match/config?match={hs.GameStateID:N}&key={hs.PlayerJoinKey}").Wait(); }
            catch (Exception ex) { Checks.Fail("coop", "host hook /match/config: " + ex.GetBaseException().Message); }
            MenuClient.PumpFor(4.5);
            lock (guest.Got) Checks.Expect(!guest.Got.Skip(gm).OfType<DataStartGame>().Any(), "coop",
                "the friend's game was started while the host's game had not reported listening (it would fail to connect)");
            try
            {
                var lr = http.GetAsync($"{results}/match/listening?match={hs.GameStateID:N}&key={hs.PlayerJoinKey}").Result;
                Checks.Expect(lr.IsSuccessStatusCode, "coop", $"/match/listening -> {(int)lr.StatusCode}");
            }
            catch (Exception ex) { Checks.Fail("coop", "/match/listening: " + ex.GetBaseException().Message); }
        }
        var gs = guest.Wait<DataStartGame>(gm, 15);
        if (gs == null) return;
        string hostLine = LaunchLine(hs), guestLine = LaunchLine(gs);
        Checks.Note("[co-op host]  SpitfireGame.exe " + hostLine);
        Checks.Note("[co-op guest] SpitfireGame.exe " + guestLine);
        string hostIp = new IPAddress((long)hs.TargetIP).ToString(), guestIp = new IPAddress((long)gs.TargetIP).ToString();

        // Host: its own game is the listen server (the hook turns 127.0.0.1:7777 into "<map>?listen?PlayerReadyCount=2").
        Checks.Expect(hostIp == "127.0.0.1", "coop", $"host's game should start as listen server on 127.0.0.1, got {hostIp}");
        Checks.Expect(hs.AdditionaGameLaunchParams.Contains("-omduhost") && hs.AdditionaGameLaunchParams.Contains("--net_mode=ListenServer"), "coop", "host launch line lacks -omduhost / ListenServer: " + hostLine);
        Checks.Expect(Switch(hs.AdditionaGameLaunchParams, "-omduplayers") == "2", "coop", "host launch line must carry -omduplayers=2 (PlayerReadyCount): " + hostLine);
        Checks.Expect(Switch(hs.AdditionaGameLaunchParams, "-omdumap")?.EndsWith(".umap") == true, "coop", "host launch line has no -omdumap=<map>.umap: " + hostLine);
        Checks.Expect(Switch(hs.AdditionaGameLaunchParams, "-omduresults")?.StartsWith("http://127.0.0.1:") == true, "coop", "host's hook should talk to the server on 127.0.0.1: " + hostLine);

        // Guest: connects to the host's reachable address (the one it used to reach the server), never 127.0.0.1.
        Checks.Expect(guestIp == via, "coop", $"guest must connect to the host at {via} (the address it used), got {guestIp}");
        Checks.Expect(gs.Port == hs.Port && gs.Port == 7777, "coop", $"game ports differ or are not 7777: host {hs.Port}, guest {gs.Port}");
        Checks.Expect(!gs.AdditionaGameLaunchParams.Contains("-omduhost") && gs.AdditionaGameLaunchParams.Contains("--net_mode=Client"), "coop", "guest launch line must be a plain client: " + guestLine);
        Checks.Expect(Switch(gs.AdditionaGameLaunchParams, "-omduresults")?.StartsWith($"http://{via}:") == true, "coop", "guest's -omduresults must point at the host's reachable address: " + guestLine);
        Checks.Expect(hs.PlayerJoinKey != gs.PlayerJoinKey && hs.GameStateID == gs.GameStateID, "coop", "join keys must differ and the match id must be shared");

        // ---- the host's hook asks the server for every seat (what it writes into the host's DefaultCharacterData.ini).
        if (!string.IsNullOrEmpty(results))
        {
            try
            {
                string body = http.GetStringAsync($"{results}/match/config?match={hs.GameStateID:N}&key={hs.PlayerJoinKey}").Result;
                Checks.Expect(body.Contains(hs.PlayerJoinKey.ToString()) && body.Contains(gs.PlayerJoinKey.ToString()), "coop", "/match/config does not list both players' join keys");
                CheckLoadout(body, gs.PlayerJoinKey);
                // Live ServerManager values the hook re-applies after PreMatch: The Baths (Apprentice) par time 480 s, not
                // the offline 300 s (server MatchModes).
                Checks.Expect(body.Contains("\"modes\"") && body.Contains("\"parTime\": 480"), "coop", "/match/config has no modes block with The Baths' par time 480");
            }
            catch (Exception ex) { Checks.Fail("coop", "/match/config: " + ex.GetBaseException().Message); }
        }

        // ---- the server PC is the host's PC: the server wrote both loadouts into its game install.
        string root = Environment.GetEnvironmentVariable("OMDU_GAME_ROOT");
        if (!string.IsNullOrEmpty(root))
        {
            string chars = Path.Combine(root, "SpitfireGame", "Config", "DefaultCharacterData.ini");
            string game = Path.Combine(root, "SpitfireGame", "Config", "DefaultGame.ini");
            string ct = File.Exists(chars) ? File.ReadAllText(chars) : "";
            string gt = File.Exists(game) ? File.ReadAllText(game) : "";
            foreach (var (who, key) in new[] { ("host", hs.PlayerJoinKey), ("guest", gs.PlayerJoinKey) })
            {
                int at = ct.IndexOf($"[RCharacterData_{key} RCharacterData]", StringComparison.Ordinal);
                if (!Checks.Expect(at >= 0, "coop", $"host's DefaultCharacterData.ini has no section for the {who} (key {key})")) continue;
                int next = ct.IndexOf("\n[", at + 1, StringComparison.Ordinal);
                string sec = next < 0 ? ct[at..] : ct[at..next];
                Checks.Expect(sec.Contains("PawnTemplateName=") && sec.Contains("RItemTrap"), "coop", $"{who}'s ini section has no hero or traps");
            }
            Checks.Expect(ct.Contains("PlayerName=" + guest.Name), "coop", "guest's PlayerName missing from the host's ini");
            Checks.Expect(gt.Contains("PlayerCountOverride=2"), "coop", "DefaultGame.ini PlayerCountOverride is not 2");
            Checks.Expect(ct.Contains("KeepMe=1"), "coop", "ini writer dropped an unrelated section of DefaultCharacterData.ini");
            byte[] graw = File.Exists(game) ? File.ReadAllBytes(game) : Array.Empty<byte>();
            Checks.Expect(!(graw.Length > 2 && graw[0] == 0xEF && graw[1] == 0xBB && graw[2] == 0xBF), "coop", "DefaultGame.ini (ASCII in the game) got a UTF-8 BOM: UE3 would read '\u00ef\u00bb\u00bf[Configuration]'");
            byte[] raw = File.Exists(chars) ? File.ReadAllBytes(chars) : Array.Empty<byte>();
            Checks.Expect(raw.Length > 2 && raw[0] == 0xFF && raw[1] == 0xFE, "coop", "DefaultCharacterData.ini is no longer UTF-16LE (UE3's encoding)");
        }
        else Checks.Note("OMDU_GAME_ROOT not set: ini check skipped");

        // ---- match over (the host's hook reports it): both menus get their post-game screens.
        if (string.IsNullOrEmpty(results)) return;
        mark = TestHooks.Mark();
        gm = guest.Mark();
        string json = $"{{\"matchId\":\"{hs.GameStateID:N}\",\"joinKey\":{hs.PlayerJoinKey},\"victory\":true,\"cancelled\":false,\"wave\":10,\"score\":5000,\"stars\":3,\"durationSeconds\":700,\"source\":\"hook\"," +
                      $"\"players\":[{{\"joinKey\":{hs.PlayerJoinKey},\"name\":\"{Acct.Name}\",\"kills\":80}},{{\"joinKey\":{gs.PlayerJoinKey},\"name\":\"{guest.Name}\",\"kills\":70}}]}}";
        try
        {
            var resp = http.PostAsync($"{results}/match/result", new StringContent(json, Encoding.UTF8, "application/json")).Result;
            Checks.Expect(resp.IsSuccessStatusCode, "coop", $"POST /match/result -> {(int)resp.StatusCode}");
        }
        catch (Exception ex) { Checks.Fail("coop", "POST /match/result: " + ex.GetBaseException().Message); return; }
        var hr = MenuClient.WaitMsg<DataGameResults>(mark, 10);
        var gr = guest.Wait<DataGameResults>(gm, 10);
        if (gr != null)
        {
            var mine = gr.TeamStats?.SelectMany(t => t.PlayerStats ?? new List<DataPlayerStats>()).FirstOrDefault(p => p.Name == guest.Name);
            Checks.Expect(mine != null, "coop", "guest's DataGameResults has no stats row for the guest");
        }
        guest.Wait<PlayerAwardNotification>(gm, 10);
        MenuClient.WaitMsg<PlayerAwardNotification>(mark, 10);
        // Party panel: each member's new level reaches the others (RServiceParty.Handler_PushPartyMemberUpdate).
        var upd = MenuClient.WaitMsg<PushPartyMemberUpdate>(mark, 5, p => p.PartyMember?.AccountSUID == guest.Suid);
        Checks.Expect(upd != null && upd.PartyMember.AccountLevel >= 1, "coop", "no PushPartyMemberUpdate for the guest after the game");
        // Feat "Fearless Leader": the host led a party of two to a win.
        var leader = FeatByIcon("ico_ach_party_leader");
        MenuClient.WaitUntil(() => leader != null && leader.Numerator >= 1, 5, "Fearless Leader progress", fail: false);
        Checks.Expect(leader != null && leader.Numerator >= 1, "coop", $"Fearless Leader progress {leader?.Numerator} after winning as party leader");
        gm = guest.Mark();
        guest.Send(new RequestLobbyLeave { LobbyID = lobbyId });
        guest.Wait<DataLobbyEvent>(gm, 5);
    }

    // The friend leads the party (they invited the host, or got promoted) and presses Launch: the game on the server's
    // PC must still be the listen server (that PC has the firewall rule and gets the ini files), the friend connects to it.
    static void CoopFriendLeads(SecondClient guest, ulong partyId, string via)
    {
        LeaveLobby();
        int gm = guest.Mark();
        guest.Send(new RequestLobbyLeave { LobbyID = 0 });
        guest.Wait<ResponseLobbyRequest>(gm, 3);
        int ev = MenuClient.EvMark();
        DB.PartyService.PromoteNewLeader(partyId, guest.Suid);
        if (!MenuClient.WaitUntil(() => !DB.PartyService.IsLeader, 5, "host no longer party leader")) return;

        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048);
        gm = guest.Mark();
        guest.Send(new RequestDirectLobbyCreateParty { PartyID = partyId, GameType = eGameType.PVEDirectSurvival, LobbyName = "CampaignParty", MapGUID = map.ID });
        var created = guest.Wait<ResponseLobbyRequest>(gm);
        if (created == null || !Checks.Expect(created.Result == eLobbyRequestResult.LobbyRequest_Succeeded, "coop", $"friend's party lobby: {created.Result}")) return;
        ulong lobbyId = created.LobbyID;
        if (!MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby()?.LobbyID == lobbyId, 10, "host pulled into the friend's lobby")) return;

        gm = guest.Mark();
        guest.Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100003, IsCharacterSelected = true });
        guest.Wait<ResponseLobbyRequest>(gm);
        gm = guest.Mark();
        guest.Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true });
        guest.Wait<ResponseLobbyRequest>(gm);
        var hero = DB.DataMap.PlayerCharacters.FirstOrDefault(h => Acct.FindItemInInventory(h.GUID)?.DoesOwn == true);
        ev = MenuClient.EvMark();
        DB.LobbyService.SetCharacter(hero.GUID, (r, a, m) => MenuClient.Record("Coop2SetCharacter.cb", new object[] { r }));
        MenuClient.WaitEvent("Coop2SetCharacter.cb", ev);
        ev = MenuClient.EvMark();
        DB.LobbyService.SetReady(true, false, (r, a, m) => MenuClient.Record("Coop2SetReady.cb", new object[] { r }));
        MenuClient.WaitEvent("Coop2SetReady.cb", ev);

        int mark = TestHooks.Mark();
        gm = guest.Mark();
        guest.Send(new RequestLobbyStartGame { LobbyID = lobbyId });
        var started = guest.Wait<ResponseLobbyRequest>(gm, 10, r => r.LobbyID == lobbyId);
        if (started == null || !Checks.Expect(started.Result == eLobbyRequestResult.LobbyRequest_Succeeded, "coop", $"friend's Launch: {started.Result}")) return;
        var hs = MenuClient.WaitMsg<DataStartGame>(mark, 10);
        var gs = guest.Wait<DataStartGame>(gm, 15);
        if (hs == null || gs == null) return;
        Checks.Note("[friend leads] host:  " + LaunchLine(hs));
        Checks.Note("[friend leads] guest: " + LaunchLine(gs));
        Checks.Expect(hs.AdditionaGameLaunchParams.Contains("-omduhost") && new IPAddress((long)hs.TargetIP).ToString() == "127.0.0.1", "coop",
            "friend leads: the server PC's game must still be the listen server: " + LaunchLine(hs));
        Checks.Expect(!gs.AdditionaGameLaunchParams.Contains("-omduhost") && new IPAddress((long)gs.TargetIP).ToString() == via, "coop",
            $"friend leads: the friend's game must connect to {via}: " + LaunchLine(gs));
        // Back to the host leading (the cleanup leaves the party anyway).
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
        if (!string.IsNullOrEmpty(results))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            try { http.GetAsync($"{results}/match/finish?result=cancel&key={hs.PlayerJoinKey}").Wait(); } catch { }
            MenuClient.WaitMsg<DataGameResults>(mark, 10);
        }
        gm = guest.Mark();
        guest.Send(new RequestLobbyLeave { LobbyID = lobbyId });
        guest.Wait<ResponseLobbyRequest>(gm, 5);
    }
}
