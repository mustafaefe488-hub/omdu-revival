# OMDU game-side reverse engineering

Target: `Binaries/Win64/SpitfireGame.exe` from the staged install (Steam manifest 4932913164832566208,
PE timestamp 1521156169 = March 2018, image base 0x140000000) and `CookedPCConsole/SpitfireGame.upk`
(UE3 v870/licensee 3, LZO; decompiled with UELib: 3230 classes, 0 failures).
All RVAs below are relative to the image base.

Tags: **[V]** verified against the staged exe/upk (disassembly, strings, xrefs or decompiled script);
**[I]** inferred (standard UE3 layout, Project Rechained facts, or reading code without running it).

Working files (not part of this repo): a local `re/` folder (decompiled script in `uc/*.uc`, exports list
`exports.txt`, DataMap dump `datamap.tsv`, full GUID map `out/templates_raw.json`).

---

## 1. Engine globals and functions

| What | RVA | Signature (unique in .text; `??` = rip disp/rel32) | Tag |
|---|---|---|---|
| GNames `TArray<FNameEntry*>` (data, num at +8) | 0x2664c88 | ref site 0xda516: `48 8B 05 ?? ?? ?? ?? 48 F7 D7` (disp at +3) | V |
| GObjects `TArray<UObject*>` (data, num at +8) | 0x2664cd0 | ref site 0x45d9c: `48 8B 05 ?? ?? ?? ?? 44 89 74` (disp at +3) | V |
| FName hash table | 0x25e4750 | | V |
| GNatives `Native[]` | 0x2551690 | ref site 0x6ea6d: `4C 8D 0D ?? ?? ?? ?? 48 8B D9` | V |
| GEngine | 0x26761e0 | (omdu-hook finds it via `USEALLAVAILABLECORES`) | V |
| GWorld | 0x267d058 | (omdu-hook) | V |
| UObject::ProcessEvent(UFunction*, void* Parms, void* Result) | 0x9afc0 | `40 55 41 55 41 56 48 81 EC C0 00 00` ; vtable slot 0x218 (index 67) | V |
| AActor::ProcessEvent (GWorld check, then 0x9afc0) | 0x344130 | `48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18 57 48 83 EC 20 48 8B D9 48 8B 0D` | V |
| UObject::ProcessInternal(FFrame&, void* Result) | 0x91300 | `40 53 55 56 57 41 54 48 81 EC 90 00 00 00 48 C7` (string "Infinite script recursion", limit 0xfa) | V |
| UObject::FindFunctionChecked | 0xe4780 | `48 8B C4 48 89 50 10 56 57 41 54 48 83 EC 50 48 C7 44 24 20 FE FF FF FF 48 89 58 08 48 89 68 18 48 8B D9` | V |
| UObject::StaticFindObject | 0xe75b0 | `44 89 4C 24 20 55 56 57 41 54 41 55 41 56 41 57 48 8B EC 48 83 EC 70 48 C7 45 D0 FE FF FF FF 48 89 9C 24 B0 00 00 00 41` | V |
| StaticFindObjectFast | ~0xe7310 | | I |
| FName::Hardcode ("Hardcoded name '%s'...") | 0xda670 | | V |
| FName::FName(const TCHAR*, EFindName) | 0xe31c0 | | I |
| UObject::CollectGarbage incremental purge ("GC purged %i objects") | ~0xffc8b | | V |
| Execution of unknown bytecode ("Unknown code token") | 0x6e700 | | V |

omdu-hook's existing addresses all match this build: IsPlayerGuidValid 0xf216c0, UWorld::Listen stub
0x7f6540 (`sub rsp,28; call log; mov eax,1; ret`), TArray::AddItem 0x677860, UWorld::GetWorldInfo 0x7f8cf0,
GUseSeekFreePackageMap 0x2539738, UPackage::NetObjectNotifies 0x2559850. [V]

`ProcessEvent` sees only events (`event`/`simulated event`), timers, state `BeginState`/`EndState`,
Kismet handlers (`OnXxx(SeqAct_...)`), replicated RPCs and calls from C++. Ordinary script-to-script
`function` calls do **not** go through it; they go `CallFunction -> Function->Func`, which is
`ProcessInternal` (0x91300) for every non-native UFunction. To see any script function, detour 0x91300 and read
`Stack.Node` (the UFunction) and `Stack.Object`. [V]

### Object layout (x64)

| Field | Offset | Tag |
|---|---|---|
| UObject: VfTable +0, ObjectFlags (u64) +0x10, StateFrame +0x20, Index +0x38, Outer +0x40, Name (FName: index i32 + number i32) +0x48, Class +0x50, ObjectArchetype +0x58; sizeof 0x60 | | V (Flags/StateFrame/Index/Name/Class), I (Outer/Archetype) |
| UField::Next | +0x60 | I (used by omdu-hook at runtime) |
| UStruct: SuperField +0x78, Children +0x80, PropertiesSize +0x88 | | V (Super), I (rest) |
| UFunction: FunctionFlags +0xd0 (0x400 Native, 0x2 Final, 0x20 Singular), iNative +0xd4, FriendlyName +0xd8, NumParms +0xe1, ParmsSize (u16) +0xe2, ReturnValueOffset (u16) +0xe4, Func +0xf0 | | V (flags, ParmsSize, RetOffset, Func: ProcessEvent reads +0xe2/+0xe4 and calls [fn+0xf0]) |
| UProperty: ArrayDim +0x68, ElementSize +0x6c, PropertyFlags (u64) +0x70, Offset +0x8c | | V |
| FNameEntry: Index +0x8 (`idx<<1 | isUnicode`), HashNext +0xc, chars +0x14 | | V |
| FFrame: Node +0x14, Object +0x1c, Code +0x24, Locals +0x2c | | V |

Read gameplay values by property **name** (walk `Class -> Children/SuperField`, match `Name`, use
`Offset`); do not hard-code property offsets.

---

## 2. Match flow and hook targets (UnrealScript)

Names are `Class.Function` (or `Class.State.Function`). "PE" = visible in ProcessEvent; "PI" = needs the
ProcessInternal hook.

| Event | Function | Seen by | Notes |
|---|---|---|---|
| Game init / URL options | `SpitfireGameInfo.InitGame` (event) | PE | parses `PlayerReadyCount`, `AutoReadyBufferTime` |
| Player join | `SpitfireGameInfo.PreLogin` / `Login` / `PostLogin` (events) | PE | `PlayerGUID` option (section key in CharacterData ini) |
| Loadout applied | `SpitfireGameInfo.ApplyCharacterData` -> `RPlayerController.SetCharacterData(guid)` (native) | PI | empty GUID falls back to `PRI.PlayerIndex` |
| Pre-match | `RGameState.PreMatch.BeginState` | PE | sets difficulty/stars/keystone; adds bots |
| Countdown | `RGameState.PreMatchCountdown.BeginState` | PE | only when `PlayerReadyCount >= 2` |
| **Match start** | `RGameState.InGame.BeginState` | PE | |
| Wave assembly/launch | `RGameReplicationInfo.BeginWaveAssembly(TeamID, startOfGame)`, `LaunchAssembledWave(TeamID)` | PI | |
| Wave timer | `RGameReplicationInfo.SetWaveTime` (event) | PE | |
| Endless wave done | `RGameReplicationInfo.BroadcastEndlessWaveCompleted` | PI | |
| Current wave | property `RGameReplicationInfo.WaveCount` (1-based; "waves reached" = `WaveCount-1`) | | |
| Score | `RGameState` timer `UpdatePVEScore` (1 s) -> `RGameReplicationInfo.TotalDynamicScore` | PE (timer) | |
| End check | `RGameReplicationInfo.CheckEndGame` | PI | |
| **Game over** | `RGameReplicationInfo.GameOverManGameOver(byte winningTeamNum, bool shouldSurrender, bool Aborted)` (private final) | PI | sets `WinningTeam`, `LosingTeamSurrendered`, `GameAborted` |
| Abort | `AbortGame` -> `GameOverManGameOver(0,false,true)`; `GracefulAbortGame` -> `(1,false,false)`; `ForceWinGame` (event) | | |
| Game ended | `SpitfireGameInfo.GameEnded` -> `RGameState.GameEnded` -> state `ShuttingDown` -> timer -> `PostMatch` | PI/PE | |
| **Post match (server)** | `RGameState.PostMatch.BeginState` | PE | calls `InitStatsToLog` + `ServerManager.OnGameComplete` only if `WorldInfo.ServerManager != None` |
| Post-game screen (client) | `RPlayerController.OnShowPostgameScreen` (Kismet handler) -> `LoadPostgameMovie` -> `RGFxMenu_PostGame.Display(...)` | PE / PI | Continue -> `RGFxMenu_PostGame.QuitGame` (native, exits the game) |
| Stars | `RGameReplicationInfo.GetSurvivalStarRating(bool writeStats)` returns 0..5 | PI (call it yourself via ProcessEvent) | |

Winner: Survival victory when `WaveCount > GameEndingWave` with the rift intact (`WinningTeam` = player
team). Endless: winner if stars > 0. Read `WinningTeam`, `GameAborted`, `WaveCount`, `GameEndingWave`,
`TotalDynamicScore`, `RiftPoints[0]`, `StartingRiftPoints`, `SurvivalMode`, `mbIsHeadToHead` from the GRI. [V]

Stars [V from script]: Survival = rift stars (4 thresholds on `RiftPoints[0]/StartingRiftPoints`) +
1 time star (`GetTimeInGameFromFirstWave() <= ParTimeForStar`). Endless = number of
`EndlessWaveRatingThresholds[0..4]` that are `<= WaveCount-1`. Without a ServerManager the game calls
`SetStarRatingInfo(false, 300, [0,0,0,0,0])`, so **offline Endless always gives 5 stars** and the
Survival par time is 300 s. [I: read from code] **Fixed by the hook (modes.cpp):** after PreMatch it calls
`SetStarRatingInfo` again with the map's `NormalParTime` and Endless thresholds from `/match/config` `modes`
(server `MatchModes.cs`).

Chaos Trials [V: exe]: `URKeystoneManager::SetKeystoneModifiers(TArray<FString>&)` (rva 0xe0bcf0, KeystoneManager vtable
+0x290, called by the thunk execSetKeystoneModifiers 0x10c5ef0) resolves each string as a template name (FName ->
RGameTypeManager lookup; "Failed to find keystone"/"Tried to add a non-keystone modifier" otherwise), counts apply types,
fires the KAT_GameStart modifiers at once and calls `GRI.SetKeystoneMode(true)` (vtable +0x918) when at least one
resolved. Offline nothing calls it, so a Chaos Trial had no keystone mode at all (no modifiers, no
`game.KeystoneTier` minion scaling). The hook calls it after PreMatch with the key's modifier templates (DataMap
`RDBKeystoneModifierTemplate.Name` without `.DisplayName`), then `SetGRIKeystoneList(GRI)`. Tier/lives go through
`DefaultOfflineKeystone*`; `GetLocalizedKeystoneBucketName` (0xea63e0) localizes `<section>.<key>` from SpitfireGame.int
(section unknown; a value without '.' yields ""). Restart: `RequestRestart` only acts with a ServerManager (status code
6 = dedicated relaunch), so offline `MaximumRestartCount` stays 0 and the menu hides Restart.

Recommended hook (simplest): detour ProcessInternal; on `GameOverManGameOver` (read the params from
`Stack.Locals` after the call, or the GRI fields after it returns) snapshot GRI + every
`RPlayerReplicationInfo`, call `GetSurvivalStarRating(false)` through ProcessEvent, and POST the result.
Use `RGameState.InGame.BeginState` (PE) for "match started" and `PostMatch.BeginState` as a backstop.

### Original dedicated-server reporting

The real backend got stats from `RServerManager`/`RStatsTracker` (`SetStat*`, `WriteToPostGameReport`,
`ReportStatsBlob`) via a named pipe (`\\.\Pipe\...`, statuses STARTUP/PREGAME/INGAME/POSTGAME/STOPPED,
commands GRACEFUL_SHUTDOWN etc.) and `[GAMERESULTDATA]` PostGameReport files. In this client build
`AServerManager::Update` logs "called in non decidated server build" and "ServerManagerClass is NOT
used in this target" [V strings], so on a listen host `ServerManager` is most likely None [I] and none
of this runs. The hook must collect stats itself.

Per-player stats the original server sent (`RGameState.SetPlayerStats`, all from `RPlayerReplicationInfo`) [V]:
`PlayerName, PlayerIndex, HeroSkinName, CharacterGUID, AccountSUID, playerGUID, Level, OriginalLevel, XP,
Kills, Deaths, Assists, MinionKills, TrapsBuilt, TrapsSold, PeakTrapCount, TrapKills, TotalCoin
(coin earned), StartingCoin, Coin, ComboCoinEarned, CombosEarned, BestCombo, Experience* (PlayerKills,
PlayerAssists, Minions, MinionCombos, Escort, Trickle, Destructibles, TrapTinkers, FromConsumables),
EnemyRiftPoints, Waves, ShotsFired, ShotsHit, MeleeSwings, MeleeHits, DamageMitigated, DamageTaken,
DamageTakenActual, PlayerDamageDealt, MobDamageDealt, MiscDamageDealt, Mitigated*DamageDealt,
Physical/Fire/Frost/Arcane/LightningDamageDealt, PlayerSiegeDamageDealt, TrapDamageDealt, BattleLevel,
HealingDone, ContributionScore (float), AncestorSoulCount, Primary/Secondary/TertiaryAbilityUseCount`.
Bot flag: `PRI.IsBot` (`PlayerIsBot`); disconnected: `mbDisconnected`.

Team stats (`InitStatsToLog`): `starsEarned = GetSurvivalStarRating(true)`, `PVEScore = TotalDynamicScore`,
`PVEMaxWaveReached = WaveCount-1`, `GameWaveCount`, `StartingRiftPoints`, `TeamRemainingRiftPoints =
RiftPoints[i]`, `StatGameLengthInSeconds = GetTimeInGame()`, `StatGameLengthFromFirstWave`,
`GameWasCancelled`, `KillScore = baseKillScore`, `ComboBonusScore = comboScore`, `*ScoreMultiplier`.

Mapping to the server's `MatchReportPlayer`: kills=Kills, deaths=Deaths, score=int(ContributionScore),
trapKills=TrapKills, coinEarned=TotalCoin, damageDealt=Player+Mob+MiscDamageDealt, bestCombo=BestCombo.
Match: wave=WaveCount-1, score=TotalDynamicScore, stars=GetSurvivalStarRating(false),
victory=(WinningTeam == player team && !GameAborted), cancelled=GameAborted.

### Natives worth knowing (from the native lookup tables) [V]

| Native | RVA |
|---|---|
| ARGameReplicationInfo::execIsEndless (calls vt+0x9c0) | 0x10425d0 |
| ARGameReplicationInfo::execGetMapDifficulty (vt+0x948) | 0x103c710 |
| ARGameReplicationInfo::execEndGame (vt+0x838) | 0x1066240 |
| URCharacterData::execCreateCharacterData | 0x10a9270 |
| ARPlayerController::execSetCharacterData | 0x10ac9d0 |
| ASpitfireGameInfo::execIsPlayerGuidValid -> 0xf216c0 (formats `"%s_%s %s"` = `RCharacterData_<guid> RCharacterData`) | 0x10a9720 |
| URCharacterData::AddAllCharacterDataToNetPackages (config "CharacterData") | 0xdaa300 |
| URCharacterData::GetCharacterGUIDFromSectionName | 0xda7ff0 |

---

## 3. How a loadout reaches the game

`RCharacterData` is `config(CharacterData) perobjectconfig`: one section per player,
`[RCharacterData_<PlayerGUID> RCharacterData]`, read from `SpitfireGame/Config/DefaultCharacterData.ini`
(UE3 regenerates the per-user `SpitfireGameCharacterData.ini` from it). The `PlayerGUID` comes from the
join URL (`?PlayerGUID=<key>`); the server reads the section and **replicates** the resulting pawn,
inventory and skin to clients (clients do not need the ini; the host does). [V]

Keys (struct `RCharacterConfigInfo{ItemTemplateName, ItemUseCount, ItemSecondaryUseCount, ItemLevel,
Strength, ItemTinkerEffects[]}`) [V]:

```
PlayerName, PawnTemplateName, PlayerSkinName, HeroicDyeIdx, Team, GuildName, GuildTag, BadgeIcon
EquippableInventory=(ItemTemplateName="...", Strength=N, ItemTinkerEffects=("...","..."))   ; weapons, gear, traps
PlaceableGuardians=(ItemTemplateName="...", ItemUseCount=1)
Consumables=(ItemTemplateName="...", ItemUseCount=N)
PassiveUpgrades=<trait>     ; 8 entries: [0..3] traits, [4..7] bonus traits
Waves=(ItemTemplateName="SpitfireGame.RWaveHeadToHeadNNN")    ; Sabotage
HeadToHeadConsumableList=(ItemTemplateName, ItemCount, ItemUseCount, VIP)   ; Sabotage
WeaponSkinNames, MinionSkinNames, Abilities, Tasks
GodMode, UseDefaultData, CharacterOwned, AdditionalHelp, LevelCompletedPreviously, SurvivalPassActive,
PartyLeader, CanUserRestart, StreamInteractionActive
CharacterGUID, AccountSUID, SessionPlayerGUID, SessionId, RemoteIP, MMRRating,
Level, OriginalLevel, XP, BonusStartingCoin, BonusGuardians
```

### Unreal names per item type (all in `match-templates.json`, 424 entries) [V unless noted]

The DataMap `Name` loc path gives the template by dropping the last component; a single remaining
component means a class in SpitfireGame:

| Type (DataMap) | Example | Template |
|---|---|---|
| Hero `RDBHero` | 100020 Cygnus | `PawnWeapon_Cygnus.Pawn_cygnus` (separate package, I) |
| Gear/weapon `RDBItem` | 100051 Flame Wall Bracers | `SpitfireGame.RItemWeaponFlameWallBracers` |
| Gear in its own package | 100046 Flame Bracers | `Gear_FireBracers.Gear_FireBracers` (I: package not staged; match-design.md's guess was wrong) |
| Trap `RDBItem` (decks use RDBItem GUIDs, not RDBTrap) | 100037 Brimstone | `SpitfireGame.RItemTrap...` |
| Trap part `RDBPart` | | `SpitfireGame.RTrapTinkeringEffect...` |
| Trait `RDBTrait` | 100791 | `SpitfireGame.RTraitStartingCoin3` |
| Trait (3-part loc path) | 100759 | `Trait.Upgrades.Big_Brother` (also confirmed by Rechained) |
| Bonus trait `RDBWeaverUpgrade` | 100980 | `SpitfireGame.RWeaverBonusTraitManaMax` |
| Guardian `RDBGuardian` | 100950 | `Pawn_GuardianBear.Placeable_Bear` (I) |
| Consumable `RDBConsumable` | 100959 | `Consumable_RagePotion.Consumable_RagePotion` (I) |
| Skin `RDBSkin` (no Name in DataMap) | 100445 | `SpitfireGame.RPlayerSkinProspector001` |
| Wave `RDBWave` (Sabotage) | 102372 | `SpitfireGame.RWaveHeadToHeadInfinite005` (not in the json; the 2-part heuristic is right) |
| Weaver upgrades `RDBWeaverUpgrade` | | `Weavers_<Hero>.Upgrades.Upgrade_NN_<Hero>`; chosen in-match, not part of the loadout |

Skins: all 98 skin GUIDs are mapped; for every one, `Default__RPlayerSkinX.PlayerTemplate` equals the
hero pawn of the DataMap hero the skin links to (checked). `SpitfireGame.` prefix + class name works
(Rechained uses the same form).

Dyes: `HeroicDyeIdx` = `RDBHeroicDye.DyeIndex` (0 = default, 1, 2). The menu sends the chosen dye as
`RequestLobbySelectPlayerSkin.HeroicDyeUnlockID` (an RDBHeroicDye GUID); the server must store it and
translate it to the index. [V menu code]

Trap tier: `Strength` is 0-based. The menu shows tier = inventory `Strength + 1`, unless
`DeckItem.Tier != 0` (an override). So Strength = `DeckItem.Tier - 1` if Tier != 0, else the owned
inventory item's Strength. [V menu code]

Bonus traits: `PassiveUpgrades[4+i]` = the trait in slot i's `BonusUpgradeGUID` template when the slot's
TraitType matches (slot 0 = A, 1 = B, 2 = C; slot 3 has none). [I: Rechained facts + DataMap]

Only `SpitfireGame.upk` is staged, so templates in other packages (heroes, guardians, consumables,
Gear_FireBracers) come from DataMap and cannot be checked here. Every `SpitfireGame.*` name in the json
exists as a class in the upk.

---

## 4. Map, mode, difficulty, players, bots

URL options (`SpitfireGameInfo`) [V]: `?PlayerGUID=<key>` (each joining player), `?PlayerReadyCount=<humans>`
(on the host's map URL), `?AutoReadyBufferTime=<sec>`. Example listen host:
`<UMap>?listen?PlayerGUID=<hostKey>?PlayerReadyCount=<humans>`; clients: `<ip>:<port>?PlayerGUID=<key>`.

`PlayerReadyCount` defaults to -1. Then the match starts as soon as every connected player is ready, so the host
can start before friends join; with `>= 2` there is a countdown, otherwise it goes straight to InGame.
`GetNumPossiblePlayers` uses `PlayerReadyCount`, except in Standalone where it uses
`RGameReplicationInfo.PlayerCountOverride` (ini). `SetupWaves(PlayerReadyCount)` scales Survival waves.
**Set it on the listen URL.** [V]

Mode: from the map's placed `RGameOverride` actor (`EndlessMode`, `TutorialMode`, `FinalEndlessWave`,
`StartingCoin`...) and `RGameReplicationInfo.SetSurvivalMode`/`mbIsHeadToHead`. [V script]

Difficulty/level (`DefaultGame.ini`, `[SpitfireGame.RGameReplicationInfo]`, used when there is no
ServerManager) [V]: `DefaultOfflineDifficulty` -> `GRI.MapDifficulty` (bots use it if 0..4),
`DefaultOfflineSuggestedLevel`, `DefaultOfflinePlayerLevel`, `DefaultOfflineWeeklyChallenge`,
`DefaultOfflineHeadToHeadLevel` (Sabotage), `DefaultOfflineKeystone*`, `PlayerCountOverride`,
`DefaultOfflinePauseTimerDurationInSeconds`. `5` = Endless (shipped default; matches Rechained) [I:
`IsEndless` is native, vt+0x9c0, not resolved].

Bots [V]: `PreMatch.BeginState` uses `serverMgr.BotPlayerIDs` or, without a ServerManager,
`[SpitfireGame.RGameState] .DebugBotPlayerIDs=<id>` (list). Each `AddBotPlayer(id)` calls
`CreateCharacterData(bot, id)`, so a bot reads `[RCharacterData_<id> RCharacterData]`; write one section
per bot ID (hero, team, traps). Bot difficulty = `MapDifficulty` if 0..4.

---

### Player-count and level scaling (PvE) [V script + natives]

Nothing here reads `NetMode` or the ServerManager: a listen host computes what the dedicated server did, given the same
inputs. Expression stats are evaluated on every read (`URStatEntryExpression` GetValue, vtable +0x260 = rva 0xf7a6b0).

* Hero damage: `RPawnPlayer` stat `LevelScalingDamageBonus` =
  `(1.014^(min(AccountLevel,100)-1) + 0.00066*max(AccountLevel-100,0)) * min(game.PlayerCountPVEDamageBonus, PVEDamageBonusCap)
  * (Sabotage|Keystone ? 1 : max(1 - max((game.MapLevel-2) - AccountLevel,0)*0.02, 0.6))`, applied by every player damage
  stat (`RStatEntryExpressionPlayerDamage`: `Value*if(game.IsSurvivalMode, src.LevelScalingDamageBonus, 1.0)`). Health:
  `1.00763^(min(L,100)-1) + ...`. `PVEDamageBonusCap` = 99999 for humans, 1.0 for bots.
* `game.*` resolver (rva 0xe98d80): MapLevel = `GRI.SuggestedLevel` (+0x94c) if SurvivalMode else 0;
  PlayerCountPVEDamageBonus = event `GetPlayerCountPVEDamageBonus()` if SurvivalMode else 1.0; IsSurvivalMode/IsKeystoneMode
  = bits 0x4000/0x8000 of GRI+0x720; AvgPlayerLevel = average `PRI.Level`; EndlessWaveScalar = WaveCount (Endless) else 1.
* `GetPlayerCountPVEDamageBonus` = `PlayerCountPVEDamageBonuses[n-1]` = 4.0 / 2.125 / 1.5 / 1.1875 / 1.0 with
  n = native `GetTeamPlayerCount(1, false)` (rva 0xea0cd0: `PlayerPRIs` on team 1, not `mbDisconnected`; bots count).
  Solo hero = 4x, four players = 1.1875x each.
* Minions: `SpitfireGameInfo.MinionUpgradeByPlayerCountClasses[n-1]` (rva 0xf14220, n = `GetTeamPlayerCount(team, true)`):
  `RUpgradePVEMinionsByPlayerCount1..5` HealthMax x0.72 / 0.86 / 1.0 / 1.1 / 1.2 (2+: damage vs "Damageable" x1.25..2.0).
  Enemy level: health `1.01613^MapLevel`, damage `1.0144^(MapLevel-1)` (RAIMinionPawn), plus `ROnslaught`
  SuggestedLevelUpgradeClasses.
* AccountLevel = `PRI.Level` on possess (rva 0x102d620); `PRI.Level` = `RCharacterData.Level` (+0x1cc, rva 0xda8525), the
  server's account level ("Level=" line). A level-1 account gets 1.014^0 = 1.0; level 50 = 1.98; level 100 = 3.96.
* `GetNumPossiblePlayers` (`PlayerReadyCount`, Standalone: `PlayerCountOverride`) only feeds the spaz threshold, resource
  shares and the Sabotage damage bonus; `SetupWaves` uses `PlayerCountOverride` if > 0 (any NetMode), else `PlayerReadyCount`.

ServerManager-only values (PreMatch.BeginState) and what the host does instead: SuggestedLevel/BotDifficulty/WeeklyChallenge/
Keystone* (DefaultOffline* ini), StarSystemDisabled/NormalParTime/EndlessWaveRatingThresholds (offline: false/300/zeros; the
hook calls `SetStarRatingInfo` with `/match/config` `parTimeSeconds` / `endlessWaveRatingThresholds`), GameModifierUpgrades and
KeystoneModifiers (none offline), LootBonusFactor = LevelDifferenceXPMultiplier*NumPlayersXPMultiplier (offline 1.0, live
values unknown), BalanceOverrides (EBS, unknown), MaximumRestartCount (0 offline), SubBucketSuggestedLevelRange and
AverageTeamLevels (UI/debug only). The hook logs all scaling inputs as `scaling:` lines after PreMatch and at InGame.

## 5. What the server/hook should change

Server (`MatchGameFiles.cs`):
1. `FromLocPath` drops the 3rd component of 4-part names (`Trait.Upgrades.X.DisplayName` -> `Trait.Upgrades`).
   Keep all but the last part. `match-templates.json` already overrides these.
2. `match-templates.json` is resolved from `AppContext.BaseDirectory`, but the csproj does not copy it.
   Add `<None Include="match-templates.json" CopyToOutputDirectory="PreserveNewest" />`.
3. Skins: use the json (the `Contains("RPlayerSkin")` check then passes). Dye: `HeroicDyeIdx` from the stored
   dye GUID's DyeIndex, not 0.
4. Trap `Strength`: use the inventory item's Strength when `DeckItem.Tier == 0`.
5. Bonus traits in `PassiveUpgrades[4..6]`.
6. Optional per-player keys: `Level`, `XP`, `CharacterGUID`, `AccountSUID` (they appear in PRI/stats).
7. Bots: `.DebugBotPlayerIDs` + one `RCharacterData_<id>` section each.
8. Endless stars offline are always 5 (thresholds 0) unless the hook re-applies the thresholds (modes.cpp, done).

Hook: add `?PlayerReadyCount=<humans>` to the host URL; detour ProcessInternal (0x91300) for
`GameOverManGameOver` and ProcessEvent (0x9afc0) for `InGame.BeginState` / `OnShowPostgameScreen`; read
PRI/GRI by property name.

---

### Status (integration, 2026-12-15)

Done in the server: 1 (`FromLocPath` keeps all but the last part), 2 (json copied to the output and embedded in the
exe), 3 (dye index from the stored `HeroicDyeUnlockID`), 4 (trap Strength), 5 (bonus traits by TraitType/slot),
6 (`Level` key), 7 (bots already get a section each from `lobby.Members`; `.DebugBotPlayerIDs` lists them),
8 (`MatchResults.ComputeStars`: Endless stars from waves and the map's thresholds). `?PlayerReadyCount` is added
by the hook from `-omduplayers` (the server does not add it in listen mode). DataMap.xml is read from the player's
install (`GameRoot`, or `DataMapFile`) and never shipped. `/match/config` carries `playerLevel` (match and seat).
`-omduresults` is per player: loopback for the server PC, else `--public-address`, else the server's address on
that player's connection; the results endpoint binds to the same address as the menu ports.

### Per-player section vs the native reader (2026-12-15) [V]

`RCharacterData` field offsets (UObject 0x60): PassiveUpgrades 0xf0, bools 0x160 (GodMode bit0 .. StreamInteractionActive
bit8), HeroicDyeIdx 0x164, CharacterGUID 0x16c, AccountSUID 0x17c, Level 0x1cc, OriginalLevel 0x1d0, XP 0x1d4.
`URCharacterDataRuntime` apply (0xda82f0) copies Level/OriginalLevel/XP/CharacterGUID/AccountSUID/flags into the PRI
(Level -> PRI+0x137c); pawn possession copies PRI.Level into `RPawnPlayer.AccountLevel` (0x102d620). Only when
`SpitfireGameInfo.SurvivalMode` and `Level > 0` does it add `SpitfireGame.RWeaverUpgradePlayerByLevel`, whose
`ScalingDamageMultiplier`/`AffinityAbility` = `LevelScalingDamageBonus` = `(1.014^(min(L,100)-1) + ...) *
min(PlayerCountPVEDamageBonus, PVEDamageBonusCap) * max(1 - max(MapLevel-2-L, 0)*0.02, 0.6)` and HealthMax *=
`1.00763^(L-1)`. So a section without `Level` gets neither level scaling nor the solo/duo damage bonus.
The writer now also sends OriginalLevel/XP/CharacterGUID/AccountSUID, `SurvivalPassActive` (Battle Pass) and
`PartyLeader` (lobby owner), takes trap Strength and parts from the account (not the lobby deck snapshot; the
hero-select deck editor sent Tier 1 and no parts), and uses `SpitfireGame.RTraitFeelsSafeAtHome` /
`RTraitExecutionAdvantage` for the two traits whose `Trait.Upgrades.*` names Rechained does not use. Live downscaled
`Level` below `OriginalLevel` on low maps (info screen shows both); the rule is unknown, we send the account level.

## 6. Open questions

- Exact meaning of `MapDifficulty` values / `IsEndless` (native vt+0x9c0) and whether Endless also needs
  an Endless map variant (`RGameOverride.EndlessMode`).
- Whether `WorldInfo.ServerManager` is None on a listen host in practice (expected; confirm in the hook log).
- Sabotage (HeadToHead): Waves/HeadToHeadConsumableList content and team setup not tested.
- Tutorial/campaign-specific settings.
- Templates in packages other than SpitfireGame.upk are unverified (not staged).
