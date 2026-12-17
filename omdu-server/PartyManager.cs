using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

public sealed class Party
{
    public ulong Id;
    public ulong LeaderAccountId;
    public readonly List<ulong> Members = new();      // account ids, leader included
    public readonly HashSet<ulong> Invitees = new();
    public ulong ChatId;
}

// Parties (max 3 players: the client keeps two PartyMembers slots besides you). Caller holds MatchState.Sync.
//
// Wire flow, from RServiceParty:
//   leader  -> ServerInviteToParty            server -> leader  ServerAckInviteToParty (party id)
//                                              server -> invitee RecipientRequestInviteToParty
//   invitee -> ResponseServerInviteToParty     server -> invitee ResponseServerAckInviteToParty
//                                              server -> leader  RecipientResponseInviteToParty
//                                              server -> all     PlayerJoinedParty
//   member  -> ServerLeaveParty                server -> member  ServerAckLeaveParty, all PlayerLeftParty (+PartyClosed when < 2)
public static class PartyManager
{
    public const int MaxSize = 3;
    private static readonly Dictionary<ulong, Party> _parties = new();
    private static ulong _nextPartyId = 91001;

    public static Party Get(ulong id) => _parties.TryGetValue(id, out var p) ? p : null;
    public static Party ForAccount(ulong accountId) => _parties.Values.FirstOrDefault(p => p.Members.Contains(accountId));

    public static NetworkPartyMember ToNet(ulong accountId, Party party)
    {
        var s = MatchRegistry.Get(accountId);
        return new NetworkPartyMember
        {
            AccountSUID = accountId,
            AccountLevel = s != null ? MatchAccountBridge.GetLevel(s) : 1,
            PlayerName = s?.Account?.Name ?? "Player",
            GuildTag = SocialStore.GuildTagOf(accountId),
            GuildName = SocialStore.GuildNameOf(accountId),
            IsLeader = party != null && party.LeaderAccountId == accountId,
            // Nameplate (party panel avatar/backplate), as RNavPanel2 / UICampaignPartyDisplay show it.
            Avatar = s?.Account?.Nameplate.Avatar ?? 0,
            Background = s?.Account?.Nameplate.Background ?? 0,
            Badge = s?.Account?.Nameplate.Badge ?? 0,
            Title = s?.Account?.Nameplate.Title ?? 0,
        };
    }

    // PushPartyMemberUpdate to every member (RServiceParty.Handler_PushPartyMemberUpdate refreshes the cached member:
    // level after a game, nameplate after a change).
    public static void BroadcastMemberUpdate(ulong accountId)
    {
        try
        {
            lock (MatchState.Sync)
            {
                var p = ForAccount(accountId);
                if (p == null || p.Members.Count < 2) return;
                SendAll(p, () => new PushPartyMemberUpdate { PartyID = p.Id, PartyMember = ToNet(accountId, p) });
            }
        }
        catch (Exception ex) { Log.Warn($"[party] member update for {accountId} failed: {ex.Message}"); }
    }

    private static void SendAll(Party p, Func<BotNetMessage> make, ulong except = 0)
    {
        foreach (ulong a in p.Members.ToList())
            if (a != except) MatchRegistry.Get(a)?.SafeSend(make());
    }

    public static void Invite(ClientSession leader, ServerInviteToParty m)
    {
        ulong me = leader.Account.AccountId;
        ClientSession target = m.AccountSUID != 0 ? MatchRegistry.Get(m.AccountSUID) : MatchRegistry.FindByName(m.PlayerName);
        var party = ForAccount(me);

        ePartyOperationStatus status = ePartyOperationStatus.Success;
        if (target == null) status = ePartyOperationStatus.RecipientOffline;
        else if (target == leader) status = ePartyOperationStatus.RecipientIneligible;
        else if (ForAccount(target.Account.AccountId) != null) status = ePartyOperationStatus.RecipientAlreadyInParty;
        else if (party != null && party.LeaderAccountId != me) status = ePartyOperationStatus.LeaderIneligible;
        else if (party != null && party.Members.Count + party.Invitees.Count >= MaxSize) status = ePartyOperationStatus.PartyIsFull;
        else if (party != null && party.Invitees.Contains(target.Account.AccountId)) status = ePartyOperationStatus.RecipientAlreadyInvited;

        if (status != ePartyOperationStatus.Success)
        {
            leader.SafeSend(new ServerAckInviteToParty { PartyID = party?.Id ?? 0, AccountSUID = m.AccountSUID, Status = status }, m);
            return;
        }

        if (party == null)
        {
            party = new Party { Id = _nextPartyId++, LeaderAccountId = me };
            party.Members.Add(me);
            party.ChatId = MatchChat.CreateRoom(eChatRoomType.Party, "Party", new[] { me }).Id;
            _parties[party.Id] = party;
            Log.Info($"[party] {party.Id} created by {leader.Account.Name}");
        }
        party.Invitees.Add(target.Account.AccountId);
        leader.SafeSend(new ServerAckInviteToParty { PartyID = party.Id, AccountSUID = target.Account.AccountId, Status = ePartyOperationStatus.Success }, m);
        target.SafeSend(new RecipientRequestInviteToParty { PartyID = party.Id, Leader = ToNet(me, party) });
    }

    public static void RespondToInvite(ClientSession s, ResponseServerInviteToParty m)
    {
        ulong me = s.Account.AccountId;
        var party = Get(m.PartyID);
        if (party == null || !party.Invitees.Remove(me))
        {
            s.SafeSend(new ResponseServerAckInviteToParty { PartyID = m.PartyID, Status = ePartyOperationStatus.PartyNotFound }, m);
            return;
        }
        var leader = MatchRegistry.Get(party.LeaderAccountId);
        if (!m.DidJoin)
        {
            s.SafeSend(new ResponseServerAckInviteToParty { PartyID = party.Id, Status = ePartyOperationStatus.Success }, m);
            leader?.SafeSend(new RecipientResponseInviteToParty { PartyID = party.Id, AccountSUID = me, PartyMember = ToNet(me, party), DidJoin = ePartyJoinResponses.PlayerRefused });
            DisbandIfEmpty(party);
            return;
        }
        if (party.Members.Count >= MaxSize)
        {
            s.SafeSend(new ResponseServerAckInviteToParty { PartyID = party.Id, Status = ePartyOperationStatus.PartyIsFull }, m);
            leader?.SafeSend(new RecipientResponseInviteToParty { PartyID = party.Id, AccountSUID = me, PartyMember = ToNet(me, party), DidJoin = ePartyJoinResponses.ServerRefused });
            return;
        }

        party.Members.Add(me);
        MatchChat.Join(party.ChatId, me);
        s.SafeSend(new ResponseServerAckInviteToParty { PartyID = party.Id, Status = ePartyOperationStatus.Success }, m);
        leader?.SafeSend(new RecipientResponseInviteToParty { PartyID = party.Id, AccountSUID = me, PartyMember = ToNet(me, party), DidJoin = ePartyJoinResponses.Joined });
        // Everybody (including the joiner) learns about every member it does not know yet.
        foreach (ulong a in party.Members)
        {
            if (a == me) continue;
            s.SafeSend(new PlayerJoinedParty { PartyID = party.Id, PartyMember = ToNet(a, party) });
            MatchRegistry.Get(a)?.SafeSend(new PlayerJoinedParty { PartyID = party.Id, PartyMember = ToNet(me, party) });
        }
        s.SafeSend(new PlayerJoinedParty { PartyID = party.Id, PartyMember = ToNet(me, party) });
        Log.Info($"[party] {s.Account.Name} joined {party.Id} ({party.Members.Count} members)");
    }

    public static void Leave(ClientSession s, ulong partyId, BotNetMessage request)
    {
        var party = Get(partyId) ?? ForAccount(s.Account.AccountId);
        if (party == null || !party.Members.Contains(s.Account.AccountId))
        {
            s.SafeSend(new ServerAckLeaveParty { PartyID = partyId, Status = ePartyOperationStatus.PartyNotFound }, request);
            return;
        }
        s.SafeSend(new ServerAckLeaveParty { PartyID = party.Id, Status = ePartyOperationStatus.Success }, request);
        RemoveMember(party, s.Account.AccountId, kicked: false);
    }

    public static void Kick(ClientSession s, RequestKickPlayerFromParty m)
    {
        var party = Get(m.PartyID);
        if (party == null || party.LeaderAccountId != s.Account.AccountId || !party.Members.Contains(m.AccountSUID))
        {
            s.SafeSend(new ResponseKickPlayerFromParty { PartyID = m.PartyID, AccountSUID = m.AccountSUID, Status = ePartyOperationStatus.Failure }, m);
            return;
        }
        s.SafeSend(new ResponseKickPlayerFromParty { PartyID = party.Id, AccountSUID = m.AccountSUID, Status = ePartyOperationStatus.Success }, m);
        SendAll(party, () => new PushPlayerKickedFromParty { PartyID = party.Id, AccountSUID = m.AccountSUID });
        RemoveMember(party, m.AccountSUID, kicked: true);
    }

    public static void Promote(ClientSession s, ServerPromoteNewLeader m)
    {
        var party = Get(m.PartyID);
        if (party == null || party.LeaderAccountId != s.Account.AccountId || !party.Members.Contains(m.AccountSUID))
        {
            s.SafeSend(new ServerAckPromoteNewLeader { PartyID = m.PartyID, AccountSUID = m.AccountSUID, Status = ePartyOperationStatus.Failure }, m);
            return;
        }
        party.LeaderAccountId = m.AccountSUID;
        s.SafeSend(new ServerAckPromoteNewLeader { PartyID = party.Id, AccountSUID = m.AccountSUID, Status = ePartyOperationStatus.Success }, m);
        SendAll(party, () => new NewLeaderSelected { PartyID = party.Id, NewLeader = ToNet(m.AccountSUID, party) });
    }

    public static void RemoveMember(Party party, ulong accountId, bool kicked)
    {
        if (!party.Members.Contains(accountId)) return;
        var leaving = ToNet(accountId, party);
        SendAll(party, () => new PlayerLeftParty { PartyID = party.Id, PartyMember = leaving });
        party.Members.Remove(accountId);
        MatchChat.Leave(party.ChatId, accountId);
        Log.Info($"[party] {leaving.PlayerName} left {party.Id}{(kicked ? " (kicked)" : "")}");

        if (party.Members.Count < 2 && party.Invitees.Count == 0)
        {
            Disband(party);
            return;
        }
        if (party.LeaderAccountId == accountId && party.Members.Count > 0)
        {
            party.LeaderAccountId = party.Members[0];
            SendAll(party, () => new NewLeaderSelected { PartyID = party.Id, NewLeader = ToNet(party.LeaderAccountId, party) });
        }
    }

    private static void DisbandIfEmpty(Party party)
    {
        if (party.Members.Count < 2 && party.Invitees.Count == 0) Disband(party);
    }

    public static void Disband(Party party)
    {
        SendAll(party, () => new PartyClosed { PartyID = party.Id });
        MatchChat.Close(party.ChatId);
        _parties.Remove(party.Id);
        Log.Info($"[party] {party.Id} closed");
    }

    public static ResponsePartyStatus Status(ulong partyId, ulong accountId)
    {
        var party = Get(partyId) ?? ForAccount(accountId);
        var r = new ResponsePartyStatus { PartyID = party?.Id ?? partyId };
        if (party == null)
        {
            r.Status = ePartyOperationStatus.PartyNotFound;
            return r;
        }
        r.Status = ePartyOperationStatus.Success;
        r.Members = party.Members.Select(a => ToNet(a, party)).ToList();
        r.Invitees = party.Invitees.Select(a => ToNet(a, party)).ToList();
        return r;
    }

    // Leader's menu location is mirrored to the other members' menus (RServiceParty.Handler_PushPartyLeaderViewSync).
    public static void LeaderViewSync(ClientSession s, RequestPartyLeaderViewSync m)
    {
        var party = ForAccount(s.Account.AccountId);
        if (party == null || party.LeaderAccountId != s.Account.AccountId) return;
        SendAll(party, () => new PushPartyLeaderViewSync
        {
            MapGUID = m.MapGUID,
            GameType = m.GameType,
            SyncType = m.SyncType,
            LeaderSceneID = m.LeaderSceneID,
        }, except: s.Account.AccountId);
    }

    public static void OnSessionGone(ulong accountId)
    {
        foreach (var p in _parties.Values.ToList())
        {
            p.Invitees.Remove(accountId);
            if (p.Members.Contains(accountId)) RemoveMember(p, accountId, kicked: false);
        }
    }
}
