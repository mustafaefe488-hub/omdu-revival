# Localization and client-asset findings (w2/loc, w3/loc, 2026-12-15)

## Where the text is
* Menu text: `SpitfireDashboard_Data/StreamingAssets/Localization/<lang>/Dashboard_<lang>.txt` (RGameMgr.Awake,
  Localization.currentLanguage setter, ByteReader.ReadDictionary). Not inside resources.assets / sharedassets0.assets
  (all 11 TextAssets are the Resources/*.xml configs; NGUI prefabs hold keys and design placeholders only).
  The player has since uploaded `Localization/en` and `Localization/tr` (see "The real table" below).
* In-game (Unreal) text: `-Language=INT|TUR|...` selects `SpitfireGame/Localization/<LANG>` (not needed for the menu).

## How the client turns server data into text
| What | Client code | What the server must send |
|---|---|---|
| Quest name/description | RDBQuest.Localize: `Quests.Quest_{GUID}_Name/_Desc` | an original quest GUID (no text field exists) |
| Quest inbox message | RDBQuestRewardMessage: same key | same |
| Achievement name/desc | RDBAchievement.Localize: `Achievements.Achievement_{GUID}_Name/_Desc` | an original achievement GUID |
| Map name/description, loot/minion text | RDBGameMap: Localization.Get(field) | key or literal text (Get falls back to the input) |
| Weekly challenge title/description | UIWeeklyChallengeTab: the challenge map's DisplayName / Description | as maps |
| Bucket name/descriptions | RDBBattlegroundBucket: Get(field) | key or literal |
| Chest names (protos) | RDBChestDefinitionProto: Get(Name) from EventChests.xml (`EventChest_{GUID}_Name`) | nothing (client data) |
| Store offer / sale item names | RDBOffer/RDBSaleItem: `LocalizedString` shown verbatim | final text (RequestStoreData.Locale = player language) |
| Keystone modifiers | RDBKeystoneModifierProto: Localize(Name/Description), IconName from DataMap | nothing |

## Applied in w2/loc
* Weekly challenge descriptions (all 23) sent as MapDescription (ConfigData.Text.cs). SOURCE: Project Rechained
  WeeklyChallenge.cs "Description" fields.
* Quest icons: QuestForNetwork.Icon was empty (icon hidden); now an atlas sprite (QuestSystem.Icon).
* Sabotage-unlock achievement Icon = `ico_ach_Sabotage_Unlock` (sprite exists in the menu atlas).
* Store offer names use the player's own table when readable (`Card_{CardGUID}_Name`, `EventChest_{GUID}_Name`;
  CardDatabase.xml: all 560 CardDisplayName values are exactly `Card_{GUID}_Name`), else the English names as before.
* LocTable: the server reads the player's Dashboard_en.txt (data/loc, GameRoot, or next to DataMapFile) and logs the
  quest/achievement GUIDs that would show raw keys. Test stage "text: ..." fails on unresolved names when a table is found.

## The real table (w3/loc, 2026-12-15)
The player uploaded `StreamingAssets/Localization/en/Dashboard_en.txt` (9633 keys, UTF-8, CRLF) and
`tr/Dashboard_tr.txt`. Only `en` and `tr` were uploaded: the other folders (de es fr it pl pt ru zh pseudo) could not be
checked. `tools/loc/extract_loc.py` copies them to data/loc and prints the facts below (FACT_KEYS). A copy of the English
table is test data in omdu-tests/TestData (private test runs only).

Key families: `Quests.Quest_{GUID}_Name/_Desc` 461 quests, `Achievements.Achievement_{GUID}_Name/_Desc` 138 achievements
(1000-1139 without 1039/1097; `Achievement_11010_Desc` is a stray quest line), `Buckets.*` 13, `KeystoneModifiers.*`
(Chaos Trial modifiers, client data), `SabotageTiers_*`, `EventChest_*`, `Card_*`, `Vanity_Title_*`.

### Applied in this branch (w3/loc)
* **Achievements** (AchievementSystem.cs): the 138 live GUIDs are now fixed in code (no file needed at run time); every
  name/description resolves. Corrections from the live descriptions: Forever Unchained (1114) is "Use Unchained Scroll
  150x in Sabotage" and Around-the-clock Unchained (1035) "Be Unchained for a total of 1 hour" (Exophase had them
  swapped); Out of Sight 30 min (was 60); Extra Crispy 200 cauldrons (was 1000 gallons); In B4 Tubifore 50, Mercenary
  Mercy 75, Infinitely Unstable 35, Get Swifty 75 (Sabotage consumables; were 100/125/75/150); Ironsides counts Hogarth
  only, Loving Healing Ivy only; Beauty and Beast (200,000 damage in 1 match as Bionka) is now tracked. New: 1006 Shoot
  for Stars (name differs from Exophase "Shoot for the Stars") and the six Sabotage rank feats 1104-1106 ("Achieve
  gold/platinum/diamond rank 5") and 1111-1113 ("Reach gold/platinum/diamond rank 1"), tracked from the Sabotage MMR.
  Rewards from the "\nReward:" lines: Apprentice/War Mage/Master Chaos Key for War Mage Warm-Up/Master
  Motivation/Rift Lord Ready, Apprentice Chest for Sabotage 1, War Mage Chest for Sabotage 2 and 4, titles (DataMap
  RDBVanity 102530-102536 = the block of achievement titles: The War Mage -> Shoot for Stars, The Master -> Starstruck,
  The Rift Lord -> Star Search, Endless Painbringer -> Endless Domination, Master Saboteur -> Master Saboteur, Engineer
  -> Top Tier, Tinkerer -> Slots Machine (these two by subject: GUESS); 102451 Herald of Havoc -> Herald of Havoc).
  Avatars/backgrounds/Infinite consumables named by the texts are not granted (item unknown / consumable feats cannot be
  tracked). The skull amounts per feat remain a GUESS.
* **Quests** (QuestSystem.cs): only live GUIDs are handed out, each with the target its description states. Easy
  (Survival chest): 11802 Match Made in Battle (win 5 match-made Survival games), 1000 Match MVP, 1001 Battleground
  Bully, 1002 Gone Trapping, 1003 The Combinator, 1004 Death Dealer, 1005 Play to Win, 1009 Sir Gibs-a-Lot, 1010 Trap
  Trauma, 1012 Cash Stash, 10004 Match Made in Win, 10012 Good Reviews, 10014 Very Good Reviews, 10041 Triple Play.
  Medium (Survival chest): 11800 Beginner Saboteur (win 2 Sabotage), 11803 Saboteur-Assassin (450 minions in Sabotage),
  11804 Orcacide (1200 minions). Hard (500 skulls): 158-171 "Quality Time with <hero>: Play 10 matchmade games as
  <hero>" (owned heroes only; 172 is Winston, not a hero). Not handed out (the game reports no such counts): bounties
  by enemy type 11000-11664, per-ability hero quests 11100-11737, guardians 1008/11805, abilities 1006/1007, social
  10000-10011, daily 1-4, the per-difficulty variants 101xx-105xx. Which subset the final rotation used: not in the table.
* **Migration** (Account load + Refresh): old quest GUIDs 2001->11802, 2002->10041, 2003->10012, 3001->11800,
  3002->11804, 4001/4002->Quality Time of the same hero (progress kept when the objective counts the same thing);
  old achievement GUIDs (1..132 fallback order, 1140+ "unmatched" order, live GUIDs unchanged) -> live GUIDs with
  progress and completion merged; inbox reward messages renamed the same way.
* **Percentages** (AccountRules/AccountProgression/ConfigData): owned-hero bonus +25% when the hero played is owned
  (`CardItem_OwnedHeroBonusDescription`; was a GUESS 1% per owned hero); Survival matchmaking bonus 25%
  (`GameSelectPage_SurvivalMatchmakeDesc`, `CampaignPage_MatchmakeBonus`; was GUESS 10%); star bonus "up to +30%"
  (`PostGameRewardPage2_StarBonus`) now a percentage, 6% per star (even split: GUESS), was a flat 20 XP per star.
* Battle Pass: the table names no percentage (only "Battle Pass!", "{0} XP from your Battle Pass"); the wiki's
  +25% / double skulls stand.

### Settled by the text table, NOT applied (other owners) - see FACT_KEYS in extract_loc.py
* **Sabotage ranks: 5 ranks per tier, TierName "{Major}Tier{N}".** Loc keys `SabotageTiers_GoldTier1` = "Gold I" ..
  `SabotageTiers_DiamondTier5` = "Diamond V" (Bronze..Diamond x I..V), headers `SabotageTierHeader_Gold`, sprites
  `Ico_GoldTier1_lg/_sm` .. (resources.assets). The client builds `SabotageTiers_{TierName}` (tooltips, party display,
  leaderboards) and `Ico_{TierName}_lg/_sm`. ConfigData.BuildSabotageRankings sends TierName "Gold" with 3 minors
  (Diamond 1): those keys/sprites do not exist (raw key "SabotageTiers_Gold" in tooltips, missing rank sprite). Fix:
  5 minors for every major incl. Diamond, TierName = $"{name}Tier{rank}", TierNumber = rank (1 = top).
* **Daily login is per calendar month:** `PlayerProgressPopup_DailyLoginDescription` "Log in up to {0} times this month",
  `PlayerProgressPopup_LoginProgressForMonth` "Login Rewards for {month}", `..._DailyLoginComplete` "More rewards coming
  next month!", achievement 1075 "Claim the 30-day login reward" (so a day-30 entry exists). Server: a 28-day period.
* **Nickname rules:** 4-16 characters, letters and digits only (`LoginPage_eRegistrationStatus_NicknameTooShort` /
  `TooLong` / `InvalidNickname`). Server GUESS: 3-16 with underscore (Handlers.Account.cs, ConfigData regexes).
* **Star rewards:** chest at 3 and 5 stars, skulls at 1, 2 and 4 stars, "(1st time per map)"; hero victory chest "every
  time you beat a map with a new hero" "(1st time only)" - matches the server.
* Survival party max 3 (`CampaignPage_CantLaunchWithPartySize`); practice games yield no XP
  (`GameSelectPage_SurvivalPracticeDesc`); Sabotage unlocks at account level 5; guild Sabotage leaderboard needs 2
  ranked members; Chaos Trials apply "up to 15 random gameplay modifiers"; gibs come from surplus parts / tier-7 trap
  cards; `CampaignPage_RiftsUnlockTooltip` "Rift battlegrounds unlock at account level 80" (old-era text, probably not
  final); matchmaking "Reward Bonus" text: "Increases XP, materials, skulls, and the chance of getting a chest".

## Facts from the asset files that settle other GUESSes (not applied here: other areas)
* Map art (ConfigData MapDef.SplashImage is a GUESS "PvE_Baths"): the client loads `Resources MapImages/{SplashImage}_camp_med`
  (MapSummaryData) and sprite `{SplashImage}_camp_sm` (leaderboards, Chaos Trial tab). resources.assets has textures
  `customgame_map_<x>_0{1,2,3}_camp_med` and the atlas has `customgame_map_<x>_0{1,2,3}_camp_sm` for x in:
  academycanals, academydungeon, avalanche, banquethall, baths, besieged, castlegates, corridors, crogons_keep, flushed,
  frostbite, gap, highlands, jungle, midnightmarket, oneway, orc_temple, orcatraz, pirates, restrictedsection,
  rifttemple4door, sewers, shark_island, surrounded, thewall, throneroom, towering, traininggrounds, twolane,
  watergarden (+ _camp_med only: AcademyLibrary_01, AcademyTemple_01). No art for Mausoleum (Temple Graveyard).
  So SplashImage should be e.g. `customgame_map_baths_01` (case as in the atlas for the _sm sprite). Which of 01/02/03
  is which: GUESS (probably variants per difficulty). Mapping besieged = SUR_NorthernClans, rifttemple4door = ?: GUESS.
* Minimap textures exist as `MiniMap_PvE_<umap>` / `Minimap_PvE_ASN_*` (client builds `Minimaps/Minimap_{umap}` itself).
* Achievement icon sprites in the menu atlas (143) = the live achievement set: ico_ach_Blackpaw_Summon_Gnolls, ico_ach_Bloodspike_Bloodbath_Stacks, ico_ach_Bloodspike_Execute_Ogres, ico_ach_Dobbin_Dig_Mineshafts, ico_ach_Midnight_Dash_Distance, ico_ach_Oziel_Damage_Self_With_Life_Tap, ico_ach_Reach_Diamond, ico_ach_Reach_Diamond_1, ico_ach_Reach_Gold, ico_ach_Reach_Gold_1, ico_ach_Reach_Plat, ico_ach_Reach_Plat_1, ico_ach_Rift_Points_Saved, ico_ach_Sabotage_Unlock, ico_ach_Scroll_Resurrect_Teammates, ico_ach_Smolder_Kill_With_Passive, ico_ach_Sorceress_Fire_Traps, ico_ach_Stinkeye_Place_Totems, ico_ach_Temper_Gain_Rage, ico_ach_Temper_Kill_With_Hazards, ico_ach_Zoey_Change_Schools, ico_ach_Zoey_Pet_Kills, ico_ach_Zoey_Stun_Yourself, ico_ach_archers_1000, ico_ach_bionka_damage, ico_ach_bionka_kobolds_1000, ico_ach_bionka_rifts_50, ico_ach_bionka_secondary, ico_ach_blackpaw_passive, ico_ach_blackpaw_secondary, ico_ach_bloodspike_meals, ico_ach_bloodspike_shift, ico_ach_boss_kills, ico_ach_boulders_100, ico_ach_brass_pickup_coinbags, ico_ach_brass_pickup_scrap, ico_ach_brass_rc_kills, ico_ach_chandeliers_100, ico_ach_coin_billion, ico_ach_coin_collector, ico_ach_collect_all_trophies, ico_ach_combo_fifteen, ico_ach_complete_prologue, ico_ach_complete_x_wave_in_endless, ico_ach_damage_gear_50000, ico_ach_deadeye_bomb, ico_ach_deadeye_stacks, ico_ach_deadeye_use_dash, ico_ach_dobbin_coinbag, ico_ach_dobbin_e, ico_ach_dobbin_earn_5m, ico_ach_earn_X_stacks_with_his_passive, ico_ach_endless_wave_15, ico_ach_endless_wave_25, ico_ach_endless_wave_35, ico_ach_endless_wave_45, ico_ach_enviromental_5k, ico_ach_five_star, ico_ach_five_star_natural, ico_ach_gabriella_e, ico_ach_gabriella_q, ico_ach_gabriella_secondary, ico_ach_hogarth_damage_1m, ico_ach_hogarth_passive, ico_ach_hogarth_secondary, ico_ach_home_guardians, ico_ach_ivy_damage_minions_with_penetrating_shot, ico_ach_ivy_e, ico_ach_ivy_q, ico_ach_ivy_secondary, ico_ach_kill_minions_midair_while_pouncing, ico_ach_kill_x_minions_by_knocking_them_into_hazards, ico_ach_kobolds_10000, ico_ach_login_day_30, ico_ach_master_chain_lightning, ico_ach_master_use_rift, ico_ach_maximilian_e, ico_ach_maximilian_secondary, ico_ach_mesmerize_minions_single_use, ico_ach_midnight_prowl, ico_ach_midnight_secondary, ico_ach_midnight_stunned_500, ico_ach_minion_100k, ico_ach_minion_hazards, ico_ach_minions_in_air, ico_ach_ogres_5000, ico_ach_oil_gallons_1000, ico_ach_open_chest_100, ico_ach_orcs_10000, ico_ach_oziel_passive, ico_ach_oziel_secondary, ico_ach_oziel_souls, ico_ach_part_fivetraps, ico_ach_party_leader, ico_ach_place_traps, ico_ach_rift_buster, ico_ach_ring_of_fire, ico_ach_second_tier, ico_ach_smolder_e, ico_ach_smolder_naptha, ico_ach_soldiers_10000, ico_ach_starter_heroes_win, ico_ach_stinkeye_orbs, ico_ach_stinkeye_secondary, ico_ach_three_parts, ico_ach_three_star_master, ico_ach_three_star_riftlord, ico_ach_three_star_warmage, ico_ach_total_stars_200, ico_ach_traps_tier7, ico_ach_tundra_e, ico_ach_tundra_frozen_1000, ico_ach_tundra_shift, ico_ach_unchained_drops, ico_ach_unchained_hour, ico_ach_unlock_master, ico_ach_unlock_riftlord, ico_ach_unlock_warmage, ico_ach_use_bomb, ico_ach_use_hire_merc, ico_ach_use_kobold_pups, ico_ach_use_polymorph, ico_ach_use_swifty, ico_ach_use_tubifore, ico_ach_use_unchained_scroll, ico_ach_use_unstable_rift, ico_ach_warmage_q, ico_ach_weekly_challenge, ico_ach_weekly_challenge_50star, ico_ach_win_fifteen_chaos_trial, ico_ach_win_fifty_chaos_trial, ico_ach_win_five_chaos_trial, ico_ach_win_five_sabotage, ico_ach_win_four_sabotage, ico_ach_win_hundred_sabotage, ico_ach_win_one_chaos_trial, ico_ach_win_one_sabotage, ico_ach_win_ten_sabotage, ico_ach_win_twentyfive_sabotage, ico_ach_win_two_sabotage, ico_ach_yilin_e_hits, ico_ach_yilin_use_rc, ico_ach_zoey_secondary
* Chaos Trial modifier sprites (31): ico_chaos_E_ability_cooldown, ico_chaos_Q_ability_cooldown, ico_chaos_RC_ability_cooldown, ico_chaos_barricade_cost_3x, ico_chaos_barricade_cost_half, ico_chaos_barricade_rubble, ico_chaos_biggametraps_3x, ico_chaos_ceilingtraps_2x, ico_chaos_death_mercs, ico_chaos_fast_minion_health, ico_chaos_floortraps_2x, ico_chaos_guardian_spin, ico_chaos_healthpotions_2x, ico_chaos_healthpotions_none, ico_chaos_ice_archers, ico_chaos_kill_or_fast, ico_chaos_manapotions_2x, ico_chaos_manapotions_none, ico_chaos_minion_healing_aura, ico_chaos_minions_drop_grenades, ico_chaos_no_gear, ico_chaos_nogobreaks, ico_chaos_nomap, ico_chaos_physicstraps_3x, ico_chaos_rift_polymorph, ico_chaos_riftpoint_1, ico_chaos_riftpoint_deathloss, ico_chaos_riftpoint_double, ico_chaos_traps_half, ico_chaos_unchained_5x, ico_chaos_walltraps_2x
* Bucket art: atlas/texture names `panel_prologue`, `battle_select_bg`, `Chest_bucket1..4`; no per-bucket panel
  sprite was found by name (bucket SpriteName stays a GUESS).

## Turkish
* **No Turkish translation exists.** The uploaded `tr/Dashboard_tr.txt` has the same 9633 keys as English and every
  value empty (`key=`). The client's ByteReader.ReadDictionary drops lines without a value (`Split('=', 2,
  RemoveEmptyEntries)` must give 2 parts) and Localization.Get returns the key itself for a missing key, with no English
  fallback: selecting `tr` would show raw keys everywhere in the menu. Keep the menu on English (do not add `tr` to
  DashboardConfig.xml <Languages>). A Turkish menu would need a translated Dashboard_tr.txt (9633 lines).
* Client support (for a future translation): eLanguageCode.Turkish = "tr" (Unreal "TUR"); Turkish switches the menu font
  to `Fonts/Turkish_Bangers` (RGameMgr.Awake); SteamManager maps Steam "turkish" -> "tr". Selection
  (RDBPlayerConfig.AutoSelectLanguage, every launch): Steam game language of OMDU -> code; it must be listed in
  `Resources/DashboardConfig.xml` <Languages>, otherwise the FIRST entry is used. Shipped list: en, de, fr, es, ru (tr,
  pl, it commented out - consistent with their tables being empty). The player's log: game language "english" -> en.
* Client support: yes in code. eLanguageCode.Turkish = "tr" (Unreal "TUR"); Turkish switches the menu font to
  `Fonts/Turkish_Bangers` (RGameMgr.Awake); SteamManager maps Steam "turkish" -> "tr".
* Selection (RDBPlayerConfig.AutoSelectLanguage, every launch): Steam *game* language of OMDU (GetCurrentGameLanguage,
  falls back to the Steam UI language only if empty) -> code; it must be listed in `Resources/DashboardConfig.xml`
  <Languages>, otherwise the FIRST entry is used. The shipped list is en, de, fr, es, ru; **tr is commented out**
  (with it, pl, it). The player's log: game language "english", Steam UI "turkish" -> en.
* So Turkish needs (1) `StreamingAssets/Localization/tr/Dashboard_tr.txt` on the PC (unverified: folder not uploaded),
  (2) `<string>tr</string>` in DashboardConfig.xml (the installer already patches this file), and (3) either Steam
  game language Turkish, or tr as the only/first entry while Steam reports a language not in the list.

## Map select screens (w3/maptiles)
Applied (ConfigData.MapDisplay.cs, generated table ConfigData.MapDisplay.gen.cs, tools/maps/gen_map_display.py):
* The localization folder is now available. Dashboard_en.txt keeps the live server's map records: `MapNames.<rec>`,
  `MapDescriptions.<rec>`, `MapSubBucketSuggestedLevelRange.<rec>` (e.g. PvE_Baths_Lvl1 = "Level Range (1-3)").
  Each of the 55 Survival battlegrounds matches exactly one record whose sub-range holds its enemy level; Endless
  `PvE_<map>_Endless`; Sabotage `SAB_<map>_LvlNN`; weekly `WC_<map>_0N`. The server now sends these keys.
* Live rosters visible in those records (not applied here, other areas): Sabotage records exist for Training Grounds,
  Falling Folly, Baths, Banquet Hall (1-10 .. 46-100), Eventide Ramparts / The Wall (marked DEACTIVATED), Academy Sewers,
  Restricted Section, Throne Room, Midnight Market (11-25 ..), Orcri-La, Thuricvod Village, Castle Gates, Temple
  Graveyard (26-45 ..), Stables, Gates of Thuricvod, Maximum Security (46-100). Endless records also exist for Banquet
  Hall (1-10), Thuricvod Village / Shark Island (11-25), Highlands / Frostbite (26-45), Storm Drain / Eventide Fortress
  (46-75), Avalanche (76-100). Weekly: "Alms for the Poor" = WC_Flushed_01 (Storm Drain, onslaught code WCFlushed01),
  "Freezed to Meet You" = WC_AcademyTemple_01 (Riftmaker's Temple, WCAcademyTemple01), "Do The Trap Shuffle" =
  WC_Mausoleum_01; ConfigData.ChallengeTable has the first two on Temple Graveyard / Orcatraz.
