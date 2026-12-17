using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Inventory / currency operations on a PlayerAccount, and conversion to the client's network types.
public static class AccountInventory
{
    public static OwnedItem Find(this PlayerAccount a, ulong guid) => a.Inventory.TryGetValue(guid, out var i) ? i : null;

    public static bool Owns(this PlayerAccount a, ulong guid)
    {
        var i = a.Find(guid);
        return i != null && (i.Owned || i.AlwaysOwned);
    }

    // Adds copies of an item (inventory GUID or card GUID). Returns the entry, or null if the GUID is unknown.
    // Traps/gear/guardians/parts/consumables stack: Count is the number of copies collected (trap copies are the
    // upgrade material, see CraftRecipes.xml). Heroes, skins, dyes, vanity items and unlock items are owned once.
    public static OwnedItem Grant(this PlayerAccount a, ulong guid, uint count = 1, bool markNew = true)
    {
        var def = AccountGameData.ItemOrCard(guid);
        if (def == null)
        {
            Log.Warn($"[account {a.AccountId}] grant of unknown item {guid} ignored");
            return null;
        }
        if (!a.Inventory.TryGetValue(def.Guid, out var item))
        {
            item = new OwnedItem { Guid = def.Guid, Type = def.Type };
            if (def.IsTrap) item.Slots = new List<ulong>(new ulong[SlotCount(def.Guid)]);
            a.Inventory[def.Guid] = item;
        }
        bool single = IsSingleOwnership(def.Type);
        if (!item.Owned || !single)
        {
            if (!item.Owned && markNew) item.New = true;
            item.Owned = true;
            item.Count = single ? 1 : item.Count + Math.Max(count, 1u);
        }
        else if (single)
        {
            // GUESS (searched: the wiki names only surplus tier-7 trap copies and surplus parts as gib sources; chest rolls
            // skip owned single items, so this only triggers on a forced duplicate): duplicate hero/skin/vanity -> gibs.
            a.Gibs += 50 * Math.Max(count, 1u);
        }
        return item;
    }

    public static bool IsSingleOwnership(eInventoryProtoType t) => t is eInventoryProtoType.PlayerCharacter or eInventoryProtoType.Skin
        or eInventoryProtoType.HeroicDye or eInventoryProtoType.Vanity or eInventoryProtoType.UnlockItem or eInventoryProtoType.Weaver
        or eInventoryProtoType.Trait;

    private static int SlotCount(ulong gearGuid) =>
        AccountGameData.TrapsByGear.TryGetValue(gearGuid, out var t) ? Math.Max(t.PartSlots.Length, 4) : 4;

    public static bool TrySpend(this PlayerAccount a, uint gold, uint skulls, uint gibs = 0)
    {
        if (a.Gold < gold || a.Skulls < skulls || a.Gibs < gibs) return false;
        a.Gold -= gold;
        a.Skulls -= skulls;
        a.Gibs -= gibs;
        return true;
    }

    public static InventoryEntry ToEntry(this OwnedItem i)
    {
        var def = AccountGameData.Item(i.Guid);
        bool upgradable = def != null && def.IsTrap;
        var e = new InventoryEntry
        {
            InventoryProtoGUID = i.Guid,
            Count = i.Count,
            IsBanned = false,
            DoesOwn = i.Owned || i.AlwaysOwned,
            InventoryProtoType = i.Type,
            NewItem = i.New,
            AlwaysOwned = i.AlwaysOwned,
            IsUpgradable = upgradable,
            Strength = upgradable ? i.Strength : 0,
        };
        if (upgradable) e.Slots = new List<ulong>(i.Slots);
        return e;
    }

    public static List<InventoryEntry> FullInventory(this PlayerAccount a) =>
        a.Inventory.Values.Select(i => i.ToEntry()).ToList();

    // ---------------------------------------------------------------- award conversion

    // Applies a list of grants and returns the matching award entries (ItemAward etc.) for notifications.
    public static List<BaseAwardEntry> ApplyGrants(this PlayerAccount a, uint gold, uint skulls, uint gibs, IEnumerable<ItemGrant> items, ulong chestGuid = 0)
    {
        var awards = new List<BaseAwardEntry>();
        if (gold > 0) { a.Gold += gold; awards.Add(new GoldCredit { Quantity = gold, HardAwardType = HardAwardTypes.Gold }); }
        if (skulls > 0) { a.Skulls += skulls; awards.Add(new SkullsCredit { Quantity = skulls, HardAwardType = HardAwardTypes.Skulls }); }
        if (gibs > 0) { a.Gibs += gibs; awards.Add(new GibsCredit { Quantity = gibs, HardAwardType = HardAwardTypes.Gibs }); }
        foreach (var g in items ?? Enumerable.Empty<ItemGrant>())
        {
            var item = a.Grant(g.Guid, g.Count);
            if (item == null) continue;
            awards.Add(new ItemAward { AwardInventoryGUID = item.Guid, Quantity = g.Count, TrapStrength = item.Strength, HardAwardType = HardAwardTypes.ItemCredit });
        }
        if (chestGuid != 0)
            awards.Add(new ChestAward { EventChestGUID = chestGuid, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
        return awards;
    }

    // Reads gold/skull/gibs/item grants out of a config award (level unlock, hero level, daily login, mission award...).
    public static (uint gold, uint skulls, uint gibs, uint xp, List<ItemGrant> items, List<ulong> chests) Unpack(BaseAwardItem award)
    {
        uint gold = 0, skulls = 0, gibs = 0, xp = 0;
        var items = new List<ItemGrant>();
        var chests = new List<ulong>();
        if (award == null) return (gold, skulls, gibs, xp, items, chests);
        foreach (var e in award.Awards)
        {
            switch (e)
            {
                case GoldCredit: gold += e.Quantity; break;
                case SkullsCredit: skulls += e.Quantity; break;
                case GibsCredit: gibs += e.Quantity; break;
                case ItemAward ia: items.Add(new ItemGrant(ia.AwardInventoryGUID, Math.Max(ia.Quantity, 1u))); break;
                case StoreOfferPurchaseItem sp: items.Add(new ItemGrant(sp.AwardInventoryGUID, Math.Max(sp.Quantity, 1u))); break;
                case ChestAward ca: for (int n = 0; n < Math.Max(ca.Quantity, 1u); n++) chests.Add(ca.EventChestGUID); break;
                case BaseXP or WinningXP or BonusXP: xp += e.Quantity; break;
                default:
                    switch (e.HardAwardType)
                    {
                        case HardAwardTypes.Gold: gold += e.Quantity; break;
                        case HardAwardTypes.Skulls: skulls += e.Quantity; break;
                        case HardAwardTypes.Gibs: gibs += e.Quantity; break;
                        case HardAwardTypes.XP: xp += e.Quantity; break;
                    }
                    break;
            }
        }
        if (award is EventChestAward eca && eca.EventChestGUID != 0) chests.Add(eca.EventChestGUID);
        if (award is DailyLoginAwardChestItem dl && dl.EventChestGUID != 0 && chests.Count == 0) chests.Add(dl.EventChestGUID);
        return (gold, skulls, gibs, xp, items, chests);
    }

    // PacketPlayerAward (hero level rewards, tutorial rewards) -> grants.
    public static (uint gold, uint skulls, uint xp, List<ItemGrant> items, List<ulong> chests) Unpack(IEnumerable<PacketPlayerAward> awards)
    {
        uint gold = 0, skulls = 0, xp = 0;
        var items = new List<ItemGrant>();
        var chests = new List<ulong>();
        foreach (var p in awards ?? Enumerable.Empty<PacketPlayerAward>())
        {
            switch (p.AwardType)
            {
                case ePlayerAwardType.Gold: gold += (uint)p.Value; break;
                case ePlayerAwardType.Skulls: skulls += (uint)p.Value; break;
                case ePlayerAwardType.XP: xp += (uint)p.Value; break;
                case ePlayerAwardType.CardGUID: items.Add(new ItemGrant(p.Value, 1)); break;
                case ePlayerAwardType.LootTable: chests.Add(p.Value); break;
            }
        }
        return (gold, skulls, xp, items, chests);
    }
}

// Contents of a brand-new account.
public static class AccountStarter
{
    // Vanity: the standard avatar / backplate sets (see AccountRules.StarterVanityIconPrefixes); no titles or badges.
    // Also run at every login: accounts made before the sets existed have avatar/backplate 0, which the menu cannot
    // resolve (RDBPlayerAcct.GetPortraitString / GetBackgroundSprite log "Failed to find portrait/background for ID: 0"
    // on hero select, party bar and post-game; player's output_log). Returns true when something changed.
    public static bool EnsureStarterVanity(PlayerAccount a)
    {
        bool changed = false;
        var vanity = AccountGameData.OfType(eInventoryProtoType.Vanity).Where(v => !v.Internal).ToList();
        foreach (var v in vanity.Where(v => AccountRules.StarterVanityIconPrefixes.Any(p => v.Icon.StartsWith(p, StringComparison.Ordinal))))
            if (a.Find(v.Guid)?.Owned != true) { a.Grant(v.Guid, 1, markNew: false); changed = true; }
        var (avatar, backplate) = DefaultNameplate();
        if (a.Nameplate.Avatar == 0 && avatar != 0) { a.Nameplate.Avatar = avatar; changed = true; }
        if (a.Nameplate.Background == 0 && backplate != 0) { a.Nameplate.Background = backplate; changed = true; }
        return changed;
    }

    // The default avatar and backplate (first standard avatar, Banner_Default); also used for lobby bots.
    public static (ulong Avatar, ulong Backplate) DefaultNameplate()
    {
        var vanity = AccountGameData.OfType(eInventoryProtoType.Vanity).Where(v => !v.Internal).ToList();
        return (vanity.FirstOrDefault(v => v.SubType == "Avatar" && v.Icon.StartsWith(AccountRules.DefaultAvatarIcon, StringComparison.Ordinal))?.Guid ?? 0,
                vanity.FirstOrDefault(v => v.SubType == "Backplate" && v.Icon == AccountRules.DefaultBackplateIcon)?.Guid ?? 0);
    }

    public static void Initialize(PlayerAccount a)
    {
        a.Version = PlayerAccount.CurrentVersion;
        if (a.CreatedUtc == default) a.CreatedUtc = DateTime.UtcNow;
        a.Level = Math.Max(a.Level, 1);
        a.Gold = Math.Max(a.Gold, AccountRules.StartingGold + (AccountRules.ApplyShutdownGrant ? AccountRules.ShutdownGrantGold : 0));
        a.Skulls = Math.Max(a.Skulls, AccountRules.StartingSkulls + (AccountRules.ApplyShutdownGrant ? AccountRules.ShutdownGrantSkulls : 0));
        a.Gibs = Math.Max(a.Gibs, AccountRules.StartingGibs);
        // Release 2.7.1 compensation: a 7-day Battle Pass for all current and future players.
        if (AccountRules.StarterBattlePassDays > 0 && !a.Boosts.Any(b => b.Type == ePlayerBoostType.SurvivalBonus))
            a.Boosts.Add(new PlayerBoostRecord { Type = ePlayerBoostType.SurvivalBonus, ExpiresUtc = DateTime.UtcNow.AddDays(AccountRules.StarterBattlePassDays) });

        foreach (var h in AccountRules.StarterHeroes) a.Grant(h, 1, markNew: false).AlwaysOwned = true;
        foreach (var t in AccountRules.StarterTraps) a.Grant(t, AccountRules.StarterTrapCopies, markNew: false);
        foreach (var g in AccountRules.StarterGear) a.Grant(g, 1, markNew: false);
        foreach (var g in AccountRules.StarterGuardians) a.Grant(g, 1, markNew: false);

        EnsureStarterVanity(a);

        foreach (var h in a.Inventory.Values.Where(i => i.Type == eInventoryProtoType.PlayerCharacter).ToList())
            a.HeroFor(h.Guid);

        if (a.Decks.Count == 0) a.Decks.Add(DefaultDeck(a));

        if (a.Buckets.Count == 0) a.Buckets[1] = new BucketRecord { BucketId = 1, Unlocked = true };
        a.CurrentBucketId = Math.Max(a.CurrentBucketId, 1);
        foreach (var gt in new[] { eGameType.PVEMatchmadeSurvival, eGameType.MatchmadeSabotage, eGameType.MatchmadeChallenge })
            a.Mmr.TryAdd(gt, new MmrRecord());

        a.PrologueComplete |= AccountRules.NewAccountsSkipPrologue;
        if (AccountRules.NewAccountsSkipTutorial) AccountTutorial.MarkNewPlayerTutorialDone(a);
    }

    public static PlayerDeck DefaultDeck(PlayerAccount a)
    {
        var d = new PlayerDeck { Id = a.NextDeckId++, ProtoGuid = AccountRules.PveDeckProto, Name = AccountRules.DefaultDeckName, Icon = AccountRules.DefaultDeckIcon };
        uint slot = 0;
        foreach (var g in AccountRules.StarterGear) d.Slots[slot++] = g;
        slot = 2;
        foreach (var g in AccountRules.StarterGuardians) d.Slots[slot++] = g;
        slot = 4;
        foreach (var t in AccountRules.StarterTraps) d.Slots[slot++] = t;
        return d;
    }

    public static HeroRecord HeroFor(this PlayerAccount a, ulong heroGuid)
    {
        if (!a.Heroes.TryGetValue(heroGuid, out var h))
            a.Heroes[heroGuid] = h = new HeroRecord { HeroCardGuid = heroGuid };
        return h;
    }
}
