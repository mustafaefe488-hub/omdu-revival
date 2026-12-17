using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NetworkProtocols;

namespace OmduServer;

// "Matchmaking" with nobody else to match against: the player (or party) is matched with itself after a short
// fake search, and Sabotage seats are filled with bots. Message order follows RServiceMatchmaking:
//   StartMatchmakingSolo/Party -> MatchmakingStarted, MatchmakingUserUpdate(Searching)
//   ... -> PushMatchmakingGameFound (UIGameReadyPanel asks to accept)
//   RequestMatchmakingGameFoundSetReady -> PushMatchmakingGameFoundPlayerReady (each)
//   all ready -> PushMatchmakingGameFoundComplete, MatchmakingUserUpdate(Success), DataLobbyDetail (SelectCharacters)
public static class MatchMatchmaking
{
    private sealed class Ticket
    {
        public ulong Id;
        public eMatchmakingType Type;
        public ulong PartyId;
        public List<ulong> Players = new();
        public HashSet<ulong> Ready = new();
        public bool Found;
        public bool Cancelled;
    }

    private static readonly Dictionary<ulong, Ticket> _byAccount = new();
    private static ulong _nextId = 30001;

    public static eGameType GameTypeFor(eMatchmakingType t) => t switch
    {
        eMatchmakingType.Challenge => eGameType.MatchmadeChallenge,
        eMatchmakingType.Sabotage => eGameType.MatchmadeSabotage,
        _ => eGameType.PVEMatchmadeSurvival,
    };

    private static MatchmakingUserUpdate Update(Ticket t, eMatchmakingState state) => new()
    {
        State = state,
        GameType = GameTypeFor(t.Type),
        MatchmakingType = t.Type,
        PlayerCount = (uint)t.Players.Count,
        WaitTime = eApproximateWaitTime.ApproxOneMinute,
        Population = eApproximatePopulation.Low,
    };

    public static void Start(ClientSession s, eMatchmakingType type, ulong partyId, BotNetMessage request)
    {
        var players = new List<ulong> { s.Account.AccountId };
        if (partyId != 0 && PartyManager.Get(partyId) is { } party)
        {
            if (party.LeaderAccountId != s.Account.AccountId) return;
            players = party.Members.ToList();
        }
        foreach (ulong a in players)
        {
            if (_byAccount.ContainsKey(a) || LobbyManager.ForAccount(a) is { State: < eLobbyState.LobbyState_Game_PostGame })
            {
                s.SafeSend(new MatchmakingUserUpdate { State = eMatchmakingState.MatchmakingState_Failed_PlayerAlreadyMatchmaking, MatchmakingType = type, GameType = GameTypeFor(type) }, request);
                return;
            }
        }

        var t = new Ticket { Id = _nextId++, Type = type, PartyId = partyId, Players = players };
        foreach (ulong a in players)
        {
            _byAccount[a] = t;
            var ps = MatchRegistry.Get(a);
            ps?.SafeSend(new MatchmakingStarted());
            ps?.SafeSend(Update(t, eMatchmakingState.MatchmakingState_Searching), a == s.Account.AccountId ? request : null);
        }
        Log.Info($"[mm] ticket {t.Id} {type} for {players.Count} player(s)");

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, MatchConfig.Current.MatchmakingFakeSearchSeconds)));
            lock (MatchState.Sync)
            {
                if (t.Cancelled) return;
                t.Found = true;
                var found = new PushMatchmakingGameFound
                {
                    MatchmakingGameID = t.Id,
                    Players = t.Players.Select(a => new MatchmakingGamePlayer
                    {
                        AccountSUID = a,
                        Username = MatchRegistry.Get(a)?.Account?.Name ?? "Player",
                        Team = 1,
                        IsReady = false,
                    }).ToList(),
                };
                foreach (ulong a in t.Players) MatchRegistry.Get(a)?.SafeSend(found);
            }
        });
    }

    public static void Stop(ClientSession s, BotNetMessage request)
    {
        if (_byAccount.TryGetValue(s.Account.AccountId, out var t))
        {
            Cancel(t, eMatchmakingState.MatchmakingState_Failed_PlayerCanceled, except: s.Account.AccountId);
        }
        // The client's StopMatchmaking callback (OnMatchmakingStopped) fires on any reply with this RequestID.
        s.SafeSend(new MatchmakingUserUpdate { State = eMatchmakingState.MatchmakingState_Failed_PlayerCanceled, MatchmakingType = t?.Type ?? eMatchmakingType.None }, request);
    }

    private static void Cancel(Ticket t, eMatchmakingState why, ulong except = 0)
    {
        t.Cancelled = true;
        foreach (ulong a in t.Players)
        {
            _byAccount.Remove(a);
            if (a != except) MatchRegistry.Get(a)?.SafeSend(Update(t, why));
        }
    }

    public static void SetReady(ClientSession s, ulong gameId)
    {
        if (!_byAccount.TryGetValue(s.Account.AccountId, out var t) || t.Id != gameId || !t.Found) return;
        t.Ready.Add(s.Account.AccountId);
        foreach (ulong a in t.Players)
            MatchRegistry.Get(a)?.SafeSend(new PushMatchmakingGameFoundPlayerReady { MatchmakingGameID = t.Id, AccountSUID = s.Account.AccountId });
        if (t.Ready.Count < t.Players.Count) return;

        foreach (ulong a in t.Players) _byAccount.Remove(a);
        var sessions = t.Players.Select(MatchRegistry.Get).Where(x => x != null).ToList();
        if (sessions.Count == 0) return;

        foreach (var ps in sessions)
        {
            ps.SafeSend(new PushMatchmakingGameFoundComplete { MatchmakingGameID = t.Id });
            ps.SafeSend(Update(t, eMatchmakingState.MatchmakingState_Success));
        }

        eGameType type = GameTypeFor(t.Type);
        ulong mapId = type == eGameType.MatchmadeChallenge && MatchAccountBridge.ActiveChallenge?.Invoke() is { GameMapID: not 0 } ch
            ? ch.GameMapID
            : MatchMaps.DefaultFor(type).Id;
        var lobby = LobbyManager.Create(sessions[0], type, mapId, "Matchmade", isPublic: false, eLobbyState.LobbyState_Game_SelectCharacters);
        lobby.PartyId = t.PartyId;
        foreach (var ps in sessions) LobbyManager.AddHuman(lobby, ps, 1, t.PartyId);
        LobbyManager.FillBots(lobby);
        LobbyManager.Broadcast(lobby);
    }

    public static void Decline(ClientSession s, ulong gameId)
    {
        if (!_byAccount.TryGetValue(s.Account.AccountId, out var t) || t.Id != gameId) return;
        foreach (ulong a in t.Players)
            MatchRegistry.Get(a)?.SafeSend(new PushMatchmakingGameFoundPlayerDeclined { MatchmakingGameID = t.Id, AccountSUID = s.Account.AccountId });
        Cancel(t, eMatchmakingState.MatchmakingState_Failed_PlayerLeft);
    }

    public static void OnSessionGone(ulong accountId)
    {
        if (_byAccount.TryGetValue(accountId, out var t))
            Cancel(t, eMatchmakingState.MatchmakingState_Failed_PlayerLeft, except: accountId);
    }
}
