using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using NetworkProtocols;

namespace OmduServer;

// Match area: party, lobby, matchmaking, hero/team select, game launch, results, plus the minimal chat/friends
// the menu needs around them. Design notes: docs/match-design.md.
//
// Typical solo flow (campaign page -> survival map -> Play):
//   RequestDirectLobbyCreate(map, private)  -> DataLobbyDetail(state SelectCharacters) + ResponseLobbyRequest
//        (RNavPanel2 navigates to HeroSelectPage3 when it sees the SelectCharacters lobby)
//   RequestLobbyDeckList                    -> ResponseLobbyDeckList + DataLobbyDetail
//   RequestLobbySelectCharacter / Deck / PlayerSkin -> DataLobbyDetail + ResponseLobbyRequest
//   RequestLobbySelectReady (lock in)       -> DataLobbyDetail (launch button enables when everyone is ready)
//   RequestLobbyStartGame                   -> DataLobbyDetail(Launching), DataStartGame, DataLobbyDetail(InGame)
//        (menu runs SpitfireGame.exe <ip>:<port>?PlayerGUID=<joinkey> ...)
//   game over (hook / log / process exit)   -> DataGameResults + PlayerAwardNotification, DataLobbyDetail(PostGame)
//   post-game page                          -> RequestLobbyLeave -> DataLobbyEvent(LobbyLeft)
public static class MatchState
{
    // One lock for all lobby/party/matchmaking state; handlers run on per-connection threads.
    public static readonly object Sync = new();
}

// Connected players by account id (filled as soon as a logged-in session sends any match/social request).
public static class MatchRegistry
{
    private static readonly ConcurrentDictionary<ulong, ClientSession> _sessions = new();
    private static Timer _sweeper;

    public static IEnumerable<ClientSession> Online => _sessions.Values.Where(s => s.MatchIsConnected);
    public static ClientSession Get(ulong accountId) => _sessions.TryGetValue(accountId, out var s) && s.MatchIsConnected ? s : null;
    public static ClientSession FindByName(string name) =>
        string.IsNullOrEmpty(name) ? null : Online.FirstOrDefault(s => string.Equals(s.Account?.Name, name, StringComparison.OrdinalIgnoreCase));

    // Call on login (Handlers.Core could call this; until then every match handler does it lazily).
    public static void Touch(ClientSession s)
    {
        if (s.Account == null) return;
        bool isNew = !_sessions.TryGetValue(s.Account.AccountId, out var prev) || prev != s;
        if (!isNew) return;
        _sessions[s.Account.AccountId] = s;
        _sweeper ??= new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        MatchResults.StartServices();
        lock (MatchState.Sync)
        {
            // A reconnecting menu takes over its seat in a running game.
            var lobby = LobbyManager.ForAccount(s.Account.AccountId);
            var seat = lobby?.Find(s.Account.AccountId);
            if (seat != null)
            {
                seat.Session = s;
                seat.Net.SessionToken = s.SessionId;
            }
            MatchFriends.BroadcastPresence(s, ePlayerPresence.PlayerPresence_Online);
        }
    }

    private static void Sweep()
    {
        try { SweepOnce(); }
        catch (Exception ex) { Log.Warn("[match] session sweep failed: " + ex); }   // a timer exception would end the process
    }

    private static void SweepOnce()
    {
        foreach (var kv in _sessions.ToList())
        {
            if (kv.Value.MatchIsConnected) continue;
            if (!_sessions.TryRemove(kv.Key, out var gone)) continue;
            lock (MatchState.Sync)
            {
                Log.Info($"[match] {gone.Account?.Name} went offline");
                MatchMatchmaking.OnSessionGone(kv.Key);
                PartyManager.OnSessionGone(kv.Key);
                LobbyManager.OnSessionGone(kv.Key);
                MatchChat.OnSessionGone(kv.Key);
                MatchFriends.BroadcastPresence(gone, ePlayerPresence.PlayerPresence_Offline);
            }
        }
    }
}

public sealed partial class ClientSession
{
    internal bool MatchIsConnected
    {
        get { try { return _client?.Client != null && _client.Connected; } catch { return false; } }
    }

    internal IPAddress MatchRemoteAddress
    {
        get { try { return (_client?.Client?.RemoteEndPoint as IPEndPoint)?.Address; } catch { return null; } }
    }

    // This server's address on the player's connection (the address that player's PC used to reach us).
    internal IPAddress MatchLocalAddress
    {
        get { try { return (_client?.Client?.LocalEndPoint as IPEndPoint)?.Address; } catch { return null; } }
    }

    // Send that never throws into match logic (a dead peer must not break the sender's request).
    internal void SafeSend(BotNetMessage msg, BotNetMessage inReplyTo = null)
    {
        try { Send(msg, inReplyTo); }
        catch (Exception ex) { Log.Warn($"[{SessionId}] send {msg.GetType().Name} failed: {ex.Message}"); }
    }

    private void LobbyReply(BotNetMessage request, ulong lobbyId, eLobbyRequestResult result)
    {
        SafeSend(new ResponseLobbyRequest { LobbyID = lobbyId, Result = result }, request);
    }

    private static void OnMatch<T>(Action<ClientSession, T> handler) where T : BotNetMessage
    {
        On<T>((s, m) =>
        {
            if (s.Account == null)
            {
                Log.Warn($"[{s.SessionId}] {typeof(T).Name} before login, ignored");
                return;
            }
            MatchRegistry.Touch(s);
            lock (MatchState.Sync) handler(s, m);
        });
    }

    // For requests another area may legitimately own (friends, chat filter...): theirs wins.
    private static void OnMatchIfAbsent<T>(Action<ClientSession, T> handler) where T : BotNetMessage
    {
        if (!Handlers.ContainsKey(typeof(T))) OnMatch(handler);
    }

    static partial void RegisterMatch()
    {
        RegisterMatchLobby();
        RegisterMatchParty();
        RegisterMatchMatchmaking();
        RegisterMatchSocial();
    }

    // ------------------------------------------------------------------ lobby

    private static void RegisterMatchLobby()
    {
        // RequestMapList is owned by Handlers.Config (ConfigData.BuildGameMapList); not registered here.

        OnMatch<RequestDirectLobbyCreate>((s, m) => s.CreateDirectLobby(m, m.GameType, m.MapGUID, m.LobbyName, m.IsPrivate, 0, m.BotDifficulty));
        OnMatch<RequestDirectLobbyCreateParty>((s, m) => s.CreateDirectLobby(m, m.GameType, m.MapGUID, m.LobbyName, isPrivate: true, m.PartyID, eBotDifficulty.BotDifficulty_None));

        OnMatch<RequestCreateLobbyKeystone>((s, m) =>
        {
            var l = s.CreateDirectLobby(m, eGameType.PVEDirectKeystone, s.KeystoneMap(m.KeystoneID), m.LobbyName, isPrivate: true, 0, eBotDifficulty.BotDifficulty_None);
            if (l != null) l.KeystoneId = m.KeystoneID;
        });
        OnMatch<RequestCreateLobbyKeystoneParty>((s, m) =>
        {
            var l = s.CreateDirectLobby(m, eGameType.PVEDirectKeystone, s.KeystoneMap(m.KeystoneID), m.LobbyName, isPrivate: true, m.PartyID, eBotDifficulty.BotDifficulty_None);
            if (l != null) l.KeystoneId = m.KeystoneID;
        });

        // Prologue/tutorial: the page calls LobbyService.LaunchGame() itself right after the response, so the
        // lobby must exist first. LobbyState_Setup keeps RNavPanel2 from navigating to hero select.
        OnMatch<RequestCreateSpecialLobby>((s, m) =>
        {
            ulong mapId = m.MapGUID != 0 ? m.MapGUID : MatchMaps.DefaultFor(m.GameType).Id;
            var lobby = LobbyManager.Create(s, m.GameType == eGameType.None ? eGameType.Tutorial : m.GameType, mapId, "Tutorial", false, eLobbyState.LobbyState_Setup);
            var me = LobbyManager.AddHuman(lobby, s, 1);
            me.Net.Ready = true;
            LobbyManager.Broadcast(lobby);
            s.SafeSend(new ResponseCreateSpecialLobby { ResponseCode = eSpecialLobbyEventCodes.Success }, m);
        });

        // Campaign mission (PVECampaign): RProloguePageMgr.OnLobbyJoin launches immediately; RNavPanel2 ignores
        // PVECampaign lobbies, so no hero select. Mission -> map/hero comes from ConfigData.FindCampaignMission.
        OnMatch<RequestStartCampaignMission>((s, m) =>
        {
            var mission = MatchAccountBridge.CampaignMissionLookup?.Invoke(m.CampaignID, m.MissionID);
            ulong mapId = mission?.GameMapID ?? 0;
            if (mapId == 0 || MatchMaps.Find(mapId) == null)
                mapId = MatchMaps.Find(m.MissionID)?.Id ?? MatchMaps.DefaultFor(eGameType.PVECampaign).Id;
            var lobby = LobbyManager.Create(s, eGameType.PVECampaign, mapId, "Campaign", false, eLobbyState.LobbyState_Game_SelectCharacters);
            lobby.Mission = mission;
            lobby.CampaignId = m.CampaignID;
            lobby.MissionId = m.MissionID;
            var me = LobbyManager.AddHuman(lobby, s, 1);
            me.Net.SelectedCharacter = mission?.HeroGUID ?? 0;
            me.Net.IsCharacterSelected = true;
            me.Net.Ready = true;
            s.SafeSend(new ResponseStartCampaignMission { Status = eCampaignOperationStatus.Success }, m);
            LobbyManager.Broadcast(lobby);
        });

        OnMatch<RequestLobbyJoin>((s, m) => s.JoinLobby(m, m.LobbyID, m.Password, 0));
        OnMatch<RequestLobbyJoinForParty>((s, m) => s.JoinLobby(m, m.LobbyID, m.Password, m.PartyID));

        OnMatch<RequestLobbyLeave>((s, m) =>
        {
            var lobby = LobbyManager.Get(m.LobbyID) ?? LobbyManager.ForAccount(s.Account.AccountId);
            if (lobby == null)
            {
                // Client still thinks it is in a lobby we do not know: free it.
                s.SafeSend(new DataLobbyEvent { LobbyID = m.LobbyID, EventCode = eLobbyEventCodes.LobbyLeft });
                s.LobbyReply(m, m.LobbyID, eLobbyRequestResult.LobbyRequest_Succeeded_LobbyClosed);
                return;
            }
            LobbyManager.RemoveMember(lobby, s.Account.AccountId, eLobbyEventCodes.LobbyLeft, notifyLeaver: true);
            s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Succeeded);
        });

        OnMatch<RequestLobbyDeckList>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby == null)
            {
                s.SafeSend(new ResponseLobbyDeckList { Result = eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE }, m);
                return;
            }
            var decks = MatchAccountBridge.GetDecks(s);
            if (lobby.Type is eGameType.Challenge or eGameType.MatchmadeChallenge && MatchAccountBridge.ActiveChallenge?.Invoke() is { } ch && ch.Deck != null)
            {
                // Weekly challenge: one fixed deck (the page shows "View Loadout" and disables the dropdown).
                decks = new List<DeckEntry> { new DeckEntry { DeckGUID = ch.Deck.DeckGUID != 0 ? ch.Deck.DeckGUID : 1, Name = "Challenge Deck", Locked = true, IsDesignerDeck = false } };
            }
            s.SafeSend(new ResponseLobbyDeckList { Result = eLobbyRequestResult.LobbyRequest_Succeeded, Decks = decks }, m);
            // Hero select waits for one lobby update after it loaded (MyDeckContentsReady).
            s.SafeSend(LobbyManager.ToDetail(lobby));
        });

        OnMatch<RequestLobbyDetail>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby != null) s.SafeSend(LobbyManager.ToDetail(lobby), m);
            else s.LobbyReply(m, m.LobbyID, eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE);
        });

        OnMatch<RequestLobbySelectCharacter>((s, m) => s.UpdateSeat(m, m.LobbyID, seat =>
        {
            seat.Net.SelectedCharacter = m.SelectedCharacter;
            seat.Net.IsCharacterSelected = m.IsCharacterSelected;
            seat.Net.SelectedPlayerSkin = 0;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbySelectPlayerSkin>((s, m) => s.UpdateSeat(m, m.LobbyID, seat =>
        {
            seat.Net.SelectedPlayerSkin = m.SelectedSkin;
            seat.HeroicDyeId = m.HeroicDyeUnlockID;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbySelectDeck>((s, m) => s.UpdateSeat(m, m.LobbyID, seat =>
        {
            var deck = MatchAccountBridge.GetDecks(s).FirstOrDefault(d => d.DeckGUID == m.SelectedDeck);
            seat.Net.SelectedDeckGUID = m.SelectedDeck;
            if (deck != null) seat.Net.SelectedDeck = deck;
            else seat.Net.SelectedDeck = new DeckEntry { DeckGUID = m.SelectedDeck, Name = seat.Net.SelectedDeck?.Name ?? "Deck" };
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        // Hero select deck editor: temporary deck for this lobby only.
        OnMatch<RequestLobbyUpdateDeck>((s, m) => s.UpdateSeat(m, m.LobbyID, seat =>
        {
            seat.Net.SelectedDeckGUID = m.DeckGUID;
            seat.Net.SelectedDeck = new DeckEntry
            {
                DeckGUID = m.DeckGUID,
                Name = string.IsNullOrEmpty(m.Name) ? seat.Net.SelectedDeck?.Name ?? "Deck" : m.Name,
                Items = (m.Items ?? new List<RequestPlayerPostDeckUpdateDetail>())
                    .Select(i =>
                    {
                        // Tier/parts of the owned item, as in the deck list (the request carries neither); a hard-coded
                        // Tier 1 made the match loadout drop every trap upgrade after an edit in hero select.
                        var inv = s.Account?.Find(i.InventoryProtoGUID);
                        return new DeckItem { InventoryProtoGUID = i.InventoryProtoGUID, DeckSlot = (int)i.Slot, Tier = (inv?.Strength ?? 0) + 1,
                                              Slots = inv != null ? new List<ulong>(inv.Slots) : new List<ulong>() };
                    }).ToList(),
            };
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }, reply: false));

        OnMatch<RequestLobbySelectReady>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            s.UpdateSeat(m, m.LobbyID, seat =>
            {
                if (m.Ready && !seat.Net.IsCharacterSelected) return eLobbyRequestResult.LobbyRequest_Failed_NoCharacterSelected;
                seat.Net.Ready = m.Ready;
                return eLobbyRequestResult.LobbyRequest_Succeeded;
            });
            // Matchmade lobbies have no host to press Launch: go as soon as every player locked in.
            if (lobby != null && lobby.IsMatchmade && lobby.State == eLobbyState.LobbyState_Game_SelectCharacters && lobby.Humans.All(h => h.Net.Ready))
                MatchHost.Launch(lobby);
        });

        OnMatch<RequestLobbySelectTeam>((s, m) => s.UpdateSeat(m, m.LobbyID, seat =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby.State != eLobbyState.LobbyState_Game_SelectTeam) return eLobbyRequestResult.LobbyRequest_Failed_InvalidState;
            if (m.Team < 1 || m.Team > lobby.TeamCount) return eLobbyRequestResult.LobbyRequest_Failed_InvalidTeam;
            if (seat.Net.Team != m.Team && lobby.Members.Count(x => x.Net.Team == m.Team) >= lobby.TeamCapacity) return eLobbyRequestResult.LobbyRequest_Failed_TeamFull;
            seat.Net.Team = m.Team;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        // Team select "Launch" (and hero select's roster refresh) -> hero selection.
        OnMatch<RequestLobbyLockTeams>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby == null) { s.LobbyReply(m, m.LobbyID, eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE); return; }
            if (lobby.State == eLobbyState.LobbyState_Game_SelectTeam)
            {
                if (lobby.OwnerAccountId != s.Account.AccountId) { s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_NotOwner); return; }
                if (lobby.Members.Any(x => x.Net.Team == 0)) { s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_NotAllPlayersOnTeam); return; }
                LobbyManager.SetState(lobby, eLobbyState.LobbyState_Game_SelectCharacters);
            }
            s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Succeeded);
        });

        OnMatch<RequestLobbyStartGame>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby == null) { s.LobbyReply(m, m.LobbyID, eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE); return; }
            if (lobby.OwnerAccountId != s.Account.AccountId) { s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_NotOwner); return; }
            if (lobby.State >= eLobbyState.LobbyState_Game_Launching && lobby.State <= eLobbyState.LobbyState_Game_InGame)
            {
                s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_InvalidState);
                return;
            }
            bool special = lobby.Type is eGameType.PVECampaign or eGameType.Tutorial;
            if (!special && lobby.Humans.Any(h => !h.Net.Ready))
            {
                s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_NotEveryoneReady);
                return;
            }
            s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Succeeded);
            MatchHost.Launch(lobby);
        });

        OnMatch<RequestLobbyMap>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            if (MatchMaps.Find(m.MapID) == null) return eLobbyRequestResult.LobbyRequest_Failed_MapDNE;
            lobby.MapId = m.MapID;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbySetVisibility>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            lobby.IsPublic = m.IsVisible;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbySetDetails>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            lobby.Description = m.Description ?? string.Empty;
            lobby.Password = m.Password ?? string.Empty;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbySwitchOwner>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            if (lobby.Find(m.NewOwnerAccountSUID) is not { IsBot: false }) return eLobbyRequestResult.LobbyRequest_Failed_PlayerDNE;
            lobby.OwnerAccountId = m.NewOwnerAccountSUID;
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbyKickPlayer>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            if (lobby == null || lobby.OwnerAccountId != s.Account.AccountId || m.KickedSUID == s.Account.AccountId)
            {
                s.LobbyReply(m, m.LobbyID, eLobbyRequestResult.LobbyRequest_Failed_NotOwner);
                return;
            }
            LobbyManager.RemoveMember(lobby, m.KickedSUID, eLobbyEventCodes.PlayerKicked, notifyLeaver: true);
            s.LobbyReply(m, lobby.Id, eLobbyRequestResult.LobbyRequest_Succeeded);
        });

        OnMatch<RequestBotList>((s, m) => s.SafeSend(new ResponseBotList
        {
            BotDetails = MatchHeroes.All.Select(h => new BotDetail { BotGUID = h.Guid, BotName = h.Name }).ToList(),
        }, m));

        OnMatch<RequestLobbyBotJoin>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            uint team = m.Team != 0 ? m.Team : LobbyManager.PickTeam(lobby);
            if (team == 0 || team > lobby.TeamCount || lobby.Members.Count(x => x.Net.Team == team) >= lobby.TeamCapacity)
                return eLobbyRequestResult.LobbyRequest_Failed_TeamFull;
            LobbyManager.AddBot(lobby, m.BotID, team);
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestLobbyBotLeave>((s, m) => s.OwnerEdit(m, m.LobbyID, lobby =>
        {
            var bot = lobby.Members.FirstOrDefault(x => x.IsBot && x.Net.MemberID == m.MemberID);
            if (bot == null) return eLobbyRequestResult.LobbyRequest_Failed_InvalidBot;
            lobby.Members.Remove(bot);
            return eLobbyRequestResult.LobbyRequest_Succeeded;
        }));

        OnMatch<RequestSendLobbyChat>((s, m) =>
        {
            var lobby = s.MyLobby(m.LobbyID);
            var me = lobby?.Find(s.Account.AccountId);
            if (me == null) return;
            var line = new DataLobbyChat
            {
                LobbyID = lobby.Id,
                PlayerName = me.Net.Name,
                GuildTag = me.Net.GuildTag ?? string.Empty,
                GuildName = me.Net.GuildName ?? string.Empty,
                Level = me.Net.Level,
                ChatLine = m.ChatLine ?? string.Empty,
                TeamOnly = m.TeamOnly,
            };
            foreach (var h in lobby.Humans.Where(h => !m.TeamOnly || h.Net.Team == me.Net.Team).ToList())
                h.Session.SafeSend(line);
        });

        // Custom games tab.
        OnMatch<RequestLobbyList>((s, m) =>
        {
            var entries = LobbyManager.All.Where(LobbyManager.IsListed)
                .Where(l => m.GameType == eGameType.All || m.GameType == eGameType.None || l.Type == m.GameType)
                .OrderByDescending(l => l.Created)
                .Take(m.RequestCount > 0 ? m.RequestCount : 50)
                .Select(LobbyManager.ToListEntry).ToList();
            s.SafeSend(new DataLobbyList { Lobbies = entries }, m);
        });
        OnMatch<RequestSubscribeToLobbyList>((s, m) =>
        {
            LobbyManager.Subscribe(s.Account.AccountId, true);
            s.SafeSend(new ResponseSubscribeToLobbyList { Status = eLobbyRequestResult.LobbyRequest_Succeeded }, m);
        });
        OnMatch<RequestUnsubscribeFromLobbyList>((s, m) =>
        {
            LobbyManager.Subscribe(s.Account.AccountId, false);
            s.SafeSend(new ResponseUnsubscribeFromLobbyList { Status = eLobbyRequestResult.LobbyRequest_Succeeded }, m);
        });

        // Lobby invites (friends list -> "invite to game").
        OnMatch<ServerInviteToLobby>((s, m) =>
        {
            var lobby = LobbyManager.ForAccount(s.Account.AccountId);
            var target = m.AccountSUID != 0 ? MatchRegistry.Get(m.AccountSUID) : MatchRegistry.FindByName(m.PlayerName);
            eLobbyRequestResult status =
                lobby == null ? eLobbyRequestResult.LobbyRequest_Failed_NotInLobby
                : target == null ? eLobbyRequestResult.LobbyRequest_Failed_PlayerOffline
                : LobbyManager.ForAccount(target.Account.AccountId) != null ? eLobbyRequestResult.LobbyRequest_Failed_AlreadyInLobby
                : LobbyManager.PickTeam(lobby) == 0 ? eLobbyRequestResult.LobbyRequest_Failed_LobbyFull
                : eLobbyRequestResult.LobbyRequest_Succeeded;
            s.SafeSend(new ServerAckInviteToLobby { LobbyID = lobby?.Id ?? 0, AccountSUID = target?.Account.AccountId ?? m.AccountSUID, Status = status }, m);
            if (status == eLobbyRequestResult.LobbyRequest_Succeeded)
                target.SafeSend(new RecipientRequestInviteToLobby { LobbyID = lobby.Id, LobbyGameType = lobby.Type, LeaderName = s.Account.Name ?? "Player", GuildTag = string.Empty });
        });
        OnMatch<ResponseServerInviteToLobby>((s, m) =>
        {
            var lobby = LobbyManager.Get(m.LobbyID);
            var owner = lobby?.Owner?.Session;
            if (!m.DidJoin || lobby == null)
            {
                s.SafeSend(new ResponseServerAckInviteToLobby { LobbyID = m.LobbyID, DidJoin = false, Status = lobby == null ? eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE : eLobbyRequestResult.LobbyRequest_Succeeded }, m);
                owner?.SafeSend(new RecipientResponseInviteToLobby { LobbyID = m.LobbyID, AccountSUID = s.Account.AccountId, Username = s.Account.Name ?? "Player", DidJoin = eLobbyInviteStatus.LobbyInviteStatus_Failed_Rejected });
                return;
            }
            var result = s.TryJoin(lobby, 0);
            s.SafeSend(new ResponseServerAckInviteToLobby { LobbyID = lobby.Id, DidJoin = result == eLobbyRequestResult.LobbyRequest_Succeeded, Status = result }, m);
            owner?.SafeSend(new RecipientResponseInviteToLobby
            {
                LobbyID = lobby.Id, AccountSUID = s.Account.AccountId, Username = s.Account.Name ?? "Player",
                DidJoin = result == eLobbyRequestResult.LobbyRequest_Succeeded ? eLobbyInviteStatus.LobbyInviteStatus_Succeeded : eLobbyInviteStatus.LobbyInviteStatus_Failed,
            });
        });

        // Sent by hero select when the game was killed/kicked; there is no leaver penalty here.
        OnMatch<RequestApplyLeaverPenalty>((s, m) => { });
        // Rejoin after a menu restart: re-send the lobby so the menu can offer "rejoin game".
        OnMatch<ReadyToReconnectRequest>((s, m) =>
        {
            var lobby = LobbyManager.ForAccount(s.Account.AccountId);
            if (lobby != null) s.SafeSend(LobbyManager.ToDetail(lobby));
        });
    }

    // ---- lobby helpers (instance, run under MatchState.Sync) ----

    private Lobby MyLobby(ulong lobbyId)
    {
        var lobby = LobbyManager.Get(lobbyId);
        if (lobby != null && lobby.Find(Account.AccountId) is { IsBot: false }) return lobby;
        return LobbyManager.ForAccount(Account.AccountId);
    }

    // A Chaos Trial is played on its key's map (KeystoneDetailPacket.MapGUID; the menu sends only the key id). Without it
    // the lobby fell back to the first Survival map (The Baths) for every key.
    // Keys granted before Chaos Trials were limited to Survival maps may name an Endless map: they get a new one here.
    private ulong KeystoneMap(ulong keystoneId)
    {
        var k = Account?.Keystones?.FirstOrDefault(x => x.Id == keystoneId && x.Active);
        if (k == null) return 0;
        if (MatchMaps.Find(k.MapGuid) is not { Type: eMapGameType.MapGameType_Survival } && MatchModes.KeystoneTemplate(k) is { } tpl)
        {
            ulong map = AccountKeystones.PickMap(tpl, k);
            if (map != 0)
            {
                Log.Info($"[lobby] keystone {k.Id}: map {k.MapGuid} is not a Survival battleground, now {map}");
                k.MapGuid = map;
                SaveAccount();
                PushKeystones();
            }
        }
        return k.MapGuid;
    }

    private Lobby CreateDirectLobby(BotNetMessage request, eGameType type, ulong mapGuid, string name, bool isPrivate, ulong partyId, eBotDifficulty difficulty)
    {
        var party = partyId != 0 ? PartyManager.Get(partyId) : null;
        if (party != null && party.LeaderAccountId != Account.AccountId)
        {
            LobbyReply(request, 0, eLobbyRequestResult.LobbyRequest_Failed_NotOwner);
            return null;
        }
        if (type == eGameType.None) type = eGameType.PVEDirectSurvival;

        ulong mapId = mapGuid;
        if (type == eGameType.Challenge && mapId == 0 && MatchAccountBridge.ActiveChallenge?.Invoke() is { } ch) mapId = ch.GameMapID;
        if (mapId == 0 || MatchMaps.Find(mapId) == null)
        {
            if (mapId != 0) Log.Warn($"[lobby] unknown map {mapId}, using a default {type} map");
            mapId = MatchMaps.DefaultFor(type).Id;
        }

        // Private/party/challenge games go straight to hero select; public ones are custom games that sit in
        // team select (listed in the custom games tab) until the owner presses Launch (RequestLobbyLockTeams).
        bool customGame = !isPrivate && party == null && type is not (eGameType.Challenge or eGameType.PVECampaign or eGameType.Tutorial);
        var state = customGame ? eLobbyState.LobbyState_Game_SelectTeam : eLobbyState.LobbyState_Game_SelectCharacters;

        var lobby = LobbyManager.Create(this, type, mapId, name, isPublic: !isPrivate, state);
        lobby.BotDifficulty = difficulty;
        lobby.PartyId = party?.Id ?? 0;
        LobbyManager.AddHuman(lobby, this, 1, lobby.PartyId);
        if (party != null)
            foreach (ulong a in party.Members.Where(a => a != Account.AccountId))
                if (MatchRegistry.Get(a) is { } ms) LobbyManager.AddHuman(lobby, ms, 1, party.Id);
        if (state == eLobbyState.LobbyState_Game_SelectCharacters) LobbyManager.FillBots(lobby);

        // Join first (DataLobbyDetail makes RServiceLobby enter the lobby), then complete the request.
        LobbyManager.Broadcast(lobby);
        LobbyReply(request, lobby.Id, eLobbyRequestResult.LobbyRequest_Succeeded);
        return lobby;
    }

    private eLobbyRequestResult TryJoin(Lobby lobby, ulong partyId)
    {
        if (lobby.State != eLobbyState.LobbyState_Game_SelectTeam && lobby.State != eLobbyState.LobbyState_Game_SelectCharacters)
            return eLobbyRequestResult.LobbyRequest_Failed_InvalidState;
        var joiners = new List<ClientSession> { this };
        if (partyId != 0 && PartyManager.Get(partyId) is { } party)
            joiners = party.Members.Select(MatchRegistry.Get).Where(x => x != null).ToList();
        int free = lobby.TeamCapacity * lobby.TeamCount - lobby.Members.Count(x => !x.IsBot);
        if (joiners.Count > free) return eLobbyRequestResult.LobbyRequest_Failed_LobbyFull;
        foreach (var j in joiners)
        {
            uint team = LobbyManager.PickTeam(lobby);
            if (team == 0)
            {
                // Make room by dropping a bot.
                var bot = lobby.Members.LastOrDefault(x => x.IsBot);
                if (bot == null) return eLobbyRequestResult.LobbyRequest_Failed_LobbyFull;
                lobby.Members.Remove(bot);
                team = bot.Net.Team;
            }
            LobbyManager.AddHuman(lobby, j, team, partyId);
        }
        LobbyManager.Broadcast(lobby);
        return eLobbyRequestResult.LobbyRequest_Succeeded;
    }

    private void JoinLobby(BotNetMessage request, ulong lobbyId, string password, ulong partyId)
    {
        var lobby = LobbyManager.Get(lobbyId);
        eLobbyRequestResult result =
            lobby == null ? eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE
            : !string.IsNullOrEmpty(lobby.Password) && lobby.Password != password ? eLobbyRequestResult.LobbyRequest_Failed_IncorrectPassword
            : TryJoin(lobby, partyId);
        LobbyReply(request, lobbyId, result);
    }

    // Changes this player's seat, broadcasts the lobby, then completes the request (callbacks such as
    // RHeroSelectPageMgr3.OnSetCharacterResponse run after the lobby update that way).
    private void UpdateSeat(BotNetMessage request, ulong lobbyId, Func<LobbyMember, eLobbyRequestResult> change, bool reply = true)
    {
        var lobby = MyLobby(lobbyId);
        var seat = lobby?.Find(Account.AccountId);
        if (seat == null)
        {
            if (reply) LobbyReply(request, lobbyId, eLobbyRequestResult.LobbyRequest_Failed_NotInLobby);
            return;
        }
        var result = change(seat);
        if (result == eLobbyRequestResult.LobbyRequest_Succeeded) LobbyManager.Broadcast(lobby);
        if (reply) LobbyReply(request, lobby.Id, result);
    }

    private void OwnerEdit(BotNetMessage request, ulong lobbyId, Func<Lobby, eLobbyRequestResult> change)
    {
        var lobby = MyLobby(lobbyId);
        if (lobby == null) { LobbyReply(request, lobbyId, eLobbyRequestResult.LobbyRequest_Failed_LobbyDNE); return; }
        if (lobby.OwnerAccountId != Account.AccountId) { LobbyReply(request, lobby.Id, eLobbyRequestResult.LobbyRequest_Failed_NotOwner); return; }
        var result = change(lobby);
        if (result == eLobbyRequestResult.LobbyRequest_Succeeded) LobbyManager.Broadcast(lobby);
        LobbyReply(request, lobby.Id, result);
    }

    // ------------------------------------------------------------------ party

    private static void RegisterMatchParty()
    {
        OnMatch<ServerInviteToParty>((s, m) => PartyManager.Invite(s, m));
        OnMatch<ResponseServerInviteToParty>((s, m) => PartyManager.RespondToInvite(s, m));
        OnMatch<ServerLeaveParty>((s, m) => PartyManager.Leave(s, m.PartyID, m));
        OnMatch<ServerPromoteNewLeader>((s, m) => PartyManager.Promote(s, m));
        OnMatch<RequestKickPlayerFromParty>((s, m) => PartyManager.Kick(s, m));
        OnMatch<RequestPartyStatus>((s, m) => s.SafeSend(PartyManager.Status(m.PartyID, s.Account.AccountId), m));
        OnMatch<RequestPartyChatID>((s, m) =>
        {
            var party = PartyManager.Get(m.PartyID) ?? PartyManager.ForAccount(s.Account.AccountId);
            s.SafeSend(new ResponsePartyChatID
            {
                PartyID = party?.Id ?? m.PartyID,
                ChatID = party?.ChatId ?? 0,
                Status = party != null ? ePartyOperationStatus.Success : ePartyOperationStatus.PartyNotFound,
            }, m);
        });
        OnMatch<RequestPartyLeaderViewSync>((s, m) => PartyManager.LeaderViewSync(s, m));
    }

    // ------------------------------------------------------------------ matchmaking

    private static void RegisterMatchMatchmaking()
    {
        OnMatch<StartMatchmakingSolo>((s, m) => MatchMatchmaking.Start(s, m.MatchmakingType, 0, m));
        OnMatch<StartMatchmakingParty>((s, m) => MatchMatchmaking.Start(s, m.MatchmakingType, m.PartyID, m));
        OnMatch<StopMatchmaking>((s, m) => MatchMatchmaking.Stop(s, m));
        OnMatch<RequestMatchmakingGameFoundSetReady>((s, m) => MatchMatchmaking.SetReady(s, m.MatchmakingGameID));
        OnMatch<RequestMatchmakingGameFoundSetDeclined>((s, m) => MatchMatchmaking.Decline(s, m.MatchmakingGameID));
    }

    // ------------------------------------------------------------------ chat / friends (minimal)

    private static void RegisterMatchSocial()
    {
        OnMatchIfAbsent<RequestSendChat>((s, m) => MatchChat.Say(s, m));
        OnMatchIfAbsent<RequestCreateChatRoom>((s, m) => MatchChat.Create(s, m));
        OnMatchIfAbsent<RequestCreateWhisperChatRoom>((s, m) => MatchChat.Whisper(s, m));
        OnMatchIfAbsent<RequestLeaveChatRoom>((s, m) => MatchChat.Leave(m.ChatID, s.Account.AccountId));

        OnMatchIfAbsent<RequestGetFriends>((s, m) => s.SafeSend(MatchFriends.GetFriends(s), m));
        OnMatchIfAbsent<RequestGetFriendRequests>((s, m) => s.SafeSend(new ResponseGetFriendRequests { Status = eGetFriendRequestsStatus.GetFriendRequests_Success }, m));
        OnMatchIfAbsent<RequestCreateFriendRequestByName>((s, m) =>
        {
            var other = MatchRegistry.FindByName(m.PlayerName);
            // Everyone online already is a "friend" (see MatchFriends).
            s.SafeSend(new ResponseCreateFriendRequestByName
            {
                PlayerName = m.PlayerName ?? string.Empty,
                Status = other != null ? eCreateFriendRequestStatus.CreateFriendRequestStatus_AlreadyFriends : eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown,
            }, m);
        });
        OnMatchIfAbsent<RequestCreateFriendRequestByAccountSUID>((s, m) => s.SafeSend(new ResponseCreateFriendRequestByAccountSUID
        {
            AccountSUID = m.AccountSUID,
            Status = MatchRegistry.Get(m.AccountSUID) != null ? eCreateFriendRequestStatus.CreateFriendRequestStatus_AlreadyFriends : eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown,
        }, m));
        OnMatchIfAbsent<RequestDeleteFriend>((s, m) => s.SafeSend(new ResponseDeleteFriend { AccountSUID = m.AccountSUID, Status = eDeleteFriendStatus.DeleteFriendStatus_Success }, m));
        OnMatchIfAbsent<PlayerPresenceChanged>((s, m) => { });
    }
}
