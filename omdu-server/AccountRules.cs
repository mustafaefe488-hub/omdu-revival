using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Tunable rules of the account area, and the hooks through which it reads the static game config.
//
// The config area (Handlers.Config.cs / ConfigData*.cs) owns the tables the client receives (level curve, level unlocks,
// hero level rewards, daily login rewards, tutorial rewards, campaigns, buckets, trap tiers, achievements). The account
// area must apply the SAME tables when it grants progress, so every table below is a settable property. Wire them once at
// startup to the config area's lists, e.g.  AccountRules.LevelCurve = ConfigData.LevelCurve;  Until wired, the defaults
// below (marked GUESS) are used.
public static class AccountRules
{
    // ---------------------------------------------------------------- config hooks (wire to the config area)

    public static IReadOnlyList<PacketLevelCurveEntry> LevelCurve { get; set; } = DefaultLevelCurve();
    public static IReadOnlyList<PacketLevelUnlock> LevelUnlocks { get; set; } = Array.Empty<PacketLevelUnlock>();
    public static IReadOnlyList<PacketHeroLevelReward> HeroLevelRewards { get; set; } = DefaultHeroLevels();
    public static IReadOnlyList<PacketDailyLoginPeriodEntry> DailyLoginRewards { get; set; } = DefaultDailyLogin();
    public static IReadOnlyList<PacketTutorialRewards> TutorialRewards { get; set; } = Array.Empty<PacketTutorialRewards>();
    public static IReadOnlyList<PacketCampaign> Campaigns { get; set; } = Array.Empty<PacketCampaign>();
    public static IReadOnlyList<PacketBattlegroundBucket> Buckets { get; set; } = DefaultBuckets();
    public static IReadOnlyList<TrapTier> TrapTiers { get; set; } = DefaultTrapTiers();
    public static IReadOnlyList<AchievementProtoForNetwork> Achievements { get; set; } = Array.Empty<AchievementProtoForNetwork>();
    public static PacketChallenge ActiveChallenge { get; set; }

    // ---------------------------------------------------------------- new player experience

    // Live 2.6+: "the prologue was removed for new players; the tutorial launches automatically on first login"
    // (patch notes). The client still enforces campaign 1, so new accounts get every campaign-1 mission marked completed.
    public static bool NewAccountsSkipPrologue { get; set; } = true;

    // If true, new accounts also skip the auto-launched survival tutorial (handy when the game client cannot launch).
    // Live behaviour is false.
    public static bool NewAccountsSkipTutorial { get; set; } = false;

    // ---------------------------------------------------------------- starting account

    // Currencies (client: SoftCurrency = Skulls, shown with the skull icon and spent on upgrades / heroes;
    // HardCurrency = Gold, the premium currency; Gibs from surplus tier-7 copies and parts).
    // SOURCE: https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics ("Currencies"), client RNavPanel2 / UIPurchasePanel2.
    // SOURCE: Release 2.7.1 notes (steamcommunity.com/app/427270/announcements, Mar 20 2018): "all current and future
    // players will receive 9,000 Skulls and a seven (7) day Battle Pass".
    public const uint StartingSkulls = 9000;
    public const uint StarterBattlePassDays = 7;
    // GUESS (searched wiki, Steam news, forums): no other starting currency is documented; a fresh account had none.
    public const uint StartingGold = 0;
    public const uint StartingGibs = 0;
    // SOURCE: "Ceasing Operations" (Jan 7 2019, steamcommunity.com/app/427270/announcements): players who log in get "a
    // substantial free grant of hard and soft currencies"; amount per player report: "yesterday i got 1m gold and 1m
    // skulls" (steamcommunity.com/app/427270/discussions/1/1741104717713786422/, Jan 9 2019). This was the live state of
    // the final months; set ApplyShutdownGrant = false to play the pre-shutdown economy instead.
    public static bool ApplyShutdownGrant { get; set; } = false;
    public const uint ShutdownGrantGold = 1_000_000, ShutdownGrantSkulls = 1_000_000;

    // SOURCE: Release 1.6 notes (steamcommunity.com/app/427270/discussions/3/152390648081219056/): "All players now own
    // Maximilian, Gabriella, and Blackpaw. There is no longer a free hero rotation, but additional heroes can be
    // purchased from the store with either gold or skulls." Also EventChests.xml chest 52 "Starter Hero Vanity Chest"
    // holds skins for exactly these three (Steam "Chest Guide", sharedfiles 907776348).
    public static readonly ulong[] StarterHeroes = { 100005 /*Maximilian*/, 100004 /*Gabriella*/, 100000 /*Blackpaw*/ };

    // Starter traps/gear/guardian: exactly the items flagged with SourceMask bit 11 in DataMap, which form a full
    // 7-trap default deck (Arrow Wall, Floor Spikes, Push Trap, Ice Vent, Shock Zapper, Barricade, Wall Charger),
    // plus Vegetable of Mending (gear) and Lion Guardian. Floor Spikes' gear entry lacks the bit, its trap entry has it.
    public static readonly ulong[] StarterTraps = { 100036, 100040, 100090, 100092, 100093, 100454, 100571 };
    public static readonly ulong[] StarterGear = { 100344 };
    public static readonly ulong[] StarterGuardians = { 100953 };
    public const uint StarterTrapCopies = 1;    // GUESS (searched wiki/forums: starter trap card counts not documented)

    // Starting avatars / backplates, by the DataMap IconName families: "Avatar_Standard_*", "Banner_Default",
    // "Banner_Starter_*" and "Banner_Standard_*" are the base sets; "*_Premium_*" were sold in the Premium Shoppe [patch
    // 2.1 "Additional avatars and backgrounds are available in the Premium Shoppe"]; Summer/Winter/WuXing came from events;
    // titles and badges were earned (achievements, founders, community roles) and "Vanity_Test_*" titles are test data.
    // GUESS (searched: not documented) that the whole Standard/Starter family was owned from the start.
    public static readonly string[] StarterVanityIconPrefixes = { "Avatar_Standard_", "Banner_Default", "Banner_Starter_", "Banner_Standard_" };
    public const string DefaultAvatarIcon = "Avatar_Standard_", DefaultBackplateIcon = "Banner_Default";

    // ---------------------------------------------------------------- decks (DataMap ProtoDeck 100883, PvE)

    public const ulong PveDeckProto = 100883;
    // SOURCE: patch 2.2 (Jun 2017) "We have increased the maximum number of loadouts to 14 (from 8)"; the client's DataMap
    // ProtoDeck 100883 has MaxPlayerDecks 14 and RDeckSelectCntr offers that many "New" slots (the wiki's 8 predates 2.2).
    public const int MaxPlayerDecks = 14;
    // Slot layout follows ProtoDeck IndexedTypes/IndexedCounts: Gear 0-1, Guardian 2-3, Trap 4-10, Trait 11-14,
    // Consumable 15-16, VIP consumable 17-21 (VIP slot unlock items 101900-101904 use CardSlotNumber 17-21).
    public static readonly (eInventoryProtoType type, uint first, uint count)[] DeckSlotLayout =
    {
        (eInventoryProtoType.Gear, 0, 2),          // non-trap gear
        (eInventoryProtoType.Guardian, 2, 2),
        (eInventoryProtoType.Gear, 4, 7),          // traps (Gear entries linked to a trap)
        (eInventoryProtoType.Trait, 11, 4),
        (eInventoryProtoType.Consumable, 15, 2),
        (eInventoryProtoType.Consumable, 17, 5),
    };
    public const string DefaultDeckName = "Default Deck";   // GUESS (searched: name not documented)
    public const string DefaultDeckIcon = "";

    // ---------------------------------------------------------------- traps

    // Strength is tier-1 (client: upgrade recipe tier == Strength + 2). Part slots open on tiers 3, 5, 7 (GUESS (searched), matches
    // the client's "(tier-1)/2" slot math in UIUpgradingOverlay) unless TrapTiers says otherwise.
    public static uint UnlockedPartSlots(uint strength)
    {
        uint n = 0;
        foreach (var t in TrapTiers.OrderBy(t => t.Strength))
        {
            if (t.Strength > strength) break;
            if (t.SlotAvailable) n++;
        }
        return n;
    }

    // Upgrade recipes are gated by level unlocks (PacketLevelUnlock.UnlockedCraftRecipes) when the config provides them.
    // Fallback when no unlock lists them (normally unused: ConfigData.BuildLevelUnlocks lists every recipe). GUESS: tier T needs account level 5*(T-1).
    public static uint RequiredLevelForRecipe(RecipeDef r)
    {
        foreach (var u in LevelUnlocks.OrderBy(u => u.PlayerLevel))
            if (u.UnlockedCraftRecipes.Any(c => c.CraftRecipeGUID == r.Guid)) return u.PlayerLevel;
        bool anyListed = LevelUnlocks.Any(u => u.UnlockedCraftRecipes.Count > 0);
        return anyListed ? uint.MaxValue : 5 * (r.Tier - 1);
    }

    // Parts are not consumed by slotting (GUESS (searched: wiki says surplus parts "beyond the slots they can fill" become
    // gibs, which suggests a part copy per slot, but the client shows owned counts only)); one owned part can sit in any number of traps.
    public const bool PartsConsumedWhenSlotted = false;

    // ---------------------------------------------------------------- match rewards

    // Star milestones, first time per battleground only; bonus XP on every victory, more stars = more XP.
    // SOURCE: https://orcsmustdieunchained.gamepedia.com/Survival and Steam "5-Star Guide" (sharedfiles 904108427):
    // 1 star 50 Skulls, 2 stars 100 Skulls, 3 stars victory chest, 4 stars 200 Skulls, 5 stars victory chest.
    public static readonly uint[] StarMilestoneSkulls = { 0, 50, 100, 0, 200, 0 };   // index = star count
    public static bool StarMilestoneGivesChest(uint stars) => stars == 3 || stars == 5;
    // Battle Pass (ePlayerBoostType.SurvivalBonus): "+25% account XP, double Skulls from games, +5% XP for teammates".
    // SOURCE: https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics ("Battle Pass").
    public const uint BattlePassXpPercent = 25, BattlePassSkullPercent = 100, BattlePassTeammateXpPercent = 5;
    // XP amounts. GUESS (searched wiki, Steam forums/guides, patch notes 1.2-2.7.1, softpedia changelog: no formula
    // published; the game server also reports ExperiencePointsGained, added on top as MatchResult.ExtraXp). Scaled to the
    // only figures known (steamcommunity.com/app/427270/discussions/1/365163686086009453): a good Survival game "over
    // 300 xp", ~2.5-3 games per level at level 39 (445 XP, see ConfigData.XpForLevel). E.g. Master win, 11 waves,
    // 4 stars = (40 + 88 + 60) x 1.24 star bonus = 233, with an owned hero +47 = 280, matchmade +47 more = 327; Rift Lord
    // 14 waves 5 stars = 212 x 1.3 = 275 (+53 per bonus); a wave-5 loss = 80.
    public const uint XpPerMatch = 40, XpPerWin = 60, XpPerWave = 8;
    // Star bonus: "Get more XP with every star you earn (up to +30%)!" [Dashboard_en.txt PostGameRewardPage2_StarBonus].
    // 30% at 5 stars: SOURCE; an even 6% per star: GUESS. A percentage of the game's base + win XP (BonusXP entry).
    public const uint StarBonusPercentPerStar = 6, StarBonusPercentMax = 30;
    // Skulls paid by every finished game (on top of the first-time star milestones). Games DID pay skulls: "Skulls:
    // obtained by completing Quests, leveling up and from playing battlegrounds" and Battle Pass "Double Skulls Rewards
    // from games" [wiki Game_Mechanics / Coin_bags]; "skulls, in-game currency you're rewarded with at the end of each
    // match" [gamingtrend review, Apr 2017]; "Sabotage game rewards have been increased. Players will receive more XP
    // and skulls per match" [Release 2.1 notes, May 12 2017, store.steampowered.com/news]. Amounts: GUESS (searched
    // wiki, Steam news 2.0-2.7.1, Steam discussions, gamefaqs/neoseeker (unreachable): never published). Scaled by
    // difficulty 1:2:3:4 like every documented skull reward (hero victory chest 50/100/150/200, Chaos Trials chest
    // 25/50/75/100 per tier). E.g. Apprentice win 30, Rift Lord win 120, Rift Lord loss 40 (x2 with a Battle Pass).
    public const uint SkullsPerMatch = 10, SkullsPerWin = 20;
    public static uint SkullDifficultyFactor(ulong bucket) => (uint)Math.Clamp(bucket, 1ul, 4ul);
    // "Owned hero bonus" (OwnedHeroBonusXPAward): playing a hero the player OWNS (not a free-rotation one) adds 25%.
    // SOURCE: menu text table Dashboard_en.txt, CardItem_OwnedHeroBonusDescription "+25% owned hero reward bonus." and
    // PostGameRewardPage2_UnownedHeroXPNotice "Earn more XP when you own this hero." (docs/loc-findings.md).
    public const uint OwnedHeroBonusPercent = 25;
    // Matchmaking XP bonus (MatchmakingBonusXP entry), percent per game type as sent in ResponseDashboardConfigs
    // .MatchmakingBonusConfig (the Survival play window shows it as a tooltip, UIPlayWindow). Read from the config area.
    private static IReadOnlyList<MatchmakingBonusXPConfig> _mmBonus;
    public static IReadOnlyList<MatchmakingBonusXPConfig> MatchmakingBonus
    {
        get => _mmBonus ??= ConfigData.BuildDashboardConfigs().MatchmakingBonusConfig;
        set => _mmBonus = value;
    }
    public static uint MatchmakingBonusPercent(eGameType t) => (uint)Math.Max(0, MatchmakingBonus.FirstOrDefault(c => c.GameType == t)?.BonusPercent ?? 0);
    // Sabotage: every game drops a consumable chest by the last even wave reached and the result. SOURCE: client
    // EventChests.xml 5011-5018 "Sabotage Wave 2/4/6/8 Loss/Win Chest"; wiki Chest: Sabotage consumable cards "come from
    // playing Sabotage matches, with more rewards for wins and longer games"; the post-game panel shows the first chest
    // award of a Sabotage game (UIPostGameRewardPanel2.SabotageChestAward). Games ending before wave 2 get the wave-2
    // chest: GUESS.
    public static ulong SabotageChest(uint wavesReached, bool won) => 5011 + 2 * (Math.Clamp(wavesReached / 2, 1u, 4u) - 1) + (won ? 1u : 0u);
    // Chaos Trials: each victory upgrades the key and "brings ... a chest"; a loss costs a life and gives no chest. Chest
    // contents per tier: Apprentice 25 x tier skulls + 2 items, War Mage 50 x tier + 3, Master 75 x tier + 4, Rift Lord
    // 100 x tier + 5. SOURCE: wiki War_Mage_Chaos_Key / Chest, client EventChests.xml 4101-4412 "Keystone - <difficulty>
    // Level N".
    public const uint ChaosChestSkullsPerTierPerDifficulty = 25;
    // "Chaos Keys can be randomly discovered through playing other modes" [Release 2.2 notes, Jun 15 2017]; keys of
    // "all challenge levels up to their current progression" [Chaos Trials announcement, Jun 1 2017]. Chance per
    // finished game and level: GUESS (searched: not published) 5%, a level-1 key of a difficulty the player has unlocked.
    public const int ChaosKeyDropPercent = 5;
    // Hero XP. GUESS (searched): the final menu client never reads ResponseHeroLevelRewards nor shows HeroProgressAward /
    // HeroLevelUpAward (no reference outside NetworkProtocols), so hero levels are invisible in the final patch. Hero
    // ranks existed in 2016 ("first dye for a hero is now unlocked at rank 20, down from rank 50" [patch 1.2,
    // worthplaying.com]; level-100 heroes, Steam thread 350533172677677770, Jun 2016); the final client has no UI for them.
    public const uint HeroXpPerMatch = 300, HeroXpPerWin = 300;

    // ---------------------------------------------------------------- store prices

    // Hero prices (skulls, gold). SOURCE skulls: Steam "Hero Overview" guide (sharedfiles 815309763, updated Aug 2017).
    // SOURCE gold: wiki Bloodspike "1250 Gold or 9000 Skulls", Yi-Lin "1500 Gold or 12000 Skulls"
    // (orcsmustdieunchained.fandom.com/wiki/Bloodspike, /wiki/Yi-Lin). The 6000-skull tier's 1000 gold: GUESS (searched;
    // follows the +250 gold per +3000 skulls step). Brass (Dec 2017, after the guide): GUESS 12000 / 1500 like Yi-Lin.
    public static readonly Dictionary<ulong, (uint gold, uint skulls)> HeroPrices = new()
    {
        [100001] = (1000, 6000) /*Hogarth*/, [100120] = (1000, 6000) /*Smolder*/, [100020] = (1000, 6000) /*Cygnus*/,
        [100052] = (1250, 9000) /*Stinkeye*/, [100173] = (1250, 9000) /*Bloodspike*/, [100119] = (1250, 9000) /*Midnight*/,
        [100019] = (1250, 9000) /*Dobbin*/, [100003] = (1250, 9000) /*Ivy*/,
        [100121] = (1500, 12000) /*Oziel*/, [100115] = (1500, 12000) /*Bionka*/, [100408] = (1500, 12000) /*Tundra*/,
        [100438] = (1500, 12000) /*Zoey*/, [100122] = (1500, 12000) /*Temper*/, [101058] = (1500, 12000) /*Deadeye*/,
        [101125] = (1500, 12000) /*Yi-Lin*/, [102595] = (1500, 12000) /*Brass*/,
    };
    public const uint HeroGoldPrice = 1500, HeroSkullPrice = 12000;   // fallback for a hero missing above
    // Store skins: wiki Bloodspike "Grizzly Kill: Store, 1000 gold". Other skins' prices: GUESS (searched) same.
    public const uint SkinGoldPrice = 1000;
    // "Players may now purchase consumables with skulls" (Release 1.6 notes). Price: GUESS (searched).
    public const uint ConsumableSkullPrice = 500;
    // Battle Pass: SOURCE https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics "175, 450, 750, or 2000 Gold for
    // 1, 3, 7, or 30 days".
    public static readonly (uint days, uint gold)[] BattlePassOffers = { (1, 175), (3, 450), (7, 750), (30, 2000) };
    // Chest prices (gold, skulls, gibs). SOURCE: https://orcsmustdieunchained.fandom.com/wiki/Chest: store survival
    // chests "Apprentice 150, War Mage 250, Master 350, Rift Lord 450" (Gold: the store sells chests for Gold, wiki
    // Game_Mechanics "Currencies"); Traps Chest / Parts Chest "4000 Gibs"; vanity chests 500-950 Gold, Grand Vanity
    // Chest 750 Gold (wiki Bloodspike). Starter Hero Vanity Chest 52: GUESS (searched) 500, the low end of the range.
    public static readonly Dictionary<ulong, (uint gold, uint skulls, uint gibs)> ChestPrices = new()
    {
        [1] = (150, 0, 0), [2] = (250, 0, 0), [3] = (350, 0, 0), [4] = (450, 0, 0),
        [10] = (0, 0, 4000), [11] = (0, 0, 4000), [51] = (750, 0, 0), [52] = (500, 0, 0),
    };

    // ---------------------------------------------------------------- defaults for config tables (all GUESS; replaced at startup by ConfigData)

    public const uint MaxAccountLevel = 100;

    private static List<PacketLevelCurveEntry> DefaultLevelCurve()
    {
        var l = new List<PacketLevelCurveEntry> { new() { Level = 1, XP = 0 } };
        for (uint lv = 2; lv <= MaxAccountLevel; lv++)
            l.Add(new PacketLevelCurveEntry { Level = lv, XP = ConfigData.XpForLevel(lv) });
        return l;
    }

    private static List<PacketHeroLevelReward> DefaultHeroLevels()
    {
        var l = new List<PacketHeroLevelReward>();
        for (uint lv = 1; lv <= 10; lv++) l.Add(new PacketHeroLevelReward { Level = lv, ExperiencePoints = lv == 1 ? 0 : 1000 * (lv - 1) });
        return l;
    }

    private static List<PacketDailyLoginPeriodEntry> DefaultDailyLogin()
    {
        var l = new List<PacketDailyLoginPeriodEntry>();
        for (uint d = 1; d <= 28; d++)
        {
            BaseAwardItem award = d % 7 == 0
                ? new DailyLoginAwardChestItem { Day = d, EventChestGUID = Math.Min(d / 7, 4), Awards = { new ChestAward { EventChestGUID = Math.Min(d / 7, 4), Quantity = 1, HardAwardType = HardAwardTypes.EventChest } } }
                : new DailyLoginAward { Day = d, Awards = { new GoldCredit { Quantity = 100 * d, HardAwardType = HardAwardTypes.Gold } } };
            l.Add(new PacketDailyLoginPeriodEntry { Day = d, AwardItem = award });
        }
        return l;
    }

    private static List<PacketBattlegroundBucket> DefaultBuckets() => new()
    {
        // Bucket GUIDs 1-4 come from the client (ContentSourceHelpers.GetBucketGUID); chest N belongs to bucket N.
        new() { BucketID = 1, EventChestGUID = 1, LevelRequired = 1 },
        new() { BucketID = 2, EventChestGUID = 2, LevelRequired = 10, PrerequisiteBucketID = 1 },
        new() { BucketID = 3, EventChestGUID = 3, LevelRequired = 20, PrerequisiteBucketID = 2 },
        new() { BucketID = 4, EventChestGUID = 4, LevelRequired = 30, PrerequisiteBucketID = 3 },
    };

    private static List<TrapTier> DefaultTrapTiers()
    {
        var l = new List<TrapTier>();
        for (uint s = 0; s <= 6; s++) l.Add(new TrapTier { Strength = s, SlotAvailable = s == 2 || s == 4 || s == 6 });
        return l;
    }

    // ---------------------------------------------------------------- helpers

    public static uint XpNeededForLevel(uint level) =>
        LevelCurve.FirstOrDefault(e => e.Level == level)?.XP ?? 0;

    public static uint MaxLevel => LevelCurve.Count == 0 ? MaxAccountLevel : LevelCurve.Max(e => e.Level);
}
