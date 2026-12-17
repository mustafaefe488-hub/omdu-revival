using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Static game configuration the live server sent and the client does not ship (final patch, 2019).
//
// Sources, in order of trust:
//   [client]     the decompiled menu (Assembly-CSharp) or its Resources/*.xml
//   [rechained]  Project Rechained / OMDU-SinglePlayer launcher (map file names, which map exists at which difficulty,
//                enemy levels per difficulty), github.com/TimeMaster18/OMDU-SinglePlayer
//   [patchnotes] OMDU patch notes 1.2 - 2.6 (Sabotage map list, Endless map list, "upgrades unlock at level 10")
//   [wiki]       orcsmustdieunchained.fandom.com ("War Mage unlocks at account lvl 8, Master 20, Rift Lord 40",
//                "max level is 100", "250 per level up", Gates of Thuricvod (War Mage): 8 waves, par 7:05)
// Anything else is marked GUESS.
//
// Map IDs are ours (the live list was server-only, GameMapList). Scheme, stable on purpose because accounts store them:
//   survival  B*10000 + 1000 + n     (B = bucket 1..4, n = index in MapTable, 1-based)
//   endless   B*10000 + 2000 + n
//   challenge 3000 + k
//   sabotage  B*10000 + 4000 + n
//   tutorials 444006 / 444048 [client constants], prologue NPE_1..5 444101..444105 (GUESS ids)
public static partial class ConfigData
{
    // ------------------------------------------------------------------ heroes [client DataMap.xml]
    public const ulong HeroCygnus = 100020, HeroHogarth = 100001, HeroIvy = 100003, HeroDobbin = 100019,
        HeroGabriella = 100004, HeroMaximilian = 100005, HeroOziel = 100121, HeroTemper = 100122, HeroTundra = 100408,
        HeroZoey = 100438, HeroYiLin = 101125, HeroBrass = 102595, HeroBlackpaw = 100000, HeroStinkeye = 100052,
        HeroBionka = 100115, HeroMidnight = 100119, HeroSmolder = 100120, HeroBloodspike = 100173, HeroDeadeye = 101058;

    public static readonly ulong[] AllHeroes =
    {
        HeroCygnus, HeroHogarth, HeroIvy, HeroDobbin, HeroGabriella, HeroMaximilian, HeroOziel, HeroTemper, HeroTundra,
        HeroZoey, HeroYiLin, HeroBrass, HeroBlackpaw, HeroStinkeye, HeroBionka, HeroMidnight, HeroSmolder,
        HeroBloodspike, HeroDeadeye,
    };

    public const ulong PveProtoDeck = 100883;           // [client] DataMap ProtoDecks
    public const ulong PrologueCampaignId = 1;          // [client] RPrologueState.InProgressCampaignID
    public const ulong BasicsTutorialMapId = 444006;    // [client] RServiceOfflineTutorial
    public const ulong SurvivalTutorialMapId = 444048;  // [client] RServiceOfflineTutorial
    public const ulong SiegeTutorialMapId = 444123;     // [client] (Siege mode no longer exists in the final patch)

    // The client unlocks the Sabotage tab when the achievement with this GUID is Completed
    // (RCampaignPageMgr.IsSabotageUnlocked): the "Sabotage 101" feat ("Achieve level 5 to unlock Sabotage mode"), whose
    // GUID AchievementSystem resolves; live rule was "Sabotage requires account level 5" [patchnotes 2.2].
    public static ulong SabotageUnlockAchievementGuid => AchievementSystem.SabotageUnlockGuid;
    public const uint SabotageUnlockLevel = 5;

    // ------------------------------------------------------------------ difficulty buckets
    public sealed class BucketDef
    {
        public ulong Id;
        public string Name;
        public uint LevelRequired;          // account level
        public ulong Prerequisite;
        public eMatchmakingType Matchmaking;
        public string EnemyLevelRange;      // shown as "suggested level"
        public int EnemyLevel;              // DefaultOfflineDifficulty for a Survival game at this difficulty [rechained]
        public int SabotageAverageLevel;
        public ulong EventChest;            // [client] EventChests.xml: chest N = "Bucket N Chest"
        public ulong HeroEventChest;        // [client] EventChests.xml: 201..204 HeroicChest "Bucket N"
    }

    public static readonly BucketDef[] Buckets =
    {
        // LevelRequired [wiki]; enemy levels 1/11/26/46 [rechained]; ranges from the Endless notes "(1-10)", "(11-25)",
        // "(46-75)" [patchnotes 1.8]; 26-45 by elimination. SabotageAverageLevel: GUESS. It picks the pre-selected map
        // in the Sabotage map popup (bucket with the nearest average, its first map) [client UICustomGameMapSelectPopup.
        // CalculateMapSelection]; the client's own map-less Prologue bucket 0 (average 0) comes first in that search, so
        // Apprentice's average must stay below 2 x the Sabotage unlock level or the popup indexes an empty list.
        new() { Id = 1, Name = "Apprentice", LevelRequired = 0, Prerequisite = 0, Matchmaking = eMatchmakingType.Tier1,
                EnemyLevelRange = "1-10", EnemyLevel = 1, SabotageAverageLevel = 5, EventChest = 1, HeroEventChest = 201 },
        new() { Id = 2, Name = "War Mage", LevelRequired = 8, Prerequisite = 1, Matchmaking = eMatchmakingType.Tier2,
                EnemyLevelRange = "11-25", EnemyLevel = 11, SabotageAverageLevel = 18, EventChest = 2, HeroEventChest = 202 },
        new() { Id = 3, Name = "Master", LevelRequired = 20, Prerequisite = 2, Matchmaking = eMatchmakingType.Tier3,
                EnemyLevelRange = "26-45", EnemyLevel = 26, SabotageAverageLevel = 35, EventChest = 3, HeroEventChest = 203 },
        new() { Id = 4, Name = "Rift Lord", LevelRequired = 40, Prerequisite = 3, Matchmaking = eMatchmakingType.Tier4,
                EnemyLevelRange = "46-75", EnemyLevel = 46, SabotageAverageLevel = 60, EventChest = 4, HeroEventChest = 204 },
    };

    public static BucketDef FindBucket(ulong id) => Buckets.FirstOrDefault(b => b.Id == id);

    // ------------------------------------------------------------------ maps
    public sealed class MapDef
    {
        public uint Id;
        public string UMap;                 // e.g. "PvE_Baths.umap" [rechained]
        public string DisplayName;          // plain English; the client's Localization.Get falls back to the key
        public eMapGameType Type;
        public ulong BucketId;              // 0 = not in a difficulty bucket
        public int EnemyLevel;              // GRI DefaultOfflineDifficulty to launch with
        public int TrapCap;
        public int StartingCoin;
        public uint NumWaves;               // final wave: Weekly Challenge tab "Waves: N", post-game "Wave X/N", game end. The
                                            // Survival details panel label (MapNumWaves) is inactive in the final client (level8).
        public ulong ParTimeSeconds;
        public ulong HeroGuid;              // forced hero (tutorials); 0 = player's choice
        public string LevelRange = string.Empty;
        public string ChallengeCode = string.Empty;   // weekly challenge: GRI WeeklyChallenge code ("WCBaths01"); "" otherwise
        public string Description = string.Empty;   // shown by the map details / Weekly Challenge tab
        public List<int> EndlessThresholds = new();
        // Map select screen art and details panel (ConfigData.MapDisplay.cs; set by ApplyDisplay from the generated table).
        public string SplashImage = string.Empty;   // atlas "{x}_camp_sm" tile / Resources "MapImages/{x}_camp_med"
        public List<ulong> Mobs = new();            // "Notable Enemies" (DataMap RDBBoss / RDBMob GUIDs)
        public MapCondition Conditions;             // "Special Conditions" icons
        public bool ChineseStyle;                   // red Wu Xing tile style (eMapPresentationStyle.Chinese)

        public GameMap ToNetwork() => new()
        {
            MapID = Id,
            MapName = UMap,                                         // the client launches "{MapName}?PlayerGUID=.." for tutorials
            MapDisplayName = DisplayName,
            MapDescription = Description ?? string.Empty,
            SplashImage = SplashImage ?? string.Empty,
            HeroGUID = HeroGuid,
            DeckGUID = 0,
            SuggestedLevel = EnemyLevel,
            ArrangedGame = false,
            GameType = Type,
            Bots = new List<GameMapBot>(),
            LootText = string.Empty,
            MinionText = string.Empty,
            Leaderboard = Type is eMapGameType.MapGameType_Survival or eMapGameType.MapGameType_Rift or eMapGameType.MapGameType_Challenge,
            NumWaves = NumWaves,
            NormalParTime = ParTimeSeconds,
            EliteParTime = ParTimeSeconds,
            EndlessWaveRatingThresholds = new List<int>(EndlessThresholds),
            PresentationStyle = ChineseStyle ? eMapPresentationStyle.Chinese : eMapPresentationStyle.Default,
            Mobs = new List<ulong>(Mobs),
            SubBucketSuggestedLevelRange = LevelRange,
            FlagBots = Conditions.HasFlag(MapCondition.Bots),
            FlagRifts = Conditions.HasFlag(MapCondition.Rifts),
            FlagOrder = Conditions.HasFlag(MapCondition.Order),
            FlagUnchained = Conditions.HasFlag(MapCondition.Unchained),
            FlagNorthernClan = Conditions.HasFlag(MapCondition.NorthernClan),
            FlagBarbarian = Conditions.HasFlag(MapCondition.Barbarian),
            FlagFireFiends = Conditions.HasFlag(MapCondition.FireFiends),
            FlagPirate = Conditions.HasFlag(MapCondition.Pirate),
            FlagChinese = Conditions.HasFlag(MapCondition.Chinese),
        };
    }

    // n (1-based), umap, name, trap cap, starting coin, buckets with Survival [rechained GameInfo.Maps, final patch].
    // SOURCE trap caps and starting coin: Project Rechained SingleplayerLauncher/Entities/Map.cs (TrapCap, StartingCoin);
    // Gates of Thuricvod 100 also [wiki]. Survival buckets: SOURCE rechained Entities/Battlegrounds/Survival.cs (the 55
    // final-patch battlegrounds). Archmage Library and Riftmaker's Temple are not among them (their onslaughts only
    // carry level-1 GameEndingWaves entries [re/uc ROnslaughtAcademyLibrary01/Temple01]): no Survival there.
    private static readonly (string umap, string name, int cap, int coin, int[] survival)[] MapTable =
    {
        ("PvE_TrainingGrounds.umap",   "Training Grounds",    90, 9000, new[] { 1, 2, 3 }),
        ("PvE_Sewers.umap",            "Academy Sewers",      85, 9000, new[] { 4 }),
        ("PvE_AcademyLibrary.umap",    "Archmage Library",    85, 9000, new int[0]),
        ("PvE_Avalanche.umap",         "Avalanche",          120, 9000, new[] { 3, 4 }),
        ("PvE_BanquetHall.umap",       "Banquet Hall",        85, 9000, new[] { 1, 2, 4 }),
        ("PvE_ASN_CastleGates.umap",   "Castle Gates",        85, 6000, new[] { 3, 4 }),
        ("PvE_2Lane.umap",             "Cliffside Clash",     85, 9000, new[] { 1, 3 }),
        ("PvE_AcademyCanals.umap",     "Confluence",          85, 9000, new[] { 4 }),
        ("PvE_CrogonKeep.umap",        "Crogon Keep",        100, 9000, new[] { 2, 3, 4 }),
        ("PvE_SUR_Pirates.umap",       "Docks at Eventide",   90, 9000, new[] { 3 }),
        ("PvE_Surrounded.umap",        "Eventide Fortress",  120, 9000, new[] { 4 }),
        ("PvE_SUR_NorthernClans.umap", "Eventide Ramparts",  100, 9000, new[] { 1, 2 }),
        ("PvE_FrostBite.umap",         "Frostbite",          110, 9000, new[] { 3, 4 }),
        ("PvE_Corridors.umap",         "Gates of Thuricvod", 100, 9000, new[] { 2, 4 }),
        ("PvE_Highlands.umap",         "Highlands",          110, 9000, new[] { 1, 2, 4 }),
        ("PvE_AcademyDungeon.umap",    "Maximum Security",    85, 9000, new[] { 4 }),
        ("PvE_ASN_NightMarket.umap",   "Midnight Market",     85, 6000, new[] { 2, 4 }),
        ("PvE_Orcatraz.umap",          "Orcatraz",            85, 9000, new[] { 3 }),
        ("PvE_OrcVil_Temple.umap",     "Orcri-La",            85, 9000, new[] { 3 }),
        ("PvE_RestrictedSection.umap", "Restricted Section",  85, 9000, new[] { 2, 4 }),
        ("PvE_AcademyTemple.umap",     "Riftmaker's Temple",  60, 6000, new int[0]),
        ("PvE_SharkIsle.umap",         "Shark Island",       120, 9000, new[] { 2, 3 }),
        ("PvE_SUR_JungleTribe.umap",   "Stables at Eventide",120, 9000, new[] { 2, 3 }),
        ("PvE_Flushed.umap",           "Storm Drain",         85, 9000, new[] { 3 }),
        ("PvE_Mausoleum.umap",         "Temple Graveyard",    85, 9000, new[] { 2, 4 }),
        ("PvE_Baths.umap",             "The Baths",           85, 6000, new[] { 1, 4 }),
        ("PvE_Towering.umap",          "The Falling Folly",   85, 9000, new[] { 3 }),
        ("PvE_TheWall.umap",           "The Wall",           120, 9000, new[] { 2, 3 }),
        ("PvE_ThroneRoom.umap",        "Throne Room",         85, 9000, new[] { 1, 2, 4 }),
        ("PvE_Gap.umap",               "Thuricvod Village",   85, 9000, new[] { 2 }),
        ("PvE_OneWay.umap",            "Unchained Fortress",  85, 9000, new[] { 1, 3 }),
        ("PvE_ASN_WaterGarden.umap",   "Water Garden",        85, 6000, new[] { 1, 3 }),
    };

    // Survival battlegrounds (map, bucket) -> (enemy level, waves, par time seconds): each battleground has its own level.
    // SOURCE: Project Rechained SingleplayerLauncher/Entities/Battlegrounds/Survival.cs (EnemyLevel, WaveCount, ParTime);
    // all 55 wave counts match the game's own ROnslaught*01 GameEndingWaves for that level (re/uc), and Gates of
    // Thuricvod War Mage 8 waves / 7:05 matches [wiki].
    private static readonly Dictionary<(string map, int bucket), (int level, uint waves, ulong par)> SurvivalStats = new()
    {
        [("The Baths", 1)] = (1, 6, 480), [("Eventide Ramparts", 1)] = (2, 8, 600),
        [("Banquet Hall", 1)] = (4, 6, 450), [("Cliffside Clash", 1)] = (5, 6, 650),
        [("Throne Room", 1)] = (6, 8, 575), [("Water Garden", 1)] = (7, 6, 420),
        [("Unchained Fortress", 1)] = (8, 6, 530), [("Highlands", 1)] = (9, 6, 555),
        [("Training Grounds", 1)] = (10, 7, 590), [("Eventide Ramparts", 2)] = (12, 10, 810),
        [("Temple Graveyard", 2)] = (13, 10, 690), [("Banquet Hall", 2)] = (14, 10, 765),
        [("Gates of Thuricvod", 2)] = (15, 8, 425), [("The Wall", 2)] = (16, 10, 900),
        [("Midnight Market", 2)] = (17, 8, 510), [("Training Grounds", 2)] = (18, 9, 705),
        [("Thuricvod Village", 2)] = (19, 8, 555), [("Throne Room", 2)] = (20, 10, 870),
        [("Crogon Keep", 2)] = (21, 10, 840), [("Shark Island", 2)] = (23, 10, 750),
        [("Stables at Eventide", 2)] = (24, 8, 630), [("Highlands", 2)] = (25, 8, 765),
        [("Restricted Section", 2)] = (25, 8, 630), [("Cliffside Clash", 3)] = (26, 9, 875),
        [("The Falling Folly", 3)] = (27, 10, 760), [("Frostbite", 3)] = (28, 10, 735),
        [("Orcatraz", 3)] = (30, 10, 795), [("Unchained Fortress", 3)] = (32, 12, 930),
        [("Water Garden", 3)] = (33, 10, 735), [("Training Grounds", 3)] = (35, 11, 900),
        [("Storm Drain", 3)] = (36, 10, 870), [("Stables at Eventide", 3)] = (37, 10, 780),
        [("The Wall", 3)] = (39, 12, 900), [("Avalanche", 3)] = (40, 10, 930), [("Castle Gates", 3)] = (41, 10, 660),
        [("Docks at Eventide", 3)] = (42, 10, 825), [("Crogon Keep", 3)] = (43, 12, 1080),
        [("Orcri-La", 3)] = (44, 12, 780), [("Shark Island", 3)] = (45, 12, 1080), [("The Baths", 4)] = (46, 14, 720),
        [("Maximum Security", 4)] = (48, 14, 1005), [("Throne Room", 4)] = (50, 12, 945),
        [("Restricted Section", 4)] = (52, 14, 900), [("Midnight Market", 4)] = (53, 12, 720),
        [("Banquet Hall", 4)] = (55, 12, 825), [("Confluence", 4)] = (57, 14, 930),
        [("Frostbite", 4)] = (59, 12, 825), [("Gates of Thuricvod", 4)] = (62, 12, 795),
        [("Temple Graveyard", 4)] = (63, 12, 840), [("Highlands", 4)] = (65, 14, 1185),
        [("Avalanche", 4)] = (66, 12, 1065), [("Castle Gates", 4)] = (67, 12, 840),
        [("Academy Sewers", 4)] = (68, 14, 810), [("Crogon Keep", 4)] = (70, 14, 1365),
        [("Eventide Fortress", 4)] = (75, 14, 1215)
    };

    // Endless [patchnotes 1.8: "New Endless Maps: Baths (1-10), Throne Room (11-25), Crogon Keep (46-75), The Wall
    // (76-100)"; 2.5: Castle Gates got Endless]. Since 1.6 "when players unlock a new difficulty, they also unlock a
    // corresponding Endless level" [patchnotes 1.6], so each Endless map sits in a difficulty bucket and is locked with
    // it. The client lists Endless bucket by bucket, each bucket's maps in GameMaps order, locked buckets included
    // [client UICampaignRiftsTab -> UICampaignMapListFrame.LoadCampaignViewByBuckets]; it shows SuggestedLevel and
    // the per-map SubBucketSuggestedLevelRange (the "(1-10)" ranges) [client UIMapItem].
    // Bucket of Castle Gates (26-45 -> Master) and The Wall (76-100 -> Rift Lord): GUESS.
    // Open question: Project Rechained Endless.cs lists 12 Endless maps (also Banquet Hall, Highlands, Thuricvod
    // Village, Shark Island, Frostbite, Avalanche, Eventide Fortress, all at one level 75), and the wiki has
    // "<map> (Endless)" pages for Highlands, Frostbite, Shark Island, Banquet Hall, Avalanche and Thuricvod Village.
    // Those pages may date from the pre-1.6 beta Endless (searched: pages not readable, no level ranges found); the
    // patch notes only ever name the five maps below, one per level range, so the list stays at five.
    private static readonly (string name, int bucket, string range, int enemyLevel)[] EndlessTable =
    {
        ("The Baths", 1, "1-10", 1), ("Throne Room", 2, "11-25", 11), ("Castle Gates", 3, "26-45", 26),
        ("Crogon Keep", 4, "46-75", 46), ("The Wall", 4, "76-100", 76),
    };

    // Sabotage maps [patchnotes 2.1-2.6: Falling Folly 2.1, Academy Sewers 2.2, Stables 2.3, Temple Graveyard 2.4,
    // Midnight Market / Castle Gates 2.5-2.6]. Every one of these maps has Sabotage wave blocks in its onslaught
    // (GetHeadToHeadLevel branches, re/uc ROnslaught*01). Temple Graveyard is Master/Rift Lord only [patchnotes 2.4].
    // Throne Room has no Apprentice Sabotage: ROnslaughtThroneRoom01 only has HeadToHead blocks for levels 11-25, 26-45
    // and 46-100, while every map the patch notes put in Apprentice Sabotage also has a 1-10 block [re/uc].
    // Every other map in every bucket, and the order inside a bucket (patch order), is a GUESS (searched patch notes,
    // wiki, Steam: no per-difficulty Sabotage list). Which umap Sabotage really loaded is unknown: GUESS same file as Survival.
    private static readonly (string name, int[] buckets)[] SabotageTable =
    {
        ("The Falling Folly", new[] { 1, 2, 3, 4 }), ("Restricted Section", new[] { 1, 2, 3, 4 }),
        ("Banquet Hall", new[] { 1, 2, 3, 4 }), ("Throne Room", new[] { 2, 3, 4 }), ("Orcri-La", new[] { 1, 2, 3, 4 }),
        ("The Baths", new[] { 1, 2, 3, 4 }), ("Academy Sewers", new[] { 1, 2, 3, 4 }),
        ("Stables at Eventide", new[] { 1, 2, 3, 4 }), ("Temple Graveyard", new[] { 3, 4 }),
        ("Midnight Market", new[] { 1, 2, 3, 4 }), ("Castle Gates", new[] { 1, 2, 3, 4 }),
    };

    // Weekly challenges of the live game: title, map, the game's challenge code (GRI WeeklyChallenge, selects the
    // onslaught's "WC..." wave block), final wave, par time (s), starting coin, allowed heroes, fixed deck (traps, gear,
    // guardians). SOURCE: Project Rechained SingleplayerLauncher/Entities/Battlegrounds/WeeklyChallenge.cs (23 challenges:
    // heroes, loadout, StartingCoin, ParTime; item names resolved to DataMap GUIDs; its "Lightning Ring" has no DataMap
    // item and is left out; The Merc's Litter uses Flame Bracers per its own note). Codes and waves: SOURCE re/uc
    // ROnslaught*01 GameEndingWaves WeeklyChallenge entries (e.g. WCWaterGarden01 = 1 wave = "Memory Lanes: 1 wave";
    // WCOrcatraz01 doubles each wave = "Doublets!"). Freezed to Meet You / Gotta Go Fast -> WCOrcatraz02: GUESS.
    // The rotation order and dates of the live schedule: GUESS (searched: not documented).
    private static readonly (uint id, string title, string map, string code, uint waves, ulong par, int coin, ulong[] heroes, ulong[] deck)[] ChallengeTable =
    {
        (3001, "Alms for the Poor", "Temple Graveyard", "WCMausoleum01", 6, 660, 9000, new ulong[] { 100001, 100000, 100120 },
            new ulong[] { 100345, 100565, 100042, 100934, 100393, 100036, 100497, 100937 }),
        (3002, "Do The Trap Shuffle", "Temple Graveyard", "WCMausoleum01", 6, 360, 30000, new ulong[] { 100020, 100000, 100408 },
            new ulong[] { 100091, 100051, 100454, 100037, 101198, 100563, 100043, 100886, 100954, 100971 }),
        (3003, "Dodge City", "Gates of Thuricvod", "WCCorridors01", 5, 450, 9000, new ulong[] { 100004, 100438, 100120 },
            new ulong[] { 100091, 100089, 100040, 100468, 100093, 100043, 100954 }),
        (3004, "Doublets!", "Orcatraz", "WCOrcatraz01", 5, 360, 9000, new ulong[] { 100122, 100408, 100438 },
            new ulong[] { 100344, 100091, 100042, 100089, 100040, 100036, 100390, 101782, 100991 }),
        (3005, "Freezed to Meet You", "Orcatraz", "WCOrcatraz02", 5, 435, 6000, new ulong[] { 100408, 100001, 100438 },
            new ulong[] { 100252, 100345, 100454, 100092, 100936, 100393, 101095, 100336, 100954 }),
        (3006, "Fun with Physics", "Thuricvod Village", "WCGap01", 6, 375, 9000, new ulong[] { 100004, 100438, 100003 },
            new ulong[] { 100354, 100089, 100090, 100890, 100886, 100954 }),
        (3007, "Gotta Go Fast", "Orcatraz", "WCOrcatraz02", 5, 240, 9000, new ulong[] { 100122, 100020, 100019 },
            new ulong[] { 100091, 100344, 100042, 100089, 100040, 100036, 100390 }),
        (3008, "Grand Finale", "Midnight Market", "WCMidnightMarket01", 6, 300, 6000, new ulong[] { 100438, 100005, 100003 },
            new ulong[] { 100558, 100250, 100565, 100938, 100487, 100335, 100336, 100334 }),
        (3009, "I'm the Boss Now", "The Baths", "WCBaths01", 5, 240, 6000, new ulong[] { 101058, 100020, 100119 },
            new ulong[] { 100344, 100422, 100247, 100397 }),
        (3010, "Inferiority Complex", "The Falling Folly", "WCTowering01", 6, 360, 9000, new ulong[] { 100001, 100173, 100115 },
            new ulong[] { 100399, 100091, 100454, 100890, 100090, 100558, 100089, 100510, 100249 }),
        (3011, "Keep Your Distance", "Training Grounds", "WCTrainingGrounds01", 6, 630, 9000, new ulong[] { 101058, 100005, 100003 },
            new ulong[] { 100091, 100051, 100454, 100042, 100037, 100038, 100468, 100390, 100336, 100954, 101147 }),
        (3012, "Library-rinth", "Archmage Library", "WCAcademyLibrary01", 6, 600, 9000, new ulong[] { 100020, 100120, 100121 },
            new ulong[] { 100091, 100051, 100454, 100042 }),
        (3013, "Memory Lanes", "Water Garden", "WCWaterGarden01", 1, 240, 6000, new ulong[] { 100005, 100438, 100003 },
            new ulong[] { 100037, 100040 }),
        (3014, "Off the Chain!", "Maximum Security", "WCAcademyDungeon01", 5, 400, 9000, new ulong[] { 100121, 100020, 100173 },
            new ulong[] { 100345, 100051, 100454, 100334, 100633, 100517, 100513, 101095 }),
        (3015, "One and Done", "Restricted Section", "WCRestrictedSection01", 6, 600, 9000, new ulong[] { 100020, 100005, 100438 },
            new ulong[] { 100252, 100344, 100454, 100113, 100040, 100090, 100468, 100890, 100042, 100954, 100971 }),
        (3016, "Playing With Fire", "Banquet Hall", "WCBanquet01", 5, 330, 9000, new ulong[] { 100001, 100003, 100438 },
            new ulong[] { 100344, 100573, 100510, 100335, 100336, 100247 }),
        (3017, "Purple Maze", "Eventide Fortress", "WCSurrounded01", 6, 720, 9000, new ulong[] { 100004, 100121, 100052 },
            new ulong[] { 100345, 100344, 100454, 100565, 100250, 100139, 100037, 100571, 100093, 100952, 101841 }),
        (3018, "Rift Instability", "Stables at Eventide", "WCJungle01", 5, 330, 9000, new ulong[] { 100115, 100408, 100000 },
            new ulong[] { 100091, 100036, 100250, 100113, 100040, 100089 }),
        (3019, "Rolling in it", "Academy Sewers", "WCSewers01", 6, 480, 9000, new ulong[] { 100019, 100020, 100120 },
            new ulong[] { 100345, 100344, 100565, 100113, 100037, 100886, 100093, 100890, 100250, 100954, 100955 }),
        (3020, "The Merc's Litter", "Confluence", "WCAcademyCanals01", 5, 360, 9000, new ulong[] { 100005, 100001, 100003 },
            new ulong[] { 100046, 100399, 100454, 100422, 100247, 100397, 100991 }),
        (3021, "Vanishing Act", "Frostbite", "WCFrostbite01", 6, 450, 9000, new ulong[] { 100004, 100003, 100438 },
            new ulong[] { 100344, 100400, 100042, 100089, 100040, 100038, 100390 }),
        (3022, "We Can Rebuild It", "Docks at Eventide", "WCSUR_Pirates01", 4, 500, 9000, new ulong[] { 100052, 100004, 100119 },
            new ulong[] { 100345, 100344, 100454, 100250, 100089, 100043, 100093, 100991, 100955 }),
        (3023, "Your Own Devices", "The Wall", "WCTheWall01", 6, 450, 9000, new ulong[] { 100120, 100119, 100121 },
            new ulong[] { 100091, 100252, 100565, 100954, 100955 }),
    };

    public static readonly List<MapDef> Maps = BuildMaps();
    private static readonly Dictionary<uint, MapDef> MapsById = Maps.ToDictionary(m => m.Id);

    public static MapDef FindMap(ulong id) => id <= uint.MaxValue && MapsById.TryGetValue((uint)id, out var m) ? m : null;

    public static GameMapList BuildGameMapList()
    {
        var list = new GameMapList();
        foreach (var m in Maps) list.GameMaps.Add(m.ToNetwork());
        return list;
    }

    private static int MapIndex(string name)
    {
        for (int i = 0; i < MapTable.Length; i++)
            if (MapTable[i].name == name) return i + 1;
        throw new InvalidOperationException("unknown map " + name);
    }

    private static List<MapDef> BuildMaps()
    {
        var maps = new List<MapDef>();

        // Tutorials and prologue [rechained IniConfig.Maps: NPE_1..5, NewbieTutorial, TutorialSurvival].
        string[] npe = { "Grand Foyer", "Archmage Library", "Dungeon", "Canals", "Riftmaker's Temple" };
        for (int i = 0; i < npe.Length; i++)
            maps.Add(new MapDef
            {
                Id = (uint)(444101 + i), UMap = $"NPE_{i + 1}.umap", DisplayName = $"Prologue {i + 1}: {npe[i]}",
                Type = eMapGameType.MapGameType_Tutorial, EnemyLevel = 1, TrapCap = 85, StartingCoin = 6000,
                NumWaves = 0, ParTimeSeconds = 0,
            });
        maps.Add(new MapDef
        {
            Id = (uint)BasicsTutorialMapId, UMap = "NewbieTutorial.umap", DisplayName = "Basics Tutorial",
            Type = eMapGameType.MapGameType_Tutorial, EnemyLevel = 1, TrapCap = 85, StartingCoin = 6000,
        });
        maps.Add(new MapDef
        {
            Id = (uint)SurvivalTutorialMapId, UMap = "TutorialSurvival.umap", DisplayName = "Survival Tutorial",
            Type = eMapGameType.MapGameType_Tutorial, EnemyLevel = 1, TrapCap = 85, StartingCoin = 6000,
        });

        // Survival, per difficulty, in the live order: each difficulty listed its battlegrounds by rising enemy level,
        // so Apprentice starts at The Baths (level 1) [rechained Survival.cs Id order, which SurvivalStats follows;
        // ties such as Highlands / Restricted Section 25 keep that order]. The client shows a bucket's maps in the
        // order of PacketBattlegroundBucket.GameMaps [client RDBBattlegroundBucket.MapList], which is this order
        // (UICampaignMapListFrame.RebuildMapScrollView keeps packet order; MapGrid sorting is off by design).
        // Same per-difficulty order on speedrun.com/orcs_must_die_unchained (its level list: Apprentice "The Baths,
        // Eventide Ramparts, Banquet Hall, Cliffside Clash, Throne Room, Unchained Fortress, Highlands, Training
        // Grounds", likewise War Mage / Master / Rift Lord; made before Water Garden, Midnight Market and Castle Gates).
        // Pre-selected map when the tab opens [client RebuildMapScrollView]: the first map with the fewest stars, so a
        // new player lands on The Baths. Ids stay MapTable-based (B*10000 + 1000 + n), so saved progress is unaffected.
        var survivalRank = SurvivalStats.Keys.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i);
        var survival = MapTable.SelectMany((t, i) => t.survival.Select(b => (t, n: i + 1, b)))
                               .OrderBy(x => x.b).ThenBy(x => survivalRank[(x.t.name, x.b)]);
        foreach (var (t, n, b) in survival)
        {
            var bucket = Buckets[b - 1];
            maps.Add(new MapDef
            {
                Id = (uint)(b * 10000 + 1000 + n), UMap = t.umap, DisplayName = t.name,
                Type = eMapGameType.MapGameType_Survival, BucketId = bucket.Id, EnemyLevel = SurvivalStats[(t.name, b)].level,
                TrapCap = t.cap, StartingCoin = t.coin, LevelRange = bucket.EnemyLevelRange,
                NumWaves = SurvivalStats[(t.name, b)].waves,        // SOURCE: SurvivalStats (rechained + re/uc)
                ParTimeSeconds = SurvivalStats[(t.name, b)].par,    // SOURCE: SurvivalStats (rechained)
            });
        }

        // Endless.
        foreach (var e in EndlessTable)
        {
            int n = MapIndex(e.name);
            var t = MapTable[n - 1];
            maps.Add(new MapDef
            {
                Id = (uint)(e.bucket * 10000 + 2000 + n), UMap = t.umap, DisplayName = t.name + " (Endless)",
                Type = eMapGameType.MapGameType_Rift, BucketId = (ulong)e.bucket, EnemyLevel = e.enemyLevel,
                TrapCap = t.cap, StartingCoin = t.coin, LevelRange = e.range,
                NumWaves = 0, ParTimeSeconds = 0,
                EndlessThresholds = new List<int> { 5, 10, 15, 20, 25 },   // SOURCE: Steam "5-Star Guide" (sharedfiles 904108427): Endless stars at 5/10/15/20/25 waves
            });
        }

        // Sabotage.
        foreach (var s in SabotageTable)
        {
            int n = MapIndex(s.name);
            var t = MapTable[n - 1];
            foreach (int b in s.buckets)
            {
                var bucket = Buckets[b - 1];
                maps.Add(new MapDef
                {
                    Id = (uint)(b * 10000 + 4000 + n), UMap = t.umap, DisplayName = t.name,
                    Type = eMapGameType.MapGameType_Sabotage, BucketId = bucket.Id, EnemyLevel = bucket.EnemyLevel,
                    TrapCap = t.cap, StartingCoin = t.coin, LevelRange = bucket.EnemyLevelRange,
                    // SOURCE: re/uc ROnslaught*01 GameEndingWaves: HeadToHeadLevelMax 10/25 -> 6 waves, 45/100 -> 8 waves
                    // on every Sabotage map (Sabotage chests for waves 2/4/6/8 [client EventChests.xml]).
                    NumWaves = b <= 2 ? 6u : 8u, ParTimeSeconds = 0,
                });
            }
        }

        // Weekly challenge.
        foreach (var c in ChallengeTable)
        {
            var t = MapTable[MapIndex(c.map) - 1];
            maps.Add(new MapDef
            {
                // The tab is already titled Weekly Challenge and shows this name as the map name (UIWeeklyChallengeTab
                // MapNameLabel = DisplayName [client]); the wiki lists the challenge battleground under its plain title
                // ("Your Own Devices", Weekly Challenge, on The Wall's page) [wiki].
                Id = c.id, UMap = t.umap, DisplayName = c.title,
                Description = ChallengeDescriptions.GetValueOrDefault(c.title, string.Empty),
                Type = eMapGameType.MapGameType_Challenge, EnemyLevel = 30,   // GUESS (searched rechained/re/uc: WC wave blocks ignore level)
                TrapCap = t.cap, StartingCoin = c.coin, LevelRange = "30",
                NumWaves = c.waves, ParTimeSeconds = c.par,                  // SOURCE: ChallengeTable
                ChallengeCode = c.code,
            });
        }
        foreach (var m in maps) ApplyDisplay(m);   // art, notable enemies, special conditions, level range (ConfigData.MapDisplay.cs)
        return maps;
    }

    public static List<PacketBattlegroundBucket> BuildBattlegroundBuckets() => Buckets.Select(b => new PacketBattlegroundBucket
    {
        BucketID = b.Id,
        AnimaticDefinitionID = 0,                   // animatics are disabled by GameModeConfig.xml (AllowAnimatics=false)
        NameLocKey = b.Name,
        DescriptionLocKey = string.Empty,
        // SOURCE: the menu's resources.assets holds Texture2D panel_bucket_1..5 and header_bucket_1..4 (plus
        // panel_prologue for the client-side bucket 0); UIBattlegroundBucketDisplay / UICampaignBattlegroundTab load
        // Resources "BattleSelectPage/panel_{SpriteName}" / "header_{SpriteName}" and log "Failed to load banner for
        // bucket" otherwise (player's output_log with "bucket1").
        SpriteName = "bucket_" + b.Id,
        EventChestGUID = b.EventChest,
        HeroEventChestGUID = b.HeroEventChest,
        LevelRequired = b.LevelRequired,
        PrerequisiteBucketID = b.Prerequisite,
        MatchmakingType = b.Matchmaking,
        GameMaps = Maps.Where(m => m.BucketId == b.Id && m.Type is eMapGameType.MapGameType_Survival or eMapGameType.MapGameType_Rift)
                       .Select(m => (ulong)m.Id).ToList(),
        SuggestedLevelRangeLocKey = b.EnemyLevelRange,
    }).ToList();

    public static List<PacketSabotageBucket> BuildSabotageBuckets() => Buckets.Select(b => new PacketSabotageBucket
    {
        BucketID = b.Id,
        AverageLevel = b.SabotageAverageLevel,
        GameMaps = Maps.Where(m => m.BucketId == b.Id && m.Type == eMapGameType.MapGameType_Sabotage).Select(m => (ulong)m.Id).ToList(),
    }).ToList();

    // ------------------------------------------------------------------ account level
    public const uint MaxAccountLevel = 100;   // [wiki] "max level is 100"

    // XP needed to go from level L-1 to L (client: RXPBar uses GetXPNeededForLevel(level + 1); level 1 = 0).
    // GUESS (searched wiki, Steam forums/guides, patch notes 1.2-2.7.1 incl. the softpedia changelog mirror, Reddit,
    // gamefaqs/neoseeker (blocked)): no XP table was ever published. Anchors: "Rank 39 takes 445 xp to level" (level
    // 39 -> 40, 2016, level cap already 100) and "Survival can give over 300 xp in a single game ... 2.5-3 games for 1
    // level" (steamcommunity.com/app/427270/discussions/1/365163686086009453); "much steeper than Battle level" [wiki
    // Game_Mechanics]; a 2.1 quest paying "75 experience" (patch 2.1 notes) confirms XP in the hundreds. Quadratic curve
    // through 100 XP at level 2 and 445 XP at level 40 (2395 XP at level 100, ~86k XP in total).
    public static uint XpForLevel(uint level) => level <= 1 ? 0 : 100 + 345 * (level - 2) * (level - 2) / 1444;

    public static List<PacketLevelCurveEntry> BuildLevelCurve()
    {
        var l = new List<PacketLevelCurveEntry>();
        for (uint lv = 1; lv <= MaxAccountLevel; lv++) l.Add(new PacketLevelCurveEntry { Level = lv, XP = XpForLevel(lv) });
        return l;
    }

    // Trap upgrade tiers 2..7 [client CraftRecipes.xml: recipe GUID = 1000 + 6*trapIndex + (tier-2), 54 traps].
    // Upgrades start unlocking at account level 10 [patchnotes 1.2]; the later tiers' levels are a GUESS (searched: the
    // 1.6+ wiki/guides only say upgrades cost duplicates + skulls [Release 1.6 notes]; tier level gates undocumented; not
    // in the softpedia 1.2-2.7.1 changelog. Project Rechained matches tiers to battleground level (tier 2 from level 5,
    // 3 from 21, 4 from 30, 5 from 40, 6 from 50, 7 from 62, Survival.cs TrapTier) but that is the launcher's own choice).
    public static readonly (uint tier, uint level)[] UpgradeTierUnlockLevels =
        { (2, 10), (3, 13), (4, 16), (5, 20), (6, 25), (7, 30) };
    public const int UpgradeRecipeTrapCount = 54;

    public static IEnumerable<ulong> UpgradeRecipesForTier(uint tier)
    {
        for (int i = 0; i < UpgradeRecipeTrapCount; i++) yield return (ulong)(1000 + 6 * i + (tier - 2));
    }

    // Trait slots: 4 per loadout [wiki Game_Mechanics "Loadouts"]; the client shows "unlocks at level N" from
    // MaxTraitSlots (UICardSlot), so they were level-gated. Levels: GUESS (searched wiki/Steam/guides, softpedia
    // 1.2-2.7.1 changelog, worthplaying 1.2 notes, game UnrealScript/ini: not documented).
    public static uint TraitSlotsForLevel(uint level) => level >= 30 ? 4u : level >= 20 ? 3u : level >= 10 ? 2u : level >= 3 ? 1u : 0u;

    // Heroes granted by level-up: none. SOURCE: Release 1.6 notes (steamcommunity.com/app/427270/discussions/3/
    // 152390648081219056/): players own Maximilian, Gabriella and Blackpaw, "additional heroes can be purchased from the
    // store with either gold or skulls"; nothing later documents hero level rewards.
    public static readonly (uint level, ulong hero)[] HeroLevelUnlocks = Array.Empty<(uint, ulong)>();

    // SOURCE: https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics "Each level-up grants 250 Skulls".
    public const uint SkullsPerLevelUp = 250;

    // No bonus chest when a difficulty unlocks: GUESS (searched wiki/patch notes: only the level-up skulls are documented).
    public static IEnumerable<BaseAwardEntry> LevelUpAwards(uint level)
    {
        if (level >= 2) yield return new SkullsCredit { Quantity = SkullsPerLevelUp, HardAwardType = HardAwardTypes.Skulls };
        foreach (var h in HeroLevelUnlocks.Where(h => h.level == level))
            yield return new ItemAward { AwardInventoryGUID = h.hero, Quantity = 1, HardAwardType = HardAwardTypes.ItemCredit };
    }

    // One entry per level 1..MaxAccountLevel, then the "over level" template (client: the LAST entry is removed from the
    // list and cloned for every level above the previous one). UnlockedCraftRecipes is cumulative per entry: the client
    // checks only FindLatestUnlock(level).UnlockedCraftRecipes and diffs consecutive levels for "new" recipes.
    // AwardItem must be a concrete BaseAwardItem subclass: the base class serializes as type id 0 = null on the client,
    // and RDBLevelUnlock dereferences PlayerAward.Awards.
    public static List<PacketLevelUnlock> BuildLevelUnlocks()
    {
        var l = new List<PacketLevelUnlock>();
        for (uint lv = 1; lv <= MaxAccountLevel + 1; lv++)
        {
            bool over = lv == MaxAccountLevel + 1;
            var award = new LevelUnlockAward { Level = lv };
            award.Awards.AddRange(over
                ? new BaseAwardEntry[] { new SkullsCredit { Quantity = SkullsPerLevelUp, HardAwardType = HardAwardTypes.Skulls } }
                : LevelUpAwards(lv));
            var u = new PacketLevelUnlock
            {
                PlayerLevel = (ushort)lv,
                Title = over ? "Over Level" : $"Level {lv}",
                Description = string.Empty,
                Portrait = string.Empty,
                AllowedGameType = eGameType.All,
                DefaultGameType = eGameType.PVEMatchmadeSurvival,
                MaxTraitSlots = TraitSlotsForLevel(lv),
                PlayerAward = award,
            };
            foreach (var t in UpgradeTierUnlockLevels.Where(t => t.level <= lv))
                foreach (ulong r in UpgradeRecipesForTier(t.tier))
                    u.UnlockedCraftRecipes.Add(new PacketUnlockedCraftRecipe { CraftRecipeGUID = r });
            l.Add(u);
        }
        return l;
    }

    // ------------------------------------------------------------------ trap tiers
    // 7 tiers [patchnotes 1.2 "seven upgrade tiers"], Strength = tier-1 [client FindTrapTier]. Part slots 1..3 open at
    // tiers 3, 5, 7: the client shows tier art at 2/4/6 and 3 part slots (UIUpgradeWidget); exact tiers GUESS.
    public static List<TrapTier> BuildTrapTiers()
    {
        var l = new List<TrapTier>();
        for (uint s = 0; s <= 6; s++) l.Add(new TrapTier { Strength = s, SlotAvailable = s == 2 || s == 4 || s == 6 });
        return l;
    }

    // ------------------------------------------------------------------ prologue campaign (campaign 1)
    // [client] RProloguePageMgr / UIMissionBase / RPrologueState: campaign ID 1, the workshop step after 3 completed
    // missions, Survival unlock after 5 ("SurvivalUnlockedIndex = 5", needs a 6th sequential mission), optional mission 0
    // always available. Tutorial-type missions are launched locally by the menu ("{MapName}?PlayerGUID=..").
    // Order/heroes of the missions and the 6th mission being the Survival Tutorial: GUESS. The final patch no longer
    // showed the prologue to new players [patchnotes 2.6]; the account area marks these missions completed.
    public static List<PacketCampaign> BuildCampaigns()
    {
        var c = new PacketCampaign { CampaignID = PrologueCampaignId, Name = "Prologue" };
        ulong prev = 0;
        for (int i = 0; i < 5; i++)
        {
            var m = TutorialMission((ulong)(i + 1), (ulong)(444101 + i), prev);
            if (i == 2)   // workshop step: "craft" one of these (GUESS: three apprentice-chest traps)
                m.CraftableItems.AddRange(new ulong[] { 100037 /*Brimstone*/, 100042 /*Tar Trap*/, 100041 /*Swinging Mace*/ });
            c.SequentialMissions.Add(m);
            prev = m.MissionID;
        }
        c.SequentialMissions.Add(TutorialMission(6, SurvivalTutorialMapId, prev));
        c.NonSequentialMissions.Add(TutorialMission(101, BasicsTutorialMapId, 0));
        return new List<PacketCampaign> { c };
    }

    private static PacketCampaignMission TutorialMission(ulong missionId, ulong mapId, ulong prerequisite)
    {
        var m = new PacketCampaignMission
        {
            NameLocKey = string.Empty,   // the client labels missions by index (GameSelectPage_*_Name_NN)
            MissionID = missionId,
            GameMapID = mapId,
            GameType = eGameType.Tutorial,
            StarsAvailable = false,
            HeroGUID = HeroMaximilian,   // GUESS
            PrerequisiteMissionID = prerequisite,
        };
        // GUESS: first completion of each prologue mission pays 250 skulls.
        var award = new TutorialRewardsAward();
        award.Awards.Add(new SkullsCredit { Quantity = 250, HardAwardType = HardAwardTypes.Skulls });
        m.MissionAwards.Add(award);
        return m;
    }

    public static PacketCampaignMission FindCampaignMission(ulong campaignId, ulong missionId)
    {
        var c = Campaigns.FirstOrDefault(x => x.CampaignID == campaignId);
        return c?.SequentialMissions.Concat(c.NonSequentialMissions).FirstOrDefault(m => m.MissionID == missionId);
    }

    public static readonly List<PacketCampaign> Campaigns = BuildCampaigns();

    // ------------------------------------------------------------------ weekly challenge
    // Rotates every Monday 00:00 UTC (GUESS) through ChallengeTable. ChallengeID = weeks since 2019-01-07.
    private static readonly DateTime ChallengeEpoch = new(2019, 1, 7, 0, 0, 0, DateTimeKind.Utc);

    // Default deck when a challenge row has none. Per-challenge decks: SOURCE ChallengeTable (rechained).
    public static readonly ulong[] ChallengeDeck =
    {
        100036 /*Arrow Wall*/, 100040 /*Floor Spikes*/, 100090 /*Push Trap*/, 100042 /*Tar Trap*/,
        100037 /*Brimstone*/, 100043 /*Wall Blades*/, 100454 /*Barricade*/,
        100046 /*Flame Bracers*/, 100091 /*Ring of Storms*/,
    };

    public static PacketChallenge BuildActiveChallenge(DateTime utcNow)
    {
        long week = (long)Math.Floor((utcNow - ChallengeEpoch).TotalDays / 7.0);
        if (week < 0) week = 0;
        var map = ChallengeTable[(int)(week % ChallengeTable.Length)];
        var ch = new PacketChallenge
        {
            ChallengeID = (ulong)(week + 1),
            GameMapID = map.id,
            ChallengeStartDate = ChallengeEpoch.AddDays(7 * week),
            Deck = new PacketDeckContents { DeckGUID = 0, DeckProtoGUID = PveProtoDeck, DeckItems = (map.deck.Length > 0 ? map.deck : ChallengeDeck).ToList() },
        };
        ch.AllowedHeroes.AddRange(map.heroes.Length > 0 ? map.heroes : AllHeroes);
        return ch;
    }

    // ------------------------------------------------------------------ event chest contents
    public static List<EventChestProto> BuildEventChestContents()
    {
        var l = new List<EventChestProto>
        {
            Chest(1, ChestBucket1Items), Chest(2, ChestBucket2Items), Chest(3, ChestBucket3Items), Chest(4, ChestBucket4Items),
        };
        // Premium Shoppe and vanity chests: the same pools StoreChests.Open draws from.
        foreach (var (guid, items) in StoreChests.DisplayContents()) l.Add(Chest(guid, items.ToArray()));
        // Bulk purchase [patchnotes 2.3 "bundles of chests"]; amounts GUESS (searched: patch 2.3 page unreachable, not quoted elsewhere).
        foreach (var c in l.Where(c => c.EventChestGUID <= 4 || c.EventChestGUID == 51))
        {
            c.IsBulkPurchasable = true;
            c.BulkPurchaseQuantities.AddRange(new[] { 5, 10 });
        }
        return l;
    }

    private static EventChestProto Chest(ulong guid, ulong[] items)
    {
        var p = new EventChestProto { EventChestGUID = guid, ShouldShowItems = true };
        foreach (ulong i in items) p.Items.Add(new EventChestProtoItem { InventoryItemGUID = i, Quantity = 1 });
        return p;
    }

    // ------------------------------------------------------------------ daily login rewards
    // Kinds of rewards [wiki Game_Mechanics]: "Skulls, Gold, Survival Chests (highest difficulty unlocked), Consumable
    // Chests and Chaos Trials Keys"; logins need not be consecutive; a Survival chest "every 7 days" [wiki Chest, Steam
    // "Chest Guide"], the client treats every 7th day as a milestone. 28-day period and the skull/gold amounts: GUESS
    // (searched wiki, Steam forums, softpedia 1.2-2.7.1 changelog: only a 2016 "10-20 gold a week" report).
    // The Apprentice chest stands for "highest
    // difficulty unlocked"; the login handler swaps in the player's top bucket chest.
    public const uint DailyLoginPeriod = 28;

    public static List<PacketDailyLoginPeriodEntry> BuildDailyLoginRewards()
    {
        var l = new List<PacketDailyLoginPeriodEntry>();
        for (uint d = 1; d <= DailyLoginPeriod; d++)
        {
            BaseAwardEntry e = d switch
            {
                _ when d % 7 == 0 => new ChestAward { EventChestGUID = 1, Quantity = 1, HardAwardType = HardAwardTypes.EventChest },
                _ when d % 7 == 3 => new GoldCredit { Quantity = 10, HardAwardType = HardAwardTypes.Gold },
                12 or 26 => new ChestAward { EventChestGUID = 4101, Quantity = 1, HardAwardType = HardAwardTypes.EventChest },   // Chaos Trials key
                _ => new SkullsCredit { Quantity = 250, HardAwardType = HardAwardTypes.Skulls },
            };
            var award = new DailyLoginAward { Day = d };
            award.Awards.Add(e);
            l.Add(new PacketDailyLoginPeriodEntry { Day = d, AwardItem = award });
        }
        return l;
    }

    // ------------------------------------------------------------------ sabotage
    // Bronze..Diamond [client eSabotageTiers; patchnotes 2.0]. Three minor tiers per major (TierNumber 3 = lowest) and
    // the MMR bounds: GUESS (searched softpedia 1.2-2.7.1 changelog: only "5 placement matches" [2.6] is documented).
    // TierName is the major name: the client builds sprite "Ico_{TierName}_sm/_lg" and loc key
    // "SabotageTiers_{TierName}". Ranges must be contiguous: FindTierForPlayerMMR returns null otherwise.
    public static List<SabotageRankingDefinitionForNetwork> BuildSabotageRankings()
    {
        var l = new List<SabotageRankingDefinitionForNetwork>();
        var majors = new (eSabotageTiers type, string name, double min, double max, int minors)[]
        {
            (eSabotageTiers.Bronze, "Bronze", 0, 1200, 3), (eSabotageTiers.Silver, "Silver", 1200, 1500, 3),
            (eSabotageTiers.Gold, "Gold", 1500, 1800, 3), (eSabotageTiers.Platinum, "Platinum", 1800, 2100, 3),
            (eSabotageTiers.Diamond, "Diamond", 2100, 1e9, 1),
        };
        ulong id = 1;
        foreach (var m in majors)
        {
            double step = m.minors == 1 ? m.max - m.min : (m.max - m.min) / m.minors;
            for (int i = 0; i < m.minors; i++)
            {
                double lo = m.min + step * i, hi = i == m.minors - 1 ? m.max : m.min + step * (i + 1);
                l.Add(new SabotageRankingDefinitionForNetwork
                {
                    TierType = m.type, TierID = id++, TierName = m.name, TierNumber = (uint)(m.minors - i),
                    PlayerMinMMR = lo, PlayerMaxMMR = hi, GuildMinMMR = lo, GuildMaxMMR = hi,
                });
            }
        }
        return l;
    }

    // Sabotage "base set": every player may always use these (client: SabotageBaseSet, "_INF_base" art). These are the
    // DataMap consumables 102204-102222 that are HeadToHeadInfinite with SourceMask 0 - a coherent block that looks
    // like the base deck. [client data; selection inferred]
    public static readonly ulong[] BaseSabotageItems =
    {
        102205 /*Bulgod*/, 102204 /*Swiftyhooves*/, 102208 /*Tubifore*/, 102215 /*Mercenary for Hire*/,
        102212 /*Kobold Pups*/, 102217 /*Unstable Rift Spell*/, 102216 /*The Bomb Spell*/, 102220 /*Unchained Scroll*/,
        102211 /*Mountain Trolls*/, 102209 /*Satyr Runners*/, 102210 /*Pride Hunters*/, 102218 /*Ogre Spudge Spell*/,
        102219 /*Minion Stealth Spell*/, 102222 /*Guardian Potion*/,
    };

    // ------------------------------------------------------------------ guilds
    // Cost: SOURCE https://orcsmustdieunchained.fandom.com/wiki/Game_Mechanics "Creating one costs 1000 Skulls".
    // Min level, roster size and name/tag rules: GUESS (searched wiki/Steam, patch 1.3 coverage on mmobomb/mmoreviews,
    // softpedia changelog: not documented; the client only displays the server's values).
    public static ResponseGuildCreationRequirements BuildGuildCreationRequirements()
    {
        var r = new ResponseGuildCreationRequirements
        {
            CreationRequirements = new GuildCreationRequirements
            {
                MinLevelToCreateGuild = 10, CostSkullsToCreateGuild = 1000, MaximumRosterSize = 50,
            },
        };
        // The client requires every pattern to MATCH; FailureStatus is reported for the first one that does not.
        r.GuildCreationRegexes.Add(new GuildCreationRegex
        {
            Field = eGuildCreationField.Name,
            Patterns =
            {
                new GuildRegexPattern { Pattern = "^.{3,}$", FailureStatus = eGuildOperationStatus.GuildName_TooShort, LocalizationKey = string.Empty },
                new GuildRegexPattern { Pattern = "^.{0,24}$", FailureStatus = eGuildOperationStatus.GuildName_TooLong, LocalizationKey = string.Empty },
                new GuildRegexPattern { Pattern = "^[A-Za-z0-9 ]*$", FailureStatus = eGuildOperationStatus.GuildName_NotAlphaNumeric, LocalizationKey = string.Empty },
            },
        });
        r.GuildCreationRegexes.Add(new GuildCreationRegex
        {
            Field = eGuildCreationField.Tag,
            Patterns =
            {
                new GuildRegexPattern { Pattern = "^.{2,}$", FailureStatus = eGuildOperationStatus.GuildTag_TooShort, LocalizationKey = string.Empty },
                new GuildRegexPattern { Pattern = "^.{0,5}$", FailureStatus = eGuildOperationStatus.GuildTag_TooLong, LocalizationKey = string.Empty },
                new GuildRegexPattern { Pattern = "^[A-Za-z0-9]*$", FailureStatus = eGuildOperationStatus.GuildTag_NotAlphaNumeric, LocalizationKey = string.Empty },
            },
        });
        return r;
    }

    // ------------------------------------------------------------------ dashboard configs
    public const string LocalBaseUrl = "http://127.0.0.1:8080/";

    public static ResponseDashboardConfigs BuildDashboardConfigs()
    {
        var r = new ResponseDashboardConfigs
        {
            BaseCDNContentURL = LocalBaseUrl + "cdn/",   // UIWebTexture / videos: Path.Combine(base, relative)
            PartyInviteTimeoutSeconds = 60,              // GUESS
            LobbyInviteTimeoutSeconds = 60,              // GUESS
            ServerRegion = eServerRegion.NA,
            TermsOfServiceUrl = LocalBaseUrl + "tos",
            ResetPasswordUrl = string.Empty,
            ForumsUrl = LocalBaseUrl + "forums",
            LoginUrl = string.Empty,
            RegisterUrl = string.Empty,
            EULAUrl = LocalBaseUrl + "eula",
            LeaderboardUrl = LocalBaseUrl + "leaderboards",
            CustomerServiceUrl = LocalBaseUrl + "support",
            PlayerReportingUrl = LocalBaseUrl + "report",
            MatchmakingDownLevelingLevelDifference = 10, // GUESS (RServiceParty: max level gap in a party)
            MaxFriends = 200,                            // GUESS
            ChestContentsURL = LocalBaseUrl + "chests",
            GFAccountRecoveryURL = string.Empty,
            SabotageUnlockAchievementGUID = SabotageUnlockAchievementGuid,
            ReferAFriendURL = LocalBaseUrl + "refer",
            CertifiedStreamersOnly = false,
        };
        r.TrapTiers.AddRange(BuildTrapTiers());
        // Bonus XP for queuing into matchmaking. Survival 25%: SOURCE menu text table Dashboard_en.txt
        // GameSelectPage_SurvivalMatchmakeDesc "A 25% experience bonus is awarded for using the matchmaker.",
        // CampaignPage_MatchmakeBonus "(25% Bonus XP)". Sabotage / weekly challenge: GUESS (no text names a figure).
        r.MatchmakingBonusConfig.Add(new MatchmakingBonusXPConfig { GameType = eGameType.PVEMatchmadeSurvival, BonusPercent = 25 });
        r.MatchmakingBonusConfig.Add(new MatchmakingBonusXPConfig { GameType = eGameType.MatchmadeSabotage, BonusPercent = 10 });
        r.MatchmakingBonusConfig.Add(new MatchmakingBonusXPConfig { GameType = eGameType.MatchmadeChallenge, BonusPercent = 10 });
        // Only used by the non-Steam registration page. GUESS rules.
        r.ValidationRegexes.Add(new ValidationRegex
        {
            Field = eValidationField.Nickname,
            Patterns =
            {
                new RegexPattern { Pattern = "^.{3,}$", FailureStatus = eRegistrationStatus.eRegistrationStatus_NicknameTooShort, LocalizationKey = string.Empty },
                new RegexPattern { Pattern = "^.{0,16}$", FailureStatus = eRegistrationStatus.eRegistrationStatus_NicknameTooLong, LocalizationKey = string.Empty },
                new RegexPattern { Pattern = "^[A-Za-z0-9_]*$", FailureStatus = eRegistrationStatus.eRegistrationStatus_InvalidNickname, LocalizationKey = string.Empty },
            },
        });
        r.ValidationRegexes.Add(new ValidationRegex
        {
            Field = eValidationField.Email,
            Patterns = { new RegexPattern { Pattern = "^[^@\\s]+@[^@\\s]+\\.[^@\\s]+$", FailureStatus = eRegistrationStatus.eRegistrationStatus_InvalidEmail, LocalizationKey = string.Empty } },
        });
        r.ValidationRegexes.Add(new ValidationRegex
        {
            Field = eValidationField.Password,
            Patterns =
            {
                new RegexPattern { Pattern = "^.{8,}$", FailureStatus = eRegistrationStatus.eRegistrationStatus_PasswordTooShort, LocalizationKey = string.Empty },
                new RegexPattern { Pattern = "^.{0,64}$", FailureStatus = eRegistrationStatus.eRegistrationStatus_PasswordTooLong, LocalizationKey = string.Empty },
            },
        });
        return r;
    }

    // ------------------------------------------------------------------ achievements (feats): AchievementSystem.cs
    public static List<AchievementProtoForNetwork> BuildAchievements() => AchievementSystem.BuildProtos();
}
