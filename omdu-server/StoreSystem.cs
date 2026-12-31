using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// In-game store (gold / skulls / gibs only; real-money and Steam transactions are refused) and chest drop tables.
public static class StoreCatalog
{
    // Offer IDs: 1xxxxxx heroes, 2xxxxxx skins, 3xxxxxx chests, 4xxxxxx consumables, 5xxxxxx misc, 6xxxxxx Chaos Keys.
    public const ulong GoldOfferId = 5000001, BoostOfferId = 5000002;

    // Offer tags the client's store tabs search for (case-insensitive; the client upper-cases them). SOURCE [client]:
    // RStorePageState.GetSearchTagForTabLink ("Featured", "ArtifactOffer" for the Chests tab, card types as
    // CardType.ToString().Substring(1), "CardType_Keystone"), RPremiumShoppeDisplay ("PartsChestOffer", "TrapsChestOffer",
    // "FeaturedPremiumOffer", "PremiumOffer"), UIStoreSurvivalPassPurchasePanel ("PlayerBoostOffer"). The first tag is the
    // tab RFeaturedOffersDisplay/UIContentBox open for an offer.
    public const string TagHeroes = "CardType_Character", TagSkins = "CardType_Skin", TagChests = "ArtifactOffer",
        TagConsumables = "CardType_Consumable", TagKeystones = "CardType_Keystone", TagFeatured = "Featured",
        TagTrapsChest = "TrapsChestOffer", TagPartsChest = "PartsChestOffer", TagPremiumFeatured = "FeaturedPremiumOffer",
        TagPremium = "PremiumOffer", TagBoost = "PlayerBoostOffer";

    // English chest names (the client shows StoreDataOffer.Name as sent; EventChests.xml only has localization keys whose
    // text is not shipped). SOURCE: wiki Chest page / Steam "Chest Guide" (sharedfiles 907776348).
    public static readonly Dictionary<ulong, string> ChestNames = new()
    {
        [1] = "Apprentice Chest", [2] = "War Mage Chest", [3] = "Master Chest", [4] = "Rift Lord Chest",
        [10] = "Traps Chest", [11] = "Parts Chest", [51] = "Grand Vanity Chest", [52] = "Starter Hero Vanity Chest",
    };

    // Sabotage base-deck consumables with unlimited uses that were sold. SOURCE: patch 2.1 ("Bulgod - Purchased in the
    // Store", "Mountain Trolls - Purchased in the Store", "Ogre Spudge Spell - Purchased in the Store"), patch 2.6 ("The
    // purchased guardian potion consumable with unlimited uses"), patch 2.2 adds Guardian Potion, Minion Stealth, Satyrs
    // and Pride Hunters to the base deck (no achievement unlocks them, unlike the 2.1 achievement list), all via
    // games.softpedia.com changelog. Prices: GUESS (searched: not published), priced like a 6000-skull hero tier.
    public static readonly ulong[] InfiniteConsumableOffers = { 102205, 102211, 102218, 102222, 102219, 102209, 102210 };
    public const uint InfiniteConsumableGold = 500, InfiniteConsumableSkulls = 4000;

    // Chaos Keys (keystone templates, tier 1) in the store for Gold and in the Premium Shoppe for Gibs. SOURCE: patch 2.2
    // "Chaos Keys can be ... [bought] via the Premium Shoppe and store", patch 2.4 "Purchased Chaos Keys can now be
    // re-rolled for whatever currency they are purchased with (gibs or gold)". Prices and reroll prices: GUESS (searched).
    public const uint KeystoneGoldPrice = 100, KeystoneGibsPrice = 1000;            // x bucket number
    public static readonly uint[] KeystoneRerollGold = { 25, 50, 75 }, KeystoneRerollGibs = { 250, 500, 750 };   // reroll 1..3

    // Premium Shoppe skins (5-star dragon skins, SourceMask 0). SOURCE: patch 2.2 "Dragon Tamer Ivy and Dragon Ward Hogarth
    // (Premium Shoppe Skins)"; the three older 5-star dragon skins (Dragon Slayer, Dragon Charmer, Dragon Thrall) are the
    // same set: GUESS. Price: GUESS (searched), between one and two Traps Chests.
    public static readonly ulong[] PremiumSkins = { 102448, 102449, 102226, 102227, 102228 };
    public const uint PremiumSkinGibs = 6000;

    // Premium Shoppe avatars and backgrounds (IconName "Avatar_Premium_*" / "Banner_Premium_*") for Gibs. SOURCE: patch 2.1
    // "Additional avatars and backgrounds are available in the Premium Shoppe" (RPremiumShoppeDisplay lists PremiumOffer
    // vanity items). Prices: GUESS (searched).
    public const uint PremiumAvatarGibs = 500, PremiumBackplateGibs = 1000;

    private static List<StoreDataOffer> _offers;
    public static List<StoreDataOffer> Offers => _offers ??= Build();

    // Offer names are shown exactly as sent (RDBOffer/RDBSaleItem take StoreDataLocalizedContent.LocalizedString, no
    // Localization.Get) [client]. When the player's own localization table is readable (LocTable), use the client's
    // text for the card ("Card_{CardGUID}_Name", CardDatabase.xml CardDisplayName) or chest ("EventChest_{GUID}_Name",
    // EventChests.xml Name); otherwise the English names below / from the DataMap.
    private static string NameOf(ItemDef d) => d.CardGuid != 0 ? LocTable.Text($"Card_{d.CardGuid}_Name", d.DisplayName) : d.DisplayName;
    public static string ChestName(ulong chest) =>
        LocTable.Text($"EventChest_{chest}_Name", ChestNames.TryGetValue(chest, out var n) ? n : $"Chest {chest}");

    private static StoreDataLocalizedContent Text(string s) => new() { Locale = "en", LocalizedString = s ?? string.Empty };

    private static StoreDataOffer Offer(ulong id, string name, IEnumerable<string> tags, StoreDataSaleItem sale, uint gold, uint skulls, uint gibs = 0, string image = "")
    {
        var o = new StoreDataOffer
        {
            OfferID = id, Name = Text(name), Description = Text(string.Empty), Tags = tags.ToList(),
            OfferAvailability = new StoreDataDateRange { StartDate = string.Empty, EndDate = string.Empty },
            DiscountOfferAvailability = new StoreDataDateRange { StartDate = string.Empty, EndDate = string.Empty },
            ImageName = image ?? string.Empty,
        };
        o.SaleItems.Add(sale);
        if (gold > 0) o.Prices.Add(new StoreDataPrice { CurrencyType = ePriceCurrencyType.Gold, Amount = gold });
        if (skulls > 0) o.Prices.Add(new StoreDataPrice { CurrencyType = ePriceCurrencyType.Skulls, Amount = skulls });
        if (gibs > 0) o.Prices.Add(new StoreDataPrice { CurrencyType = ePriceCurrencyType.Gibs, Amount = gibs });
        return o;
    }

    private static StoreDataSaleItem ItemSale(ItemDef d, uint count = 1) => new()
    {
        Name = Text(NameOf(d)), Description = Text(string.Empty), ItemGUID = d.Guid, CardGUID = d.CardGuid, Count = count,
        FounderLevel = string.Empty,
    };

    private static StoreDataSaleItem ChestSale(ulong chest) => new()
    {
        Name = Text(ChestName(chest)), Description = Text(string.Empty),
        EventChestGUID = chest, Count = 1, FounderLevel = string.Empty,
    };

    public static string[] ChestTagsFor(ulong chest) => chest switch
    {
        10 => new[] { TagTrapsChest },
        11 => new[] { TagPartsChest },
        // GUESS: the four survival chests also on the Featured page (live featured content was server-side and is lost).
        >= 1 and <= 4 => new[] { TagChests, TagFeatured },
        _ => new[] { TagChests },
    };

    private static List<StoreDataOffer> Build()
    {
        var list = new List<StoreDataOffer>();
        ulong n = 0;
        // Heroes: every playable hero has an offer (starter heroes show as owned); RHeroOffersDisplay hangs each hero's
        // skin offers under its hero offer, so a hero without an offer would hide its skins. Order: DataMap (GUESS).
        foreach (var h in AccountGameData.OfType(eInventoryProtoType.PlayerCharacter).Where(h => !h.Internal))
        {
            var (hg, hs) = AccountRules.HeroPrices.TryGetValue(h.Guid, out var hp) ? hp : (AccountRules.HeroGoldPrice, AccountRules.HeroSkullPrice);
            list.Add(Offer(1000000 + ++n, NameOf(h), new[] { TagHeroes }, ItemSale(h), hg, hs));
        }
        // Skins: only those flagged store-purchasable (SourceMask bit 0). The others came from vanity/event chests,
        // promotions or the Premium Shoppe.
        n = 0;
        foreach (var s in AccountGameData.OfType(eInventoryProtoType.Skin).Where(s => !s.Internal && s.Linked != 0 && s.CardGuid != 0 && s.Has(AccountSource.StoreGold)))
            list.Add(Offer(2000000 + ++n, NameOf(s), new[] { TagSkins }, ItemSale(s), AccountRules.SkinGoldPrice, 0));
        foreach (var g in PremiumSkins)
        {
            var s = AccountGameData.Item(g);
            if (s != null) list.Add(Offer(2000000 + ++n, NameOf(s), new[] { TagPremiumFeatured }, ItemSale(s), 0, 0, PremiumSkinGibs));
        }
        foreach (var (chest, price) in AccountRules.ChestPrices.OrderBy(c => c.Key))
            list.Add(Offer(3000000 + chest, ChestName(chest), ChestTagsFor(chest),
                ChestSale(chest), price.gold, price.skulls, price.gibs));
        n = 0;
        foreach (var c in AccountGameData.OfType(eInventoryProtoType.Consumable).Where(c => c.Has(AccountSource.StoreGold) && !c.Internal))
            list.Add(Offer(4000000 + ++n, NameOf(c), new[] { TagConsumables }, ItemSale(c), 0, AccountRules.ConsumableSkullPrice));
        foreach (var g in InfiniteConsumableOffers)
        {
            var c = AccountGameData.Item(g);
            if (c != null) list.Add(Offer(4000000 + ++n, NameOf(c), new[] { TagConsumables }, ItemSale(c), InfiniteConsumableGold, InfiniteConsumableSkulls));
        }
        n = 0;
        foreach (var v in AccountGameData.OfType(eInventoryProtoType.Vanity).Where(v => !v.Internal &&
                     (v.Icon.StartsWith("Avatar_Premium_", StringComparison.Ordinal) || v.Icon.StartsWith("Banner_Premium_", StringComparison.Ordinal))))
            list.Add(Offer(5100000 + ++n, string.IsNullOrEmpty(v.DisplayName) ? (v.SubType == "Avatar" ? "Avatar" : "Background") : v.DisplayName, new[] { TagPremium }, ItemSale(v), 0, 0, v.SubType == "Avatar" ? PremiumAvatarGibs : PremiumBackplateGibs));
        // Gold was only sold for real money (no in-game conversion existed), so there is no "GoldOffer" here.
        ulong bp = 0;
        foreach (var (days, gold) in AccountRules.BattlePassOffers)
            list.Add(Offer(BoostOfferId + bp++, "Battle Pass", new[] { TagBoost },
                new StoreDataSaleItem { Name = Text("Battle Pass"), Description = Text(string.Empty), BoostType = ePlayerBoostType.SurvivalBonus, BoostDurationDays = days, Count = 1, FounderLevel = string.Empty }, gold, 0));
        // Chaos Keys, one per difficulty, in bucket order: Gold in the store, Gibs in the Premium Shoppe.
        n = 0;
        foreach (var t in AccountGameData.KeystoneTemplates.OrderBy(t => t.BucketId))
        {
            var d = AccountGameData.Item(t.Guid);
            if (d == null) continue;
            uint scale = (uint)Math.Clamp(t.BucketId, 1ul, 4ul);
            var gold = Offer(6000000 + ++n, NameOf(d), new[] { TagKeystones }, ItemSale(d), KeystoneGoldPrice * scale, 0);
            var gibs = Offer(6000000 + ++n, NameOf(d), new[] { TagPremium }, ItemSale(d), 0, 0, KeystoneGibsPrice * scale);
            for (int r = 0; r < KeystoneRerollGold.Length; r++)
            {
                gold.KeystoneRerollData.Add(new KeystoneRerollDataForNetwork { RerollCount = (uint)r + 1,
                    Prices = { new StoreDataPrice { CurrencyType = ePriceCurrencyType.Gold, Amount = KeystoneRerollGold[r] * scale } } });
                gibs.KeystoneRerollData.Add(new KeystoneRerollDataForNetwork { RerollCount = (uint)r + 1,
                    Prices = { new StoreDataPrice { CurrencyType = ePriceCurrencyType.Gibs, Amount = KeystoneRerollGibs[r] * scale } } });
            }
            list.Add(gold);
            list.Add(gibs);
        }
        return list;
    }

    public static StoreDataOffer Find(ulong id) => Offers.FirstOrDefault(o => o.OfferID == id);

    // Items bought once and kept (no copies): heroes, skins, ... and the unlimited-use Sabotage consumables.
    public static bool IsSingleOwnership(ItemDef d) => d != null && (AccountInventory.IsSingleOwnership(d.Type) || d.Infinite);
}

// Chest contents. Pools come from the client's DataMap SourceMask bits (ContentSource): chest N (1-5) holds items flagged
// for battleground bucket N (bucket GUIDs 1-4 per ContentSourceHelpers; chest 5 reuses bucket 4). Card counts and
// copy quantities are GUESS (searched: drop rates were never published). Item counts per chest: SOURCE wiki
// https://orcsmustdieunchained.fandom.com/wiki/Chest (Apprentice 2, War Mage 3, Master 4, Rift Lord 5; hero victory
// chests 50/100/150/200 Skulls and one item fewer except Apprentice; Traps/Parts Chest 1000 Skulls + two rare-or-better
// draws; Chaos Trials chests 25/50/75/100 Skulls x level and 2/3/4/5 items).
public static class StoreChests
{
    private static readonly Random Rng = new();

    public sealed class Roll
    {
        public uint Skulls, Gibs;
        public List<ItemGrant> Items = new();
        public List<ulong> Keystones = new();   // granted keystone IDs
    }

    private static readonly eInventoryProtoType[] CardTypes =
        { eInventoryProtoType.Gear, eInventoryProtoType.Guardian, eInventoryProtoType.Trait, eInventoryProtoType.Part };

    private static List<ItemDef> Pool(Func<ItemDef, bool> filter, params eInventoryProtoType[] types) =>
        AccountGameData.Items.Where(i => !i.Internal && i.CardGuid != 0 && types.Contains(i.Type) && filter(i)).ToList();

    // Copies per drop by rarity (CardDatabase NumStars: 1 common .. 4 epic). Upgrade recipes need 100/50/15/1 copies
    // for tier 2 at rarity 1/2/3/4, so drops are scaled to match.
    private static uint Copies(ItemDef d) => AccountInventory.IsSingleOwnership(d.Type) ? 1u : d.Stars switch
    {
        <= 1 => (uint)Rng.Next(10, 26),
        2 => (uint)Rng.Next(5, 13),
        3 => (uint)Rng.Next(2, 6),
        _ => 1u,
    };

    // Lower rarity is more likely (weights 50/30/15/5).
    // minStars: mod mode's guarantee for the first card of a chest (ProgressMod.GuaranteedStars), 0 = none.
    private static ItemDef Pick(List<ItemDef> pool, PlayerAccount a, int minStars = 0)
    {
        for (; minStars > 0; minStars--)
        {
            var good = pool.Where(d => d.Stars >= minStars && !(AccountInventory.IsSingleOwnership(d.Type) && a.Owns(d.Guid))).ToList();
            if (good.Count > 0) { pool = good; break; }
        }
        if (pool.Count == 0) return null;
        int Weight(ItemDef d) => (d.Stars <= 1 ? 50 : d.Stars == 2 ? 30 : d.Stars == 3 ? 15 : 5) * (AccountInventory.IsSingleOwnership(d.Type) && a.Owns(d.Guid) ? 0 : 1) * ProgressMod.CardWeight(a, d);
        int total = pool.Sum(Weight);
        if (total == 0) return pool[Rng.Next(pool.Count)];
        int roll = Rng.Next(total);
        return pool.First(d => (roll -= Weight(d)) < 0);
    }

    // Skins flagged Chest_Vanity plus each hero's first dye; chest 52 only for the three starter heroes.
    public static List<ItemDef> VanityChestPool(ulong chest)
    {
        var heroes = chest == 52 ? AccountRules.StarterHeroes : null;
        return AccountGameData.Items.Where(i => !i.Internal && (heroes == null || heroes.Contains(i.Linked)) &&
            (i.Type == eInventoryProtoType.Skin && i.CardGuid != 0 && i.Has(AccountSource.VanityChest) ||
             i.Type == eInventoryProtoType.HeroicDye && i.SubType == "1")).ToList();
    }

    // What the store's chest-contents popup lists (ResponseEventChestContents) for the store and vanity chests whose pools
    // are built here; the four survival chests keep ConfigData's SourceMask lists.
    public static IEnumerable<(ulong chest, IEnumerable<ulong> items)> DisplayContents()
    {
        const AccountSource anyBucket = AccountSource.Bucket1 | AccountSource.Bucket2 | AccountSource.Bucket3 | AccountSource.Bucket4;
        yield return (10, Pool(i => i.IsTrap && (i.SourceMask & (uint)anyBucket) != 0 && i.Stars >= 2, eInventoryProtoType.Gear).Select(i => i.Guid));
        yield return (11, Pool(i => (i.SourceMask & (uint)anyBucket) != 0 && i.Stars >= 2, eInventoryProtoType.Part).Select(i => i.Guid));
        foreach (ulong c in new ulong[] { 51, 52, 53 }) yield return (c, VanityChestPool(c).Select(i => i.Guid));
    }

    public static Roll Open(PlayerAccount a, ulong chest)
    {
        var r = new Roll();
        List<ItemDef> pool;
        int cards;
        if (chest >= 1 && chest <= 7 || chest >= 201 && chest <= 204)
        {
            int bucket = (int)Math.Clamp(chest > 200 ? chest - 200 : chest, 1, 4);
            var bit = (AccountSource)(1u << (2 + bucket));
            pool = Pool(i => i.Has(bit), CardTypes);
            bool heroChest = chest > 200;
            cards = 1 + bucket;                                    // 2/3/4/5
            if (heroChest) { cards = Math.Max(2, cards - 1); r.Skulls = (uint)(50 * bucket); }   // 2/2/3/4 + 50..200 skulls
        }
        else if (chest == 10 || chest == 11)
        {
            // Premium Shoppe chests: "two rare-or-better draws" plus 1000 Skulls [wiki Chest]. Pools by the chest names: traps
            // (Traps Chest) or trap parts (Parts Chest) that drop from any survival chest (bucket bits), rarity 2+. The
            // unnamed SourceMask bits 12/13 sit on old and new items alike (trinkets, traits, guardians), so they are not
            // chest pools. GUESS (searched: per-chest lists were never published).
            const AccountSource anyBucket = AccountSource.Bucket1 | AccountSource.Bucket2 | AccountSource.Bucket3 | AccountSource.Bucket4;
            pool = chest == 10
                ? Pool(i => i.IsTrap && (i.SourceMask & (uint)anyBucket) != 0 && i.Stars >= 2, eInventoryProtoType.Gear)
                : Pool(i => (i.SourceMask & (uint)anyBucket) != 0 && i.Stars >= 2, eInventoryProtoType.Part);
            cards = 2;
            r.Skulls = 1000;
        }
        else if (chest >= 51 && chest <= 58)
        {
            // Vanity chests hold "a skin or dye" [Release 1.6 notes]; avatars/backgrounds came later with the Premium Shoppe
            // [patch 2.1], so they are not in here. Grand Vanity Chest: "one skin and one dye for each hero"; Starter Hero
            // Vanity Chest (52): "two skins and one dye each for Maximilian, Gabriella, and Blackpaw" [Steam "Chest Guide"].
            pool = VanityChestPool(chest);
            cards = 1;   // SOURCE: Steam "Chest Guide" (sharedfiles 907776348): "Each vanity chest gives one item"
        }
        else if (chest >= 4101 && chest <= 4412)
        {
            // Keystone chests (EventChests.xml): 41xx apprentice, 42xx war mage, 43xx master, 44xx rift lord; last two digits = level.
            int tier = (int)(chest / 100 % 10), level = (int)(chest % 100);
            var tpl = AccountGameData.KeystoneTemplates.OrderBy(t => t.BucketId).ElementAtOrDefault(tier - 1) ?? AccountGameData.KeystoneTemplates.First();
            r.Keystones.Add(AccountKeystones.Grant(a, tpl.Guid, level).Id);
            r.Skulls = (uint)(25 * tier * level);                 // 25/50/75/100 x level
            pool = Pool(i => i.Has((AccountSource)(1u << (2 + Math.Clamp(tier, 1, 4)))), CardTypes);
            cards = 1 + Math.Clamp(tier, 1, 4);                    // 2/3/4/5
        }
        else if (chest >= 5011 && chest <= 5018)
        {
            pool = Pool(i => i.Has(AccountSource.Sabotage), eInventoryProtoType.Consumable);
            cards = chest % 2 == 0 ? 3 : 2;
        }
        else
        {
            // Event / limited-time chests (200, 250-306, 12345...): event and promotional skins.
            pool = Pool(i => i.Has(AccountSource.EventChest) || i.Has(AccountSource.Promotional), eInventoryProtoType.Skin);
            if (pool.Count == 0) pool = Pool(i => i.Has(AccountSource.Bucket1), CardTypes);
            cards = 2;
        }
        bool cardChest = chest is >= 1 and <= 7 or >= 201 and <= 204 or 10 or 11 or >= 4101 and <= 4412;
        int guaranteed = cardChest ? ProgressMod.GuaranteedStars(a) : 0, best = 0;
        for (int c = 0; c < cards; c++)
        {
            var d = Pick(pool, a, c == 0 ? guaranteed : 0);
            if (d == null) break;
            best = Math.Max(best, d.Stars);
            var existing = r.Items.FirstOrDefault(i => i.Guid == d.Guid);
            if (existing != null) existing.Count += Copies(d);
            else r.Items.Add(new ItemGrant(d.Guid, Copies(d)));
        }
        if (cardChest) ProgressMod.OnCardChest(a, best);
        return r;
    }
}

public sealed partial class ClientSession
{
    private static void RegisterStore()
    {
        On<RequestStoreData>((s, m) => s.Send(new ResponseStoreData { Offers = StoreCatalog.Offers.Select(o => s.PersonalizeOffer(o)).ToList() }, m));
        On<RequestPushPlayerRotatingStore>((s, m) => s.Send(new PushPlayerRotatingStore(), m));

        On<RequestVirtualCurrencyTransaction>((s, m) =>
        {
            var entry = s.Purchase(m.OfferID, m.CurrencyType, Math.Max(1, m.Quantity), m.Price, m.LimitedTimeOfferID);
            s.Send(new ResponseVirtualCurrencyTransaction { Transactions = { entry } }, m);
        });

        // Real-money purchases: there is no payment backend.
        On<RequestStoreTransaction>((s, m) => s.Send(new ResponseStoreTransaction { OfferID = m.OfferID, StoreCheckoutURL = string.Empty, Status = eStoreTransactionRequestStatus.OfferInvalid }, m));
        On<RequestInitiateSteamTransaction>((s, m) => s.Send(new ResponseInitiateSteamTransaction { Status = eStoreTransactionRequestStatus.OfferInvalid }, m));
        On<RequestFinalizeSteamTransaction>((s, m) => s.Send(new ResponseFinalizeSteamTransaction { TransactionID = m.TransactionID, Status = eStoreTransactionRequestStatus.Failure }, m));
    }

    private StoreDataOffer PersonalizeOffer(StoreDataOffer o)
    {
        o.HasBeenPurchased = Account.PurchasedOffers.Contains(o.OfferID) && o.SaleItems.All(si => si.ItemGUID != 0 && Account.Owns(si.ItemGUID));
        return o;
    }

    private VirtualCurrencyTransactionResponseEntry Purchase(ulong offerId, ePriceCurrencyType currency, int quantity, decimal clientPrice, ulong ltoId)
    {
        var a = Account;
        var entry = new VirtualCurrencyTransactionResponseEntry { OfferID = offerId, Status = eVirtualCurrencyTransactionStatus.Success };
        var offer = StoreCatalog.Find(offerId);
        var price = offer?.Prices.FirstOrDefault(p => p.CurrencyType == currency);
        if (offer == null || price == null) { entry.Status = eVirtualCurrencyTransactionStatus.OfferInvalid; return entry; }
        if (clientPrice != 0 && clientPrice != price.Amount) { entry.Status = eVirtualCurrencyTransactionStatus.OfferPriceMismatch; return entry; }
        bool singleItem = offer.SaleItems.Any(si => si.ItemGUID != 0 && StoreCatalog.IsSingleOwnership(AccountGameData.Item(si.ItemGUID)));
        var keystone = offer.SaleItems.Select(si => AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == si.ItemGUID)).FirstOrDefault(t => t != null);
        // Chaos Keys: one at a time (UIPurchasePanel2 expects one KeystoneGrantEntry), only for an unlocked difficulty
        // (UIPremiumShoppeKeystoneOffer / UIContentBoxStoreKeystone show the offer locked otherwise).
        if (keystone != null && !(a.Buckets.TryGetValue(keystone.BucketId, out var kb) && kb.Unlocked)) { entry.Status = eVirtualCurrencyTransactionStatus.OfferInvalid; return entry; }
        if (singleItem || keystone != null) quantity = 1;
        if (singleItem && offer.SaleItems.All(si => si.ItemGUID == 0 || a.Owns(si.ItemGUID))) { entry.Status = eVirtualCurrencyTransactionStatus.OfferQuantityExceeded; return entry; }

        uint cost = (uint)price.Amount * (uint)quantity;
        uint gold = currency == ePriceCurrencyType.Gold ? cost : 0, skulls = currency == ePriceCurrencyType.Skulls ? cost : 0, gibs = currency == ePriceCurrencyType.Gibs ? cost : 0;
        if (!a.TrySpend(gold, skulls, gibs))
        {
            entry.Status = currency switch
            {
                ePriceCurrencyType.Gold => eVirtualCurrencyTransactionStatus.NotEnoughGold,
                ePriceCurrencyType.Gibs => eVirtualCurrencyTransactionStatus.NotEnoughGibs,
                _ => eVirtualCurrencyTransactionStatus.NotEnoughSkulls,
            };
            return entry;
        }

        var purchase = new StoreVirtualCurrencyPurchase { OfferID = offerId };
        if (gold > 0) purchase.Awards.Add(new GoldDebit { Quantity = gold, HardAwardType = HardAwardTypes.DebitGold });
        if (skulls > 0) purchase.Awards.Add(new SkullsDebit { Quantity = skulls, HardAwardType = HardAwardTypes.DebitSkulls });
        if (gibs > 0) purchase.Awards.Add(new GibsDebit { Quantity = gibs, HardAwardType = HardAwardTypes.DebitGibs });
        bool messages = false, keystoneBought = false;
        foreach (var si in offer.SaleItems)
        {
            uint count = Math.Max(si.Count, 1u) * (uint)quantity;
            if (keystone != null && si.ItemGUID == keystone.Guid)
            {
                var ks = AccountKeystones.Grant(a, keystone.Guid, 1);
                purchase.Awards.Add(new KeystoneGrantEntry
                {
                    KeystoneDetailID = ks.Id, TemplateProtoGUID = ks.TemplateGuid, Level = ks.Level, MapGUID = ks.MapGuid,
                    LivesStarting = ks.LivesStarting, LivesRemaining = ks.LivesRemaining, RerollsRemaining = ks.RerollsRemaining,
                    ModifierGUIDs = new List<ulong>(ks.Modifiers), Quantity = 1, HardAwardType = HardAwardTypes.KeystoneGrant,
                });
                keystoneBought = true;
            }
            else if (si.ItemGUID != 0)
            {
                var item = a.Grant(si.ItemGUID, count);
                if (item?.Type == eInventoryProtoType.PlayerCharacter) a.HeroFor(item.Guid);
                purchase.Awards.Add(new StoreOfferPurchaseItem { AwardInventoryGUID = si.ItemGUID, Quantity = count, HardAwardType = HardAwardTypes.ItemCredit });
            }
            else if (si.EventChestGUID != 0)
            {
                // Bought chests land in the inbox and are opened from there (UIInventoryPanel -> RequestClaimMessageItems).
                for (int i = 0; i < quantity; i++) AccountMessages.Add(a, "Store", offerId, 0, chestGuid: si.EventChestGUID);
                purchase.Awards.Add(new ChestAward { EventChestGUID = si.EventChestGUID, Quantity = (uint)quantity, HardAwardType = HardAwardTypes.EventChest });
                messages = true;
            }
            else if (si.BoostType != ePlayerBoostType.None)
            {
                var b = a.Boosts.FirstOrDefault(x => x.Type == si.BoostType);
                if (b == null) a.Boosts.Add(b = new PlayerBoostRecord { Type = si.BoostType, ExpiresUtc = DateTime.UtcNow });
                if (b.ExpiresUtc < DateTime.UtcNow) b.ExpiresUtc = DateTime.UtcNow;
                b.ExpiresUtc = b.ExpiresUtc.AddDays(Math.Max(si.BoostDurationDays, 1u) * (uint)quantity);
                purchase.Awards.Add(new PlayerBoostAwardEntry { BoostType = si.BoostType, Days = si.BoostDurationDays, Quantity = 1, HardAwardType = HardAwardTypes.PlayerBoost });
            }
            else if (si.CurrencyType == eOfferEntryCurrencyType.Gold) { a.Gold += count; purchase.Awards.Add(new StoreOfferPurchaseGold { Quantity = count, HardAwardType = HardAwardTypes.Gold }); }
            else if (si.CurrencyType == eOfferEntryCurrencyType.Skulls) { a.Skulls += count; purchase.Awards.Add(new StoreOfferPurchaseSkulls { Quantity = count, HardAwardType = HardAwardTypes.Skulls }); }
            else if (si.CurrencyType == eOfferEntryCurrencyType.Gibs) { a.Gibs += count; purchase.Awards.Add(new GibsCredit { Quantity = count, HardAwardType = HardAwardTypes.Gibs }); }
        }
        a.PurchasedOffers.Add(offerId);
        SaveAccount();

        entry.Notification = new PlayerAwardNotification
        {
            Items = { purchase }, SpentCurrency = currency, SpentCost = cost, OfferID = offerId, LimitedTimeOfferID = ltoId,
            StartingLevel = a.Level, EndingLevel = a.Level, StartingXP = a.Xp, EndingXP = a.Xp,
        };
        PushAccount();
        PushInventory();
        if (offer.SaleItems.Any(si => si.BoostType != ePlayerBoostType.None)) PushBoosts();
        if (offer.SaleItems.Any(si => AccountGameData.Item(si.ItemGUID)?.Type == eInventoryProtoType.PlayerCharacter)) PushHeroStats();
        if (messages) PushNewMessages();
        if (keystoneBought) PushKeystones();
        return entry;
    }

    // Opens a chest for this player right now (used by message claims; also usable by other areas).
    // Returns the EventChestAward that drives the client's chest-opening scene.
    public EventChestAward OpenChest(ulong chestGuid)
    {
        var roll = StoreChests.Open(Account, chestGuid);
        AchievementSystem.Count(Account, AchievementSystem.CChestsOpened);
        var award = new EventChestAward { EventChestGUID = chestGuid };
        award.Awards.AddRange(Account.ApplyGrants(0, roll.Skulls, roll.Gibs, roll.Items));
        foreach (var k in roll.Keystones)
        {
            var ks = Account.Keystones.First(x => x.Id == k);
            award.Awards.Add(new KeystoneGrantEntry
            {
                KeystoneDetailID = ks.Id, TemplateProtoGUID = ks.TemplateGuid, Level = ks.Level, MapGUID = ks.MapGuid,
                LivesStarting = ks.LivesStarting, LivesRemaining = ks.LivesRemaining, RerollsRemaining = ks.RerollsRemaining,
                ModifierGUIDs = new List<ulong>(ks.Modifiers), Quantity = 1, HardAwardType = HardAwardTypes.KeystoneGrant,
            });
        }
        return award;
    }
}
