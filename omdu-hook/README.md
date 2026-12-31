# omdu-hook

A game-side hook DLL for the OMDU private server emulator (`../omdu-server`). It makes the
lobby owner's `SpitfireGame.exe` host the match as a listen server, applies every player's menu loadout,
checks join keys, and reports the result to the server.

Built against `SpitfireGame.exe` with PE timestamp `0x5AAB0049` (Steam manifest 4932913164832566208).
Addresses are found with signatures, and the RVAs of that build are logged next to them (see the table below).

## Install

Copy `build/X3DAudio1_7.dll` to `<game>\Binaries\Win64\X3DAudio1_7.dll`, next to `SpitfireGame.exe`.
If a Project Rechained `x3daudio1_7.dll` is already there, replace it, because only one hook can load. Every
player needs the DLL. On clients it does nothing, but it does no harm.

### How it loads

`SpitfireGame.exe` statically imports `X3DAudio1_7.dll` (`X3DAudioInitialize`, `X3DAudioCalculate`).
Windows looks in the exe's folder first, so this DLL loads before `WinMain`. Its two exports forward to the
real `System32\X3DAudio1_7.dll` (DirectX June 2010 runtime). If that file is missing, it uses
`X3DAudio1_7_orig.dll` next to the exe. No injector is needed.

* `DllMain` reads the command line and patches the exe's `KERNEL32!GetCommandLineW` import (UE3's
  `WinMain`, rva 0xd11460, reads the command line through it). It also rewrites the process command line
  in place, then queues an APC.
* The APC runs on the main thread after the loader finishes and before the exe's entry point. It resolves
  addresses, fetches the match from the server and writes the ini files (before the engine reads them).
  Then it installs the MinHook detours.

## Command-line switches it reads (added by the server, `MatchHost.cs`)

| Switch | Meaning |
|---|---|
| `-omduhost` | This game hosts. The URL `127.0.0.1:P?PlayerGUID=N` becomes `<map>?listen?PlayerReadyCount=<n>?PlayerGUID=N`. The `-omdu*` switches are removed from the rewritten line. |
| `-omdumap=<umap>` | Map for the host URL, e.g. `PvE_Sewers.umap` |
| `-omduplayers=<n>` | Human count, used as `PlayerReadyCount` |
| `-omdumatch=<guid>` | Match id for `/config` and `/result` |
| `-omduresults=<url>` | Server base URL, e.g. `http://127.0.0.1:8081/match`. The server picks an address this PC can reach: loopback on the server PC, else `--public-address`, else the server's LAN/VPN address the player's menu used (`ServerUrl` in the ini overrides it) |
| `-omdumode=<id>` | Logged only (the mode reaches the game through `DefaultGame.ini`) |
| `--net_mode=` | `DedicatedServer` marks a dedicated host (also `SpitfireGame.exe server <map>`). The real net mode comes from `GEngine->Client`. |
| `-omduh2h=<name>` | Sabotage: links this world to the other team's world through the game's `RCrossServerDataManager` shared memory `<name>` (see "Sabotage" below). Letters, digits and `_` only |
| `-omduside=<1\|2>` | Sabotage: the team this world plays. Appended as `&side=N` to `/config`, `/listening`, `/alive`; sent as `sabotageSide` in the result |
| `-omdutrace` | Logs every script function name once (host) |
| `-omduhookoff` | Disables the hook |

A non-default port in the menu URL (`127.0.0.1:P`) or `?Port=P` becomes the listen port. The hook writes
it into the URL handed to `InitListen`.

## What it does

1. **Listen server** (host and dedicated). Detours the stubbed `UWorld::Listen`: `ConstructNetDriver`,
   `InitListen`, `AddNetPackages` when `GUseSeekFreePackageMap == 0`, registers the driver in
   `UPackage::NetObjectNotifies`, `SpawnServerActors`, and sets `WorldInfo.NetMode` to 2 (listen) or 1
   (no client). This is a port of trumank/omdu-hook.
2. **Script fixes** (host). Five server-side functions only run their logic when `NetMode ==
   NM_Standalone`: weaver upgrade, PreMatch map overrides (trap cap, starting coin, aggro), par time,
   starting rift points, score. The hook changes that constant to the host's NetMode **in memory**. The
   `.upk` file is never modified.
3. **Loadouts** (host and dedicated). Calls `GET <server>/config?match=<id>&key=<PlayerGUID>`. For every
   seat it writes `[RCharacterData_<joinKey> RCharacterData]` into
   `SpitfireGame\Config\DefaultCharacterData.ini`, keeping its UTF-16 encoding, using the server's
   `characterData` key/value lines unchanged. Old 9-digit seats are removed. It also writes
   `[SpitfireGame.RGameReplicationInfo]` (`DefaultOfflineDifficulty`=gameModeId,
   `DefaultOfflineSuggestedLevel`, `DefaultOfflinePlayerLevel` when the server sends `playerLevel`,
   `PlayerCountOverride`, pause timer) and `[SpitfireGame.RGameState] .DebugBotPlayerIDs` into
   `DefaultGame.ini`. The first time it edits a file, it backs it up to `<file>.omdu-orig`. This works
   even when the server runs on another PC.
4. **Join keys** (host and dedicated). Detours `ASpitfireGameInfo::IsPlayerGuidValid`. A PlayerGUID is
   accepted if it belongs to the match. If the key is unknown, the hook asks the server once more. If the
   server never answered, every key is accepted, so friends are not locked out.
5. **Listening** (host and dedicated). Right after the listen server is up the hook calls
   `GET <server>/listening?match=<id>&key=<PlayerGUID>` on a background thread. The server holds the other
   players' launch until then, so a friend's game never tries to connect to a host that is still loading.
6. **Results** (host and dedicated). Detours `UObject::ProcessInternal`, which runs every script
   function, and waits for `RGameReplicationInfo.GameOverManGameOver(winningTeamNum, shouldSurrender,
   Aborted)`. Every match end goes through this function. After it returns, the hook reads the GRI
   (`WaveCount-1`, `TotalDynamicScore`) and calls `GetSurvivalStarRating(false)`. It reads each
   `RPlayerReplicationInfo` (`playerGUID`, `PlayerName`, `MinionKills`, `Deaths`, `ContributionScore`,
   `TrapKills`, `TotalCoin`, damage, `BestCombo`). Then it sends `POST <server>/result`
   (`{matchId, joinKey, victory, cancelled, wave, score, stars, durationSeconds, riftPoints, startingRiftPoints,
   parTimeSeconds, gameEndingWave, players[], source:"hook"}`). `riftPoints` is `RiftPoints[0]` and
   `startingRiftPoints` is `StartingRiftPoints`; the menu's post-game map summary needs both for its rift-point star
   rows. Each player entry also carries the stats-page values it can read (`playerKills` (PRI.Kills), `assists`,
   `trapDamage`, `combos`, `comboCoinEarned`, `trapsBuilt`, `trapsSold`, `peakTraps`, `shotsFired`, `shotsHit`,
   `meleeSwings`, `meleeHits`, `healingDone`, `damageTaken`, `damageTakenActual`, `damageMitigated`,
   `primaryAbilityUses`, `secondaryAbilityUses`); a value that is missing or 0 is left out.
   Victory means `winningTeamNum == host team` (1 in PvE) and the match was not aborted.
6. **Heartbeat** (host and dedicated). From startup, a thread calls `GET <server>/alive?match=<id>&key=<PlayerGUID>`
   every 2 s for as long as the process lives (it stops once the server answers 404 for a match it knew, i.e. after the
   result was taken). If the game ends with no result (the player quits mid-match, a crash, Alt-F4, the process is
   killed), the calls stop. After `HostHeartbeatTimeoutSeconds` (10 s) the server ends the match itself, so the menu
   gets its post-game packets before its own 15 s "stats have not returned / rejoin?" check.

7. **Sabotage** (`-omduh2h` only, `src/sabotage.cpp`). Live ran one dedicated server per team on one machine;
   the dedicated-only `RServerManager` gave both the same name and `RSingletonManager.PreBeginPlay` called
   `InitHeadToHead(name)`, which creates the `RCrossServerDataManager` (native `Init`: semaphore
   `Global\<name>_Sema`, page-file mapping `<name>`; first world = side 0, second = side 1). The client build has no
   ServerManager, so after `RSingletonManager.PreBeginPlay` returns the hook calls `InitHeadToHead(<name>)` itself
   (ProcessEvent). With the manager in place the game does the rest: `HeadToHeadMode`, Sabotage wave blocks by
   `GRI.SabotageLevel` (= `DefaultOfflineHeadToHeadLevel`, written from the server's `sabotage.headToHeadLevel`),
   players/consumables/rift state exchanged between the worlds, PreMatch waits for the remote world, and
   `TriggerHeadToHeadEndGame` ends both (1 = this world won). The ini gets only this world's bots
   (`worldBots`) and human count (`worldHumans`). After PreMatch the hook logs the manager and `SabotageLevel`; if
   `PreBeginPlay` was never seen it links late (waves then use the survival blocks). Results: host team is 1 in every
   Sabotage world.

8. **Wave callout after the last wave** (listen host only, `src/waves.cpp`). When the last wave is cleared,
   `LaunchAssembledWave` does `WaveCount++` and fires the local `WaveCount` event *before* `ForceWinGame` ends the
   game in the same tick. The native event runs `GiveSurvivalWaveNotification` (rva 0xe9d3b0, GRI vtable +0xA48),
   whose script plays the top-centre "Wave N" callout unless `CurGameState` is past InGame. Live clients received
   `WaveCount` and `CurGameState = ShuttingDown` together and never showed it; the host showed "Wave 7" after wave 6.
   The hook detours that native and skips it only when `WaveCount > GameEndingWave > 0`, no tutorial, no sudden death
   and `CurGameState == InGame` (log: `waves: 'Wave N' callout NOT shown`). The same module logs a
   `breakables:` snapshot at match start and game over (RobotPhysicsQuality, `RFXManager.CurrentState`, physics
   object manager lists, RKActor / FracturedStaticMeshActor counts) for the "props do not break" report.

## Verified addresses (staged exe, `tools/verify_sigs.py` re-checks any exe)

| What | RVA | Found by |
|---|---|---|
| UWorld::Listen (stub) | 0x7f6540 | call in UGameEngine::LoadMap: `4C 8D 44 24 ?? 48 8B D0 48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 85 C0 0F 85 ?? ?? ?? ?? 45 33 C9 4C 8D 05` |
| GWorld | 0x267d058 | same site (+8) |
| UWorld::GetWorldInfo, NetMode offset 0x638 | 0x7f8cf0 | `33 D2 48 8B C8 E8 ?? ?? ?? ?? C6 80 ?? ?? 00 00 03` |
| UPackage::NetObjectNotifies, TArray::AddItem | 0x2559850, 0x677860 | `48 8D 54 24 ?? 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 49 8B 8C 24 ?? ?? 00 00 48 8B 05` |
| GEngine | 0x26761e0 | `mov [GEngine],rax` 18 bytes before `lea rdx, L"USEALLAVAILABLECORES"` |
| GUseSeekFreePackageMap | 0x2539738 | `cmp [X],0` 12 bytes before `lea rdx, L"SEEKFREEPACKAGEMAP"` |
| GNames | 0x2664c88 | `mov r9,[X]` after `L"Hardcoded name '%s' at index %i was duplicated..."` |
| GObjObjects | 0x2664cd0 | runtime: the .data TArray whose entries carry their own index |
| ASpitfireGameInfo::IsPlayerGuidValid(const FString&) | 0xf216c0 | native table entry `ASpitfireGameInfoexecIsPlayerGuidValid` (0x10a9720), then the first `mov rcx,rsi; call` |
| UObject::ProcessEvent | 0x9afc0 | `4D 8B E8 48 8B FA 4C 8B E1 F7 82 ?? ?? 00 00 02 04 00 00`, function start from .pdata |
| URGameReplicationInfo::GiveSurvivalWaveNotification | 0xe9d3b0 | `48 83 EC 28 F7 81 20 07 00 00 00 40 00 00 0F 84 ...` (unique), checked at runtime to be GRI vtable slot 0xA48 |
| UObject::ProcessInternal | 0x91300 | `48 8B 52 14 8B B2 ?? ?? 00 00 83 E6 20 48 8B 01`, function start from .pdata |

The object layout (UObject 0x60, Outer 0x40, Name 0x48, Class 0x50, UField::Next 0x60, UStruct Super 0x78 /
Children 0x80 / Script 0x8C, UFunction flags 0xD0 / ParmsSize 0xE2 / Func 0xF0, UProperty Offset 0x8C,
FFrame Node 0x14 / Locals 0x2C) comes from the disassembly of ProcessEvent/ProcessInternal; see
`src/common.h`. The engine vtable slots (ConstructNetDriver 0x318, SpawnServerActors 0x310, InitListen 0x298,
AddNetPackages 0x290) and `UEngine::Client` 0x6E0 are omdu-hook's values. `UEngine::Client` 0x6E0 is also
what LoadMap tests before calling Listen.

Structs are **4-byte packed** in this build (pointers after a 4-byte field are not 8-aligned). Checked in the
disassembly:

* `FURL` (size 0x58): Protocol 0x00, Host 0x10, Port 0x20, Map 0x24, Op 0x34, Portal 0x44, Valid 0x54.
  `FURL::~FURL` (0x1a3900) frees +0x44/+0x34/+0x24/+0x10/+0, and `UTcpNetDriver::InitListen` (0xb6e7c0)
  writes Host at +0x10 and Port at +0x20. `UWorld::Listen` takes the FURL **by value**: LoadMap passes a copy
  (0x4ec8d5, copy constructor 0x4da790) and the stub destroys it. Map at 0x28 was the 2026-12-15 crash.
* `FFrame`: Node 0x14, Object 0x1C, Code 0x24, Locals 0x2C, PreviousFrame 0x34 (ProcessEvent builds one at
  rbp+0x20; execIsPlayerGuidValid reads Code at 0x24 and Object at 0x1C).
* `FNameEntry`: flags 0x08 (bit 0 = wide), text 0x14 (0xd90f0). `UObject::Index` 0x38, Name 0x48 (GetName,
  0x35da0). `IsA` walks Class 0x50 then SuperStruct 0x78 (0x2848b).
* `ASpitfireGameInfo::IsPlayerGuidValid(const FString&)` takes two arguments (this, FString*): see 0xf216e6.

## Crash safety

Only the steps that trumank/omdu-hook runs on this build (ConstructNetDriver, InitListen, AddNetPackages,
NetObjectNotifies.AddItem, SpawnServerActors, GetWorldInfo/NetMode) run unguarded. Everything else that reads
game memory (URL logging and port change, FString conversion, GObjObjects scan, script patches, the results
code, `-omdutrace`) runs inside `Guard()` (`src/guard.cpp`): a vectored exception handler catches an access
violation in hook code or in the CRT, restores the registers saved at the guard and makes the step return
"failed", which is logged as `guard: '<step>' faulted (...)`. Faults inside SpitfireGame.exe code are never
swallowed. While the Listen and results steps run, the handler also logs any fault it does not handle
(`fault: ... during '<step>'`) before the game's crash handler runs, so the log names the step.

`build.sh` also writes `build/X3DAudio1_7.sym.dll` (same image with symbols) and `build/hook.map`; the
shipped DLL is the stripped copy, so an offset from a crash stack (`X3DAudio1_7.dll+0x...`) can be looked
up in the map (image base 0x2038b0000 in the map: add it to the offset).

## Logs

`Binaries\Win64\omdu_hook.log`, next to the exe. The previous run is kept as `omdu_hook.log.old`. A second
instance on the same PC writes `omdu_hook.<pid>.log`. The log holds every resolved address, the command-line
rewrite, the HTTP calls, the ini writes, the Listen steps, the script patches, the join-key decisions and the
result JSON.

## Build

`./build.sh` uses x86_64-w64-mingw32 g++/gcc with a static libstdc++/libgcc and builds `build/X3DAudio1_7.dll`.
It imports only KERNEL32, msvcrt and WININET (WININET is also imported by the game). MinHook is vendored in
`third_party/minhook` (BSD-2).

`tools/` has the Python scripts (capstone/pefile) used to find and check the signatures. `tests/` has a wine
smoke test (stand-in exe + mock server) and `run_guard_test.sh` (fault-guard self-test). Neither ran in the
build sandbox (wine crashes there, even for a hello-world exe).
