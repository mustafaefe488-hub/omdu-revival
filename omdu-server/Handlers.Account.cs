using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Account area: player account, inventory, decks, trap upgrades / parts (workshop), tutorial / prologue, inbox and chests,
// store (StoreSystem.cs), quests and achievements (QuestSystem.cs), keystones, daily login.
//
// Login flow (client RLoginPageMgr / RSceneMgr.RequestLoginPackets, RHomePageMgr): after SteamLoginResponse the client
// waits on the home page for PushPlayerAccount (AcctDataReady), a non-empty PushPlayerInventoryUpdate
// (PlayerInventoryReady), PushPlayerCampaignProgress (PlayerCampaignProgressReady), PushPlayerBucketProgress (CardMgr),
// the map list (match/config area) and RequestSceneContent (config area). Then it sends RequestPostLoginPackets.
public sealed partial class ClientSession
{
    partial void SendFullAccount(BotNetMessage request)
    {
        if (Account == null) return;
        Account.LastLoginUtc = DateTime.UtcNow;
        AccountProgression.RefreshBucketUnlocks(Account);
        AccountTutorial.ApplyPrologueSkip(Account);
        AccountStarter.EnsureStarterVanity(Account);
        SaveAccount();

        PushAccount();
        PushTutorialProgress();
        PushInventory();
        PushHeroStats();
        PushBoosts();
        PushCampaignProgress();
        PushBucketProgress();
        PushChallengeProgress();
        PushMmr();
        PushProgress();
        PushKeystones();
    }

    partial void SendPostLoginPackets(BotNetMessage request)
    {
        if (Account == null) return;

        // Daily login: one reward per UTC day, cycling through the configured period (PacketDailyLoginPeriodEntry).
        // The reward goes to the inbox (NetworkDailyLoginAwardMessage); ResponseDailyLoginRewards + PushDailyLoginReward
        // open the daily panel. Both are sent only here and only on a reward day, the flow the client is built for: the panel's reward list
        // (ConfigService.LoginRewards.LoginRewards) is not part of the connect-time configs (HaveAllConfigsArrived), and
        // RHomePageMgr.StartInternal calls RDailyLoginPanel.ShowPanel *before* this reply arrives. With no list Show()
        // returns false and RHomePageMgr.OnPushDailyLoginReward shows the panel once the push lands. A list without
        // MyPlayerAccount.LoginReward makes the panel run ShowMilestone with CurrentMilestoneIndex -1, which throws
        // "Transform child out of bounds" every frame (player's output_log, 632-4055 exceptions per session).
        GrantDailyLoginIfDue();

        // Community events: rewards earned while offline (goals others finished), this player's contributions.
        if (CommunityEvents.Events.Count > 0 || ProgressMod.Enabled)
        {
            if (ProgressMod.PayMilestones(Account)) SaveAccount();
            if (ProgressMod.Enabled) Send(CommunityEvents.BuildList(Account));
            CommunityEventProgress.GrantPending(Account);
            Send(CommunityEventProgress.BuildUpdate(Account));
        }

        PushNewMessages();
        PushQuests();
        PushAchievements();
        PushStars();
        if (AccountRules.ActiveChallenge != null) Send(new PushActiveChallenge { Challenge = AccountRules.ActiveChallenge });
        Send(new PushPlayerRotatingStore());
        SaveAccount();
    }

    private void GrantDailyLoginIfDue()
    {
        var a = Account;
        var rewards = AccountRules.DailyLoginRewards;
        if (rewards.Count == 0 || a.LastDailyRewardUtc.Date >= DateTime.UtcNow.Date) return;
        // SOURCE: https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics "Logins don't need to be consecutive".
        // DailyLoginDay counts every rewarded login (the client reads PushDailyLoginReward.TotalDays as the day shown
        // on the timeline, RDBLoginReward(PushDailyLoginReward)); the reward itself cycles through the period.
        a.DailyLoginDay++;
        a.LastDailyRewardUtc = DateTime.UtcNow;
        AchievementSystem.Count(a, AchievementSystem.CDailyLogins);
        var entry = DailyLoginEntryFor(rewards, a.DailyLoginDay);
        var (gold, skulls, gibs, xp, items, chests) = AccountInventory.Unpack(entry.AwardItem);
        // Survival chests are "of the highest difficulty unlocked" (wiki Game_Mechanics / Chest).
        ulong topChest = AccountRules.Buckets.FirstOrDefault(b => b.BucketID == a.CurrentBucketId)?.EventChestGUID ?? 1;
        chests = chests.Select(c => c >= 1 && c <= 4 ? topChest : c).ToList();
        AccountMessages.Add(a, "DailyLogin", 0, 0, chests.FirstOrDefault(), gold, skulls, gibs, items, day: a.DailyLoginDay);
        foreach (var extra in chests.Skip(1)) AccountMessages.Add(a, "DailyLogin", 0, 0, extra, day: a.DailyLoginDay);
        if (xp > 0) AccountProgression.AddXp(a, xp);
        SaveAccount();
        var award = AccountMessages.ToNetwork(a.Messages.Last()).Items.FirstOrDefault() ?? new DailyLoginAward { Day = a.DailyLoginDay };
        Send(new ResponseDailyLoginRewards { Month = DateTime.UtcNow.Month, Entries = DailyLoginTimeline(rewards, a.DailyLoginDay) });
        Send(new PushDailyLoginReward { Day = a.DailyLoginDay, TotalDays = a.DailyLoginDay, AwardItem = award });
    }

    private static PacketDailyLoginPeriodEntry DailyLoginEntryFor(IReadOnlyList<PacketDailyLoginPeriodEntry> rewards, uint day)
    {
        uint cycle = (uint)rewards.Count;
        uint d = (day - 1) % cycle + 1;
        return rewards.FirstOrDefault(r => r.Day == d) ?? rewards[(int)(d - 1)];
    }

    // The panel's timeline: days 1 .. today+21 (whole weeks). RDailyLoginPanel.Init builds
    // Min(21 - idx % 7, PeriodLength - idx) slots and then reads slot 0..7, and shows the milestones of weeks
    // (idx+4)/7 and the next one: fewer than 8 days left in the list throws "Transform child out of bounds" there.
    public static List<PacketDailyLoginPeriodEntry> DailyLoginTimeline(IReadOnlyList<PacketDailyLoginPeriodEntry> rewards, uint today)
    {
        uint last = (Math.Max(today, 1) + 21 + 6) / 7 * 7;
        last = Math.Max(last, (uint)rewards.Count);
        var l = new List<PacketDailyLoginPeriodEntry>();
        for (uint d = 1; d <= last; d++)
            l.Add(new PacketDailyLoginPeriodEntry { Day = d, AwardItem = DailyLoginEntryFor(rewards, d).AwardItem });
        return l;
    }

    static partial void RegisterAccount()
    {
        RegisterStore();
        RegisterQuest();
        RegisterAccountDecks();
        RegisterAccountWorkshop();
        RegisterAccountProfile();
        RegisterAccountTutorial();
        RegisterAccountInbox();
        RegisterAccountKeystones();
    }

    // Account handlers ignore requests that arrive before login.
    private static void OnAccount<T>(Action<ClientSession, T> handler) where T : BotNetMessage
    {
        On<T>((s, m) =>
        {
            if (s.Account == null) { Log.Warn($"[{s.SessionId}] {typeof(T).Name} before login, ignored"); return; }
            handler(s, m);
        });
    }

    // ---------------------------------------------------------------- decks

    private static void RegisterAccountDecks()
    {
        OnAccount<RequestPlayerDecks>((s, m) => s.Send(new ResponsePlayerDecks
        {
            AccountSUID = s.Account.AccountId, Decks = s.BuildDeckList(), EventCode = eAccountDataEventCodes.AccountDataEventCodes_None,
        }, m));

        OnAccount<RequestPlayerAddDeck>((s, m) =>
        {
            var a = s.Account;
            var code = eAccountDataEventCodes.Success_DeckAdded;
            string name = (m.DeckName ?? string.Empty).Trim();
            if (a.Decks.Count >= AccountRules.MaxPlayerDecks) code = eAccountDataEventCodes.Failure_RequestPlayerAddDeck_MaxDeckLimit;
            else if (name.Length == 0 || name.Length > 32 || name.Any(char.IsControl)) code = eAccountDataEventCodes.Failure_RequestPlayerAddDeck_InvalidCharactersInName;
            else if (a.Decks.Any(d => string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase))) code = eAccountDataEventCodes.Failure_RequestPlayerAddDeck_DeckNameAlreadyExists;
            ulong id = 0;
            if (code == eAccountDataEventCodes.Success_DeckAdded)
            {
                // GUESS: a new deck starts as a copy of the default loadout so it is playable right away.
                var d = AccountStarter.DefaultDeck(a);
                d.Name = name;
                d.Icon = m.DeckIcon ?? string.Empty;
                d.ProtoGuid = m.DeckProtoGUID != 0 ? m.DeckProtoGUID : AccountRules.PveDeckProto;
                foreach (var k in d.Slots.Where(kv => !a.Owns(kv.Value)).Select(kv => kv.Key).ToList()) d.Slots.Remove(k);
                a.Decks.Add(d);
                id = d.Id;
                s.SaveAccount();
            }
            s.Send(new ResponsePlayerAddDeck { EventCode = code, Value = id }, m);
            if (id != 0) s.SendDecks();
        });

        OnAccount<RequestPlayerDeleteDeck>((s, m) =>
        {
            var a = s.Account;
            var d = s.FindDeck(m.DeckGUID);
            var code = d == null ? eAccountDataEventCodes.Failure_RequestPlayerDeleteDeck_NoSuchDeck
                : d.Locked ? eAccountDataEventCodes.Failure_RequestPlayerDeleteDeck_DeckLocked
                : a.Decks.Count(x => x.ProtoGuid == d.ProtoGuid) <= 1 ? eAccountDataEventCodes.Failure_RequestPlayerDeleteDeck_CannotDeleteLastDeckOfType
                : eAccountDataEventCodes.Success_DeckDeleted;
            if (code == eAccountDataEventCodes.Success_DeckDeleted) { a.Decks.Remove(d); s.SaveAccount(); }
            s.Send(new ResponsePlayerDeleteDeck { EventCode = code, Value = m.DeckGUID }, m);
            if (code == eAccountDataEventCodes.Success_DeckDeleted) s.SendDecks();
        });

        OnAccount<RequestPlayerChangeDeckMeta>((s, m) =>
        {
            var d = s.FindDeck(m.DeckGUID);
            var code = d == null ? eAccountDataEventCodes.Failure_RequestPlayerChangeDeckMeta_NoSuchDeck
                : d.Locked ? eAccountDataEventCodes.Failure_RequestPlayerChangeDeckMeta_DeckLocked
                : eAccountDataEventCodes.Success_DeckMetaChanged;
            if (code == eAccountDataEventCodes.Success_DeckMetaChanged)
            {
                if (!string.IsNullOrWhiteSpace(m.DeckName)) d.Name = m.DeckName.Trim();
                if (m.DeckIcon != null) d.Icon = m.DeckIcon;
                s.SaveAccount();
            }
            s.Send(new ResponsePlayerChangeDeckMeta { EventCode = code, Value = m.DeckGUID }, m);
            if (code == eAccountDataEventCodes.Success_DeckMetaChanged) s.SendDecks();
        });

        OnAccount<RequestPlayerDeckDetail>((s, m) =>
        {
            var d = s.FindDeck(m.DeckGUID);
            s.Send(new ResponsePlayerDeckDetail
            {
                DeckGUID = m.DeckGUID,
                Items = d?.Slots.OrderBy(kv => kv.Key).Select(kv => new ResponsePlayerDeckDetailEntry { InventoryItemGUID = kv.Value, Slot = kv.Key }).ToList() ?? new(),
                EventCode = d == null ? eAccountDataEventCodes.Failure_RequestPlayerDeckDetail_NoSuchDeck : eAccountDataEventCodes.AccountDataEventCodes_None,
                Value = m.DeckGUID,
            }, m);
        });

        OnAccount<RequestPlayerPostDeckUpdate>((s, m) =>
        {
            var d = s.FindDeck(m.DeckGUID);
            var result = d == null ? eDeckOperationResult.Failure_NoSuchDeck
                : d.Locked && !m.ForceUpdate ? eDeckOperationResult.Failure_DeckLocked
                : s.ValidateDeck(m.Items, out var slots);
            if (result == eDeckOperationResult.Success_DeckDetailPosted)
            {
                s.ValidateDeck(m.Items, out slots);
                d.Slots = slots;
                if (!string.IsNullOrWhiteSpace(m.Name)) d.Name = m.Name.Trim();
                s.SaveAccount();
            }
            // RServiceAccount.Handler_ResponsePlayerPostDeckUpdate only raises OnRequestPlayerDeckDetailPosted for
            // Success and NoSuchAccount/NoSuchDeck/CouldNotSave/Banned/DeckLocked/TooManyCardsOfType/LobbyDNE; any
            // other code is dropped and the deck editor shows no error. Send the generic code for the rest.
            var wire = result is eDeckOperationResult.Success_DeckDetailPosted or eDeckOperationResult.Failure_NoSuchAccount or eDeckOperationResult.Failure_NoSuchDeck
                or eDeckOperationResult.Failure_CouldNotSaveAccount or eDeckOperationResult.Failure_BannedCardFound or eDeckOperationResult.Failure_DeckLocked
                or eDeckOperationResult.Failure_TooManyCardsOfType or eDeckOperationResult.Failed_LobbyDNE
                ? result : eDeckOperationResult.Failure_TooManyCardsOfType;
            if (wire != result) Log.Warn($"[{s.SessionId}] deck {m.DeckGUID} rejected: {result}");
            s.Send(new ResponsePlayerPostDeckUpdate { EventCode = wire, Value = m.DeckGUID }, m);
            if (result == eDeckOperationResult.Success_DeckDetailPosted) s.SendDecks();
        });
    }

    private void SendDecks() => Send(new ResponsePlayerDecks { AccountSUID = Account.AccountId, Decks = BuildDeckList() });

    // Slot rules from ProtoDeck 100883 (AccountRules.DeckSlotLayout): each slot range takes one item type, an item may
    // appear once per deck, and every item must be owned.
    private eDeckOperationResult ValidateDeck(IEnumerable<RequestPlayerPostDeckUpdateDetail> items, out Dictionary<uint, ulong> slots)
    {
        slots = new Dictionary<uint, ulong>();
        foreach (var it in items ?? Enumerable.Empty<RequestPlayerPostDeckUpdateDetail>())
        {
            if (it.InventoryProtoGUID == 0) continue;
            var def = AccountGameData.ItemOrCard(it.InventoryProtoGUID);
            if (def == null) return eDeckOperationResult.Failure_ItemDNE;
            if (!Account.Owns(def.Guid)) return eDeckOperationResult.Failure_CardNotOwned;
            var range = AccountRules.DeckSlotLayout.FirstOrDefault(r => it.Slot >= r.first && it.Slot < r.first + r.count);
            if (range.count == 0) return eDeckOperationResult.Failure_TooManyCardsOfType;
            bool trapRange = range.first == 4;
            bool fits = def.Type == range.type && (range.type != eInventoryProtoType.Gear || def.IsTrap == trapRange);
            if (!fits)
                return def.IsTrap ? eDeckOperationResult.Failure_TooManyTrapCards
                    : def.Type switch
                    {
                        eInventoryProtoType.Gear => eDeckOperationResult.Failure_TooManyGearCards,
                        eInventoryProtoType.Guardian => eDeckOperationResult.Failure_TooManyGuardianCards,
                        eInventoryProtoType.Trait => eDeckOperationResult.Failure_TooManyTraitCards,
                        eInventoryProtoType.Consumable => eDeckOperationResult.Failure_TooManyConsumableCards,
                        _ => eDeckOperationResult.Failure_TooManyCardsOfType,
                    };
            if (slots.ContainsValue(def.Guid)) return eDeckOperationResult.Failure_TooManyCardsOfType;
            // GUESS: VIP consumable slots 17-21 need their unlock item (101900-101904) when the player has any of them.
            if (range.first == 17 && Account.UnlockedVipSlots.Count > 0 && !Account.UnlockedVipSlots.Contains(it.Slot))
                return eDeckOperationResult.Failure_TooManyConsumableCards;
            slots[it.Slot] = def.Guid;
        }
        return eDeckOperationResult.Success_DeckDetailPosted;
    }

    // ---------------------------------------------------------------- workshop: trap upgrades and parts

    private static void RegisterAccountWorkshop()
    {
        OnAccount<RequestUpgradeTrap>((s, m) =>
        {
            var a = s.Account;
            var def = AccountGameData.ItemOrCard(m.TrapProtoGUID);
            var item = def == null ? null : a.Find(def.Guid);
            var resp = new ResponseUpgradeTrap { TrapGUID = m.TrapProtoGUID, Status = eCraftingOperationStatus.Failure };
            if (item == null || !a.Owns(item.Guid) || !def.IsTrap) { s.Send(resp, m); return; }
            resp.TrapTier = item.Strength + 1;
            uint newTier = item.Strength + 2;   // client: upgrade recipe tier == Strength + 2
            if (!AccountGameData.UpgradeRecipes.TryGetValue((def.Guid, newTier), out var recipe))
            {
                resp.Status = newTier > AccountGameData.MaxTrapTier(def.Guid) ? eCraftingOperationStatus.ItemAlreadyCrafted : eCraftingOperationStatus.InvalidRecipe;
                s.Send(resp, m);
                return;
            }
            var material = recipe.MaterialGuid == 0 ? item : a.Find(AccountGameData.ItemOrCard(recipe.MaterialGuid)?.Guid ?? 0);
            if (a.Level < AccountRules.RequiredLevelForRecipe(recipe)) resp.Status = eCraftingOperationStatus.RecipeNotUnlocked;
            else if (recipe.MaterialCount > 0 && (material == null || material.Count < recipe.MaterialCount)) resp.Status = eCraftingOperationStatus.NotEnoughComponents;
            else if (a.Skulls < recipe.GoldCost) resp.Status = eCraftingOperationStatus.NotEnoughSoftCurrency;   // CraftRecipes.xml "CurrencySoft" = Skulls
            else
            {
                a.TrySpend(0, recipe.GoldCost);
                if (material != null) material.Count -= recipe.MaterialCount;
                item.Strength++;
                while (item.Slots.Count < (AccountGameData.TrapsByGear.TryGetValue(def.Guid, out var t) ? t.PartSlots.Length : 4)) item.Slots.Add(0);
                resp.Status = eCraftingOperationStatus.Success;
                resp.WasTrapUpgraded = true;
                resp.TrapTier = newTier;
                s.SaveAccount();
            }
            s.Send(resp, m);
            if (resp.WasTrapUpgraded)
            {
                s.PushAccount();
                s.PushInventory(material != null && material != item ? new[] { item.Guid, material.Guid } : new[] { item.Guid });
            }
        });

        OnAccount<RequestInsertPartIntoSlot>((s, m) =>
        {
            bool ok = s.SetPart(m.TrapProtoGUID, m.PartProtoGUID, m.SlotNumber, insert: true);
            s.Send(new ResponseInsertPartIntoSlot { WasPartInserted = ok }, m);
            if (ok) s.PushInventory();
        });

        OnAccount<RequestRemovePartFromSlot>((s, m) =>
        {
            bool ok = s.SetPart(m.TrapProtoGUID, m.PartProtoGUID, m.SlotNumber, insert: false);
            s.Send(new ResponseRemovePartFromSlot { WasPartRemoved = ok }, m);
            if (ok) s.PushInventory();
        });

        OnAccount<RequestRemoveNewInventoryFlag>((s, m) =>
        {
            var changed = new List<ulong>();
            foreach (var g in m.NonNewInventoryList ?? new List<ulong>())
            {
                var def = AccountGameData.ItemOrCard(g);
                var it = def == null ? null : s.Account.Find(def.Guid);
                if (it != null && it.New) { it.New = false; changed.Add(it.Guid); }
            }
            if (changed.Count > 0) s.SaveAccount();
            s.Send(new ResponseRemoveNewInventoryFlag(), m);
            if (changed.Count > 0) s.PushInventory(changed);
        });
    }

    // The client sends card GUIDs for trap and part (UIUpgradeWidget: CurrentRDBCardObject.GUID / part.GUID), the item
    // GUID of the part when removing. Slot 0 is TS_None; slot N opens with the Nth SlotAvailable trap tier.
    private bool SetPart(ulong trapGuid, ulong partGuid, uint slot, bool insert)
    {
        var a = Account;
        var trapDef = AccountGameData.ItemOrCard(trapGuid);
        var trap = trapDef == null ? null : a.Find(trapDef.Guid);
        if (trap == null || !trapDef.IsTrap || !a.Owns(trap.Guid)) return false;
        AccountGameData.TrapsByGear.TryGetValue(trap.Guid, out var td);
        int slotCount = td?.PartSlots.Length ?? 4;
        if (slot == 0 || slot >= slotCount || slot > AccountRules.UnlockedPartSlots(trap.Strength)) return false;
        while (trap.Slots.Count < slotCount) trap.Slots.Add(0);
        if (!insert)
        {
            if (trap.Slots[(int)slot] == 0) return false;
            if (AccountRules.PartsConsumedWhenSlotted) a.Grant(trap.Slots[(int)slot], 1, markNew: false);
            trap.Slots[(int)slot] = 0;
            SaveAccount();
            return true;
        }
        var partDef = AccountGameData.ItemOrCard(partGuid);
        var part = partDef == null ? null : a.Find(partDef.Guid);
        if (part == null || partDef.Type != eInventoryProtoType.Part || part.Count == 0) return false;
        if (td != null && !string.IsNullOrEmpty(partDef.SubType) && td.PartSlots[slot] != partDef.SubType) return false;
        if (AccountRules.PartsConsumedWhenSlotted)
        {
            if (trap.Slots[(int)slot] != 0) a.Grant(trap.Slots[(int)slot], 1, markNew: false);
            part.Count--;
        }
        trap.Slots[(int)slot] = partDef.Guid;
        SaveAccount();
        return true;
    }

    // ---------------------------------------------------------------- profile, nameplate, settings

    private static void RegisterAccountProfile()
    {
        OnAccount<RequestPlayerStats>((s, m) =>
        {
            var a = s.Account;
            var allHeroes = AccountGameData.OfType(eInventoryProtoType.PlayerCharacter).Where(h => !h.Internal).ToList();
            s.Send(new ResponsePlayerStats
            {
                AccountSUID = a.AccountId, Win = a.Stats.Wins, Games = a.Stats.Games, PlayerKills = a.Stats.PlayerKills,
                PlayerDeaths = a.Stats.PlayerDeaths, MinionKills = a.Stats.MinionKills,
                SurvivalGamesPlayed = a.Stats.SurvivalGames, SurvivalWins = a.Stats.SurvivalWins,
                SiegeGamesPlayed = a.Stats.SiegeGames, SiegeWins = a.Stats.SiegeWins,
                FiveStarredMaps = (uint)a.StarsByMap.Count(kv => kv.Value >= 5),
                NumberOfMaps = (uint)AccountRules.Buckets.SelectMany(b => b.GameMaps).Distinct().Count(),
                TotalHeroRanks = (uint)a.Heroes.Values.Sum(h => (long)h.Level),
                HeroesUnlocked = (uint)allHeroes.Count(h => a.Owns(h.Guid)),
                NumberOfHeroes = (uint)allHeroes.Count,
                EventCode = eAccountDataEventCodes.AccountDataEventCodes_None,
            }, m);
        });

        OnAccount<RequestUpdateNameplate>((s, m) =>
        {
            var a = s.Account;
            bool Valid(ulong g) => g == 0 || a.Owns(g);
            bool ok = Valid(m.SelectedAvatar) && Valid(m.SelectedBackground) && Valid(m.SelectedBadge) && Valid(m.SelectedTitle);
            if (ok)
            {
                a.Nameplate.Avatar = m.SelectedAvatar; a.Nameplate.Background = m.SelectedBackground;
                a.Nameplate.Badge = m.SelectedBadge; a.Nameplate.Title = m.SelectedTitle;
                s.SaveAccount();
            }
            s.Send(new ResponseUpdateNameplate { Status = ok ? eNameplateOperationStatus.Success : eNameplateOperationStatus.Fail }, m);
            if (ok) { s.PushAccount(); PartyManager.BroadcastMemberUpdate(s.Account.AccountId); }
        });

        OnAccount<RequestPlayerChangePortraitIndex>((s, m) =>
        {
            // Old portrait API; the nameplate avatar replaced it.
            if (m.PortraitIndex != 0 && s.Account.Owns(m.PortraitIndex)) { s.Account.Nameplate.Avatar = m.PortraitIndex; s.SaveAccount(); }
            s.Send(new ResponsePlayerChangePortraitIndex { EventCode = eAccountDataEventCodes.AccountDataEventCodes_None, Value = m.PortraitIndex }, m);
            s.PushAccount();
        });

        OnAccount<RequestSetHeroSelectedSkin>((s, m) =>
        {
            var a = s.Account;
            var hero = AccountGameData.ItemOrCard(m.HeroCardGUID);
            var skin = m.SelectedSkinCardGUID == 0 ? null : AccountGameData.ItemOrCard(m.SelectedSkinCardGUID);
            bool ok = hero != null && a.Owns(hero.Guid) && (m.SelectedSkinCardGUID == 0 || (skin != null && a.Owns(skin.Guid)));
            if (ok)
            {
                var h = a.HeroFor(hero.Guid);
                h.SelectedSkinGuid = m.SelectedSkinCardGUID;   // stored as sent (card GUID), echoed in PushHeroStats
                h.SelectedDyeId = m.SelectedHeroicDyeID;
                s.SaveAccount();
            }
            s.Send(new ResponseSetHeroSelectedSkin { WasSet = ok }, m);
            if (ok) s.PushHeroStats(new[] { hero.Guid });
        });

        OnAccount<RequestChatFilterOptionChange>((s, m) =>
        {
            s.Account.ChatFilterDisabled = m.DisableChatFilter;
            s.SaveAccount();
            s.Send(new ResponseChatFilterOptionChange { ResponseCode = eAccountDataEventCodes.Success_ChatFilterOptionChanged, ChatFilterDisabled = m.DisableChatFilter }, m);
        });

        // Superseded by ProfileHandlers.cs (any player, registered later); kept as the self-only fallback.
        OnAccount<RequestGetPlayerProfile>((s, m) =>
        {
            var a = s.Account;
            bool self = m.TargetAccountSUID == 0 || m.TargetAccountSUID == a.AccountId;
            s.Send(new ResponseGetPlayerProfile
            {
                Status = self ? eGuildOperationStatus.Success : eGuildOperationStatus.PlayerNotFound,
                PlayerBoosts = self ? a.Boosts.Where(b => b.ExpiresUtc > DateTime.UtcNow)
                    .Select(b => new PlayerBoostStatus { BoostType = b.Type, IsActive = true, Expiration = b.ExpiresUtc }).ToList() : new(),
                MemberDetail = self ? new AccountPlayerProfile
                {
                    AccountSUID = a.AccountId, Name = a.Name, AccountLevel = a.Level, AvatarKey = a.Nameplate.Avatar,
                    Badge = a.Nameplate.Badge, Background = a.Nameplate.Background, Title = a.Nameplate.Title,
                    SiegeWins = a.Stats.SiegeWins, SurvivalWins = a.Stats.SurvivalWins,
                } : new AccountPlayerProfile { Name = string.Empty },
            }, m);
        });

        // Steam DLC (founder packs etc.): no DLC entitlements are known offline.
        OnAccount<RequestReconcileSteamDLC>((s, m) => { });

        // Nickname flow (UINicknamePanel): validate then RequestValidateAccountForSteam sets it.
        On<RequestValidateNickname>((s, m) => s.Send(new ResponseValidateNickname { Status = NicknameStatus(m.Nickname) }, m));
        On<RequestValidateEmail>((s, m) => s.Send(new ResponseValidateEmail { Status = eRegistrationStatus.eRegistrationStatus_Success }, m));
        On<RequestValidatePassword>((s, m) => s.Send(new ResponseValidatePassword { Status = eRegistrationStatus.eRegistrationStatus_Success }, m));
        On<RequestValidateReferralCode>((s, m) => s.Send(new ResponseValidateReferralCode { Status = eRegistrationStatus.eRegistrationStatus_ReferralNotFound }, m));
        On<RequestValidateAccountForSteam>((s, m) =>
        {
            if (s.Account == null && m.SteamID != 0) s.Account = s._db.LoadOrCreate(m.SteamID);
            string nick = (m.Nickname ?? m.Username ?? string.Empty).Trim();
            var st = NicknameStatus(nick);
            var status = st switch
            {
                eRegistrationStatus.eRegistrationStatus_Success => eAuthLoginUserStatus.AuthLoginUserStatus_Success,
                eRegistrationStatus.eRegistrationStatus_NicknameTooShort => eAuthLoginUserStatus.AuthLoginUserStatus_NicknameTooShort,
                eRegistrationStatus.eRegistrationStatus_NicknameTooLong => eAuthLoginUserStatus.AuthLoginUserStatus_NicknameTooLong,
                eRegistrationStatus.eRegistrationStatus_NicknameExists => eAuthLoginUserStatus.AuthLoginUserStatus_NicknameExists,
                _ => eAuthLoginUserStatus.AuthLoginUserStatus_InvalidNickname,
            };
            if (status == eAuthLoginUserStatus.AuthLoginUserStatus_Success && s.Account != null)
            {
                s.Account.Name = nick;
                s.Account.NameChosen = true;
                s.SaveAccount();
            }
            s.Send(new ResponseValidateAccountForSteam { Status = status }, m);
            if (status == eAuthLoginUserStatus.AuthLoginUserStatus_Success && s.Account != null) s.PushAccount();
        });
    }

    // GUESS: 3-16 characters, letters/digits/underscore (live rules unknown; client shows the matching error string).
    private static eRegistrationStatus NicknameStatus(string nick)
    {
        nick = nick?.Trim() ?? string.Empty;
        if (nick.Length < 3) return eRegistrationStatus.eRegistrationStatus_NicknameTooShort;
        if (nick.Length > 16) return eRegistrationStatus.eRegistrationStatus_NicknameTooLong;
        if (!nick.All(c => char.IsLetterOrDigit(c) || c == '_')) return eRegistrationStatus.eRegistrationStatus_InvalidNickname;
        if (AccountDirectory.IsNameTaken(nick)) return eRegistrationStatus.eRegistrationStatus_NicknameExists;   // unique among chosen names
        return eRegistrationStatus.eRegistrationStatus_Success;
    }

    // ---------------------------------------------------------------- tutorial, prologue, campaign acks

    private static void RegisterAccountTutorial()
    {
        OnAccount<RequestAddTutorialProgress>((s, m) =>
        {
            AccountTutorial.Set(s.Account, m.SceneID, m.TabID, m.InProgress, m.IsComplete, m.NextSection);
            s.SaveAccount();
            s.Send(new ResponseAddTutorialProgress { WasCommitted = true }, m);
            s.PushTutorialProgress();
        });

        OnAccount<RequestResetTutorial>((s, m) =>
        {
            s.Account.Tutorial.Clear();
            s.SaveAccount();
            s.Send(new ResponseResetTutorial { WasCommitted = true }, m);
            s.PushTutorialProgress();
        });

        OnAccount<RequestSkipPrologue>((s, m) =>
        {
            s.Account.PrologueComplete = true;
            AccountTutorial.ApplyPrologueSkip(s.Account);
            for (ulong tab = 0; tab <= 2; tab++) AccountTutorial.Set(s.Account, eSceneID.ProloguePage, tab, false, true, 2);
            s.SaveAccount();
            s.Send(new ResponseSkipPrologue { Status = eCampaignOperationStatus.Success }, m);
            s.PushTutorialProgress();
            s.PushCampaignProgress();
            s.PushInventory();
        });

        OnAccount<NotifyCampaignStarted>((s, m) => { s.Account.CampaignsStarted.Add(m.CampaignID); s.SaveAccount(); s.PushCampaignProgress(); });
        OnAccount<NotifySurvivalUnlocked>((s, m) => { s.Account.SurvivalUnlockedAck = true; s.SaveAccount(); s.PushCampaignProgress(); });
        OnAccount<NotifySiegelUnlocked>((s, m) => { s.Account.SiegeUnlockedAck = true; s.SaveAccount(); s.PushCampaignProgress(); });
        OnAccount<NotifyWorkshopTaskComplete>((s, m) => { s.Account.WorkshopTaskCompleteAck = true; s.SaveAccount(); s.PushCampaignProgress(); });

        OnAccount<CurrentWeeklyChallengeViewed>((s, m) =>
        {
            var c = AccountRules.ActiveChallenge;
            if (c == null) return;
            if (!s.Account.Challenges.TryGetValue(c.ChallengeID, out var rec))
                s.Account.Challenges[c.ChallengeID] = rec = new ChallengeRecord { ChallengeId = c.ChallengeID };
            rec.Viewed = true;
            s.SaveAccount();
            s.PushChallengeProgress();
        });

        OnAccount<RequestOfflineTutorialStarted>((s, m) => Log.Info($"[{s.SessionId}] offline tutorial {m.GameMapID} started"));

        // Survival / siege tutorials run offline (single player map); completion grants the map's tutorial rewards once.
        OnAccount<RequestOfflineTutorialCompleted>((s, m) =>
        {
            var a = s.Account;
            var code = eAccountDataEventCodes.Success_OfflineTutorialProcessed;
            if (a.CompletedOfflineTutorials.Contains(m.GameMapID)) code = eAccountDataEventCodes.Failure_ProcessOfflineTutorial_AlreadyCompleted;
            var levelAwards = new List<BaseAwardItem>();
            if (code == eAccountDataEventCodes.Success_OfflineTutorialProcessed)
            {
                a.CompletedOfflineTutorials.Add(m.GameMapID);
                if (m.GameMapID == AccountTutorial.SurvivalTutorialMap) AccountTutorial.Set(a, eSceneID.Campaign, 1, false, true, 3);
                if (m.MissionID != 0)
                {
                    if (!a.Missions.TryGetValue(m.MissionID, out var rec))
                        a.Missions[m.MissionID] = rec = new MissionRecord { CampaignId = m.CampaignID, MissionId = m.MissionID };
                    rec.Status = eMissionStatus.Completed;
                }
                var rewards = AccountRules.TutorialRewards.Where(t => t.GameMapID == m.GameMapID).SelectMany(t => t.PlayerAwards).ToList();
                if (rewards.Count > 0)
                {
                    var (gold, skulls, xp, items, chests) = AccountInventory.Unpack(rewards);
                    var entries = a.ApplyGrants(gold, skulls, 0, items);
                    foreach (var c in chests) AccountMessages.Add(a, "Store", 0, 0, c);
                    levelAwards = AccountProgression.AddXp(a, xp);
                    var note = new PlayerAwardNotification { StartingLevel = a.Level, StartingXP = a.Xp, EndingLevel = a.Level, EndingXP = a.Xp, RewardPercentage = 100 };
                    if (entries.Count > 0)
                    {
                        var item = new StoreVirtualCurrencyPurchase();
                        item.Awards.AddRange(entries);
                        note.Items.Add(item);
                    }
                    note.Items.AddRange(levelAwards);
                    if (note.Items.Count > 0) s.Send(note);
                }
                s.SaveAccount();
            }
            s.Send(new ResponseOfflineTutorialStatus { ResponseCode = code }, m);
            if (code == eAccountDataEventCodes.Success_OfflineTutorialProcessed)
            {
                s.PushAccount();
                s.PushInventory();
                s.PushTutorialProgress();
                s.PushCampaignProgress();
                s.PushNewMessages();
                if (levelAwards.Count > 0) s.PushProgress();
            }
        });

        OnAccount<RequestTutorialRewards>((s, m) => s.Send(new ResponseTutorialRewards
        {
            ResponseCode = eAccountDataEventCodes.AccountDataEventCodes_None, TutorialRewards = AccountRules.TutorialRewards.ToList(),
        }, m));

        On<RequestReportTutorialProgressAnalytics>((s, m) => Log.Info($"[{s.SessionId}] tutorial analytics map {m.MapID}: {m.Message}"));
    }

    // ---------------------------------------------------------------- inbox and chests

    private static void RegisterAccountInbox()
    {
        OnAccount<RequestPlayerMessages>((s, m) =>
        {
            // The client keeps its inbox for the session and only adds what arrives (RServiceAccount.HandleNewPlayerMessages),
            // so answer with what this session hasn't sent yet: a message pushed at login is not repeated here.
            var fresh = s.Account.Messages.Where(msg => !s._messagesSent.Contains(msg.Id)).ToList();
            foreach (var msg in fresh) s._messagesSent.Add(msg.Id);
            s.Send(new ResponsePlayerMessages { Messages = fresh.Select(AccountMessages.ToNetwork).ToList() }, m);
        });

        OnAccount<RequestStarAwardsEarned>((s, m) => s.PushStars());

        // Claiming a message applies its rewards. A chest message rolls the chest; the PlayerAwardNotification carrying an
        // EventChestAward drives the chest-opening scene (RInventoryMgr.ShowAwards).
        OnAccount<RequestClaimMessageItems>((s, m) =>
        {
            var a = s.Account;
            var msg = a.Messages.FirstOrDefault(x => x.Id == m.PlayerMessageID);
            if (msg == null)
            {
                s.Send(new ResponseClaimMessageItems { PlayerMessageID = m.PlayerMessageID, Status = eClaimMessageItemsStatus.MessageDoesNotExist }, m);
                return;
            }
            var note = new PlayerAwardNotification { StartingLevel = a.Level, StartingXP = a.Xp, RewardPercentage = 100 };
            var shown = AccountMessages.ToNetwork(msg).Items.FirstOrDefault();
            a.Messages.Remove(msg);
            var plain = a.ApplyGrants(msg.Gold, msg.Skulls, msg.Gibs, msg.Items);
            if (msg.ChestGuid != 0)
            {
                var chest = s.OpenChest(msg.ChestGuid);
                chest.Awards.InsertRange(0, plain);
                note.Items.Add(chest);
            }
            else if (shown != null)
            {
                shown.Awards.Clear();
                shown.Awards.AddRange(plain);
                note.Items.Add(shown);
            }
            note.EndingLevel = a.Level;
            note.EndingXP = a.Xp;
            s.SaveAccount();
            s.Send(new ResponseClaimMessageItems { PlayerMessageID = m.PlayerMessageID, Status = eClaimMessageItemsStatus.Success }, m);
            s.Send(note);
            // No PushMessageDeleted: the menu registers no handler for it (warning "There was no handler registered")
            // and already drops the message on ResponseClaimMessageItems Success.
            s.PushAccount();
            s.PushInventory();
            s.PushHeroStats();
            if (a.Keystones.Any(k => k.IsNew)) s.PushKeystones();
        });
    }

    // ---------------------------------------------------------------- keystones

    private static void RegisterAccountKeystones()
    {
        // UIKeystonePurchaseConfirmPanel: reroll replaces the modifiers right away (the panel watches PushPlayerKeystone for
        // a new UpdatedOn); accept only closes the panel.
        OnAccount<RequestKeystoneReroll>((s, m) =>
        {
            var a = s.Account;
            var k = a.Keystones.FirstOrDefault(x => x.Id == m.KeystoneInstanceID && x.Active);
            var tpl = k == null ? null : AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == k.TemplateGuid);
            var st = eKeystoneRerollStatus.Success;
            uint price = (uint)Math.Max(0m, m.Price);   // GUESS: reroll price is whatever the offer listed (client sends it)
            if (k == null) st = eKeystoneRerollStatus.KeystoneNotFound;
            else if (tpl == null || k.RerollsRemaining == 0) st = eKeystoneRerollStatus.KeystoneInvalidForRerolls;
            else if (m.CurrencyType == ePriceCurrencyType.Gold && a.Gold < price) st = eKeystoneRerollStatus.NotEnoughGold;
            else if (m.CurrencyType == ePriceCurrencyType.Skulls && a.Skulls < price) st = eKeystoneRerollStatus.NotEnoughSkulls;
            else if (m.CurrencyType == ePriceCurrencyType.Gibs && a.Gibs < price) st = eKeystoneRerollStatus.NotEnoughGibs;
            if (st == eKeystoneRerollStatus.Success)
            {
                a.TrySpend(m.CurrencyType == ePriceCurrencyType.Gold ? price : 0, m.CurrencyType == ePriceCurrencyType.Skulls ? price : 0,
                    m.CurrencyType == ePriceCurrencyType.Gibs ? price : 0);
                k.Modifiers = AccountKeystones.RollModifiers(tpl, k.Level);
                k.RerollsRemaining--;
                k.UpdatedUtc = DateTime.UtcNow;
                s.SaveAccount();
            }
            s.Send(new ResponseKeystoneReroll { Status = st, RerolledKeystoneID = m.KeystoneInstanceID }, m);
            if (st == eKeystoneRerollStatus.Success) { s.PushAccount(); s.PushKeystones(); }
        });

        OnAccount<RequestAcceptKeystoneRollResult>((s, m) =>
        {
            var k = s.Account.Keystones.FirstOrDefault(x => x.Id == m.KeystoneID);
            if (k != null && k.PendingModifiers != null) { k.Modifiers = k.PendingModifiers; k.PendingModifiers = null; s.SaveAccount(); }
            s.Send(new ResponseAcceptKeystoneRollResult { ResultAccepted = k != null, KeystoneID = m.KeystoneID }, m);
        });
    }
}
