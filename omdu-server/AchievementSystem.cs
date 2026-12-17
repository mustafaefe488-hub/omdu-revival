using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Feats (achievements): the "Feats" tab of the player profile (UIAchievementTabCntr / UIAchievement), the toast that
// links to it (RServiceAchievement), the "go to achievement" link on reward cards, Steam achievements
// (SteamManager.SyncSteamAchiements) and the Sabotage lock (RCampaignPageMgr.IsSabotageUnlocked: Sabotage opens when
// the achievement DashboardConfigs.SabotageUnlockAchievementGUID is Completed).
//
// The list and the GUIDs: the 138 achievements of the menu's own text table, Dashboard_en.txt
// "Achievements.Achievement_{GUID}_Name/_Desc" (SOURCE: the player's install, StreamingAssets/Localization/en; see
// docs/loc-findings.md). The client builds the name/description keys from the GUID (RDBAchievement.Localize), so every
// GUID below shows its live text. Names are kept here for logs only. Targets (denominators) follow the live
// descriptions. Icons: the client's achievement atlas sprite names (resources.assets UIAtlas, "ico_ach_*"), matched by
// subject; categories (the tab's filter buttons): GUESS by subject.
//
// Progress: the server tracks every feat whose data it has: account state (stars, unlocks, trap tiers, parts, hero
// wins, Sabotage/Chaos Trials wins, Sabotage rank, prologue, level), menu events (chests opened, daily logins) and the
// per-player match stats the game hook reports (coin, best combo, traps built, healing, damage taken, minion kills,
// Endless waves). Feats that need in-game event counts the game never reports to the menu (ability uses, kills by type,
// unchained time...) stay at 0 progress: they cannot be earned on this server.
//
// Rewards: the live descriptions name them ("\nReward: ..."): Chaos Keys (1001-1003), chests (1122-1124), titles
// (Vanity_Title_* in DataMap.xml: 102530-102536 is the block added with the achievement rewards, 102451 Herald of Havoc;
// which of Tinkerer/Engineer belongs to Slots Machine/Top Tier: GUESS by subject), Infinite Sabotage consumables and
// avatars/backgrounds (item unknown: not granted). On top, every tracked feat pays GUESS skulls by effort (RewardTier).
// Delivered through the inbox as NetworkAchievementAwardMessage. Completion is evaluated retroactively on login.
public static class AchievementSystem
{
    public enum Track
    {
        None,               // needs in-game data the game does not report: never progresses
        Counter,            // FeatCounters[CounterKey] (summed)
        CounterMax,         // FeatCounters[CounterKey] (best single match)
        AccountLevel,
        PrologueComplete,
        BucketUnlocked,     // Arg = bucket id
        TrapsAtTier,        // Arg = tier (Strength + 1)
        TrapsWithParts,     // traps with at least one slotted part
        MostPartsInTrap,
        TotalStars,         // best stars summed over every battleground
        FiveStarMaps,       // battlegrounds at 5 stars (every map)
        ThreeStarMapsInBucket, // Arg = bucket id; battlegrounds of that difficulty at 3+ stars
        ChallengeWins,
        ChallengeStars,
        StarterHeroWins,    // starter heroes with at least one win
        SabotageWins,
        MinionKills,
        SabotageRank,       // Arg = eSabotageTiers * 10 + rank (5 = lowest rank of the tier, 1 = highest)
    }

    public sealed class Feat
    {
        public ulong Guid;
        public string Name, Icon;
        public eAchievementCategory Category;
        public ulong Denominator;
        public Track Track;
        public ulong Arg;
        public string CounterKey;
        public int RewardTier;      // 0 none, 1..4 (GUESS skulls)
        public ulong RewardChest;   // EventChest GUID named by the live description
        public ulong RewardKeyBucket; // a level-1 Chaos Key of this difficulty
        public ulong RewardItem;    // inventory item (title)
    }

    // Counter keys (PlayerAccount.FeatCounters).
    public const string CChestsOpened = "ChestsOpened", CDailyLogins = "DailyLogins", CPartyLeaderWins = "PartyLeaderWins",
        CChaosWins = "ChaosWins", CTrapsBuilt = "TrapsBuilt", CHealing = "HealingDone", CDobbinCoin = "DobbinCoin",
        CEndlessWaves = "EndlessBestWaves", CCoinInMatch = "BestCoinInMatch", CBestCombo = "BestCombo",
        CDamageTakenInMatch = "BestDamageTakenInMatch", CIvyHealing = "HealingDoneAsIvy", CHogarthDamageTaken = "BestDamageTakenAsHogarth",
        CBionkaDamage = "BestDamageInMatchAsBionka";

    public const ulong SabotageUnlockFeat = 1121;   // "Sabotage 101" (live GUID)
    private const ulong Dobbin = 100019, Hogarth = 100001, Ivy = 100003, Bionka = 100115;

    // GUESS: reward skulls per tier (patch 2.4 added rewards; the skull part, if any, is not in the live text).
    private static readonly uint[] RewardSkulls = { 0, 250, 500, 1000, 2500 };

    private static readonly object Sync = new();
    private static List<Feat> _feats;

    public static IReadOnlyList<Feat> Feats { get { lock (Sync) return _feats ??= Build(); } }

    public static ulong GuidOf(string name) => Feats.FirstOrDefault(f => f.Name == name)?.Guid ?? 0;
    public static ulong SabotageUnlockGuid => SabotageUnlockFeat;

    // ------------------------------------------------------------------ catalog

    private static Feat F(ulong guid, string name, string icon, eAchievementCategory cat, ulong den, Track track = Track.None,
        ulong arg = 0, string counter = null, int reward = 1, ulong chest = 0, ulong key = 0, ulong item = 0) => new()
    {
        Guid = guid, Name = name, Icon = string.IsNullOrEmpty(icon) ? string.Empty : "ico_ach_" + icon, Category = cat,
        Denominator = Math.Max(1, den), Track = track, Arg = arg, CounterKey = counter, RewardTier = reward,
        RewardChest = chest, RewardKeyBucket = key, RewardItem = item,
    };

    private static List<Feat> Catalog()
    {
        const eAchievementCategory G = eAchievementCategory.General, H = eAchievementCategory.Hero, S = eAchievementCategory.Stars,
            D = eAchievementCategory.Dashboard, I = eAchievementCategory.InGame, K = eAchievementCategory.Kills, U = eAchievementCategory.Unchained;
        return new List<Feat>
        {
            // Menu / account progress (tracked).
            F(1000, "Victory Nap Earned", "complete_prologue", D, 1, Track.PrologueComplete),
            F(1121, "Sabotage 101", "Sabotage_Unlock", D, ConfigData.SabotageUnlockLevel, Track.AccountLevel),
            F(1001, "War Mage Warm-Up", "unlock_warmage", D, 1, Track.BucketUnlocked, 2, key: 1),            // "Reward: Apprentice Chaos Key"
            F(1002, "Master Motivation", "unlock_master", D, 1, Track.BucketUnlocked, 3, reward: 2, key: 2), // "Reward: War Mage Chaos Key"
            F(1003, "Rift Lord Ready", "unlock_riftlord", D, 1, Track.BucketUnlocked, 4, reward: 3, key: 3), // "Reward: Master Chaos Key"
            F(1009, "Second Tier", "second_tier", D, 1, Track.TrapsAtTier, 2),
            F(1038, "Top Tier", "traps_tier7", D, 20, Track.TrapsAtTier, 7, reward: 4, item: TitleEngineer),
            F(1010, "Part Party", "part_fivetraps", D, 5, Track.TrapsWithParts, reward: 2),
            F(1014, "Slots Machine", "three_parts", D, 3, Track.MostPartsInTrap, reward: 2, item: TitleTinkerer),
            F(1084, "Great Opener", "open_chest_100", D, 100, Track.Counter, counter: CChestsOpened, reward: 3),
            F(1075, "Month-aversary", "login_day_30", D, 30, Track.Counter, counter: CDailyLogins, reward: 3),
            F(1005, "Challenge Challenger", "weekly_challenge", G, 1, Track.ChallengeWins),
            F(1044, "Star Player", "weekly_challenge_50star", S, 50, Track.ChallengeStars, reward: 3),
            F(1016, "Freeloader", "starter_heroes_win", G, 3, Track.StarterHeroWins),
            F(1017, "Fearless Leader", "party_leader", G, 5, Track.Counter, counter: CPartyLeaderWins, reward: 2),
            F(1085, "Made of Stars", "total_stars_200", S, 200, Track.TotalStars, reward: 3),
            F(1015, "Starkiller", "five_star", S, 0, Track.FiveStarMaps, reward: 4),
            F(1006, "Shoot for Stars", "three_star_warmage", S, 0, Track.ThreeStarMapsInBucket, 2, reward: 2, item: TitleWarMage),
            F(1007, "Starstruck", "three_star_master", S, 0, Track.ThreeStarMapsInBucket, 3, reward: 3, item: TitleMaster),
            F(1008, "Star Search", "three_star_riftlord", S, 0, Track.ThreeStarMapsInBucket, 4, reward: 4, item: TitleRiftLord),
            F(1122, "Sabotage 1", "win_one_sabotage", G, 1, Track.SabotageWins, chest: 1),   // "Reward: Apprentice Chest"
            F(1123, "Sabotage 2", "win_two_sabotage", G, 2, Track.SabotageWins, chest: 2),   // "Reward: War Mage Chest"
            F(1124, "Sabotage 4", "win_four_sabotage", G, 4, Track.SabotageWins, chest: 2),   // "Reward: War Mage Chest"
            F(1107, "Amateur Saboteur", "win_five_sabotage", G, 5, Track.SabotageWins),
            F(1108, "Journeyman Saboteur", "win_ten_sabotage", G, 10, Track.SabotageWins, reward: 2),
            F(1109, "Artisan Saboteur", "win_twentyfive_sabotage", G, 25, Track.SabotageWins, reward: 3),
            F(1110, "Master Saboteur", "win_hundred_sabotage", G, 100, Track.SabotageWins, reward: 4, item: TitleMasterSaboteur),
            F(1125, "Trial Trainee", "win_one_chaos_trial", G, 1, Track.Counter, counter: CChaosWins),
            F(1126, "Trial Templar", "win_five_chaos_trial", G, 5, Track.Counter, counter: CChaosWins, reward: 2),
            F(1127, "Chaos Capable", "win_fifteen_chaos_trial", G, 15, Track.Counter, counter: CChaosWins, reward: 3),
            // Every Chaos Trial win clears the key's current tier (patch 2.2), so tiers cleared = wins.
            F(1128, "Herald of Havoc", "win_fifty_chaos_trial", G, 50, Track.Counter, counter: CChaosWins, reward: 4, item: TitleHeraldOfHavoc),
            F(1045, "Toughing It Out", "endless_wave_15", I, 15, Track.CounterMax, counter: CEndlessWaves),
            F(1046, "Going the Distance", "endless_wave_25", I, 25, Track.CounterMax, counter: CEndlessWaves, reward: 2),
            F(1047, "Crushing Waves", "endless_wave_35", I, 35, Track.CounterMax, counter: CEndlessWaves, reward: 3),
            F(1048, "Endless Domination", "endless_wave_45", I, 45, Track.CounterMax, counter: CEndlessWaves, reward: 4, item: TitleEndlessPainbringer),
            // In-match stats reported by the game hook (MatchReportPlayer -> DataPlayerStats).
            F(1011, "Coin Collector", "coin_collector", I, 150_000, Track.CounterMax, counter: CCoinInMatch, reward: 2),
            F(1040, "Combo Quest", "combo_fifteen", I, 15, Track.CounterMax, counter: CBestCombo),
            F(1062, "Ironsides", "hogarth_damage_1m", H, 1_000_000, Track.CounterMax, counter: CHogarthDamageTaken, reward: 3),   // "as Hogarth in 1 match"
            F(1020, "Trapping Talent", "place_traps", I, 10_000, Track.Counter, counter: CTrapsBuilt, reward: 3),
            F(1066, "Loving Healing", "", H, 1_000_000, Track.Counter, counter: CIvyHealing, reward: 3),   // "to allies as Ivy"
            F(1004, "Beauty and Beast", "bionka_damage", H, 200_000, Track.CounterMax, counter: CBionkaDamage, reward: 2),   // "in a single match as Bionka"
            F(1060, "Little Millionaire", "dobbin_earn_5m", H, 5_000_000, Track.Counter, counter: CDobbinCoin, reward: 3),
            F(1031, "Minion Overkill", "minion_100k", K, 100_000, Track.MinionKills, reward: 4),

            // Not reported by the game to the menu: listed, never progress.
            F(1012, "Shoot Them Down", "minions_in_air", K, 50),
            F(1013, "Home Sweet Home", "home_guardians", I, 100),
            F(1018, "Rift Buster", "rift_buster", I, 100),
            F(1019, "Power Pick-Me-Ups", "unchained_drops", U, 100),
            F(1022, "Ring of Fire", "ring_of_fire", H, 75),
            F(1023, "500 Helpings", "bloodspike_meals", H, 500),
            F(1024, "Pardon My Reach", "ivy_q", H, 250),
            F(1025, "Good CATCH!", "hogarth_secondary", H, 2000),
            F(1026, "Moneymaker", "dobbin_coinbag", H, 1000),
            F(1027, "Out of Sight", "midnight_prowl", H, 30),
            F(1028, "Very Blessed", "stinkeye_orbs", H, 250),
            F(1029, "Book Ended", "zoey_secondary", H, 1000),
            F(1030, "Soul Collecting", "oziel_souls", H, 500),
            F(1021, "Touched by Can't Touch This", "maximilian_e", H, 20_000),
            F(1037, "Air-Blackpaw", "kill_minions_midair_while_pouncing", H, 1),
            F(1036, "Un-Unchained", "five_star_natural", U, 1),
            F(1035, "Around-the-clock Unchained", "unchained_hour", U, 60),   // "Be Unchained for a total of 1 hour"
            F(1034, "Empty Pockets", "coin_billion", I, 200_000_000),
            F(1033, "Improvised Weapons", "enviromental_5k", K, 5000),
            F(1032, "Hazard Play", "kill_x_minions_by_knocking_them_into_hazards", K, 1000),
            F(1042, "Landslide", "tundra_shift", H, 250_000),
            F(1041, "So Bossy", "boss_kills", K, 500),
            F(1043, "Kill-netic", "gabriella_secondary", H, 30),
            F(1049, "Wraith Wrath", "oziel_secondary", H, 1000),
            F(1051, "Iced, Baby", "tundra_frozen_1000", H, 1000),
            F(1052, "Mr. Freeze", "tundra_e", H, 5000),
            F(1053, "Kobolds on Strike", "midnight_secondary", H, 100),
            F(1054, "What Hit Them", "midnight_stunned_500", H, 500),
            F(1055, "Simply Slamming", "bionka_secondary", H, 5000),
            F(1059, "Big Bang", "dobbin_e", H, 150),
            F(1061, "STILL ANGRY!", "hogarth_passive", H, 50),
            F(1064, "Pounce and Bounce", "blackpaw_secondary", H, 1000),
            F(1065, "Skill Shots", "ivy_secondary", H, 500),
            F(1067, "Frequent Frenzier", "bloodspike_shift", H, 30),
            F(1068, "Burn Them Down", "smolder_e", H, 50_000),
            F(1069, "Deep Fried", "smolder_naptha", H, 1000),
            F(1070, "In a Blink", "gabriella_e", H, 500),
            F(1071, "Adoring Fans", "mesmerize_minions_single_use", H, 50),
            F(1072, "Faces Down", "maximilian_secondary", H, 50),
            F(1073, "Stunningly Handsome", "warmage_q", I, 10_000),
            F(1074, "Geared Up", "damage_gear_50000", I, 50_000),
            F(1076, "Extra Crispy", "oil_gallons_1000", I, 200),
            F(1078, "Ready to Rock", "boulders_100", K, 100),
            F(1077, "Chandelier Shatterer", "chandeliers_100", K, 100),
            F(1079, "Soldier Slaughter", "soldiers_10000", K, 10_000),
            F(1081, "So Over Ogres", "ogres_5000", K, 5000),
            F(1082, "Archer Assault", "archers_1000", K, 1000),
            F(1083, "Kobold Cataclysm", "kobolds_10000", K, 10_000),
            F(1080, "Orc Onslaught", "orcs_10000", K, 10_000),
            F(1050, "Soul Searching", "oziel_passive", H, 2000),
            F(1056, "Rift Rippin'", "bionka_rifts_50", H, 50),
            F(1057, "Kobold Crushin'", "bionka_kobolds_1000", H, 1000),
            F(1058, "Anomalous Apocalypse", "stinkeye_secondary", H, 1000),
            F(1063, "Fatal Wounds", "blackpaw_passive", H, 1000),
            F(1102, "Rush and Crush", "Temper_Kill_With_Hazards", H, 500),
            F(1100, "Wakey Wakey", "Scroll_Resurrect_Teammates", I, 10),
            F(1101, "Scroll Loophole", "Rift_Points_Saved", I, 50),
            F(1095, "Firey Surprise", "Smolder_Kill_With_Passive", H, 500),
            F(1088, "Ogre Overkill", "Bloodspike_Execute_Ogres", H, 50),
            F(1089, "Through and Through", "ivy_damage_minions_with_penetrating_shot", H, 5000),
            F(1093, "Gnoll Army", "Blackpaw_Summon_Gnolls", H, 100),
            F(1092, "Shortcut to Win", "Dobbin_Dig_Mineshafts", H, 200),
            F(1086, "Totem Toter", "Stinkeye_Place_Totems", H, 100),
            F(1094, "Distance Dash", "Midnight_Dash_Distance", H, 26),
            F(1096, "Undeclared", "Zoey_Change_Schools", H, 250),
            F(1091, "Pet from Hell", "Zoey_Pet_Kills", H, 500),
            F(1099, "Henpecked", "Zoey_Stun_Yourself", H, 15),
            F(1090, "Till It Hurts", "Oziel_Damage_Self_With_Life_Tap", H, 25_000),
            F(1087, "Reset Button", "Sorceress_Fire_Traps", H, 5000),
            F(1103, "Bottled Up", "Temper_Gain_Rage", H, 50),
            F(1098, "Bloody Business", "Bloodspike_Bloodbath_Stacks", H, 50),
            // Sabotage consumable feats ("Reward: Infinite <consumable>": completing them expands the base consumable deck).
            F(1115, "In B4 Tubifore", "use_tubifore", G, 50),
            F(1120, "Mercenary Mercy", "use_hire_merc", G, 75),
            F(1118, "Infinitely Unstable", "use_unstable_rift", G, 35),
            F(1117, "Going Nuclear", "use_bomb", G, 50),
            F(1114, "Forever Unchained", "use_unchained_scroll", U, 150),   // "Use Unchained Scroll 150x in Sabotage"
            F(1116, "Get Swifty", "use_swifty", G, 75),
            F(1119, "Good Puppies", "use_kobold_pups", G, 25),
            F(1129, "Poly-more", "use_polymorph", G, 75),
            F(1130, "Bouncy Bouncy Bombs", "deadeye_bomb", H, 5000),
            F(1131, "Forever Infamous", "deadeye_stacks", H, 1000),
            F(1132, "Move.  NOW!", "deadeye_use_dash", H, 500),
            F(1133, "Master Summoner", "master_use_rift", H, 100),
            F(1134, "Chaining Chain Lightning", "master_chain_lightning", H, 2500),
            F(1135, "Emperor's Reach", "yilin_use_rc", H, 100),
            F(1136, "Tempest-est Strike", "yilin_e_hits", H, 2500),
            F(1137, "Heavy Weapons", "brass_rc_kills", H, 2500),
            F(1139, "Joint Bank Account", "brass_pickup_coinbags", H, 500),
            F(1138, "Scrap Collector", "brass_pickup_scrap", H, 2500),

            // Sabotage rank (live text: "Achieve gold rank 5" = reach the tier, "Reach gold rank 1" = its top rank).
            F(1104, "24 Karat", "Reach_Gold", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Gold * 10 + 5, reward: 2),
            F(1105, "Platinum Plated", "Reach_Plat", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Platinum * 10 + 5, reward: 3),
            F(1106, "In the Sky with Diamonds", "Reach_Diamond", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Diamond * 10 + 5, reward: 4),
            F(1111, "Golden Gnoll-edge", "Reach_Gold_1", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Gold * 10 + 1, reward: 2),
            F(1112, "Certificate of Mettle", "Reach_Plat_1", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Platinum * 10 + 1, reward: 3),
            F(1113, "Gift from the Earth", "Reach_Diamond_1", G, 1, Track.SabotageRank, (ulong)eSabotageTiers.Diamond * 10 + 1, reward: 4),
        };
    }

    // Titles named by the live reward texts (DataMap.xml RDBVanity, display names Vanity_Title_*).
    private const ulong TitleHeraldOfHavoc = 102451, TitleMasterSaboteur = 102530, TitleEndlessPainbringer = 102531,
        TitleTinkerer = 102532, TitleEngineer = 102533, TitleWarMage = 102534, TitleMaster = 102535, TitleRiftLord = 102536;

    private static List<Feat> Build()
    {
        var list = Catalog();
        var dup = list.GroupBy(f => f.Guid).FirstOrDefault(g => g.Count() > 1);
        if (dup != null) throw new InvalidOperationException($"duplicate achievement GUID {dup.Key}");
        return list;
    }

    // ------------------------------------------------------------------ old GUIDs (accounts saved before the live IDs)

    // Before the live GUIDs were known, a feat got GUID (index + 1) in this order when no Dashboard_en.txt was found,
    // or, when the file was found, its live GUID matched by name, and the feats the file did not name got
    // (highest live GUID + 1), (+ 2)... in this order. Kept only to move old progress (MigrateIds).
    private static readonly string[] OldCatalogOrder =
    {
        "Victory Nap Earned", "Sabotage 101", "War Mage Warm-Up", "Master Motivation", "Rift Lord Ready", "Second Tier",
        "Top Tier", "Part Party", "Slots Machine", "Great Opener", "Month-aversary", "Challenge Challenger",
        "Star Player", "Freeloader", "Fearless Leader", "Made of Stars", "Star Killer", "Shoot for the Stars",
        "Starstruck", "Star Search", "Sabotage 1", "Sabotage 2", "Sabotage 4", "Amateur Saboteur",
        "Journeyman Saboteur", "Artisan Saboteur", "Master Saboteur", "Trial Trainee", "Trial Templar", "Chaos Capable",
        "Herald of Havoc", "Toughing It Out", "Going the Distance", "Crushing Waves", "Endless Domination", "Coin Collector",
        "Combo Quest", "Ironsides", "Trapping Talent", "Loving Healing", "Little Millionaire", "Minion Overkill",
        "Shoot Them Down", "Home Sweet Home", "Rift Buster", "Power Pick-Me-Ups", "Ring of Fire", "500 Helpings",
        "Pardon My Reach", "Good CATCH!", "Moneymaker", "Out of Sight", "Very Blessed", "Book Ended",
        "Soul Collecting", "Touched by Can't Touch This", "Beauty and Beast", "Air-Blackpaw", "Un-Unchained", "Forever Unchained",
        "Empty Pockets", "Improvised Weapons", "Hazard Play", "Landslide", "So Bossy", "Kill-netic",
        "Wraith Wrath", "Iced, Baby", "Mr. Freeze", "Kobolds on Strike", "What Hit Them", "Simply Slamming",
        "Big Bang", "STILL ANGRY!", "Pounce and Bounce", "Skill Shots", "Frequent Frenzier", "Burn Them Down",
        "Deep Fried", "In a Blink", "Adoring Fans", "Faces Down", "Stunningly Handsome", "Geared Up",
        "Extra Crispy", "Ready to Rock", "Chandelier Shatterer", "Soldier Slaughter", "So Over Ogres", "Archer Assault",
        "Kobold Cataclysm", "Orc Onslaught", "Soul Searching", "Rift Rippin'", "Kobold Crushin'", "Anomalous Apocalypse",
        "Fatal Wounds", "Rush and Crush", "Wakey Wakey", "Scroll Loophole", "Firey Surprise", "Ogre Overkill",
        "Through and Through", "Gnoll Army", "Shortcut to Win", "Totem Toter", "Distance Dash", "Undeclared",
        "Pet from Hell", "Henpecked", "Till It Hurts", "Reset Button", "Bottled Up", "Bloody Business",
        "In B4 Tubifore", "Mercenary Mercy", "Infinitely Unstable", "Going Nuclear", "Around-The-Clock-Unchained", "Get Swifty",
        "Good Puppies", "Poly-more", "Bouncy Bouncy Bombs", "Forever Infamous", "Move. NOW!", "Master Summoner",
        "Chaining Chain Lightning", "Emperor's Reach", "Tempest-est Strike", "Heavy Weapons", "Joint Bank Account", "Scrap Collector"
    };
    private const ulong OldLiveMax = 1139;
    private const string MarkerLiveIds = "_MigratedToLiveIds";   // FeatCounters marker: one-time fixes done   // highest achievement GUID in the live table

    private static string Norm(string s) => new string((s ?? string.Empty).ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    // Old name-matching could pair two feats whose Exophase names differ from the live ones: by live text
    // "Forever Unchained" (1114) is the Unchained Scroll feat and "Around-the-clock Unchained" (1035) the 1-hour one.
    private static readonly Dictionary<string, ulong> OldNameToGuid = new()
    {
        ["shootforthestars"] = 1006, ["foreverunchained"] = 1035, ["aroundtheclockunchained"] = 1114,
    };

    private static ulong NewGuidForOldName(string name)
    {
        string n = Norm(name);
        if (OldNameToGuid.TryGetValue(n, out var g)) return g;
        return Feats.FirstOrDefault(f => Norm(f.Name) == n)?.Guid ?? 0;
    }

    // Old GUID -> live GUID. 1..N: fallback index; OldLiveMax+1..: the feats the old name match left out ("Shoot for the
    // Stars" was the only one with the real table); live range: unchanged.
    public static ulong MapOldGuid(ulong old)
    {
        if (Feats.Any(f => f.Guid == old)) return old;
        if (old >= 1 && old <= (ulong)OldCatalogOrder.Length) return NewGuidForOldName(OldCatalogOrder[old - 1]);
        if (old > OldLiveMax)
        {
            // Names the old matcher could not find in the live table, in catalog order.
            var liveNorm = Feats.Select(f => Norm(f.Name)).ToHashSet();
            var unmatched = OldCatalogOrder.Where(n => !liveNorm.Contains(Norm(n))).ToList();
            ulong i = old - OldLiveMax - 1;
            if (i < (ulong)unmatched.Count) return NewGuidForOldName(unmatched[(int)i]);
        }
        return 0;
    }

    // Moves achievement records and achievement inbox messages saved under old GUIDs to the live GUIDs, keeping
    // progress (a merge keeps the higher numerator and Completed). Records with no live counterpart are dropped (they
    // were never shown with text). Idempotent; returns true if the account changed.
    public static bool MigrateIds(PlayerAccount a)
    {
        if (a?.Achievements == null) return false;
        bool changed = false;
        var live = Feats.Select(f => f.Guid).ToHashSet();
        foreach (var old in a.Achievements.Keys.Where(k => !live.Contains(k)).ToList())
        {
            var rec = a.Achievements[old];
            a.Achievements.Remove(old);
            changed = true;
            ulong nw = MapOldGuid(old);
            if (nw == 0) continue;
            if (!a.Achievements.TryGetValue(nw, out var cur)) { rec.Guid = nw; a.Achievements[nw] = rec; continue; }
            cur.Completed |= rec.Completed;
            foreach (var (task, n) in rec.Tasks)
                cur.Tasks[task] = cur.Tasks.TryGetValue(task, out var m) ? Math.Max(m, n) : n;
        }
        foreach (var m in a.Messages.Where(m => m.Kind == "Achievement" && !live.Contains(m.RefId)))
        {
            ulong nw = MapOldGuid(m.RefId);
            if (nw != 0) { m.RefId = nw; changed = true; }
        }
        // Once: Ironsides / Loving Healing counted every hero before the live text ("as Hogarth", "as Ivy") was known;
        // unfinished progress restarts from the hero-only counters.
        a.FeatCounters ??= new Dictionary<string, ulong>();
        if (!a.FeatCounters.ContainsKey(MarkerLiveIds))
        {
            foreach (ulong g in new ulong[] { 1062, 1066 })
                if (a.Achievements.TryGetValue(g, out var rec) && !rec.Completed) rec.Tasks.Clear();
            a.FeatCounters[MarkerLiveIds] = 1;
            changed = true;
        }
        return changed;
    }

    // ------------------------------------------------------------------ protos (ResponseAchievementsProto)

    public static List<AchievementProtoForNetwork> BuildProtos() => Feats.Select(f =>
    {
        var p = new AchievementProtoForNetwork
        {
            AchievementGUID = f.Guid, Category = f.Category, Icon = f.Icon, SteamAchievementID = string.Empty, PSNAchievementID = string.Empty,
            AwardItem = new AchievementAward { AchievementGUID = f.Guid },
        };
        p.Categories.Add(f.Category);
        p.TaskProtos.Add(new AchievementTaskProtoForNetwork { TaskGUID = 1, Denominator = DenominatorOf(f) });
        // What the Feats tab lists under "Rewards include:". Chaos Keys are granted on completion (a key is an instance,
        // not an award entry); the live description names them.
        uint skulls = SkullsOf(f);
        if (skulls > 0) p.AwardItem.Awards.Add(new SkullsCredit { Quantity = skulls, HardAwardType = HardAwardTypes.Skulls });
        if (f.RewardChest != 0) p.AwardItem.Awards.Add(new ChestAward { EventChestGUID = f.RewardChest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
        if (f.RewardItem != 0) p.AwardItem.Awards.Add(new ItemAward { AwardInventoryGUID = f.RewardItem, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit });
        return p;
    }).ToList();

    private static uint SkullsOf(Feat f) => f.Track == Track.None ? 0 : RewardSkulls[Math.Clamp(f.RewardTier, 0, 4)];

    // "Every map" feats count the battlegrounds the server actually serves.
    private static ulong DenominatorOf(Feat f) => f.Track switch
    {
        Track.FiveStarMaps => Math.Max(1, (ulong)AllMaps().Count),
        Track.ThreeStarMapsInBucket => Math.Max(1, (ulong)MapsOf(f.Arg).Count),
        _ => f.Denominator,
    };

    // Battlegrounds = Survival maps (the buckets also list the Endless maps). GUESS: "every map" means every Survival
    // battleground of every difficulty.
    private static bool IsBattleground(ulong map) => ConfigData.FindMap(map)?.Type == eMapGameType.MapGameType_Survival;
    private static List<ulong> MapsOf(ulong bucket) =>
        AccountRules.Buckets.Where(b => b.BucketID == bucket).SelectMany(b => b.GameMaps).Distinct().Where(IsBattleground).ToList();
    private static List<ulong> AllMaps() => AccountRules.Buckets.SelectMany(b => b.GameMaps).Distinct().Where(IsBattleground).ToList();

    // ------------------------------------------------------------------ progress

    public static void Count(PlayerAccount a, string key, ulong amount = 1)
    {
        if (a == null || amount == 0) return;
        a.FeatCounters ??= new Dictionary<string, ulong>();
        a.FeatCounters.TryGetValue(key, out ulong cur);
        a.FeatCounters[key] = cur + amount;
    }

    public static void Max(PlayerAccount a, string key, ulong value)
    {
        if (a == null || value == 0) return;
        a.FeatCounters ??= new Dictionary<string, ulong>();
        a.FeatCounters.TryGetValue(key, out ulong cur);
        if (value > cur) a.FeatCounters[key] = value;
    }

    private static ulong Counter(PlayerAccount a, string key) => key != null && a.FeatCounters != null && a.FeatCounters.TryGetValue(key, out var v) ? v : 0;

    public static ulong Current(PlayerAccount a, Feat f)
    {
        switch (f.Track)
        {
            case Track.Counter:
            case Track.CounterMax: return Counter(a, f.CounterKey);
            case Track.AccountLevel: return a.Level;
            case Track.PrologueComplete: return a.PrologueComplete ? 1ul : 0;
            case Track.BucketUnlocked: return a.Buckets.TryGetValue(f.Arg, out var b) && b.Unlocked ? 1ul : 0;
            case Track.TrapsAtTier:
                return (ulong)a.Inventory.Values.Count(i => i.Owned && i.Type == eInventoryProtoType.Trap && i.Strength + 1 >= f.Arg);
            case Track.TrapsWithParts:
                return (ulong)a.Inventory.Values.Count(i => i.Type == eInventoryProtoType.Trap && i.Slots != null && i.Slots.Any(x => x != 0));
            case Track.MostPartsInTrap:
                return (ulong)a.Inventory.Values.Where(i => i.Type == eInventoryProtoType.Trap && i.Slots != null)
                    .Select(i => i.Slots.Count(x => x != 0)).DefaultIfEmpty(0).Max();
            case Track.TotalStars:
                return (ulong)a.StarsByMap.Values.Where(v => v > 0).Sum(v => (long)Math.Min(v, 5));
            case Track.FiveStarMaps:
            {
                var maps = AllMaps();
                return (ulong)maps.Count(m => a.StarsByMap.TryGetValue(m, out int s) && s >= 5);
            }
            case Track.ThreeStarMapsInBucket:
            {
                var maps = MapsOf(f.Arg);
                return (ulong)maps.Count(m => a.StarsByMap.TryGetValue(m, out int s) && s >= 3);
            }
            case Track.ChallengeWins: return (ulong)a.Challenges.Values.Count(c => c.Status == eChallengeStatus.Completed);
            case Track.ChallengeStars: return (ulong)a.Challenges.Values.Sum(c => (long)Math.Clamp(c.Stars, 0, 5));
            case Track.StarterHeroWins:
                return (ulong)AccountRules.StarterHeroes.Count(h => a.Heroes.TryGetValue(h, out var r) && r.Wins > 0);
            case Track.SabotageWins: return a.Stats.SiegeWins;
            case Track.MinionKills: return a.Stats.MinionKills;
            case Track.SabotageRank:
                return a.Mmr.TryGetValue(eGameType.MatchmadeSabotage, out var mmr) && mmr.Mmr >= SabotageRankMin(f.Arg) ? 1ul : 0;
            default: return 0;
        }
    }

    // Brings every feat up to date with the account; completes feats (reward to the inbox). Returns true if anything
    // the client shows changed.
    public static bool Evaluate(PlayerAccount a)
    {
        if (a == null) return false;
        bool changed = false;
        foreach (var f in Feats)
        {
            if (f.Track == Track.None) continue;
            if (!a.Achievements.TryGetValue(f.Guid, out var rec))
                a.Achievements[f.Guid] = rec = new AchievementRecord { Guid = f.Guid };
            if (rec.Completed) continue;
            ulong den = DenominatorOf(f);
            ulong cur = Math.Min(Current(a, f), den);
            rec.Tasks.TryGetValue(1, out ulong old);
            if (cur > old) { rec.Tasks[1] = cur; changed = true; }
            if (Math.Max(cur, old) >= den)
            {
                rec.Completed = true;
                changed = true;
                Reward(a, f);
                Log.Info($"feats: {a.Name} completed \"{f.Name}\" ({f.Guid})");
            }
        }
        return changed;
    }

    // Pays a completed feat: one inbox message (skulls, chest, title) and the Chaos Key its live text names.
    private static void Reward(PlayerAccount a, Feat f)
    {
        uint skulls = SkullsOf(f);
        var items = f.RewardItem != 0 ? new[] { new ItemGrant(f.RewardItem, 1) } : null;
        if (skulls > 0 || f.RewardChest != 0 || items != null)
            AccountMessages.Add(a, "Achievement", f.Guid, 0, chestGuid: f.RewardChest, skulls: skulls, items: items);
        if (f.RewardKeyBucket != 0)
        {
            var tpl = AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.BucketId == f.RewardKeyBucket);
            if (tpl != null) AccountKeystones.Grant(a, tpl.Guid, 1);
        }
    }

    // Lowest MMR of a Sabotage rank (ConfigData rankings; a rank number above the tier's ranks means its lowest one).
    private static double SabotageRankMin(ulong arg)
    {
        var tier = (eSabotageTiers)(arg / 10);
        uint rank = (uint)(arg % 10);
        var ranks = ConfigData.BuildSabotageRankings().Where(r => r.TierType == tier).ToList();
        if (ranks.Count == 0) return double.MaxValue;
        var pick = ranks.Where(r => r.TierNumber >= rank).OrderBy(r => r.TierNumber).FirstOrDefault() ?? ranks.OrderByDescending(r => r.TierNumber).First();
        return pick.PlayerMinMMR;
    }

    // Counters fed by a finished game (ClientSession.ApplyMatchResult).
    public static void OnMatch(PlayerAccount a, MatchResult r)
    {
        if (a == null || r == null || r.Cancelled) return;
        var st = r.Stats;
        bool endless = r.GameType == eGameType.PVERift || ConfigData.FindMap(r.MapGuid)?.Type == eMapGameType.MapGameType_Rift;
        if (endless) Max(a, CEndlessWaves, r.WavesReached);
        if (r.KeystoneId != 0 && r.Won) Count(a, CChaosWins);
        if (r.Won && r.PartyLeader) Count(a, CPartyLeaderWins);
        if (st != null)
        {
            Max(a, CCoinInMatch, st.CoinEarned);
            Max(a, CBestCombo, st.PlayerBestCombo);
            Max(a, CDamageTakenInMatch, st.PlayerDamageTaken);
            Count(a, CTrapsBuilt, st.TrapsBuilt);
            Count(a, CHealing, st.PlayerHealingDone);
            var hero = AccountGameData.ItemOrCard(r.HeroGuid)?.Guid ?? 0;
            if (hero == Dobbin) Count(a, CDobbinCoin, st.CoinEarned);
            if (hero == Ivy) Count(a, CIvyHealing, st.PlayerHealingDone);
            if (hero == Hogarth) Max(a, CHogarthDamageTaken, st.PlayerDamageTaken);
            if (hero == Bionka) Max(a, CBionkaDamage, st.TotalDamageDealt);
        }
    }
}

public sealed partial class ClientSession
{
    // Re-evaluates the feats and, when something changed, pushes them (and any reward message).
    public void RefreshAchievements()
    {
        if (Account == null || AccountRules.Achievements.Count == 0) return;
        if (!AchievementSystem.Evaluate(Account)) return;
        SaveAccount();
        PushAchievements();
        PushNewMessages();
    }
}
