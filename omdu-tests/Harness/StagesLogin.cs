using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using NetworkProtocols;

public static partial class Program
{
    // ---- byte-level compatibility of the client's crypto/compression with what the server does -------------

    static void WireSelfTests()
    {
        var rnd = new Random(1234);
        foreach (int len in new[] { 0, 1, 15, 16, 17, 4096, 200_000 })
        {
            var data = new byte[len];
            rnd.NextBytes(data);
            for (int i = 0; i < len; i += 7) data[i] = 0;   // compressible

            // Client compress (RDBSocket.CompressByteArray, SharpCompress raw deflate) -> server inflate (ClientSession.Inflate).
            byte[] clientDeflated = InvokePrivate<byte[]>(new RDBSocket(), "CompressByteArray", data);
            byte[] serverInflated;
            using (var input = new DeflateStream(new MemoryStream(clientDeflated), CompressionMode.Decompress))
            using (var output = new MemoryStream()) { input.CopyTo(output); serverInflated = output.ToArray(); }
            Checks.Expect(serverInflated.SequenceEqual(data), "wire", $"client-deflated {len} bytes did not inflate identically with .NET DeflateStream (server)");

            // .NET deflate (the server compresses big packets to remote players, CompressionLevel.Fastest) -> client
            // RDBSocket.DecompressByteArray.
            foreach (var level in new[] { CompressionLevel.Optimal, CompressionLevel.Fastest })
            {
                byte[] netDeflated;
                using (var ms = new MemoryStream())
                {
                    using (var ds = new DeflateStream(ms, level, leaveOpen: true)) ds.Write(data, 0, data.Length);
                    netDeflated = ms.ToArray();
                }
                byte[] clientInflated = InvokePrivate<byte[]>(new RDBSocket(), "DecompressByteArray", netDeflated);
                Checks.Expect(clientInflated.SequenceEqual(data), "wire", $".NET-deflated ({level}) {len} bytes did not inflate identically in the client's SharpCompress");
            }

            // AES: client AesManaged+CryptoStream vs server Aes.EncryptCbc/DecryptCbc (ClientSession.Encrypt/Decrypt).
            var key = RandomNumberGenerator.GetBytes(32);
            var iv = RandomNumberGenerator.GetBytes(16);
            var sock = new RDBSocket();
            typeof(RDBSocket).GetField("mSymmetricKey", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(sock, key);
            typeof(RDBSocket).GetField("mSymmetricIV", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(sock, iv);
            byte[] clientEnc = sock.EncryptPayload(data);
            using var aes = Aes.Create();
            aes.Key = key; aes.IV = iv;
            byte[] serverEnc = aes.EncryptCbc(data, iv, PaddingMode.PKCS7);
            Checks.Expect(clientEnc.SequenceEqual(serverEnc), "wire", $"AES ciphertext differs between client and server for {len} bytes");
            Checks.Expect(aes.DecryptCbc(clientEnc, iv, PaddingMode.PKCS7).SequenceEqual(data), "wire", "server cannot decrypt client AES");
            Checks.Expect(InvokePrivate<byte[]>(sock, "DecryptPayload", serverEnc).SequenceEqual(data), "wire", "client cannot decrypt server AES");
        }

        // RSA: client encrypts with RSACryptoServiceProvider PKCS#1 v1.5 using the patched key; server decrypts with RSA.Decrypt(Pkcs1).
        string b64 = InvokePrivateOut(new RDBSocket(), "GenerateSymmetricKeys", 32, out byte[] raw);
        using var rsa = RSA.Create();
        rsa.FromXmlString(File.ReadAllText(TestEnv.ServerKeyPath));
        Checks.Expect(rsa.Decrypt(Convert.FromBase64String(b64), RSAEncryptionPadding.Pkcs1).SequenceEqual(raw), "wire", "server private key cannot decrypt the client's RSA-wrapped AES key");
    }

    static T InvokePrivate<T>(object o, string name, params object[] args) =>
        (T)o.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public).Invoke(o, args);

    static string InvokePrivateOut(object o, string name, int size, out byte[] raw)
    {
        var args = new object[] { size, null };
        var r = (string)o.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(o, args);
        raw = (byte[])args[1];
        return r;
    }

    // ---- connect: RLoginPageMgr.InitializeDBConnMgr -> RDBDataConnectionMgr.Initialize -------------------------

    static void Connect()
    {
        var info = RGameMgr.GetInstance().GameConfig;
        int mark = MenuClient.EvMark();
        int pm = TestHooks.Mark();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DB.Initialize(info.ServerIPAddr, info.ServerPort);
        // The login page proceeds only when OnConnectionChanged(ConnectionComplete) fires, which the manager only
        // raises once GetIsReadyToSend() (handshake done AND RServiceConfigs.HaveAllConfigsArrived()).
        bool ok = MenuClient.WaitUntil(() => MenuClient.EventsSince("DB.OnConnectionChanged", mark).Any(e => (RDBSocket.Status)e.Args[0] == RDBSocket.Status.ConnectionComplete),
            15, "OnConnectionChanged(ConnectionComplete) => HaveAllConfigsArrived");
        RecordTiming("connect -> all configs (login page ready)", sw);
        if (!ok)
        {
            var cs = DB.ConfigService;
            string missing = string.Join(", ", typeof(RServiceConfigs).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(f => f.Name.EndsWith("Arrived") && f.FieldType == typeof(bool) && !(bool)f.GetValue(cs)).Select(f => f.Name));
            Checks.Fail("config", "config flags still false: " + missing);
            throw new StopException();
        }
        var hs = TestHooks.ReceivedSince<ResponseClientHandshake>(pm).FirstOrDefault();
        Checks.Expect(hs != null && hs.Outcome == eClientHandshakeOutcome.ClientHandshake_Success, "handshake", "ResponseClientHandshake not Success");
        Checks.Expect(MenuClient.FindEvent("DB.OnVersionMismatch", mark) != null, "handshake", "OnVersionMismatch callback not raised");
        var first = TestHooks.Since(pm).FirstOrDefault();
        Checks.Expect(first?.Msg is ResponseSecurityHandshake, "handshake", $"first server packet is {first?.Msg.GetType().Name}, expected ResponseSecurityHandshake");
        Checks.Expect(RDBSocket.GetInstance().mSessionID != 0, "handshake", "session token from first server packet is 0");
        // Every later server packet carries the same session token.
        foreach (var r in TestHooks.Since(pm))
            if (r.Msg.SessionToken != RDBSocket.GetInstance().mSessionID) { Checks.Fail("handshake", $"{r.Msg.GetType().Name} has session token {r.Msg.SessionToken} != {RDBSocket.GetInstance().mSessionID}"); break; }
        // Ping/pong keeps TimeLastRecv fresh (60 s client timeout). The handshake ping must be answered.
        Checks.Expect(TestHooks.ReceivedSince<ClientPingResponse>(pm).Any(), "handshake", "no ClientPingResponse to the handshake ping");

        // Config payload sanity beyond the arrival flags (things later pages dereference).
        var cfg = DB.ConfigService;
        Checks.Expect(cfg.LevelCurve != null && cfg.LevelCurve.LevelCurve.Count > 1, "config", "LevelCurve empty");
        Checks.Expect(DB.CampaignProtos?.FindCampaignProto(1) != null, "config", "campaign 1 (prologue) missing from ResponseCampaignDefinitions: RPrologueState forces the prologue forever");
        Checks.Expect(cfg.SabotageBaseSet != null, "config", "PushBaseSabotageItems not received (SabotageBaseSet null)");
        Checks.Expect(cfg.ChallengeData != null, "config", "no active challenge");
        Checks.Expect(cfg.DashboardConfigs != null, "config", "no dashboard configs");
        if (DB.BattlegroundBucketData != null)
            Checks.Expect(DB.BattlegroundBucketData.Buckets.Count > 1, "config", "no battleground buckets");
    }

    // Live order: each difficulty lists Survival by rising enemy level, Apprentice starting at The Baths (level 1).
    // The client shows maps in bucket.MapList order (UICampaignMapListFrame.LoadCampaignView*).
    static void CheckMapOrder()
    {
        var maps = DB.LobbyService?.MapList;
        var buckets = DB.BattlegroundBucketData?.Buckets;
        if (maps == null || buckets == null) { Checks.Expect(false, "maps", "map list or buckets missing"); return; }
        foreach (var b in buckets)
        {
            var surv = b.MapList.Select(id => maps.Find(m => m.ID == id))
                                .Where(m => m != null && m.GameType == eMapGameType.MapGameType_Survival).ToList();
            for (int i = 1; i < surv.Count; i++)
                Checks.Expect(surv[i].SuggestedLevel >= surv[i - 1].SuggestedLevel, "maps",
                    $"bucket {b.BucketID}: map {surv[i].ID} (level {surv[i].SuggestedLevel}) listed after level {surv[i - 1].SuggestedLevel}");
            if (b.BucketID == 1)
                Checks.Expect(surv.Count > 0 && surv[0].ID == 11026, "maps",
                    $"first Apprentice survival map is {(surv.Count > 0 ? surv[0].ID : 0)}, live game started at The Baths (11026)");
            // UICampaignMapListFrame.RebuildMapScrollView with no cached selection: first item, then any later unlocked
            // item with strictly fewer stars. A new account has no stars, so Apprentice pre-selects The Baths.
            if (b.BucketID == 1 && surv.Count > 0)
            {
                var acct = DB.GetMyPlayerAcct();
                RDBGameMap pick = null; int fewest = 6;
                foreach (var m in surv)
                {
                    int stars = acct.GetStarsEarnedForMap(m.ID);
                    if (pick == null || stars < fewest) { pick = m; fewest = stars; }
                }
                if (surv.All(m => acct.GetStarsEarnedForMap(m.ID) == 0))
                    Checks.Expect(pick.ID == 11026, "maps", $"Survival tab pre-selects map {pick.ID} ({pick.DisplayName}) for a new player, live: The Baths (11026)");
            }
        }

        // Endless tab: UICampaignMapListFrame.LoadCampaignViewByBuckets(Rift) walks the buckets in packet order and each
        // bucket's MapList; a Rift map in no bucket is never shown. Live list: The Baths (1-10), Throne Room (11-25),
        // Castle Gates, Crogon Keep (46-75), The Wall (76-100) [patch notes 1.8 / 2.5].
        var endless = buckets.SelectMany(b => b.MapList.Select(id => maps.Find(m => m.ID == id))
                                                        .Where(m => m != null && m.GameType == eMapGameType.MapGameType_Rift)).ToList();
        int riftTotal = maps.Count(m => m.GameType == eMapGameType.MapGameType_Rift);
        Checks.Expect(endless.Count == riftTotal, "maps", $"{riftTotal - endless.Count} Endless map(s) belong to no bucket and never show in the Endless tab");
        for (int i = 1; i < endless.Count; i++)
            Checks.Expect(endless[i].SuggestedLevel >= endless[i - 1].SuggestedLevel, "maps",
                $"Endless: {endless[i].DisplayName} (level {endless[i].SuggestedLevel}) listed after level {endless[i - 1].SuggestedLevel}");
        // The range text is the live record's key "MapSubBucketSuggestedLevelRange.PvE_Baths_Endless" = "Level Range (1-10)"
        // (client Dashboard_en.txt; this test client's Localization.Get returns keys unresolved).
        var locTable = LoadClientLoc(out _);
        string firstRange = endless.Count > 0 ? endless[0].SubBucketSuggestedLevel : "";
        if (locTable != null && locTable.TryGetValue(firstRange, out var firstText)) firstRange = firstText;
        Checks.Expect(endless.Count > 0 && endless[0].Name == "PvE_Baths.umap" && firstRange == "Level Range (1-10)", "maps",
            $"first Endless map is {(endless.Count > 0 ? endless[0].Name + " " + firstRange : "none")}, live: The Baths, Level Range (1-10)");

        // Sabotage: UICustomGameMapSelectPopup lists bucket.SabotageMapList per bucket (missing maps only warn), and
        // CalculateMapSelection pre-selects SabotageMapList[0] of the bucket whose AverageSabotageLevel is nearest.
        // The client inserts its own "Prologue" bucket 0 (NonProtoBucket, no maps, AverageSabotageLevel 0) first
        // [RServiceConfigs.PopulateNonProtoBuckets], so CalculateMapSelection would index an empty list (and throw)
        // if bucket 0 were the nearest; check every level that can open Sabotage (account level 5+).
        for (int lvl = 5; lvl <= 100; lvl++)
        {
            RDBBattlegroundBucket near = null; float best = 1e8f;
            foreach (var b in buckets)
            {
                float d = Math.Abs(b.AverageSabotageLevel - lvl);
                if (best > d) { best = d; near = b; }
            }
            if (near == null || near.SabotageMapList.Count == 0) { Checks.Fail("maps", $"Sabotage map pre-selection at level {lvl} picks bucket {near?.BucketID} with no Sabotage maps (client throws)"); break; }
        }
        var proto = buckets.Where(b => !b.NonProtoBucket).ToList();
        foreach (var b in proto)
        {
            Checks.Expect(b.SabotageMapList.Count > 0, "maps", $"bucket {b.BucketID} has no Sabotage maps");
            foreach (var id in b.SabotageMapList)
            {
                var m = maps.Find(x => x.ID == id);
                Checks.Expect(m != null && m.GameType == eMapGameType.MapGameType_Sabotage, "maps", $"bucket {b.BucketID} Sabotage map {id} missing or not a Sabotage map");
            }
            var names = b.SabotageMapList.Select(id => maps.Find(x => x.ID == id)?.Name).ToList();
            if (b.BucketID <= 2)
                Checks.Expect(!names.Contains("PvE_Mausoleum.umap"), "maps", $"Temple Graveyard in Sabotage bucket {b.BucketID}; live: Master and Rift Lord only (patch 2.4)");
            if (b.BucketID == 1)
                Checks.Expect(!names.Contains("PvE_ThroneRoom.umap"), "maps", "Throne Room in Apprentice Sabotage; its onslaught has no 1-10 HeadToHead waves");
        }
        for (int i = 1; i < proto.Count; i++)
            Checks.Expect(proto[i].AverageSabotageLevel > proto[i - 1].AverageSabotageLevel, "maps", "Sabotage AverageLevel not rising with difficulty");

        // Weekly challenge: the tab shows the map's DisplayName under its own "Weekly Challenge" title.
        var ch = DB.ConfigService.ChallengeData;
        var chMap = ch == null ? null : maps.Find(m => m.ID == ch.GameMapID);
        Checks.Expect(chMap != null && chMap.GameType == eMapGameType.MapGameType_Challenge && !chMap.DisplayName.StartsWith("Weekly Challenge"), "maps",
            $"active challenge map {ch?.GameMapID} '{chMap?.DisplayName}' missing, wrong type or prefixed");
    }

    // ---- login: RLoginPageMgr.Initialize -> RequestSteamLogin; nickname flow ---------------------------------

    static ulong LoginSuid;

    static void Login(bool firstTime)
    {
        int ev = MenuClient.EvMark();
        int pm = TestHooks.Mark();
        string ticket = "14000000" + Convert.ToHexString(RandomNumberGenerator.GetBytes(64)).ToLowerInvariant();
        DB.RequestSteamLogin(ticket, SteamId);
        var resp = MenuClient.WaitEvent("AccountService.OnSteamLoginResponse", ev, 10);
        if (resp == null) throw new StopException();
        var status = (eAuthLoginUserStatus)resp.Args[0];

        if (status == eAuthLoginUserStatus.AuthLoginUserStatus_NeedUsername)
        {
            Checks.Note("server asked for a nickname (NeedUsername)");
            NicknameFlow(ticket);
            ev = MenuClient.EvMark();
            pm = TestHooks.Mark();
            DB.RequestSteamLogin(ticket, SteamId);
            resp = MenuClient.WaitEvent("AccountService.OnSteamLoginResponse", ev, 10);
            if (resp == null) throw new StopException();
            status = (eAuthLoginUserStatus)resp.Args[0];
        }
        else if (firstTime)
        {
            // The server did not ask; still exercise the nickname popup's requests (UINickname/RLoginPageMgr) so they
            // are known to work if a future server version asks.
            Checks.Note($"new account logged straight in (status {status}); exercising nickname requests anyway");
        }
        if (!Checks.Expect(status == eAuthLoginUserStatus.AuthLoginUserStatus_Success, "login", $"SteamLoginResponse status {status}")) throw new StopException();

        var slr = TestHooks.ReceivedSince<SteamLoginResponse>(pm).LastOrDefault();
        LoginSuid = slr.AccountSUID;
        Checks.Expect(slr.AccountSUID != 0, "login", "SteamLoginResponse.AccountSUID is 0: GetIsLoggedIn() false, home page bounces to login");
        Checks.Expect(!string.IsNullOrEmpty(slr.Username), "login", "SteamLoginResponse.Username empty");
        Checks.Expect(slr.ResponseSecurityToken != 0, "login", "ResponseSecurityToken 0");
        Checks.Expect(DB.GetIsLoggedIn(), "login", "GetIsLoggedIn() false after login");
        // Ordering: the account pushes must come AFTER SteamLoginResponse (handlers dereference MyPlayerAccount,
        // which SteamLoginResponse creates; PushHeroStats/PushTutorialProgress do not create it).
        var seq = TestHooks.Since(pm).Select(r => r.Msg).ToList();
        int iLogin = seq.FindIndex(m => m is SteamLoginResponse);
        var needsAcct = new[] { typeof(PushTutorialProgress), typeof(PushPlayerInventoryUpdate), typeof(PushHeroStats), typeof(PushPlayerBoostStatus),
                                typeof(PushPlayerCampaignProgress), typeof(PushPlayerBucketProgress), typeof(PushPlayerChallengeProgress), typeof(PushPlayerMMR) };
        foreach (var t in needsAcct)
        {
            int i = seq.FindIndex(m => m.GetType() == t);
            if (i >= 0 && i < iLogin) Checks.Fail("order", $"{t.Name} arrived before SteamLoginResponse (MyPlayerAccount is null then: NRE)");
        }
        // RSceneMgr/RLoginPageMgr: on success -> RequestLoginPackets, then navigate to the home page.
        if (firstTime)
            Checks.Expect(slr.Username == Nick || MenuClient.FindEvent("AccountService.OnResponseValidateAccountForSteam", 0) == null, "login",
                $"username after nickname flow is '{slr.Username}', expected '{Nick}'");
    }

    static void NicknameFlow(string ticket)
    {
        int ev = MenuClient.EvMark();
        // RLoginPageMgr.ValidateName: client regex first (DashboardConfigs.ValidationRegexes), then the server.
        DB.AccountService.RequestValidateNickname("x");
        var bad = MenuClient.WaitEvent("AccountService.OnResponseValidateNickname", ev);
        if (bad != null) Checks.Expect((eRegistrationStatus)bad.Args[0] != eRegistrationStatus.eRegistrationStatus_Success, "nickname", "1-char nickname accepted");
        ev = MenuClient.EvMark();
        DB.AccountService.RequestValidateNickname(Nick);
        var good = MenuClient.WaitEvent("AccountService.OnResponseValidateNickname", ev);
        if (good != null) Checks.Expect((eRegistrationStatus)good.Args[0] == eRegistrationStatus.eRegistrationStatus_Success, "nickname", $"nickname {Nick} rejected: {good.Args[0]}");
        ev = MenuClient.EvMark();
        // RLoginPageMgr.OnCreateNicknameClicked: Email/Password are empty strings on the Steam path.
        DB.RequestValidateAccountForSteam(string.Empty, string.Empty, ticket, SteamId, Nick);
        var r = MenuClient.WaitEvent("AccountService.OnResponseValidateAccountForSteam", ev);
        if (r != null) Checks.Expect((eAuthLoginUserStatus)r.Args[0] == eAuthLoginUserStatus.AuthLoginUserStatus_Success, "nickname", $"ResponseValidateAccountForSteam {r.Args[0]}");
    }

    // ---- RSceneMgr.RequestLoginPackets + RHomePageMgr.Start/Update readiness ----------------------------------

    static int HomeMark;
    static bool FirstPostLoginDone;

    static void HomePage()
    {
        int ev = MenuClient.EvMark();
        int pm = TestHooks.Mark();
        HomeMark = pm;
        var acct = Acct;
        // RSceneMgr.RequestLoginPackets
        DB.AccountService.RequestPlayerMessages();
        DB.AccountService.RequestPlayerAccount();
        DB.AccountService.RequestPlayerDecks();
        DB.AccountService.RequestPlayerStats();
        DB.AccountService.RequestStarAwardsEarned();
        DB.StoreService.SendStoreDataRequest();
        DB.SocialService.GetFriends();
        DB.SocialService.GetFriendRequests();
        if (acct.GuildID == 0) DB.GuildService.RequestGetIncomingGuildInvites();
        DB.AccountService.RequestChangeChatFilterOptions(!RGameMgr.GetInstance().PlayerConfig.ProfanityFilterEnabled);
        // AllowDiscord is true in GameModeConfig.xml, but RServiceDiscord only sends once its SDK started; the real
        // client may send RequestDiscordAuthentication. Send it to make sure the server tolerates it.
        DB.SendPacket(new RequestDiscordAuthentication { Type = eDiscordAuthenticationType.Automatic });

        // RHomePageMgr.Start
        if (DB.LobbyService.MapList.Count == 0) DB.LobbyService.RequestMapList();
        DB.ContentService.SendSceneContentRequest(eSceneID.HomePage);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool acctReady() => MenuClient.EventsSince("AccountService.OnPushPlayerAccount", 0).Any(e => (bool)e.Args[0]) && Acct != null && Acct.SUID != 0;
        bool invReady() => Acct != null && Acct.HasReceivedInventory;
        bool bucketReady() => Acct != null && Acct.HighestBucketGUID.HasValue;
        bool campaignReady() => Acct != null && Acct.HasReceivedCampaignProgress;
        bool mapsReady() => DB.LobbyService.MapList.Count > 0;
        bool contentReady() => MenuClient.EventsSince("ContentService.OnSceneContentReceived", ev).Any(e => (eSceneID)e.Args[0] == eSceneID.HomePage);
        MenuClient.WaitUntil(acctReady, 10, "AcctDataReady (PushPlayerAccount success)");
        MenuClient.WaitUntil(invReady, 10, "PlayerInventoryReady (non-empty PushPlayerInventoryUpdate)");
        MenuClient.WaitUntil(bucketReady, 10, "BucketProgressReady (PushPlayerBucketProgress)");
        MenuClient.WaitUntil(campaignReady, 10, "PlayerCampaignProgressReady (PushPlayerCampaignProgress)");
        MenuClient.WaitUntil(mapsReady, 10, "MapDataReady (GameMapList)");
        if (mapsReady()) CheckMapOrder();
        MenuClient.WaitUntil(contentReady, 10, "DynamicContentReady (ResponseSceneContent for HomePage)");
        MenuClient.WaitUntil(() => MenuClient.FindEvent("AccountService.OnPlayerDecksUpdated", ev) != null, 10, "ResponsePlayerDecks");
        MenuClient.WaitUntil(() => MenuClient.FindEvent("StoreService.OnStoreDataReceived", ev) != null, 10, "ResponseStoreData");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponsePlayerStats>(pm).Any(), 10, "ResponsePlayerStats");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponsePlayerMessages>(pm).Any() || TestHooks.ReceivedSince<PushPlayerMessages>(pm).Any(), 10, "player messages");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponseGetFriends>(pm).Any(), 10, "ResponseGetFriends");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponseGetFriendRequests>(pm).Any(), 10, "ResponseGetFriendRequests");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponseChatFilterOptionChange>(pm).Any(), 10, "ResponseChatFilterOptionChange");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponseStarAwardsEarnedList>(pm).Any(), 10, "ResponseStarAwardsEarnedList", fail: false);
        RecordTiming("login packets -> home page data complete", sw);
        MenuClient.PumpFor(0.3);

        var ctx = Acct;
        if (ctx == null) throw new StopException();
        Checks.Expect(ctx.Level >= 1, "account", $"player level {ctx.Level}");
        Checks.Expect(ctx.DeckList != null && ctx.DeckList.Count > 0, "decks", "no decks after ResponsePlayerDecks (deck editor / hero select need one)");
        Checks.Expect(ctx.HeroStats != null && ctx.HeroStats.Count > 0, "account", "no PushHeroStats entries");
        // RCardMgr.BuildCardList runs once inventory+bucket+campaign are in.
        try { ctx.GetAllCurrentlyUpgradableObjects(); } catch (Exception ex) { Checks.Fail("cardmgr", "GetAllCurrentlyUpgradableObjects threw: " + ex.Message); }
        CardMgrBuild();
        // RHomePageMgr.NavigateToPrologue / RPrologueState.ShouldNavigateToPrologue (release build branch).
        GoesToPrologue = ShouldNavigateToPrologue();
        Checks.Note(GoesToPrologue ? "home page would send this account to the PROLOGUE page" : "home page shows normally (prologue considered done)");
        var tp = ctx.GetTutorialProgress(eSceneID.Campaign, 1);
        Checks.Note($"tutorial Campaign/1 complete={tp?.IsComplete} next={tp?.NextSection}");
        // RHomePageMgr.StartInternal shows the daily panel right after sending RequestPostLoginPackets, before the reply.
        CheckDailyLoginPanel("RHomePageMgr.StartInternal (before the post-login reply)");
        CheckBucketBanners();
    }

    // RDailyLoginPanel.Show/Init/ShowMilestone with the data the client holds now. Show() returns false while the
    // reward list (ConfigService.LoginRewards.LoginRewards) is null; otherwise Init needs MyPlayerAccount.LoginReward
    // (CurrentMilestoneIndex stays -1 without it and ShowMilestone calls GetChild(-1) every frame: the player's
    // output_log had 632-4055 "Transform child out of bounds") and at least 8 timeline days from today on.
    static void CheckDailyLoginPanel(string when)
    {
        var lr = DB.ConfigService.LoginRewards;
        if (lr?.LoginRewards == null) return;
        var cur = Acct?.LoginReward;
        if (!Checks.Expect(cur != null, "daily-login", $"{when}: the daily panel would open (reward list present) without PushDailyLoginReward: ShowMilestone throws every frame"))
            return;
        Checks.Expect(cur.Day >= 1, "daily-login", $"{when}: PushDailyLoginReward.TotalDays {cur.Day} (the panel's current day) < 1");
        int idx = (int)cur.Day - 1;
        int slots = Math.Min(21 - idx % 7, (int)lr.PeriodLength - idx);
        Checks.Expect(slots >= 8, "daily-login", $"{when}: day {cur.Day} of a {lr.PeriodLength}-day list leaves {slots} timeline slots; RDailyLoginPanel.Init reads 8 (GetChild out of bounds)");
        Checks.Expect(lr.LoginRewards.Any(r => r.Day == cur.Day && r.Awards.Count > 0), "daily-login", $"{when}: no reward listed for today (day {cur.Day})");
    }

    // UIBattlegroundBucketDisplay / UICampaignBattlegroundTab: Resources "BattleSelectPage/panel_{sprite}" and
    // "header_{sprite}". Texture names present in the menu's resources.assets:
    static readonly string[] BucketPanels = { "bucket_1", "bucket_2", "bucket_3", "bucket_4", "bucket_5", "prologue" };
    static readonly string[] BucketHeaders = { "bucket_1", "bucket_2", "bucket_3", "bucket_4" };

    static void CheckBucketBanners()
    {
        foreach (var b in DB.ConfigService.BucketDefinitions?.Buckets ?? new List<RDBBattlegroundBucket>())
        {
            Checks.Expect(BucketPanels.Contains(b.DisplaySpriteName), "config", $"bucket {b.BucketID}: no texture panel_{b.DisplaySpriteName} (\"Failed to load banner for bucket\")");
            if (b.BucketID != 0)
                Checks.Expect(BucketHeaders.Contains(b.DisplaySpriteName), "config", $"bucket {b.BucketID}: no texture header_{b.DisplaySpriteName} (\"Failed to load banner for bucket\")");
        }
    }

    public static bool GoesToPrologue;

    static bool ShouldNavigateToPrologue()
    {
        var campaign = DB.CampaignProtos.FindCampaignProto(1);
        if (campaign == null) return true;
        int num = 0;
        foreach (var m in campaign.SequentialMissions)
        {
            var p = Acct.MissionProgress.Find(x => x.MissionID == m.MissionID);
            if (p == null || p.MissionStatus == eMissionStatus.Started) return true;
            if (p.MissionStatus == eMissionStatus.Completed && ++num > 5) return false;
        }
        return false;
    }

    // The data half of RCardMgr.BuildCardList (UI prefab lookups removed).
    static void CardMgrBuild()
    {
        var acct = Acct;
        foreach (var card in DB.CardDatabase.Cards)
        {
            if (card.CardInternal) continue;
            var obj = DB.DataMap.FindCardObject(card.ItemGUID);
            if (obj == null) continue;   // client logs an error for its own data; not a server issue
            var bucket = obj.GetLowestBucketUnlock().GetBucketGUID();
            var inv = acct.FindItemInInventory(card.ItemGUID);
            if (inv == null || !inv.DoesOwn)
            {
                if (bucket != 0 && acct.BucketProgress.Find(x => x.BucketID == bucket) == null)
                    Checks.Note($"no PlayerBucketProgress entry for bucket {bucket} (card {card.GUID}); card shown locked");
            }
        }
    }

    static void PostLogin()
    {
        int ev = MenuClient.EvMark();
        int pm = TestHooks.Mark();
        // RHomePageMgr.StartInternal
        DB.AccountService.RequestPostLoginPackets();
        MenuClient.WaitUntil(() => MenuClient.FindEvent("QuestService.OnPushActiveQuests", ev) != null, 10, "PushActiveQuests after RequestPostLoginPackets");
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<PushPlayerAchievements>(pm).Any(), 10, "PushPlayerAchievements", fail: false);
        MenuClient.PumpFor(0.5);
        var quests = DB.QuestService;
        // Quests reference QuestDefinitions.xml protos (RDBQuest from network). Checks on the active list:
        var got = TestHooks.ReceivedSince<PushActiveQuests>(pm).LastOrDefault();
        if (got != null) Checks.Expect(got.Quests.Count > 0, "quests", "PushActiveQuests has no quests");
        if (!TestHooks.ReceivedSince<PushPlayerAchievements>(pm).Any()) Checks.Note("no PushPlayerAchievements after post-login");

        // Daily login: a new account's first login is a reward day (list + push, list first); logging in again the
        // same day gives neither, so the home page shows no panel (and none half-initialised).
        var push = TestHooks.ReceivedSince<PushDailyLoginReward>(pm).ToList();
        var list = TestHooks.ReceivedSince<ResponseDailyLoginRewards>(pm).ToList();
        if (!FirstPostLoginDone)
        {
            Checks.Expect(push.Count == 1 && list.Count == 1, "daily-login", $"first login of the day: {list.Count} ResponseDailyLoginRewards / {push.Count} PushDailyLoginReward, expected 1 / 1");
            var seq = TestHooks.Since(pm).Select(r => r.Msg).ToList();
            if (push.Count == 1 && list.Count == 1)
                Checks.Expect(seq.IndexOf(list[0]) < seq.IndexOf(push[0]), "daily-login", "PushDailyLoginReward before ResponseDailyLoginRewards: RHomePageMgr opens the panel on the push");
        }
        else
            Checks.Expect(push.Count == 0, "daily-login", $"second login the same day got {push.Count} PushDailyLoginReward");
        CheckDailyLoginPanel("after the post-login packets");
        FirstPostLoginDone = true;

        // Each inbox message reaches the client once per login (ResponsePlayerMessages or a later push); a repeat makes
        // HandleNewPlayerMessages log "already contained in player messages" and re-raise OnReceivedPlayerMessages.
        var seen = new HashSet<ulong>();
        foreach (var r in TestHooks.Since(HomeMark))
        {
            var msgs = r.Msg is ResponsePlayerMessages rm ? rm.Messages : r.Msg is PushPlayerMessages pmm ? pmm.Messages : null;
            if (msgs == null) continue;
            foreach (var m in msgs)
                Checks.Expect(seen.Add(m.PlayerMessageID), "inbox", $"player message {m.PlayerMessageID} sent twice during login ({r.Msg.GetType().Name})");
        }
    }

    static void ClientCompression()
    {
        // The client compresses whenever the LAST packet it received was compressed (RecvCallback sets
        // CompressionEnabled from the packet header). Force it on for one request to prove the server inflates it.
        int pm = TestHooks.Mark();
        var sock = RDBSocket.GetInstance();
        sock.CompressionEnabled = true;
        DB.AccountService.RequestPlayerStats();
        MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponsePlayerStats>(pm).Any(), 10, "reply to a compressed request");
        sock.CompressionEnabled = false;
        if (TestHooks.All.Any(r => r.Compressed)) Checks.Note("server sends compressed packets");
    }

    static void Logout()
    {
        // RNavPanel2.Logoff: KillSocketThread + Disconnect(suppress). The real menu cannot reconnect after this
        // (IsInitialized stays true and the socket thread is gone), so "log back in" means restarting the menu.
        DB.KillSocketThread();
        DB.Disconnect(suppressDisconnectMsg: true);
        System.Threading.Thread.Sleep(1500);   // let the server notice and save
        // Fresh process state.
        RDBDataConnectionMgr.Instance = null;
        RDBSocket.Instance = null;
        RGameMgr.Instance = null;
        MenuClient.Boot();
        if (!MenuClient.QueryRouterAndStatus()) throw new StopException();
    }
}
