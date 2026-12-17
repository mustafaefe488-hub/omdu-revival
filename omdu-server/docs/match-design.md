# Match area: lobbies, parties, matchmaking, game launch, results

Files: `Handlers.Match.cs` (registration), `LobbyManager.cs`, `PartyManager.cs`, `MatchMatchmaking.cs`,
`MatchSocial.cs` (chat rooms, friends/presence), `MatchMaps.cs` (adapter over `ConfigData.Maps`),
`MatchConfig.cs` (settings + account/config bridge), `MatchGameFiles.cs` (ini loadouts), `MatchHost.cs`
(launch), `MatchResults.cs` (results intake + post-game packets).

Client references are to the decompiled SpitfireDashboard (ILSpy output of `Assembly-CSharp.dll`, see `tools/game-code`), build 11118.

## 1. Threading and session tracking

* All match state is behind one global lock, `MatchState.Sync`. Every match handler goes through
  `OnMatch<T>` (requires login, registers the session, takes the lock). Sends to other sessions use
  `SafeSend` (swallows send failures on dead sockets).
* `MatchRegistry` maps AccountSUID to the live `ClientSession`. It is filled lazily by the first match request
  of a session (`MatchRegistry.Touch`). **Integration point:** the Core login handler should call
  `MatchRegistry.Touch(session)` right after login so invites and friend lists see players who have not yet
  sent a match request. A 5 s sweeper drops disconnected sessions and runs the "player gone" path for
  matchmaking, party, lobby and chat. A reconnect with the same account takes over its lobby seat.
* Registration order is Core, Config, Account, Match, and `On<T>` overwrites, so Match wins duplicates. Social
  handlers (`RequestGetFriends`, chat rooms, etc.) use `OnMatchIfAbsent` so a future Social/Account
  implementation wins. `RequestMapList` is **not** registered here; Handlers.Config owns it.

## 2. Lobby model and the client rules it must follow

* `DataLobbyDetail` makes the client join a lobby only if it has no current lobby, its AccountSUID is in
  `Members`, and `LobbyID != LastLobbyID`. Lobby IDs are therefore never reused (monotonic counter).
* The client leaves only on `DataLobbyEvent` with LobbyClosed, LobbyLeft, PlayerLeftMatchmadeLobby,
  PlayerKicked, SabotageTeamEmpty or LeaderClosedLobby. Every server-side removal sends one of these.
* `RNavPanel2.ProcessLobbyStateChange`: `LobbyState_Game_SelectCharacters` opens HeroSelectPage3,
  `LobbyState_Game_SelectTeam` (on join) opens TeamSelectPage3, PVECampaign lobbies are ignored (the
  prologue page launches by itself). `OwnerID` is compared with our session id.
* Hero select needs `ResponseLobbyDeckList` with at least one deck (it indexes `[0]`), then a fresh
  `DataLobbyDetail`. `MatchAccountBridge.GetDecks` always returns at least a placeholder deck.
* Bots are `LobbyMember`s with `Session == null`, fake SUIDs from `0xB07_0000_0001`, always ready, random hero
  from the 19 hero GUIDs in `MatchHeroes`.

## 3. Flows (message order)

### Solo direct game (survival / endless (Rift) / keystone / weekly challenge)
1. `RequestDirectLobbyCreate{GameType, MapGUID, IsPrivate}` (or the Keystone variants).
   Unknown map falls back to `MatchMaps.DefaultFor(type)`. Challenge with no map uses the active challenge map.
2. Server: create lobby (private, party or challenge goes straight to `SelectCharacters`; public goes to
   `SelectTeam` as a custom game), add the creator, push `DataLobbyDetail`, then `ResponseLobbyRequest`.
3. Client opens hero select and sends `RequestLobbyDeckList`. Reply: `ResponseLobbyDeckList` (challenge
   lobbies get the challenge deck prepended), then `DataLobbyDetail`.
4. `RequestLobbySelectCharacter` / `SelectPlayerSkin` / `SelectDeck` / `UpdateDeck`: update the member,
   reply, broadcast `DataLobbyDetail`.
5. Lock hero: `RequestLobbySelectReady`, broadcast. The owner's Launch button enables when all are ready.
6. `RequestLobbyStartGame`: owner only, all humans ready. Goes to `MatchHost.Launch` (section 5). State
   becomes `Launching`, the per-player `DataStartGame` is sent, and the state becomes `InGame`.
   `GameClient.GetGameTarget` requires Launching or InGame.
7. Results (section 6): `DataGameResults`, then `PlayerAwardNotification`, then state `PostGame`. The
   stats page calls `LeaveCurrentLobby`, which sends `RequestLobbyLeave` and gets `LobbyLeft` + reply.

### Campaign / prologue (PVECampaign)
`RequestStartCampaignMission`: the mission comes from `ConfigData.FindCampaignMission`, and its map and hero
come from the mission. The lobby is created already ready, and the server sends
`ResponseStartCampaignMission{Success}` and then `DataLobbyDetail`. `RProloguePageMgr.OnLobbyJoin` calls
`RequestLobbyStartGame`; the server skips the all-ready check for PVECampaign and Tutorial.

### Tutorial
`RequestCreateSpecialLobby` creates a lobby in `LobbyState_Setup` (so no hero select), with the player ready,
and replies `ResponseCreateSpecialLobby{Success}`. The client launches tutorials offline itself
(`MapName?PlayerGUID=hero?Team=1`), so the lobby only exists so later calls do not fail.

### Custom games (public lobbies)
Create public, which puts the lobby in `SelectTeam` and in the custom-games list. Others call
`RequestLobbyList` / `Subscribe`, which return entries and push `PushLobbyListUpdate` on change. Joining uses
`RequestLobbyJoin{Password}`. The owner can use `SelectTeam`, `KickPlayer`, `SwitchOwner`, `SetVisibility`,
`SetDetails`, `LobbyMap`, `BotJoin/Leave`, `RequestBotList` and lobby chat (`DataLobbyChat`).
`RequestLobbyLockTeams` moves the lobby to `SelectCharacters` and continues as above. If the owner leaves a
`SelectTeam` lobby, the others get `LeaderClosedLobby`.

### Sabotage (direct and matchmade)
Same as above. Team capacity is `SabotageTeamSize` (default 3: the game's HeadToHead arrays hold 3 local and 3
remote players), with 2 teams. On entering `SelectCharacters`, `FillBots` tops up both teams with bots.

**How live ran it (exe/upk evidence, `MatchSabotage.cs` header):** two dedicated game servers per match, one per
team, on one machine. `RServerManager` (dedicated builds only) gave both the same `HeadToHeadDataName` (or the
`GameSessionName` for `MatchmadeSabotage`); `RSingletonManager.PreBeginPlay` called `InitHeadToHead(name)`, which
creates `RCrossServerDataManager` (native `Init` rva 0xdcdc70: semaphore `Global\<name>_Sema`, page-file mapping
`<name>`, first creator = side 0). The manager's tick exchanges players, sent consumables, rift state, go-breaks and
the end (`TriggerHeadToHeadEndGame`, 1 = this world won). With the manager present `HeadToHeadMode` is set,
`ROnslaught.GetHeadToHeadLevel` returns `GRI.SabotageLevel` (Sabotage wave blocks 1-10/11-25/26-45/46-100),
and PreMatch waits for the remote world's players. Without it the map plays as survival.

**What we do (Listen host mode):** `MatchHost.LaunchSabotage` starts the other team's world first as
`SpitfireGame.exe server <umap>?PlayerReadyCount=<n>?Port=<GamePort+1> --net_mode=DedicatedServer -omduh2h=<name>
-omduside=<team>` on the host's PC (`SabotageOpponent`: `Auto` = the server starts it when it runs on that Windows
PC with `GameRoot`; `Manual` = logs the command; `Off` = single world). When that world's hook calls
`/match/listening?side=N`, the players' games start: the host's world (`-omduh2h -omduside -omduhost`), its
teammates connect to it, the other team's humans connect to port GamePort+1. Each hook calls
`InitHeadToHead(<name>)` after `RSingletonManager.PreBeginPlay` (omdu-hook `sabotage.cpp`), so the game's own
manager links the worlds. `/match/config?side=N` gives each world its bots (`worldBots`), human count
(`worldHumans`) and `sabotage {name, side, headToHeadLevel, linked}`; every seat is `Team=1` in its own world;
`DefaultOfflineHeadToHeadLevel` = map level; `HeadToHeadConsumableList` lines per seat (base set and owned
Infinite versions unlimited, owned finite Sabotage cards by count, VIP for deck slots 17+). Both worlds report
(`sabotageSide`); `MatchSabotage.OnReport` merges the two reports (waits `SabotageReportMergeSeconds` for the
second) and each member's win is `report.Victory == (member.Team == report.SabotageSide)`. If the other world does
not listen within `SabotageOpponentWaitSeconds` or exits, the match falls back to one world (survival rules).

### Party (max 3; the client shows 2 other slots)
* `ServerInviteToParty` → `ServerAckInviteToParty` to the inviter + `RecipientRequestInviteToParty` to the target.
* `ResponseServerInviteToParty` → `ResponseServerAckInviteToParty`, `RecipientResponseInviteToParty` to the
  inviter, and `PlayerJoinedParty` to all. A party chat room is joined (`JoinChatRoomPush`).
* `ServerLeaveParty` → `ServerAckLeaveParty`, `PlayerLeftParty` to the rest; when the party drops to 1, `PartyClosed`.
* Kick and promote are handled. Party lobbies (`RequestDirectLobbyCreateParty`, `JoinForParty`) pull every
  member into the leader's lobby.

### Matchmaking
`StartMatchmakingSolo/Party` → `MatchmakingStarted` + `MatchmakingUserUpdate(Searching)`. After
`MatchmakingFakeSearchSeconds` the server sends `PushMatchmakingGameFound`. The client sends `SetReady`, which
broadcasts `PushMatchmakingGameFoundPlayerReady`. When everyone is ready, the server sends
`PushMatchmakingGameFoundComplete`, `UserUpdate(Success)` and `DataLobbyDetail` for a new
`SelectCharacters` lobby with bots. Matchmade lobbies auto-launch once everyone is ready. Decline and stop
cancel the ticket for the whole group. Mapping: Challenge goes to MatchmadeChallenge, Sabotage to
MatchmadeSabotage, everything else to PVEMatchmadeSurvival.

### Chat and friends (minimal)
Rooms: create, whisper room, leave, say (`BroadcastChatToRoom`), and lobby/party rooms. `RequestGetFriends`
returns every online player as a friend (an emulator convenience). Friend requests and delete are acked and
do nothing. Presence changes are broadcast as `FriendPresenceChanged`.

## 4. Data sources (integration)

* Maps: `ConfigData.Maps` / `FindMap` through `MatchMaps`. The launch mode is
  `OfflineGameModeId = Rift ? 5 : 1` (written as GRI `DefaultOfflineDifficulty`, following Rechained). The
  suggested level is `MapDef.EnemyLevel`. Note: ConfigData's comment calls EnemyLevel "DefaultOfflineDifficulty".
  We write EnemyLevel to `DefaultOfflineSuggestedLevel` and the mode id to `DefaultOfflineDifficulty`. This
  needs in-game verification.
* Decks: `ClientSession.BuildDeckList()`. Level: `PlayerAccount.Level`.
* Results: `ClientSession.ApplyMatchResult(MatchResult, send:false)`. It pushes the account, inventory, quest
  and other changes itself; we send the returned `PlayerAwardNotification` after `DataGameResults`.
* Campaign and challenge: `ConfigData.FindCampaignMission`, `ConfigData.BuildActiveChallenge`. Handlers.Config
  also sets these on `MatchAccountBridge`. Every bridge member is an overridable delegate.

## 5. Launching the game

### What the menu does
`DataStartGame{TargetIP, TargetPort, PlayerJoinKey}` makes the menu run
`SpitfireGame.exe <ip>:<port>?PlayerGUID=<PlayerJoinKey> -seekfreeloadingpcconsole -writepid -PatchIsGo
-Language=.. <AdditionaGameLaunchParams>`. `TargetIP` is `new IPAddress((long)ip)`, so the first octet is the
low byte (`MatchHost.ToTargetIp`). The WhisperTunnel pipe only carries whisper, kick, status and voice. There
is no results channel in the stock client.

### There is no game server, so someone has to host
The original game connected to Robot's dedicated servers. We have three modes (`match-config.json` `HostMode`):

1. **Listen (default).** One player's game is the host: the player whose menu runs on the server's PC
   (connected over loopback), else the lobby owner. So in a party led by the friend, the server PC's game still
   hosts; that PC has the firewall rules (installer) and gets the ini files. The host gets
   `127.0.0.1:<GamePort>?PlayerGUID=N ... -omduhost --net_mode=ListenServer`. Every other human gets
   `<host address>:<GamePort>?PlayerGUID=N ... --net_mode=Client`. The host address is the host's remote address
   when the host is on another PC; when the host is on the server PC it is `HostAddress` if not loopback, else
   `--public-address` / `PublicAddress`, else the address the friend's menu typed to reach the server (VPN, LAN or
   public IP from the `/router` Host header), else the server's local address on that connection. It is never
   127.0.0.1 for a remote player (a warning is logged if nothing better is known).
   The other players' `DataStartGame` is held back until the host's hook calls `GET /match/listening`
   (+`ClientLaunchAfterListenSeconds`, 0). If the host's hook never fetched `/match/config`, the old fixed
   `ClientLaunchDelaySeconds` (25) applies; `ClientLaunchMaxWaitSeconds` (150) caps the wait.
2. **Dedicated.** The server process starts
   `SpitfireGame.exe server <umap>?PlayerReadyCount=N?Port=P -seekfreeloadingpcconsole -unattended
   -log=omdu_dedicated.log --net_mode=DedicatedServer -omdu...` itself and points every client at it.
   This needs the server to run on Windows next to the game and is unverified (see below).
3. **External.** Everyone connects to `HostAddress:GamePort`, which you host by hand (Rechained-style).

Every launch also carries `-omdumatch=<guid> -omdumap=<umap> -omdumode=<id> -omduplayers=<humans>
-omduresults=http://127.0.0.1:<ResultsPort>/match` plus `ExtraLaunchParams` (empty by default; `-log` would open UE3's console window). The stock game ignores
unknown switches. These switches exist for the hook.

### Required game-side hook (not implemented; build it on trumank/omdu-hook, MIT, Rust)
Loaded as a proxy DLL (Rechained uses `Binaries/Win64/x3daudio1_7.dll`). It needs to do the following:

1. **Command-line rewrite (host only).** If `-omduhost` is present, before WinMain parses the command line,
   replace the URL `127.0.0.1:P?PlayerGUID=N` with `<-omdumap>?listen?PlayerReadyCount=<-omduplayers>?PlayerGUID=N`.
   Option A: patch the PEB `ProcessParameters->CommandLine` in DllMain. Option B: detour
   `GetCommandLineW`. Option C: hook the UE3 `appCmdLine` init.
   A possible experiment without a hook: put `-exec=omdu.txt` containing `open <map>?listen` in
   `ExtraLaunchParams` and see whether a failed connect then falls through to the exec.
2. **Listen and GUID hooks.** These already exist in omdu-hook: the `UWorld::Listen` stub, which builds the net
   driver and sets net_mode 1 (dedicated, no GEngine client) or 2 (listen), and `IsValidPlayerGUID`, which
   always returns true. Addresses are known for manifest 4932913164832566208 (latest) and
   808827202674972462 (Siege build). `--net_mode=` is the switch Rechained's fork reads. The user's
   `omdu_hook.txt` log shows "net_mode set to ListenServer", so that fork works on their install.
3. **Loadouts.** Either (a) the server writes ini files (below), which needs `GameRoot` and the server on the
   host machine, or (b) the hook calls `GET /match/config?key=<PlayerGUID>` (or `?match=<-omdumatch>`) and
   injects the same key/values before `RCharacterData` loads. (b) is needed whenever the server is not on the
   host PC.
4. **Results.** Detour `ProcessEvent` for the end-of-match functions (GRI/GameInfo end-game, wave-complete),
   then `POST /match/result` with JSON
   `{matchId, joinKey, victory, cancelled, wave, score, stars, durationSeconds, players:[{joinKey,name,kills,
   deaths,score,trapKills,coinEarned,damageDealt,bestCombo}], source:"hook"}`. The function names still need
   to be found by dumping UFunctions on the host.

### Ini loadouts (`MatchGameFiles.WriteForLaunch`, when `WriteIniFiles` and `GameRoot` are set)
* `SpitfireGame/Config/DefaultCharacterData.ini` gets one section per member, including bots, named
  `[RCharacterData_<JoinKey> RCharacterData]`. Keys: `PawnTemplateName`, `PlayerSkinName`, `HeroicDyeIdx`,
  `PlayerName`, `GuildTag`, `GuildName`, `Team`, repeated
  `EquippableInventory=(ItemTemplateName=..,Strength=0-6,ItemUseCount=n)`, and
  `PlaceableGuardians`, `Consumables`, `PassiveUpgrades`. Old 9-digit sections are removed first.
* `DefaultGame.ini` `[SpitfireGame.RGameReplicationInfo]`: `DefaultOfflineDifficulty`,
  `DefaultOfflineSuggestedLevel`, `DefaultOfflinePlayerLevel`, `PlayerCountOverride`,
  `DefaultOfflinePauseTimerDurationInSeconds`. `[SpitfireGame.RGameState]` `.DebugBotPlayerIDs` holds the bots.
* A one-time `.omdu-orig` backup is made, and file order and encoding are preserved.
* Item GUIDs map to Unreal templates through `DataMap.xml` (`MatchTemplates`), using the heuristic
  `A.B.Prop` → `A.B` and `A.Prop` → `SpitfireGame.A`. This is right for traps, parts, traits, guardians,
  consumables and heroes, and wrong for most gear and skins. Fix them in `match-templates.json`
  (`{"<guid>":"SpitfireGame.RItemWeaponFlameWallBracers"}`).

## 6. Results path (`MatchResults`)

### End of match as the menu expects it (decompiled client)
1. The game ends in-game: `RGameReplicationInfo.GameOverManGameOver` (every win, loss and abort goes through it). The
   game shows its own score screen (`RGFxMenu_PostGame`); Continue calls the native `QuitGame` and the process exits.
2. The host's hook POSTs `/match/result` from `GameOverManGameOver`, so the result arrives while the game is still on
   that screen. Live worked the same way: the dedicated server reported, and the backend pushed the packets during
   the in-game score screen.
3. The server applies rewards. `ApplyMatchResult` sends `PushPlayerAccount`, `PushPlayerInventoryUpdate`,
   `PushHeroStats`, `PushPlayerProgress`, `PushPlayerBucketProgress`, `PushStarAwardEarnedEntry` (new best only),
   `PushCompletedQuests`, `PushQuests`, `PushPlayerMessages` (chests). Then `Finish` sends, to every human,
   **`DataGameResults`** and **`PlayerAwardNotification`**, and broadcasts `DataLobbyDetail` with `PostGame`.
4. `RHeroSelectPageMgr3.OnGameResultsComplete` / `OnPlayerAwardNotification` store both packets in `RPostGameState`.
   With both present (any order), it navigates to `PostGameRewardPage`. `RInventoryMgr` also pops a chest
   for chest-type award items.
5. `RPostGameRewardsPageMgr2.StartInternal` waits until `GameClient.IsRunning()` is false (the game has exited).
   If `ShowPostGameRewards` is false or there are no panels, it goes straight to the stats page. Otherwise
   `RPostGameRewardDataSource` builds the panels in this order: MapSummary
   (`DisplayStarResults`, not Sabotage; it reads `StarsEarned`, `StartingRiftPoints`, `TeamStats[me].RemainingRiftPoints`,
   `PVEMaxWaveReached`, `GameLengthInSeconds` against the map's `NumWaves`/`ParCompletionTime`, and `StarAwards`/`HeroWinAward` items),
   KeystoneSummary, RewardSummary (`SabotageAward`), QuestsComplete (the quest list is not empty), GameSummary
   (always: `Starting/EndingLevel/XP`, XP and Skull entries, `LevelUpAward`), BucketUnlocked (`BucketUnlockAward`).
   The player's row is found by `Name == CurrentUserName` in `TeamStats[0]` or `[1]`, and both entries must exist.
6. `RPostGameStatsPage2Mgr.Start` calls `LeaveCurrentLobby`, and the server answers `LobbyLeft`. Continue goes back
   to the play screen with no lobby.
7. If no packets arrive: 15 s after the game exits, `DoRejoinTask` offers to "rejoin" while the lobby is `InGame`.
   Otherwise it shows "stats have not returned" and leaves the lobby. The server therefore always ends the match first.

### Sources, best first
1. The hook: `POST /match/result` (see omdu-hook README; fields in `MatchReport`/`MatchReportPlayer`). Parsing is
   lenient: negative, fractional or quoted numbers are clamped, so one bad value cannot make the server drop a result.
   An unknown or already-finished `matchId` gets 404, so a retry never finishes another match.
2. **Host gone:** the host hook calls `GET /match/alive?match=<id>` every 2 s. If it has called before and then stops
   for `HostHeartbeatTimeoutSeconds` (10), the match ends with `FallbackResultOnExit` (default Cancelled), source
   `host-lost`. This covers a mid-match quit, a crash, Alt-F4 and a killed process, wherever the server runs.
3. **Admin or manual:** `GET /match/finish?result=victory|defeat|cancel&wave=N` (the newest active match).
4. **Log scrape** (`LogVictoryRegex`...; empty by default) and **process exit** (Windows, server on the game PC, only
   for hooks that send no heartbeat): no `SpitfireGame.exe` for 3 s, then `FallbackResultOnExit`.

Other endpoints: `GET /match/active`, `GET /match/config` and `GET /match/listening?match=&key=` (host's hook: listen
server up, release the other players' launch). HTTP binds only to `127.0.0.1:ResultsPort`
(8081).

A cancelled match awards nothing: `GameWasCancelled`, `ShowPostGameRewards = false`, no star panel. The menu goes
straight to the stats page and then back to the play screen. Stars: Survival keeps the game's own rating
(`GetSurvivalStarRating`). Only if the hook reports 0 stars on a victory does the server rate it the way the menu's
rows do (won, 40 %, 75 % and 100 % of the rift points left, par time). Endless is rated from waves cleared. Other
endpoints: `GET /match/active`, `GET /match/config`.

## 7. Open questions and unknowns
* **Biggest:** whether the host command-line rewrite plus listen works on the latest build without
  Rechained's `SpitfireGame.upk` byte patches. Rechained patches multiplayer bugs in the upk; we do not ship
  those patches.
* Whether `SpitfireGame.exe server <map>` (dedicated) runs at all. omdu-hook has the net_mode 1 path, but
  this is untested.
* Sabotage in game (nothing was run: Wine cannot start the game here). Unverified: the client build's `server`
  mode as the second world; two game processes under one Steam login; `InitHeadToHead` from the hook (timing
  checked in the exe: `UWorld::Listen` runs before `BeginPlay`, so the script hook sees `PreBeginPlay`); the
  `HeadToHeadConsumableList` composition (format from `RCharacterData`, contents a guess); bots never send
  consumables (no script or native evidence they did); finite Sabotage cards are not consumed after a game; the
  other team's friend needs UDP GamePort+1 open on the host PC.
* The Launch.log lines at match end (only needed for hooks that cannot report).
* `DeckItem.Tier` and `InventoryProtoGUID` semantics, and gear/skin template names.
* `Program.cs` listens on loopback by default; `--bind 0.0.0.0` (or `OMDU_BIND_ADDRESS`) and `--public-address` let remote party members connect.
* Co-op over the internet (two PCs): only checked with the simulated menu (omdu-tests co-op stage: friend request,
  party, party lobby, launch lines, ini). The real UE3 client-to-listen-server connection over Radmin VPN, the
  firewall rules and the friend's hero/loadout replication in game are unverified until two real PCs try it.
  `/omdu/info` (HttpFrontend) gives the friend's setup the host's protocol version and hook/exe hashes to compare.

## 8. Reuse of other projects
* **Project Rechained** (GPL-3.0): we used facts only, re-implemented independently: umap names, launch URL
  shapes, ini section and key names, GameMode ids. Copying its code, tables, upk patch offsets or bytes into
  this server would make the server a GPL derivative. If we want its upk patches, ship them as a separate
  GPL tool, or have users run Rechained's patcher.
* **trumank/omdu-hook** (MIT): reusable directly as the base of the game hook in section 5 (keep the licence
  notice).

## 9. Handled outside the match area
Guilds (`GuildSystem.cs`), friends/presence/global+guild chat/chat filter (`SocialFriends.cs`), leaderboards
(`LeaderboardSystem.cs`, fed by `MatchResults.Finish`), keystone modifiers via `PushLobbyJoined`, the matchmade
hero-select `LaunchCountdownUpdate` timer and leaver-penalty bookkeeping (`SocialMisc.cs`), rejoin offer via
`SteamLoginResponse.GameInProgress` (the client then raises its own ForceReconnect flow). The social files register
after the match area, so their friends/leaderboard/leaver handlers replace the placeholders here.
Not needed: `PushUnrealGameRestart*` (the server never restarts a running game) and spectating (no client UI).
