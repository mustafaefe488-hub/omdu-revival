# Feature coverage: client requests and server pushes

Inventory of everything the original menu client (SpitfireDashboard, final patch; decompiled in `decomp/acs`) can send
to the server, and of every server message it has a handler for, against this server. Generated from the code
(`new Request...` / `SendPacket` sites in the client, `On<T>` / `OnAccount<T>` / `OnMatch<T>` / `OnSocial<T>`
registrations here) and then classified by reading each handler. Last updated: 2026-12-15 (branch w2/systems).

Status legend:

- **OK**: implemented and faithful to live as far as the sources go (remaining unknown numbers are marked GUESS in the
  code, with the search that was made).
- **PARTIAL**: works, but part of the live behaviour is missing (see notes).
- **STUB (by design)**: answered with a fixed reply because the live dependency cannot exist offline (real-money
  payments, Robot's Discord app, e-mail server, EU publisher migration). The client handles the reply cleanly.
- **STUB**: fixed/empty reply where live had content we could not recover.
- **MISSING**: no handler.

## Summary

| | Count |
|---|---|
| Message types the client can send (`SendPacket` sites) | 153 |
| Handled, faithful (OK) | 136 |
| Handled, partial | 1 (leaver penalty) |
| Fixed reply by design (no backend can exist) | 15 |
| Stub (live content unknown) | 1 (rotating store) |
| Missing | 0 |
| Server messages the client has a handler for | 198 |
| ...that this server sends | 188 |
| ...never sent | 10 (see below; none needed offline) |

## Systems (what a player sees)

| System | Client UI | State | Where |
|---|---|---|---|
| Login (Steam + nickname, e-mail page), handshake, configs | login page | OK | Handlers.Core.cs, Handlers.Config.cs |
| Account, level curve, level unlock rewards, difficulty buckets | home, profile | OK (curve/amounts partly GUESS) | AccountProgression.cs, ConfigData.cs |
| Inventory, decks, deck editor, deck limit | deck editor | OK | Handlers.Account.cs |
| Trap upgrades (tiers 1-7), part slotting, gibs from surplus | workshop | OK | Handlers.Account.cs, AccountRules.cs |
| Heroes: hero XP/levels, level rewards, skins, heroic dyes, hero stats per map | hero pages | OK | AccountProgression.cs |
| Hero weaver talents | in-game (UE3), trait bonus upgrades via loadout | OK (game side) | MatchGameFiles.cs |
| Store: heroes, skins, chests (bulk), consumables, Chaos Keys, Premium Shoppe (gibs), Survival Pass boost | store | OK (prices GUESS) | StoreSystem.cs |
| Real-money gold, Steam microtransactions | store | refused by design | StoreSystem.cs |
| Rotating (limited-time personal) store | RRotatingOffersDisplay | STUB: empty | StoreSystem.cs |
| Chests: drop tables, opening scene | inbox, store | OK (drop rates GUESS) | StoreSystem.cs |
| Inbox: reward messages of every kind, claim | inbox | OK | AccountMessages.cs |
| Daily login rewards | daily panel | OK (period/amounts GUESS) | Handlers.Account.cs, ConfigData.cs |
| Daily quests (3, reroll once a day) | quests panel | OK (live quest GUIDs/texts/targets; which subset rotated: GUESS) | QuestSystem.cs |
| **Feats (achievements)**: 138 live entries, progress, rewards, Steam achievement IDs | profile > Feats, toasts | **OK**: 49 tracked, 89 listed but not trackable (need in-game counters the game never reports); rewards per live text + GUESS skulls | AchievementSystem.cs |
| Sabotage unlock (gated by the "Sabotage 101" feat) | campaign page | **OK (fixed)**: was never completed before | AchievementSystem.cs |
| Stars, star milestones, bucket chests, hero victory chests | battleground pages, post-game | OK | AccountProgression.cs |
| Weekly challenge (rotation), challenge leaderboards | challenge page | OK (rotation GUESS) | ConfigData.cs, LeaderboardSystem.cs |
| Chaos Trials (keystones): drops, tiers, lives, rerolls, win chests, leaderboards | keystone page | OK | AccountMessages.cs, Handlers.Account.cs |
| Endless | battleground pages | OK | AccountProgression.cs |
| Campaign / prologue / tutorials | prologue, campaign | OK | Handlers.Account.cs, Handlers.Match.cs |
| Lobbies, hero select, matchmaking, bots, launch, results, post-game | play pages | OK | Handlers.Match.cs, MatchResults.cs |
| Party (invite, leader, kick, promote, leader view sync, member updates) | party panel | OK (member updates + nameplates new) | PartyManager.cs |
| Friends, presence, whispers, chat rooms, profanity filter | social panel, chat | OK | SocialFriends.cs, MatchSocial.cs |
| Guilds (war bands): create, apply, invite, ranks, MOTD, log, points, seasons, search | guild pages | OK (points/season length GUESS) | GuildSystem.cs |
| Leaderboards: maps, challenge, keystone, sabotage players/guilds; global/friends/guild filters | leaderboard pages | OK | LeaderboardSystem.cs |
| Player profile (self and others), stats page | profile | OK | ProfileHandlers.cs, Handlers.Account.cs |
| Community events: goals, community totals, top contributors, individual thresholds, goal/full/partial rewards, XP boosts | profile > events, post-game | OK (new) for events defined in community_events.json; live event data itself is lost, none by default | CommunityEvents.cs, CommunityEventProgress.cs |
| Scene content boxes, news, web links (report/feedback/support pages) | home, store tiles | OK (live art lost) | SceneContent.cs, LinkPages.cs, CdnContent.cs |
| MMR / placement | matchmaking | OK (formula GUESS) | AccountProgression.cs |
| Leaver penalty | hero select | PARTIAL: recorded, not enforced | SocialMisc.cs |
| Discord integration, streamer mode, EU migration, e-mail confirmation | settings / login | by design | SocialMisc.cs, Handlers.Config.cs |
| Replays / spectating | - | not in the client | - |
| Settings sync | - | client-local (RDBPlayerConfig file), no packet | - |

## Requests the client sends

Sent-from lists the client class and method that builds the request (first two call sites).

| Request | Sent from (client) | Server handler | Status | Notes |
|---|---|---|---|---|
| ClientPingRequest | RDBDataConnectionMgr.SocketThreadProc, RDBSocket.RecvCallback ... | Handlers.Core.cs | OK |  |
| CommunityEventDataRequest | RServiceConfigs.Handler_AdminWebCommunityEventsUpdatedPush | CommunityEvents.cs | OK | Events come from operator file community_events.json (live events were authored on Robot's admin site and are lost); none by default. Progress/rewards: CommunityEventProgress.cs. |
| CurrentWeeklyChallengeViewed | RServiceAccount.SendCurrentWeeklyChallengeViewed | Handlers.Account.cs | OK |  |
| NotifyCampaignStarted | RServiceAccount.SendNotifyCampaignStarted | Handlers.Account.cs | OK |  |
| NotifySiegelUnlocked | RServiceAccount.SendNotifySiegeUnlocked | Handlers.Account.cs | OK |  |
| NotifySurvivalUnlocked | RServiceAccount.SendNotifySurvivalUnlocked | Handlers.Account.cs | OK |  |
| NotifyWorkshopTaskComplete | RServiceAccount.SendNotifyWorkshopTaskComplete | Handlers.Account.cs | OK |  |
| PlayerPresenceChanged | RServiceSocial.SendPlayerPresenceChanged | SocialFriends.cs | OK | Triggers a presence broadcast to friends/guild. |
| ReadyToReconnectRequest | RServiceFrontEnd.ReadyToReconnectRequest | Handlers.Match.cs | OK |  |
| RequestAcceptFriendRequest | RServiceSocial.AcceptFriendRequest | SocialFriends.cs | OK |  |
| RequestAcceptGuildApplication | RServiceGuild.RequestAcceptGuildApplication | GuildSystem.cs | OK |  |
| RequestAcceptGuildInvite | RServiceGuild.RequestAcceptGuildInvite | GuildSystem.cs | OK |  |
| RequestAcceptKeystoneRollResult | UIKeystonePurchaseConfirmPanel.FailsafeKeystoneAccept, UIKeystonePurchaseConfirmPanel.OnAcceptKeystoneClicked | Handlers.Account.cs | OK |  |
| RequestAddTutorialProgress | RServiceAccount.RequestAddTutorialProgress | Handlers.Account.cs | OK |  |
| RequestApplyLeaverPenalty | RServiceLobby.RequestLobbyLeaver | SocialMisc.cs | PARTIAL | Leaves are recorded per account; no matchmaking cooldown is enforced (live durations unknown, GUESS). |
| RequestApplyToGuild | RServiceGuild.RequestApplyToGuild | GuildSystem.cs | OK |  |
| RequestAssignGuildLeader | RServiceGuild.RequestAssignGuildLeader | GuildSystem.cs | OK |  |
| RequestCancelGuildApplication | RServiceGuild.RequestCancelGuildApplication | GuildSystem.cs | OK |  |
| RequestCancelGuildInvite | RServiceGuild.RequestCancelGuildInvite | GuildSystem.cs | OK |  |
| RequestChallengeLeaderboardInfo | RServiceLeaderboard.RequestChallengeLeaderboardInfo | LeaderboardSystem.cs | OK |  |
| RequestChatFilterOptionChange | RServiceAccount.RequestChangeChatFilterOptions | Handlers.Account.cs | OK |  |
| RequestCheckGuildName | RServiceGuild.RequestCheckGuildName | GuildSystem.cs | OK |  |
| RequestCheckGuildTag | RServiceGuild.RequestCheckGuildTag | GuildSystem.cs | OK |  |
| RequestClaimMessageItems | RServiceAccount.RequestClaimAllMessageRewards, RServiceAccount.RequestClaimMessageReward | Handlers.Account.cs | OK |  |
| RequestClientHandshake | RDBSocket.RequestClientHandshake | Handlers.Core.cs | OK |  |
| RequestCreateFriendRequestByAccountSUID | RServiceSocial.SendFriendRequestByAccountSUID | SocialFriends.cs | OK |  |
| RequestCreateFriendRequestByName | RServiceSocial.SendFriendRequestByName | SocialFriends.cs | OK |  |
| RequestCreateGuild | RServiceGuild.RequestCreateGuild | GuildSystem.cs | OK |  |
| RequestCreateLobbyKeystone | RServiceLobby.CreateKeystoneLobby | Handlers.Match.cs | OK |  |
| RequestCreateLobbyKeystoneParty | RServiceLobby.CreateKeystoneLobbyForParty | Handlers.Match.cs | OK |  |
| RequestCreateSpecialLobby | RServiceLobby.CreateSpecialLobby | Handlers.Match.cs | OK |  |
| RequestCreateWhisperChatRoom | RServiceChat.RequestCreateWhisperChatRoom | Handlers.Match.cs | OK |  |
| RequestCurrentChallengeLeaderboardInfo | RServiceLeaderboard.RequestCurrentLeaderboardChallengeInfo | LeaderboardSystem.cs | OK |  |
| RequestDeleteFriend | RServiceSocial.DeleteFriend | SocialFriends.cs | OK |  |
| RequestDemoteGuildMember | RServiceGuild.RequestDemoteGuildMember | GuildSystem.cs | OK |  |
| RequestDenyFriendRequest | RServiceSocial.DenyFriendRequest | SocialFriends.cs | OK |  |
| RequestDirectLobbyCreate | RServiceLobby.CreateDirectLobby | Handlers.Match.cs | OK |  |
| RequestDirectLobbyCreateParty | RServiceLobby.CreateDirectLobbyForParty | Handlers.Match.cs | OK |  |
| RequestDisbandGuild | RServiceGuild.RequestDisbandGuild | GuildSystem.cs | OK |  |
| RequestDiscordAuthentication | RServiceDiscord.RequestAccessToken, RServiceDiscord.RequestDiscordAuthentication ... | SocialMisc.cs | STUB (by design) | Robot's Discord OAuth app is gone; auth dropped, channel requests answer UserNotAuthenticated / UserNotInChannel. |
| RequestFinalizeSteamTransaction | RServiceStore.FinalizeSteamTransaction | StoreSystem.cs | STUB (by design) | Real-money purchases (Gold packs via Steam microtransactions): no payment backend, refused cleanly (OfferInvalid / Failure). |
| RequestFullPlayerAccountPush | RServiceAccount.RequestPlayerAccount | Handlers.Core.cs | OK |  |
| RequestGetApplicationsForGuild | RServiceGuild.RequestGetApplicationsForGuild | GuildSystem.cs | OK |  |
| RequestGetFriendRequests | RServiceSocial.GetFriendRequests | SocialFriends.cs | OK |  |
| RequestGetFriends | RServiceSocial.GetFriends | SocialFriends.cs | OK |  |
| RequestGetGuildDetail | RServiceGuild.RequestGetGuildDetail | GuildSystem.cs | OK |  |
| RequestGetGuildDetailByTag | RServiceGuild.RequestGetGuildDetailByTag | GuildSystem.cs | OK |  |
| RequestGetGuildInvitesForGuild | RServiceGuild.RequestGetGuildInvitesForGuild | GuildSystem.cs | OK |  |
| RequestGetIncomingGuildInvites | RServiceGuild.RequestGetIncomingGuildInvites | GuildSystem.cs | OK |  |
| RequestGetOutgoingGuildApplications | RServiceGuild.RequestGetOutgoingGuildApplications | GuildSystem.cs | OK |  |
| RequestGetPlayerProfile | RServiceGuild.RequestGetPlayerProfile | ProfileHandlers.cs | OK |  |
| RequestGuildListFindByName | RServiceGuild.RequestGuildLeaderboardFindName | GuildSystem.cs | OK |  |
| RequestGuildListFindByTag | RServiceGuild.RequestGuildLeaderboardFindTag | GuildSystem.cs | OK |  |
| RequestGuildListSearchByName | RServiceGuild.RequestGuildLeaderboardSearchName | GuildSystem.cs | OK |  |
| RequestGuildListSearchByTag | RServiceGuild.RequestGuildLeaderboardSearchTag | GuildSystem.cs | OK |  |
| RequestInitiateSteamTransaction | RServiceStore.InitiateSteamTransaction | StoreSystem.cs | STUB (by design) | Real-money purchases (Gold packs via Steam microtransactions): no payment backend, refused cleanly (OfferInvalid / Failure). |
| RequestInsertPartIntoSlot | RServiceAccount.RequestInsertPartIntoSlot | Handlers.Account.cs | OK |  |
| RequestJoinDiscordChannel | RServiceDiscord.RequestJoinChannel | SocialMisc.cs | STUB (by design) | Robot's Discord OAuth app is gone; auth dropped, channel requests answer UserNotAuthenticated / UserNotInChannel. |
| RequestKeystoneLeaderboardInfo | RServiceLeaderboard.RequestKeystoneLeaderboardInfo | LeaderboardSystem.cs | OK |  |
| RequestKeystoneReroll | UIKeystonePurchaseConfirmPanel.OnRerollKeystoneClicked | Handlers.Account.cs | OK |  |
| RequestKickPlayerFromParty | RServiceParty.KickPlayer | Handlers.Match.cs | OK |  |
| RequestLeaderboardInfo | RServiceLeaderboard.RequestLeaderboardInfo | LeaderboardSystem.cs | OK |  |
| RequestLeaveDiscordChannel | RServiceDiscord.RequestLeaveChannel | SocialMisc.cs | STUB (by design) | Robot's Discord OAuth app is gone; auth dropped, channel requests answer UserNotAuthenticated / UserNotInChannel. |
| RequestLeaveGuild | RServiceGuild.RequestLeaveGuild | GuildSystem.cs | OK |  |
| RequestLobbyDeckList | RServiceLobby.SendRequestLobbyDeckList | Handlers.Match.cs | OK |  |
| RequestLobbyJoin | RServiceLobby.JoinLobby, RServiceLobby.RequestJoinLobby | Handlers.Match.cs | OK |  |
| RequestLobbyJoinForParty | RServiceLobby.RequestLobbyJoinForParty | Handlers.Match.cs | OK |  |
| RequestLobbyKickPlayer | RServiceLobby.KickPlayer | Handlers.Match.cs | OK |  |
| RequestLobbyLeave | RServiceLobby.LeaveLobby | Handlers.Match.cs | OK |  |
| RequestLobbyList | RServiceLobby.StartCustomLobbyFetch | Handlers.Match.cs | OK |  |
| RequestLobbyLockTeams | RServiceLobby.LockTeams | Handlers.Match.cs | OK |  |
| RequestLobbyMap | RServiceLobby.SetMap | Handlers.Match.cs | OK |  |
| RequestLobbySelectCharacter | RServiceLobby.SetCharacter | Handlers.Match.cs | OK |  |
| RequestLobbySelectDeck | RServiceLobby.SetDeck | Handlers.Match.cs | OK |  |
| RequestLobbySelectPlayerSkin | RServiceLobby.SetPlayerSkin | Handlers.Match.cs | OK |  |
| RequestLobbySelectReady | RServiceLobby.SetReady | Handlers.Match.cs | OK |  |
| RequestLobbySelectTeam | RServiceLobby.SetTeam | Handlers.Match.cs | OK |  |
| RequestLobbySetDetails | RServiceLobby.SetLobbyDetails | Handlers.Match.cs | OK |  |
| RequestLobbySetVisibility | RServiceLobby.SetLobbyVisibility | Handlers.Match.cs | OK |  |
| RequestLobbyStartGame | RServiceLobby.LaunchGame | Handlers.Match.cs | OK |  |
| RequestLobbyUpdateDeck | RServiceLobby.LobbyUpdateDeck | Handlers.Match.cs | OK |  |
| RequestMapList | RServiceLobby.RequestMapList | Handlers.Config.cs | OK |  |
| RequestMatchmakingGameFoundSetDeclined | RServiceMatchmaking.RequestMatchmakingGameFoundSetDeclined | Handlers.Match.cs | OK |  |
| RequestMatchmakingGameFoundSetReady | RServiceMatchmaking.RequestMatchmakingGameFoundSetReady | Handlers.Match.cs | OK |  |
| RequestOfflineTutorialCompleted | RServiceOfflineTutorial.SendOfflineTutorialCompleted | Handlers.Account.cs | OK |  |
| RequestOfflineTutorialStarted | RServiceOfflineTutorial.SendOfflineTutorialStarted | Handlers.Account.cs | OK (log only) | Analytics only in live; logged. |
| RequestPartyChatID | RServiceParty.RequestChatIDForParty | Handlers.Match.cs | OK |  |
| RequestPartyLeaderViewSync | RServiceParty.SendPartyLeaderUpdate | Handlers.Match.cs | OK |  |
| RequestPartyStatus | RServiceParty.RequestPartyStatus | Handlers.Match.cs | OK |  |
| RequestPlayerAddDeck | RServiceAccount.RequestPlayerAddDeck | Handlers.Account.cs | OK |  |
| RequestPlayerChangeDeckMeta | RServiceAccount.RequestPlayerChangeDeckMeta | Handlers.Account.cs | OK |  |
| RequestPlayerDeckDetail | RServiceAccount.RequestPlayerDeckDetail | Handlers.Account.cs | OK |  |
| RequestPlayerDecks | RServiceAccount.RequestPlayerDecks | Handlers.Account.cs | OK |  |
| RequestPlayerDeleteDeck | RServiceAccount.RequestPlayerDeleteDeck | Handlers.Account.cs | OK |  |
| RequestPlayerMessages | RServiceAccount.RequestPlayerMessages | Handlers.Account.cs | OK |  |
| RequestPlayerPostDeckUpdate | RServiceAccount.RequestPlayerDeckDetailPost | Handlers.Account.cs | OK |  |
| RequestPlayerStats | RServiceAccount.RequestPlayerStats | Handlers.Account.cs | OK |  |
| RequestPostLoginPackets | RServiceAccount.RequestPostLoginPackets | Handlers.Core.cs | OK |  |
| RequestPreviousChallengeLeaderboardInfo | RServiceLeaderboard.RequestPreviousLeaderboardChallengeInfo | LeaderboardSystem.cs | OK |  |
| RequestPromoteGuildMember | RServiceGuild.RequestPromoteGuildMember | GuildSystem.cs | OK |  |
| RequestReconcileSteamDLC | RServiceAccount.RequestReconcileSteamDLC | Handlers.Account.cs | STUB (by design) | Sent only after a Steam microtransaction (SteamManager.OnMicroTxnAuthorizationResponse); real-money purchases are refused, so there is nothing to reconcile. No-op. |
| RequestRejectGuildApplication | RServiceGuild.RequestRefuseGuildApplication | GuildSystem.cs | OK |  |
| RequestRejectGuildInvite | RServiceGuild.RequestRejectGuildInvite | GuildSystem.cs | OK |  |
| RequestRemoveGuildMember | RServiceGuild.RequestRemoveGuildMember | GuildSystem.cs | OK |  |
| RequestRemoveNewInventoryFlag | RServiceAccount.RequestRemoveNewInventoryFlag | Handlers.Account.cs | OK |  |
| RequestRemovePartFromSlot | RServiceAccount.RequestRemovePartFromSlot | Handlers.Account.cs | OK |  |
| RequestReplaceQuest | RServiceQuest.RequestReplaceQuest | QuestSystem.cs | OK |  |
| RequestReportTutorialProgressAnalytics | RServiceOfflineTutorial.SendTutorialProgressAnalytics | Handlers.Account.cs | OK (log only) | Analytics only in live; logged. |
| RequestResendConfirmationCode | RDBDataConnectionMgr.RequestResendConfirmationCode | SocialMisc.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestResendSteamConfirmationCode | RDBDataConnectionMgr.RequestResendSteamConfirmationCode | SocialMisc.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestResetTutorial | RServiceAccount.RequestResetTutorial | Handlers.Account.cs | OK |  |
| RequestSabotageGuildInfo | RServiceLeaderboard.RequestSabotageGuildLeaderboardInfo | LeaderboardSystem.cs | OK |  |
| RequestSabotagePlayerInfo | RServiceLeaderboard.RequestSabotagePlayerLeaderboardInfo | LeaderboardSystem.cs | OK |  |
| RequestSceneContent | RServiceContent.SendSceneContentRequest | Handlers.Config.cs | OK |  |
| RequestSecurityHandshake | RDBSocket.RequestSecurityHandshake | ClientSession.cs | OK | Handled in ClientSession.Dispatch (RSA/AES key exchange). |
| RequestSendChat | RServiceChat.RequestSendChat | Handlers.Match.cs | OK |  |
| RequestSendGuildInvite | RServiceGuild.RequestSendGuildInvite | GuildSystem.cs | OK |  |
| RequestSendLobbyChat | RServiceLobby.SendLobbyChat | Handlers.Match.cs | OK |  |
| RequestServerProtoData | RServiceConfigs.RequestServerProtoData | Handlers.Core.cs | OK |  |
| RequestSetGuildDescription | RServiceGuild.RequestSetGuildDescription | GuildSystem.cs | OK |  |
| RequestSetGuildMOTD | RServiceGuild.RequestSetGuildMOTD | GuildSystem.cs | OK |  |
| RequestSkipPrologue | RServiceAccount.RequestSkipPrologue | Handlers.Account.cs | OK |  |
| RequestStarAwardsEarned | RServiceAccount.RequestStarAwardsEarned | Handlers.Account.cs | OK |  |
| RequestStartCampaignMission | RServiceLobby.StartCampaignMission | Handlers.Match.cs | OK |  |
| RequestStoreData | RServiceStore.SendStoreDataRequest | StoreSystem.cs | OK |  |
| RequestStoreTransaction | RServiceStore.SendStoreTransactionRequest | StoreSystem.cs | STUB (by design) | Real-money purchases (Gold packs via Steam microtransactions): no payment backend, refused cleanly (OfferInvalid / Failure). |
| RequestStreamerAPIStateChange | RServiceConfigs.RequestStreamModeStateChange | Handlers.Config.cs | STUB (by design) | Streamer mode is off in GameModeConfig.xml (AllowStreamerMode=false); acknowledged only. |
| RequestSubmitConfirmationCode | RDBDataConnectionMgr.SubmitConfirmationCode | SocialMisc.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestSubmitSteamConfirmationCode | RDBDataConnectionMgr.SubmitSteamConfirmationCode | SocialMisc.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestSubscribeToLobbyList | RServiceLobby.RequestSubscribeToLobbyListUpdates | Handlers.Match.cs | OK |  |
| RequestToggleGuildAcceptingApplications | RServiceGuild.RequestSetAcceptingApplications, RServiceGuild.RequestToggleGuildAcceptingApplications | GuildSystem.cs | OK |  |
| RequestTutorialRewards | RServiceOfflineTutorial.SendRequestTutorialRewards | Handlers.Account.cs | OK |  |
| RequestUnsubscribeFromLobbyList | RServiceLobby.RequestUnsubscribeFromLobbyListUpdates | Handlers.Match.cs | OK |  |
| RequestUpdateNameplate | RServiceAccount.RequestSetVanity | Handlers.Account.cs | OK |  |
| RequestUpgradeTrap | RServiceAccount.UpgradeItem | Handlers.Account.cs | OK |  |
| RequestValidateAccountForSteam | RDBDataConnectionMgr.RequestValidateAccountForSteam | Handlers.Account.cs | OK |  |
| RequestValidateEmail | RServiceAccount.RequestValidateEmail | Handlers.Account.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestValidateNickname | RServiceAccount.RequestValidateNickname | Handlers.Account.cs | OK |  |
| RequestValidatePassword | RServiceAccount.RequestValidatePassword | Handlers.Account.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestValidateReferralCode | RServiceAccount.RequestValidateReferralCode | Handlers.Account.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |
| RequestVirtualCurrencyTransaction | RServiceStore.SendVirtualCurrencyPurchase | StoreSystem.cs | OK |  |
| ResponseServerInviteToLobby | RServiceLobby.RespondToLobbyInvite, RServiceLobby.ResponseToLobbyInvite | Handlers.Match.cs | OK |  |
| ResponseServerInviteToParty | RServiceParty.RespondToPartyInvite | Handlers.Match.cs | OK |  |
| ServerInviteToLobby | RServiceLobby.RequestInviteToLobby | Handlers.Match.cs | OK |  |
| ServerInviteToParty | RServiceParty.InviteToParty | Handlers.Match.cs | OK |  |
| ServerLeaveParty | RServiceParty.LeaveParty | Handlers.Match.cs | OK |  |
| ServerPromoteNewLeader | RServiceParty.PromoteNewLeader | Handlers.Match.cs | OK |  |
| StartMatchmakingParty | RServiceMatchmaking.StartMatchmakingForParty | Handlers.Match.cs | OK |  |
| StartMatchmakingSolo | RServiceMatchmaking.SendMatchmakingRequest | Handlers.Match.cs | OK |  |
| SteamLoginRequest | RDBDataConnectionMgr.RequestSteamLogin | Handlers.Core.cs | OK |  |
| StopMatchmaking | RServiceMatchmaking.StopMatchmaking, RServiceMatchmaking.StopMatchmakingForGroup | Handlers.Match.cs | OK |  |
| UserLoginRequest | RDBDataConnectionMgr.RequestUserLogin | SocialMisc.cs | OK |  |
| UserRegisterRequest | RDBDataConnectionMgr.RequestUserRegistration | SocialMisc.cs | STUB (by design) | Non-Steam e-mail registration page: no mail server, codes always accepted; referral codes always "not found". |


## Server messages never sent

| Message | Live purpose | Why not sent |
|---|---|---|
| AdminWebCommunityEventsUpdatedPush | Robot's admin site told menus to re-request event data | events come from community_events.json, loaded at login |
| ForceReconnectPush | push a menu back into its running game | the login response's GameInProgress flag covers it (RSceneMgr) |
| PushCanceledQuests | quests withdrawn server-side | quests are never withdrawn |
| PushDiscordAccessToken, PushDiscordRpcToken | Discord OAuth | no Discord app |
| PushLimitedTimeOffers | timed featured offers (FEATURED tag) | live offers lost; the Featured tab shows Featured-tagged catalog offers |
| PushUnrealGameRestartData, PushUnrealGameRestarting | dedicated game server restart | games are listen servers on a player PC |
| PushUserRegionStore | real-money currency region | no real-money store |
| StoreTransactionComplete | real-money purchase finished | no real-money store |

## Feats (achievements) details

- List and GUIDs: the 138 achievements of the menu's own text table (Dashboard_en.txt
  `Achievements.Achievement_<guid>_Name/_Desc`, GUIDs 1000-1139), fixed in AchievementSystem.cs, so every name and
  description resolves with no file at run time. Icons are the client's own `ico_ach_*` atlas sprites. Old accounts'
  GUIDs are migrated on load (docs/loc-findings.md).
- Tracked (49): prologue, account level (Sabotage 101), difficulty unlocks, trap tiers, parts slotted, chests opened,
  daily logins, weekly challenge wins/stars, starter hero wins, party-leader wins, stars (total, every map, 3+ on every
  map of a difficulty), Sabotage wins, Sabotage rank (6), Chaos Trial wins/tiers, Endless waves, and from the game
  hook's stats: coin in a match, best combo, damage taken in a match as Hogarth, damage in a match as Bionka, traps
  built, healing as Ivy, Dobbin's coin, minion kills.
- Not trackable (89): hero ability feats, kills by enemy type or cause, unchained time/drops, consumable uses, coin
  spent. The game keeps these counters in UE3 and never sends them to the menu; they would need new hook reports.
- Rewards: as the live descriptions name them (Chaos Keys, Apprentice/War Mage chests, titles), plus GUESS
  250/500/1000/2500 skulls by effort, through the inbox. Steam achievement IDs are left empty (live API names unknown),
  so nothing is written to the player's Steam profile.

## Community events details

- Definition: `community_events.json` next to the server (JSON array of PlayerCommunityEventsForNetwork; enums by name;
  reward entries `{"Type": "Gold|Skulls|Gibs|XP|Item|Chest", "Quantity": n, "Guid": id}`). Reloaded when the file
  changes. run-tests.sh writes a complete example.
- Every finished game of every player on this server adds to the running goals (GameWon, Score, WavesCompleted,
  TotalStarsEarned, RiftPointsRemaining (won games), KillXofYUnit (all minion kills: the game reports no per-unit counts,
  GUESS)); a goal's GameType matches both direct and matchmade variants (GUESS).
- Goal reached -> goal reward to every contributor; individual thresholds -> reward to the player; all goals -> full
  reward; at the end, PercentCompletionForPartialReward of the goals -> partial reward. Rewards are inbox messages of the
  client's community-event message classes, granted after the player's next game or at login. Totals and the top
  contributors are pushed to everyone online after each game. ExperienceBoost multipliers add a
  CommunityEventXPBoostAward step to the post-game XP while they run. State: `community_progress.json`.
