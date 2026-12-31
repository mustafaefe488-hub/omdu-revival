using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using NetworkProtocols;

public static partial class Program
{
    static void RunScenarios()
    {
        Step("new-player tutorial (RHomePageMgr.NavigateToPrologue)", NewPlayerTutorial);
        Step("profile: nameplate / hero skin / stats", Profile);
        Step("deck editor: add / detail / post / rename / delete", DeckEditor);
        Step("deck limit (ProtoDeck MaxPlayerDecks)", DeckLimit);
        Step("workshop: trap upgrade + part slotting", Workshop);
        Step("store: virtual currency purchase", Store);
        Step("cdn + scene content + web links", CdnAndContent);
        Step("inbox: claim messages (chests)", Inbox);
        Step("quests: replace quest, new-item flags", Quests);
        Step("text: names / descriptions the player reads (client localization)", TextShown);
        Step("map select screens: tile art, level range, description, notable enemies, special conditions", MapDisplay);
        Step("map wave counts: weekly tab, post-game, Chaos Trials (details panel label is hidden in the final client)", MapWaveCounts);
        Step("leaderboards + profile page", Leaderboards);
        Step("party: invite / accept / status / leave (2nd client)", Party);
        Step("co-op: friend request -> party -> survival lobby -> launch (host listens, guest connects over the network)", Coop);
        Step("solo survival: lobby -> hero select -> launch -> result -> post-game", () => SoloGame(eGameType.PVEDirectSurvival));
        Step("post-game: won Survival (hook POST) -> reward + stats pages", PostGameWon);
        Step("post-game: lost Survival (hook POST) -> reward + stats pages", PostGameLost);
        Step("post-game: host game gone mid-match (heartbeat stops) -> cancelled", PostGameAbandoned);
        Step("loadout: upgraded account (level 30, tier-4 trap + parts, traits, hero-select deck edit) -> RCharacterData", UpgradedLoadout);
        Step("weekly challenge lobby -> launch -> cancel result", ChallengeGame);
        Step("sabotage: create game -> teams + bots -> two linked worlds -> both results -> post-game", SabotageGame);
        Step("matchmaking: search -> found -> ready -> lobby -> leave", Matchmaking);
        Step("prologue mission (StartCampaignMission)", PrologueMission);
        Step("keystones", Keystones);
        Step("community event: goals, boost, rewards", CommunityEvent);
        Step("mod mode: bonuses, progress page, account copy (original run: none of it)", ProgressModStage);
        Step("feats: profile Feats tab, Sabotage unlock, achievement reward claim", Feats);
        Step("snapshot for persistence", Snapshot);
    }

    // ------------------------------------------------------------------------------------------------------------

    static void NewPlayerTutorial()
    {
        var tp = Acct.GetTutorialProgress(eSceneID.Campaign, 1);
        var gm = RGameMgr.GetInstance();
        if (GoesToPrologue) { Checks.Note("account goes to the prologue page; tutorial branch not taken"); return; }
        if (tp.IsComplete || !gm.GameMode.EnforceNPE) { Checks.Note("tutorial already complete: home page StartInternal path"); return; }
        if (tp.NextSection != 0) { Checks.Note($"tutorial NextSection={tp.NextSection}: client calls OnTutorialGameExit directly"); }
        else
        {
            int pm = TestHooks.Mark();
            DB.AccountService.RequestAddTutorialProgress(eSceneID.Campaign, 2, 1);
            DB.AccountService.RequestAddTutorialProgress(eSceneID.ProloguePage, 1, 0, isLast: true);
            DB.AccountService.RequestAddTutorialProgress(eSceneID.ProloguePage, 1, 1, isLast: true);
            DB.AccountService.RequestAddTutorialProgress(eSceneID.ProloguePage, 1, 2, isLast: true);
            DB.AccountService.RequestPostLoginPackets();
            DB.TutorialService.SendTutorialProgressAnalytics(eTutorialProgressAnalytics.SurvivalTutorial_ClickSurvivalTutorialButton.ToString(), 0);
            // LaunchTutorial: the tutorial map must be in the map list or the player is stuck on an empty home page.
            var map = DB.LobbyService.MapList.FirstOrDefault(m => m.ID == 444048);
            if (!Checks.Expect(map != null, "tutorial", "survival tutorial map 444048 not in GameMapList: RHomePageMgr.LaunchTutorial logs an error and the new player is stuck")) return;
            Checks.Expect(!string.IsNullOrEmpty(map.Name), "tutorial", "tutorial map has no Name (used as the UE3 URL)");
            DB.TutorialService.SendOfflineTutorialStarted(444048);
            MenuClient.WaitUntil(() => TestHooks.ReceivedSince<ResponseAddTutorialProgress>(pm).Count >= 4, 10, "4x ResponseAddTutorialProgress");
            Checks.Note($"client would now run: SpitfireGame.exe {map.Name}?Team=1 -seekfreeloadingpcconsole -writepid -Language=INT (offline)");
        }
        // Game exits -> RHomePageMgr.OnTutorialGameExit -> SendOfflineTutorialCompleted -> Campaign page.
        int ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        DB.TutorialService.SendOfflineTutorialCompleted(444048);
        var r = MenuClient.WaitMsg<ResponseOfflineTutorialStatus>(mark, 10);
        if (r != null) Checks.Expect(r.ResponseCode == eAccountDataEventCodes.Success_OfflineTutorialProcessed || r.ResponseCode == eAccountDataEventCodes.Failure_ProcessOfflineTutorial_AlreadyCompleted,
            "tutorial", $"ResponseOfflineTutorialStatus {r.ResponseCode}");
        MenuClient.PumpFor(0.5);
        // Next login must not relaunch the tutorial: Campaign tutorial tab 1 has to be complete now.
        DB.AccountService.RequestPlayerAccount();
        MenuClient.PumpFor(0.5);
        var after = Acct.GetTutorialProgress(eSceneID.Campaign, 1);
        Checks.Expect(after.IsComplete || after.NextSection != 0, "tutorial",
            "after the survival tutorial, tutorial progress Campaign/1 is still not started/complete: the home page relaunches the tutorial on every login");
    }

    static void Profile()
    {
        var a = Acct;
        int mark = TestHooks.Mark();
        // Pick owned vanity items (if any) like UINameplateEditor does.
        ulong Owned(eVanityType t)
        {
            foreach (var v in DB.DataMap.VanityItems ?? new List<RDBVanityItem>())
                if (v.VanityType == t) { var inv = a.FindItemInInventory(v.GUID); if (inv != null && inv.DoesOwn) return v.GUID; }
            return 0;
        }
        ulong avatar = Owned(eVanityType.Avatar), badge = Owned(eVanityType.Badge), bg = Owned(eVanityType.Backplate), title = Owned(eVanityType.Title);
        DB.AccountService.RequestSetVanity(avatar, badge, bg, title);
        var r = MenuClient.WaitMsg<ResponseUpdateNameplate>(mark);
        if (r != null) Checks.Expect(r.Status == eNameplateOperationStatus.Success, "profile", $"ResponseUpdateNameplate {r.Status} for owned items {avatar}/{badge}/{bg}/{title}");
        MenuClient.PumpFor(0.3);
        if (avatar != 0) Checks.Expect(Acct.AvatarID == avatar, "profile", "PushPlayerAccount did not reflect the new avatar");

        // Hero skin: first owned hero with an owned skin.
        mark = TestHooks.Mark();
        foreach (var hero in DB.DataMap.PlayerCharacters)
        {
            var heroInv = a.FindItemInInventory(hero.GUID);
            if (heroInv == null || !heroInv.DoesOwn) continue;
            var heroCard = DB.CardDatabase.FindCardByItemGUID(hero.GUID);
            var skin = DB.DataMap.Skins.FirstOrDefault(s => s.LinkedGUID == hero.GUID && a.FindItemInInventory(s.GUID)?.DoesOwn == true);
            if (heroCard == null) continue;
            ulong skinCard = skin != null ? DB.CardDatabase.FindCardByItemGUID(skin.GUID)?.GUID ?? 0 : 0;
            int ev = MenuClient.EvMark();
            var req = new RequestSetHeroSelectedSkin { HeroCardGUID = heroCard.GUID, SelectedSkinCardGUID = skinCard };
            DB.SendPacket(req);
            var rs = MenuClient.WaitEvent("AccountService.OnResponseSetHeroSelectedSkin", ev);
            if (rs != null) Checks.Expect((bool)rs.Args[0], "profile", $"ResponseSetHeroSelectedSkin false for hero card {heroCard.GUID} skin card {skinCard}");
            break;
        }
        int e2 = MenuClient.EvMark();
        DB.AccountService.RequestPlayerStats();
        MenuClient.WaitEvent("AccountService.OnRequestPlayerStatsUpdate", e2);
    }

    // ---- deck editor (RDeckEditorPageMgr / UIDeck* -> RServiceAccount deck requests) ---------------------------

    static string RenamedDeck;
    static ulong EditedDeckGuid;
    static List<DeckDetail> EditedDeckItems;

    static void DeckEditor()
    {
        var a = Acct;
        var proto = DB.DataMap.ProtoDecks.FirstOrDefault();
        if (!Checks.Expect(proto != null, "decks", "client DataMap has no ProtoDecks")) return;
        int before = a.DeckList.Count;

        int ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerAddDeck("Test Deck", "deckicon_01", proto.GUID);
        var add = MenuClient.WaitEvent("AccountService.OnRequestPlayerAddDeck", ev);
        if (add == null || !Checks.Expect((bool)add.Args[0], "decks", $"add deck failed: {add?.Args[2]}")) return;
        ulong deckGuid = (ulong)add.Args[1];
        Checks.Expect(deckGuid != 0, "decks", "ResponsePlayerAddDeck.Value (new deck GUID) is 0");
        // The deck editor re-requests the list after adding.
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDecks();
        MenuClient.WaitEvent("AccountService.OnPlayerDecksUpdated", ev);
        Checks.Expect(Acct.DeckList.Any(d => d.GUID == deckGuid), "decks", "new deck missing from ResponsePlayerDecks");

        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDeckDetail(deckGuid);
        var det = MenuClient.WaitEvent("AccountService.OnPlayerDeckDetailUpdated", ev);
        if (det == null || !Checks.Expect((bool)det.Args[0], "decks", "ResponsePlayerDeckDetail failed")) return;
        Checks.Expect(Acct.DeckGUID == deckGuid, "decks", "deck detail for wrong deck");

        // Like RDeckEditCntr: start from the template deck's contents, drop the last trap (slots 4-10) and move
        // the first trap one slot right if free; slot layout per ProtoDeck 100883.
        var items = Acct.DeckItems.Select(d => new DeckDetail { InventoryProtoGUID = d.InventoryProtoGUID, Slot = d.Slot }).OrderBy(d => d.Slot).ToList();
        var traps = items.Where(d => d.Slot >= 4 && d.Slot <= 10).ToList();
        if (traps.Count > 1) items.Remove(traps.Last());
        Checks.Expect(items.Count > 0, "decks", "new deck from template has no items");
        // An invalid deck (trap in a gear slot) must come back as an error the editor shows, not silence.
        {
            var bad = items.Select(d => new DeckDetail { InventoryProtoGUID = d.InventoryProtoGUID, Slot = d.Slot }).ToList();
            var t = bad.FirstOrDefault(d => d.Slot >= 4 && d.Slot <= 10);
            if (t != null)
            {
                bad.RemoveAll(d => d.Slot == 0); t.Slot = 0;
                int e0 = MenuClient.EvMark();
                DB.AccountService.RequestPlayerDeckDetailPost(deckGuid, "Test Deck", bad);
                var badPost = MenuClient.WaitEvent("AccountService.OnRequestPlayerDeckDetailPosted", e0);
                if (badPost != null) Checks.Expect(!(bool)badPost.Args[0], "decks", "trap in gear slot 0 accepted");
            }
        }
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDeckDetailPost(deckGuid, "Test Deck", items);
        var post = MenuClient.WaitEvent("AccountService.OnRequestPlayerDeckDetailPosted", ev);
        if (post != null) Checks.Expect((bool)post.Args[0], "decks", $"post deck failed: {post.Args[2]}");
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDeckDetail(deckGuid);
        MenuClient.WaitEvent("AccountService.OnPlayerDeckDetailUpdated", ev);
        var got = Acct.DeckItems.OrderBy(d => d.Slot).Select(d => (d.InventoryProtoGUID, d.Slot)).ToList();
        Checks.Expect(got.SequenceEqual(items.Select(d => (d.InventoryProtoGUID, d.Slot))), "decks",
            $"deck detail after post differs: sent [{string.Join(",", items.Select(i => i.InventoryProtoGUID + "@" + i.Slot))}] got [{string.Join(",", got.Select(i => i.InventoryProtoGUID + "@" + i.Slot))}]");

        RenamedDeck = "Renamed " + (SteamId % 1000);
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerChangeDeckMeta(deckGuid, RenamedDeck, "deckicon_02");
        var meta = MenuClient.WaitEvent("AccountService.OnRequestPlayerChangeDeckMeta", ev);
        if (meta != null) Checks.Expect((bool)meta.Args[0], "decks", $"rename failed: {meta.Args[2]}");
        EditedDeckGuid = deckGuid;
        EditedDeckItems = items;

        // Add + delete a second deck.
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerAddDeck("Delete Me", "deckicon_01", proto.GUID);
        var add2 = MenuClient.WaitEvent("AccountService.OnRequestPlayerAddDeck", ev);
        if (add2 != null && (bool)add2.Args[0])
        {
            ev = MenuClient.EvMark();
            DB.AccountService.RequestPlayerDeleteDeck((ulong)add2.Args[1]);
            var del = MenuClient.WaitEvent("AccountService.OnRequestPlayerDeleteDeck", ev);
            if (del != null) Checks.Expect((bool)del.Args[0], "decks", $"delete deck failed: {del.Args[2]}");
        }
        ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDecks();
        MenuClient.WaitEvent("AccountService.OnPlayerDecksUpdated", ev);
        Checks.Expect(Acct.DeckList.Count == before + 1, "decks", $"deck count {Acct.DeckList.Count}, expected {before + 1}");
        Checks.Expect(Acct.DeckList.Any(d => d.GUID == deckGuid && d.Name == RenamedDeck), "decks", "renamed deck name not in deck list");
    }

    // ---- workshop (RWorkshopPageMgr / UIWorkshop*) ---------------------------------------------------------------

    static void Workshop()
    {
        var a = Acct;
        List<ulong> upgradable = a.GetAllCurrentlyUpgradableObjects();
        Checks.Note($"{upgradable.Count} currently upgradable objects; skulls {a.SoftCurrency}, gold {a.HardCurrency}, gibs {a.GibsCurrency}");
        // Pick an owned upgradable trap even if not affordable: the server must answer either way.
        var trap = a.Inventory.OfType<UpgradableInventoryListEntry>().FirstOrDefault(t => t.DoesOwn && upgradable.Contains(t.InventoryItemGUID))
                   ?? a.Inventory.OfType<UpgradableInventoryListEntry>().FirstOrDefault(t => t.DoesOwn);
        if (!Checks.Expect(trap != null, "workshop", "no owned upgradable trap in inventory")) return;
        uint strengthBefore = trap.Strength;
        int ev = MenuClient.EvMark();
        DB.AccountService.UpgradeItem(trap.InventoryItemGUID, isCampaign: false);
        var up = MenuClient.WaitEvent("AccountService.OnResponseUpgradeItem", ev);
        if (up != null)
        {
            var st = (eCraftingOperationStatus)up.Args[0];
            Checks.Note($"upgrade trap {trap.InventoryItemGUID} (strength {strengthBefore}): {st}");
            if (upgradable.Contains(trap.InventoryItemGUID))
            {
                Checks.Expect(st == eCraftingOperationStatus.Success, "workshop", $"upgrade of an upgradable trap returned {st}");
                MenuClient.PumpFor(0.3);
                var t2 = Acct.FindItemInInventory(trap.InventoryItemGUID) as UpgradableInventoryListEntry;
                Checks.Expect(t2 != null && t2.Strength > strengthBefore, "workshop", $"trap strength {t2?.Strength} not raised after successful upgrade (PushPlayerInventoryUpdate)");
            }
        }

        // Parts: an owned part + a trap with a free slot (RDBPart.ProtoGUID / UIWorkshopParts).
        var part = DB.DataMap.Parts.FirstOrDefault(p => a.FindItemInInventory(p.GUID)?.DoesOwn == true && a.FindItemInInventory(p.GUID).Count > 0);
        var slotted = a.Inventory.OfType<UpgradableInventoryListEntry>().FirstOrDefault(t => t.DoesOwn && t.Slots != null && t.Slots.Count > 0);
        if (part == null || slotted == null) { Checks.Note($"no owned part ({part?.GUID}) or slotted trap ({slotted?.InventoryItemGUID}); part slotting not exercised"); return; }
        uint slotNo = (uint)Math.Max(0, slotted.Slots.IndexOf(0));
        ev = MenuClient.EvMark();
        DB.AccountService.RequestInsertPartIntoSlot(slotted.InventoryItemGUID, part.GUID, slotNo);
        var ins = MenuClient.WaitEvent("AccountService.OnResponseInsertPartIntoSlot", ev);
        if (ins != null && Checks.Expect((bool)ins.Args[0], "workshop", $"insert part {part.GUID} into trap {slotted.InventoryItemGUID} slot {slotNo} failed"))
        {
            MenuClient.PumpFor(0.3);
            var t3 = (UpgradableInventoryListEntry)Acct.FindItemInInventory(slotted.InventoryItemGUID);
            Checks.Expect(t3.Slots.Contains(part.GUID), "workshop", "inventory push after insert does not show the part in the trap's Slots");
            ev = MenuClient.EvMark();
            DB.AccountService.RequestRemovePartFromSlot(slotted.InventoryItemGUID, part.GUID, slotNo);
            var rem = MenuClient.WaitEvent("AccountService.OnResponseRemovePartFromSlot", ev);
            if (rem != null) Checks.Expect((bool)rem.Args[0], "workshop", "remove part failed");
        }
    }

    // ---- store (RStorePageMgr / UIPurchasePanel2) ------------------------------------------------------------

    static void Store()
    {
        var store = DB.StoreService;
        int ev = MenuClient.EvMark();
        DB.ContentService.SendSceneContentRequest(eSceneID.StorePage);
        DB.StoreService.SendStoreDataRequest();
        MenuClient.WaitEvent("StoreService.OnStoreDataReceived", ev);
        MenuClient.WaitUntil(() => MenuClient.EventsSince("ContentService.OnSceneContentReceived", ev).Any(e => (eSceneID)e.Args[0] == eSceneID.StorePage), 10, "store page scene content");
        var offers = store.CurrentStore.Offers;
        Checks.Expect(offers.Count > 0, "store", "store has no offers");
        foreach (var o in offers)
        {
            if (o.Prices == null || o.Prices.Count == 0) Checks.Fail("store", $"offer {o.OfferID} has no prices");
            foreach (var si in o.SaleItems)
                if (si is RDBObjectSaleItem isi && DB.DataMap.FindRDBVanityItem(isi.ItemGUID) == null)   // vanity items are not card objects
                    Checks.CardObject(isi.ItemGUID, $"store offer {o.OfferID} item", fatal: false);
        }
        StoreTabs(offers);
        StoreSkullPurchase(offers);
        var a = Acct;
        decimal gold = a.HardCurrency;   // ePriceCurrencyType.Gold is HardCurrency (premium); Skulls = SoftCurrency
        // Cheapest gold offer the player can afford and does not own.
        var pick = offers.Where(o => !o.HasBeenPurchased && !o.SaleItems.All(si => si.IsOwned()))
            .Select(o => (o, p: o.Prices.FirstOrDefault(p => p.CurrencyType == ePriceCurrencyType.Gold)))
            .Where(x => x.p != null && x.p.Amount > 0 && x.p.Amount <= gold).OrderBy(x => x.p.Amount).FirstOrDefault();
        if (pick.o == null) { Checks.Note($"no affordable gold offer (gold {gold}); purchase not exercised"); return; }
        ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        Checks.Expect(store.SendVirtualCurrencyPurchase(pick.o.OfferID, pick.p, 1), "store", "SendVirtualCurrencyPurchase refused (TransactionInProgress stuck?)");
        var done = MenuClient.WaitEvent("StoreService.OnStoreVirtualTransactionComplete", ev);
        Checks.Expect(!store.TransactionInProgress, "store", "TransactionInProgress still set: the store UI stays locked");
        if (done != null)
        {
            var status = (eVirtualCurrencyTransactionStatus)done.Args[1];
            Checks.Expect(status == eVirtualCurrencyTransactionStatus.Success, "store", $"purchase of offer {pick.o.OfferID} for {pick.p.Amount} gold: {status}");
            MenuClient.PumpFor(0.5);
            Checks.Expect((decimal)Acct.HardCurrency == gold - pick.p.Amount, "store", $"gold (HardCurrency) {Acct.HardCurrency} after purchase, expected {gold - pick.p.Amount}");
            Checks.Note($"bought offer {pick.o.OfferID} ({pick.o.Name}) for {pick.p.Amount} gold");
        }
        // Over-spend must be refused, not crash.
        var tooMuch = offers.Select(o => (o, p: o.Prices.FirstOrDefault(p => p.CurrencyType == ePriceCurrencyType.Skulls))).FirstOrDefault(x => x.p != null && x.p.Amount > Acct.SoftCurrency);
        if (tooMuch.o != null)
        {
            ev = MenuClient.EvMark();
            store.SendVirtualCurrencyPurchase(tooMuch.o.OfferID, tooMuch.p, 1);
            var r = MenuClient.WaitEvent("StoreService.OnStoreVirtualTransactionComplete", ev);
            if (r != null) Checks.Expect((eVirtualCurrencyTransactionStatus)r.Args[1] != eVirtualCurrencyTransactionStatus.Success, "store", "unaffordable skull purchase succeeded");
        }
    }

    // Every store tab finds its offers by the tags the client hard-codes (RStorePageState.GetSearchTagForTabLink,
    // RPremiumShoppeDisplay, RHeroOffersDisplay, UIStoreChestDisplayMgr, UIStoreSurvivalPassPurchasePanel).
    static void StoreTabs(List<RDBOffer> offers)
    {
        var data = DB.StoreService.CurrentStore;
        var heroes = data.GetOffersByTag("CardType_Character").ToList();
        var heroGuids = heroes.SelectMany(o => o.SaleItems.OfType<RDBObjectSaleItem>()).Select(si => si.ItemGUID).ToHashSet();
        var allHeroes = DB.DataMap.PlayerCharacters.Select(h => h.GUID).ToHashSet();
        Checks.Expect(heroGuids.SetEquals(allHeroes), "store", $"hero tab (CardType_Character) offers {heroGuids.Count} heroes, DataMap has {allHeroes.Count}");
        foreach (var o in heroes)
            Checks.Expect(o.Prices.Any(p => p.CurrencyType == ePriceCurrencyType.Gold) && o.Prices.Any(p => p.CurrencyType == ePriceCurrencyType.Skulls),
                "store", $"hero offer {o.OfferID} ({o.Name}) not priced in both gold and skulls");
        Checks.Expect(heroes.All(o => !string.IsNullOrEmpty(o.Name) && !o.Name.StartsWith("Card_")), "store", "hero offer without an English name");
        // RHeroOffersDisplay lists a skin only under its hero's offer.
        var skins = data.GetOffersByTag("CardType_Skin").ToList();
        Checks.Expect(skins.Count > 0, "store", "no skin offers (CardType_Skin)");
        foreach (var o in skins)
        {
            var sk = DB.DataMap.FindRDBSkin(o.SaleItems.OfType<RDBObjectSaleItem>().FirstOrDefault()?.ItemGUID ?? 0);
            Checks.Expect(sk != null && heroGuids.Contains(sk.LinkedGUID), "store", $"skin offer {o.OfferID} ({o.Name}) has no hero offer to sit under");
        }
        // Chests tab: one bucket chest per difficulty (UIStoreChestDisplayMgr matches them to BucketDefinitions).
        var chests = data.GetOffersByTag("ArtifactOffer").ToList();
        foreach (var b in DB.ConfigService.BucketDefinitions.Buckets.Where(b => b.BucketID != 0))   // 0: client-made prologue bucket
            Checks.Expect(chests.Any(o => o.SaleItems.Count == 1 && o.SaleItems[0] is RDBChestSaleItem c && c.ChestGUID == b.EventChestGUID),
                "store", $"chests tab (ArtifactOffer) lacks the chest of bucket {b.BucketID} (chest {b.EventChestGUID})");
        foreach (var o in chests)
            Checks.Expect(o.SaleItems.Count == 1 && o.SaleItems[0] is RDBChestSaleItem && !o.Name.StartsWith("Chest "), "store", $"chest offer {o.OfferID} malformed or unnamed ({o.Name})");
        // Premium Shoppe: one Traps Chest and one Parts Chest, for Gibs.
        foreach (var (tag, chest) in new[] { ("TrapsChestOffer", 10ul), ("PartsChestOffer", 11ul) })
        {
            var p = data.GetOffersByTag(tag).ToList();
            Checks.Expect(p.Count == 1 && p[0].SaleItems[0] is RDBChestSaleItem c && c.ChestGUID == chest && p[0].Prices.All(x => x.CurrencyType == ePriceCurrencyType.Gibs),
                "store", $"{tag}: expected one chest {chest} offer priced in gibs, got {p.Count}");
            var contents = DB.ConfigService.ChestContents.EventChests.FirstOrDefault(e => e.EventChestGUID == chest);
            Checks.Expect(contents != null && contents.ChestContents.Count > 0, "store", $"no chest contents for premium chest {chest}");
        }
        Checks.Expect(data.GetOffersByTag("PlayerBoostOffer").Any(), "store", "no Battle Pass offers (PlayerBoostOffer)");
        Checks.Expect(data.GetOffersByTag("CardType_Consumable").Any(), "store", "no consumable offers (CardType_Consumable)");
        // Chaos Keys: gold in the store, gibs in the Premium Shoppe; every offer carries its reroll prices.
        foreach (var (tag, cur) in new[] { ("CardType_Keystone", ePriceCurrencyType.Gold), ("PremiumOffer", ePriceCurrencyType.Gibs) })
        {
            var keys = data.GetOffersByTag(tag).Where(o => o.SaleItems.Count == 1 && o.SaleItems[0] is RDBObjectSaleItem si && DB.DataMap.FindRDBKeystoneProto(si.ItemGUID) != null).ToList();
            Checks.Expect(keys.Count == 4, "store", $"{tag}: {keys.Count} Chaos Key offers, expected 4");
            foreach (var k in keys)
                Checks.Expect(k.Prices[0].CurrencyType == cur && k.KeystoneRerollData.Count >= 1 && k.KeystoneRerollData.All(r => r.Prices.Count > 0 && r.Prices[0].CurrencyType == cur),
                    "store", $"Chaos Key offer {k.OfferID} prices/reroll data not in {cur}");
        }
        // Premium Shoppe avatars/backgrounds: listed, and a new account owns none of them (it starts with the standard sets).
        var vanity = data.GetOffersByTag("PremiumOffer").Where(o => o.SaleItems[0] is RDBObjectSaleItem si && DB.DataMap.FindRDBVanityItem(si.ItemGUID) != null).ToList();
        Checks.Expect(vanity.Count > 0, "store", "no Premium Shoppe vanity offers (PremiumOffer)");
        Checks.Expect(vanity.All(o => !o.IsOwned()), "store", "new account already owns Premium Shoppe vanity items");
        var ownedVanity = Acct.Inventory.Where(i => i.DoesOwn).Select(i => DB.DataMap.FindRDBVanityItem(i.InventoryItemGUID)).Where(v => v != null).ToList();
        Checks.Expect(ownedVanity.Any(v => v.VanityType == eVanityType.Avatar) && ownedVanity.Any(v => v.VanityType == eVanityType.Backplate), "store", "new account owns no avatar or no backplate");
        Checks.Expect(!ownedVanity.Any(v => v.VanityType == eVanityType.Title), "store", "new account owns titles (test/achievement titles)");
        // Store offer tags must all be ones a tab searches for, or the offer is invisible.
        var known = new[] { "CardType_Character", "CardType_Skin", "ArtifactOffer", "Featured", "TrapsChestOffer", "PartsChestOffer",
            "FeaturedPremiumOffer", "PremiumOffer", "PlayerBoostOffer", "CardType_Consumable", "CardType_Keystone" };
        foreach (var o in offers)
            Checks.Expect(o.Tags.Count > 0 && o.Tags.All(t => known.Contains(t, StringComparer.OrdinalIgnoreCase)), "store", $"offer {o.OfferID} ({o.Name}) has tags no store tab searches for: {string.Join(",", o.Tags)}");
        // A locked difficulty's Chaos Key cannot be bought (the client shows it locked).
        var locked = data.GetOffersByTag("CardType_Keystone").FirstOrDefault(o => o.SaleItems[0] is RDBObjectSaleItem si &&
            DB.DataMap.FindRDBKeystoneProto(si.ItemGUID) is RDBKeystoneProto kp && !(Acct.BucketProgress?.Any(b => b.BucketID == kp.BucketID && b.Unlocked) ?? false));
        if (locked != null)
        {
            int ev = MenuClient.EvMark();
            DB.StoreService.SendVirtualCurrencyPurchase(locked.OfferID, locked.Prices[0], 1);
            var r = MenuClient.WaitEvent("StoreService.OnStoreVirtualTransactionComplete", ev);
            if (r != null) Checks.Expect((eVirtualCurrencyTransactionStatus)r.Args[1] != eVirtualCurrencyTransactionStatus.Success, "store", $"Chaos Key of a locked difficulty bought (offer {locked.OfferID})");
        }
    }

    // Skull purchase of a permanent (single-ownership) item: unlimited-use Sabotage consumable, then a second try is refused.
    static void StoreSkullPurchase(List<RDBOffer> offers)
    {
        var store = DB.StoreService;
        var pick = offers.Where(o => o.HasTag("CardType_Consumable") && !o.SaleItems.All(si => si.IsOwned()) &&
                o.SaleItems[0] is RDBObjectSaleItem si && DB.DataMap.FindRDBConsumable(si.ItemGUID)?.Infinite == true)
            .Select(o => (o, p: o.Prices.FirstOrDefault(p => p.CurrencyType == ePriceCurrencyType.Skulls)))
            .Where(x => x.p != null && x.p.Amount <= Acct.SoftCurrency).OrderBy(x => x.p.Amount).FirstOrDefault();
        if (pick.o == null) { Checks.Note($"no affordable unlimited-use consumable offer (skulls {Acct.SoftCurrency})"); return; }
        ulong skulls = Acct.SoftCurrency;
        var guid = ((RDBObjectSaleItem)pick.o.SaleItems[0]).ItemGUID;
        int ev = MenuClient.EvMark();
        store.SendVirtualCurrencyPurchase(pick.o.OfferID, pick.p, 1);
        var done = MenuClient.WaitEvent("StoreService.OnStoreVirtualTransactionComplete", ev);
        if (done == null || !Checks.Expect((eVirtualCurrencyTransactionStatus)done.Args[1] == eVirtualCurrencyTransactionStatus.Success, "store", $"skull purchase of offer {pick.o.OfferID}: {done.Args[1]}")) return;
        MenuClient.PumpFor(0.5);
        Checks.Expect(Acct.SoftCurrency == skulls - (ulong)pick.p.Amount, "store", $"skulls {Acct.SoftCurrency} after purchase, expected {skulls - (ulong)pick.p.Amount}");
        Checks.Expect(Acct.FindItemInInventory(guid)?.DoesOwn == true && pick.o.IsOwned(), "store", $"bought consumable {guid} not owned");
        ev = MenuClient.EvMark();
        store.SendVirtualCurrencyPurchase(pick.o.OfferID, pick.p, 1);
        var again = MenuClient.WaitEvent("StoreService.OnStoreVirtualTransactionComplete", ev);
        if (again != null) Checks.Expect((eVirtualCurrencyTransactionStatus)again.Args[1] == eVirtualCurrencyTransactionStatus.OfferQuantityExceeded, "store", $"second purchase of permanent item {guid}: {again.Args[1]}");
        Checks.Note($"bought {pick.o.Name} for {pick.p.Amount} skulls");
    }

    // RDeckSelectCntr offers ProtoDeck.MaxPlayerDecks deck slots (14 since patch 2.2): all must be creatable, one more refused.
    static void DeckLimit()
    {
        var proto = DB.DataMap.FindProtoDeckByGameMode(DeckGameMode.eDeckGameMode_PvE);
        if (!Checks.Expect(proto != null, "decks", "no PvE ProtoDeck")) return;
        var added = new List<ulong>();
        bool refused = false;
        int before = Acct.DeckList.Count;
        for (int i = 0; before + added.Count <= proto.MaxPlayerDecks && i < 20; i++)
        {
            int ev = MenuClient.EvMark();
            DB.AccountService.RequestPlayerAddDeck($"Limit {i}", "deckicon_01", proto.GUID);
            var add = MenuClient.WaitEvent("AccountService.OnRequestPlayerAddDeck", ev);
            if (add == null) break;
            if ((bool)add.Args[0]) { added.Add((ulong)add.Args[1]); continue; }
            refused = true;
            break;
        }
        int total = before + added.Count;
        Checks.Expect(refused && total == proto.MaxPlayerDecks, "decks", $"deck limit: {total} decks before refusal (refused={refused}), client offers {proto.MaxPlayerDecks}");
        foreach (var g in added)
        {
            int ev = MenuClient.EvMark();
            DB.AccountService.RequestPlayerDeleteDeck(g);
            MenuClient.WaitEvent("AccountService.OnRequestPlayerDeleteDeck", ev);
        }
        int e2 = MenuClient.EvMark();
        DB.AccountService.RequestPlayerDecks();
        MenuClient.WaitEvent("AccountService.OnPlayerDecksUpdated", e2);
    }

    // ---- inbox: chests / rewards (UIInboxPanel, RChestMgr) -------------------------------------------------------

    static void Inbox()
    {
        int ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerMessages();
        MenuClient.WaitEvent("AccountService.OnReceivedPlayerMessages", ev);
        var msgs = Acct.PlayerMessages;
        Checks.Note($"{msgs.Count} inbox message(s)");
        foreach (var m in msgs.ToList())
        {
            ev = MenuClient.EvMark();
            int mark = TestHooks.Mark();
            DB.AccountService.RequestClaimAllMessageRewards(m);
            var r = MenuClient.WaitEvent("AccountService.OnResponseClaimAllMessageRewards", ev);
            if (r == null) continue;
            Checks.Expect((eClaimMessageItemsStatus)r.Args[1] == eClaimMessageItemsStatus.Success, "inbox", $"claim message {m.GUID} ({m.GetType().Name}): {r.Args[1]}");
            foreach (var n in TestHooks.ReceivedSince<PlayerAwardNotification>(mark)) ValidateAward(n, $"claim message {m.GUID}");
            Checks.Expect(!Acct.PlayerMessages.Any(x => x.GUID == m.GUID), "inbox", "claimed message still in inbox");
            break;   // one is enough; more just repeats
        }
    }

    // RChestMgr / RPostGameRewardDataSource walk PlayerAwardNotification items; ItemAward GUIDs must resolve.
    static void ValidateAward(PlayerAwardNotification n, string what)
    {
        foreach (var item in n.Items)
        {
            if (item == null) { Checks.Fail("awards", $"{what}: null award item (base class serialized?)"); continue; }
            foreach (var e in item.Awards)
            {
                if (e == null) { Checks.Fail("awards", $"{what}: null award entry"); continue; }
                if (e is ItemAward ia) Checks.CardObject(ia.AwardInventoryGUID, $"{what} ItemAward");
                if (e is ChestAward ca && DB.ChestDefinitionProtos.FindChestDefinitionProto(ca.EventChestGUID) == null)
                    Checks.Fail("awards", $"{what}: chest {ca.EventChestGUID} not in EventChests.xml");
            }
        }
    }

    static void Quests()
    {
        int ev = MenuClient.EvMark();
        var q = DB.QuestService.Quests;
        Checks.Note($"{q?.Count ?? 0} active quests");
        if (q != null && q.Count > 0)
        {
            var target = q.First();
            DB.QuestService.RequestReplaceQuest(new List<ulong> { target.GUID });
            var r = MenuClient.WaitEvent("QuestService.OnResponseReplaceQuest", ev);
            if (r != null)
            {
                var st = (List<ReplaceQuestStatus>)r.Args[0];
                Checks.Expect(st.Count > 0, "quests", "ResponseReplaceQuest with empty status list");
            }
        }
        var newItems = Acct.Inventory.Where(i => i.NewItem).Select(i => i.InventoryItemGUID).Take(5).ToList();
        if (newItems.Count > 0)
        {
            ev = MenuClient.EvMark();
            DB.AccountService.RequestRemoveNewInventoryFlag(newItems);
            MenuClient.WaitEvent("AccountService.OnResponseRemoveNewInventoryFlag", ev);
        }
        DB.AccountService.RequestDailyQuests(force: true);
        MenuClient.PumpFor(0.3);
    }

    static void Leaderboards()
    {
        int mark = TestHooks.Mark();
        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.Leaderboard) ?? DB.LobbyService.MapList.First();
        DB.LeaderboardService.RequestLeaderboardInfo(map.ID, eLeaderboardType.ByScore, eLeaderboardFilter.None, eLeaderboardSearchType.Top, 1, "");
        MenuClient.WaitMsg<ResponseLeaderboardInfo>(mark);
        DB.LeaderboardService.RequestCurrentLeaderboardChallengeInfo(1);
        MenuClient.WaitMsg<ResponseCurrentChallengeLeaderboardInfo>(mark);
        DB.GuildService.RequestGetPlayerProfile(Acct.SUID);
        var prof = MenuClient.WaitMsg<ResponseGetPlayerProfile>(mark);
        if (prof != null) Checks.Expect(prof.MemberDetail != null && prof.MemberDetail.AccountSUID == Acct.SUID, "profile", "ResponseGetPlayerProfile for self has wrong MemberDetail");
    }

    static void Keystones()
    {
        var ks = Acct.KeystoneInstanceList;
        Checks.Note($"{ks?.Count ?? 0} keystones");
        if (ks == null || ks.Count == 0) return;
        var k = ks.First();
        Checks.Expect(DB.DataMap.FindRDBKeystoneProto(k.ProtoGUID) != null, "keystones", $"keystone {k.ID} proto {k.ProtoGUID} not in DataMap");
        int ev = MenuClient.EvMark();
        int mark = TestHooks.Mark();
        DB.LobbyService.CreateKeystoneLobby(k.ID, (res, arg, msg) => MenuClient.Record("CreateKeystoneLobby.cb", new object[] { res }));
        var cb = MenuClient.WaitEvent("CreateKeystoneLobby.cb", ev);
        if (cb != null && Checks.Expect((eLobbyRequestResult)cb.Args[0] == eLobbyRequestResult.LobbyRequest_Succeeded, "keystones", $"CreateKeystoneLobby {cb.Args[0]}"))
        {
            MenuClient.WaitUntil(() => DB.LobbyService.GetCurrentGameLobby() != null, 10, "keystone lobby joined");
            // A Chaos Trial is played on its key's map (the menu sends only the key id).
            var lobby = DB.LobbyService.GetCurrentGameLobby();
            if (lobby != null && k.MapGUID != 0)
                Checks.Expect(lobby.GameMapGUID == k.MapGUID, "keystones", $"keystone lobby map {lobby.GameMapGUID}, the key's map is {k.MapGUID}");
            LeaveLobby();
        }
    }

    // ------------------------------------------------------------------------------------------------------------
    // Persistence: values captured before logout must come back after a fresh login.

    static ulong SnapGold, SnapXp; static uint SnapLevel; static string SnapName; static int SnapDecks; static ulong SnapAvatar;
    static Dictionary<ulong, ulong> SnapInv;

    static void Snapshot()
    {
        var a = Acct;
        SnapGold = a.SoftCurrency; SnapXp = a.ExperiencePoints; SnapLevel = a.Level; SnapName = a.Name; SnapDecks = a.DeckList.Count; SnapAvatar = a.AvatarID;
        SnapInv = a.Inventory.Where(i => i.DoesOwn).GroupBy(i => i.InventoryItemGUID).ToDictionary(g => g.Key, g => g.First().Count);
    }

    static void PersistenceChecks()
    {
        var a = Acct;
        Checks.Expect(a.SUID == LoginSuid, "persist", "AccountSUID changed between logins");
        Checks.Expect(a.Name == SnapName, "persist", $"name '{a.Name}' != '{SnapName}'");
        Checks.Expect(a.SoftCurrency == SnapGold, "persist", $"gold {a.SoftCurrency} != {SnapGold}");
        Checks.Expect(a.ExperiencePoints == SnapXp && a.Level == SnapLevel, "persist", $"xp/level {a.ExperiencePoints}/{a.Level} != {SnapXp}/{SnapLevel}");
        Checks.Expect(a.DeckList.Count == SnapDecks, "persist", $"deck count {a.DeckList.Count} != {SnapDecks}");
        Checks.Expect(a.AvatarID == SnapAvatar, "persist", $"avatar {a.AvatarID} != {SnapAvatar}");
        if (EditedDeckGuid != 0)
        {
            Checks.Expect(a.DeckList.Any(d => d.GUID == EditedDeckGuid && d.Name == RenamedDeck), "persist", "renamed deck lost");
            int ev = MenuClient.EvMark();
            DB.AccountService.RequestPlayerDeckDetail(EditedDeckGuid);
            MenuClient.WaitEvent("AccountService.OnPlayerDeckDetailUpdated", ev);
            Checks.Expect(Acct.DeckItems.Count == EditedDeckItems.Count, "persist", "deck contents lost");
        }
        foreach (var kv in SnapInv)
        {
            var inv = a.FindItemInInventory(kv.Key);
            if (inv == null || !inv.DoesOwn || inv.Count != kv.Value) { Checks.Fail("persist", $"inventory {kv.Key}: count {inv?.Count} owned {inv?.DoesOwn}, expected {kv.Value}"); break; }
        }
        if (PostGameMapId != 0)
        {
            int ev2 = MenuClient.EvMark();
            DB.AccountService.RequestStarAwardsEarned();
            MenuClient.WaitUntil(() => a.GetStarsEarnedForMap(PostGameMapId) >= PostGameMapStars, 5, "map stars after reconnect", fail: false);
            Checks.Expect(a.GetStarsEarnedForMap(PostGameMapId) == PostGameMapStars, "persist", $"stars on map {PostGameMapId}: {a.GetStarsEarnedForMap(PostGameMapId)} after reconnect, {PostGameMapStars} before");
        }
        var tp = a.GetTutorialProgress(eSceneID.Campaign, 1);
        Checks.Expect(tp.IsComplete || tp.NextSection != 0 || !RGameMgr.GetInstance().GameMode.EnforceNPE, "persist", "tutorial progress lost: the tutorial would launch again");
    }
}
