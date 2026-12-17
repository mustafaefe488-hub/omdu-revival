using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using NetworkProtocols;

namespace OmduServer;

// Friends (RServiceSocial in the client): persistent friend lists and friend requests in SocialStore, presence
// pushes, global and guild chat rooms, and the per-recipient chat filter.
//
// Client flow: login -> RequestGetFriends + RequestGetFriendRequests. "Add friend" -> RequestCreateFriendRequestByName
// -> recipient gets FriendRequestReceived; accept -> RequestAcceptFriendRequest -> both get PushFriendUpdate, the
// originator also FriendRequestAccepted. Remove -> RequestDeleteFriend -> the other side gets FriendRemoved.
// The protocol has no block/ignore request, so there is nothing to block with.
public static class SocialFriends
{
    public const int MaxFriendsFallback = 100;

    public static ePlayerPresence PresenceOf(ulong accountId)
    {
        if (MatchRegistry.Get(accountId) == null) return ePlayerPresence.PlayerPresence_Offline;
        var lobby = LobbyManager.ForAccount(accountId);
        if (lobby != null)
            return lobby.State >= eLobbyState.LobbyState_Game_Launching && lobby.State <= eLobbyState.LobbyState_Game_InGame
                ? ePlayerPresence.PlayerPresence_InGame : ePlayerPresence.PlayerPresence_InLobby;
        if (PartyManager.ForAccount(accountId) != null) return ePlayerPresence.PlayerPresence_InParty;
        return ePlayerPresence.PlayerPresence_Online;
    }

    public static FriendItem ToFriendItem(ulong accountId)
    {
        var a = AccountDirectory.Get(accountId);
        var (_, gname, gtag) = SocialStore.GuildInfo(accountId);
        return new FriendItem
        {
            AccountSUID = accountId,
            PlayerName = a?.Name ?? "Player",
            GuildTag = gtag,
            GuildName = gname,
            Level = Math.Max(1u, a?.Level ?? 1),
            Avatar = a?.Nameplate?.Avatar ?? 0,
            Badge = a?.Nameplate?.Badge ?? 0,
            Background = a?.Nameplate?.Background ?? 0,
            Title = a?.Nameplate?.Title ?? 0,
            IsRobotEmployee = false,
            Presence = PresenceOf(accountId),
        };
    }

    private static HashSet<ulong> Set(ulong a)
    {
        var d = SocialStore.Data.Friends;
        if (!d.TryGetValue(a, out var set)) d[a] = set = new HashSet<ulong>();
        return set;
    }

    private static int MaxFriends()
    {
        try { return (int)Math.Max(1u, ConfigData.BuildDashboardConfigs().MaxFriends); }
        catch { return MaxFriendsFallback; }
    }

    public static void Register()
    {
        ClientSession.OnSocial<RequestGetFriends>((s, m) => s.SafeSend(new ResponseGetFriends
        {
            Status = eGetFriendsStatus.GetFriends_Success,
            Friends = SocialStore.FriendsOf(s.Account.AccountId).Select(ToFriendItem).OrderBy(f => f.PlayerName).ToList(),
        }, m));

        ClientSession.OnSocial<RequestGetFriendRequests>((s, m) => s.SafeSend(new ResponseGetFriendRequests
        {
            Status = eGetFriendRequestsStatus.GetFriendRequests_Success,
            FriendRequests = SocialStore.Data.FriendRequests.Where(r => r.To == s.Account.AccountId)
                .Select(r => new FriendRequestItem { AccountSUID = r.From, PlayerName = AccountDirectory.NameOf(r.From), GuildTag = SocialStore.GuildTagOf(r.From) })
                .ToList(),
        }, m));

        ClientSession.OnSocial<RequestCreateFriendRequestByName>((s, m) =>
        {
            var target = AccountDirectory.FindByName(m.PlayerName);
            var st = target == null ? eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown : CreateRequest(s, target.AccountId);
            s.SafeSend(new ResponseCreateFriendRequestByName { PlayerName = m.PlayerName ?? string.Empty, Status = st }, m);
        });

        ClientSession.OnSocial<RequestCreateFriendRequestByAccountSUID>((s, m) =>
        {
            var target = AccountDirectory.Get(m.AccountSUID);
            var st = target == null ? eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown : CreateRequest(s, target.AccountId);
            s.SafeSend(new ResponseCreateFriendRequestByAccountSUID { AccountSUID = m.AccountSUID, Status = st }, m);
        });

        // Legacy name-based request (not sent by the shipped client, but in the protocol).
        ClientSession.OnSocial<RequestCreateFriendRequest>((s, m) =>
        {
            var target = AccountDirectory.FindByName(m.RecipientName);
            var st = target == null ? eCreateFriendRequestStatus.CreateFriendRequestStatus_AccountUnknown : CreateRequest(s, target.AccountId);
            s.SafeSend(new ResponseCreateFriendRequestByName { PlayerName = m.RecipientName ?? string.Empty, Status = st }, m);
        });

        ClientSession.OnSocial<RequestAcceptFriendRequest>((s, m) =>
        {
            ulong me = s.Account.AccountId, other = m.AccountSUID;
            var req = SocialStore.Data.FriendRequests.FirstOrDefault(r => r.From == other && r.To == me);
            eAcceptFriendRequestStatus st;
            if (SocialStore.AreFriends(me, other))
            {
                SocialStore.Data.FriendRequests.RemoveAll(r => (r.From == other && r.To == me) || (r.From == me && r.To == other));
                st = eAcceptFriendRequestStatus.AcceptFriendRequestStatus_FailureAlreadyFriends;
            }
            else if (req == null || AccountDirectory.Get(other) == null)
            {
                st = eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Failure;
            }
            else
            {
                MakeFriends(me, other);
                st = eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success;
            }
            SocialStore.Save();
            s.SafeSend(new ResponseAcceptFriendRequest { AccountSUID = other, Status = st }, m);
            if (st == eAcceptFriendRequestStatus.AcceptFriendRequestStatus_Success) AnnounceFriendship(me, other);
        });

        ClientSession.OnSocial<RequestDenyFriendRequest>((s, m) =>
        {
            int n = SocialStore.Data.FriendRequests.RemoveAll(r => r.From == m.AccountSUID && r.To == s.Account.AccountId);
            SocialStore.Save();
            s.SafeSend(new ResponseDenyFriendRequest
            {
                AccountSUID = m.AccountSUID,
                Status = n > 0 ? eDenyFriendRequestStatus.DenyFriendRequestStatus_Success : eDenyFriendRequestStatus.DenyFriendRequestStatus_Failure,
            }, m);
        });

        ClientSession.OnSocial<RequestDeleteFriend>((s, m) =>
        {
            ulong me = s.Account.AccountId, other = m.AccountSUID;
            bool was = SocialStore.AreFriends(me, other);
            if (was)
            {
                Set(me).Remove(other);
                Set(other).Remove(me);
                SocialStore.Save();
            }
            s.SafeSend(new ResponseDeleteFriend
            {
                AccountSUID = other,
                Status = was ? eDeleteFriendStatus.DeleteFriendStatus_Success
                    : AccountDirectory.Get(other) == null ? eDeleteFriendStatus.DeleteFriendStatus_AccountUnknown : eDeleteFriendStatus.DeleteFriendStatus_Failure,
            }, m);
            if (was) MatchRegistry.Get(other)?.SafeSend(new FriendRemoved { FriendAccountSUID = me, FriendName = s.Account.Name ?? "Player" });
        });

        // Prologue start/finish notice; presence is tracked server-side (SocialPresence), nothing to answer.
        ClientSession.OnSocial<PlayerPresenceChanged>((s, m) => SocialPresence.Poke());

        // Chat: same rooms as the match area, plus guild tag and per-recipient profanity filter (MatchChat.Say).
        ClientSession.OnSocial<SendWhisper>((s, m) =>
        {
            var target = MatchRegistry.Get(m.AccountSUID);
            if (target == null) return;
            MatchChat.Whisper(s, new RequestCreateWhisperChatRoom { AccountSUID = m.AccountSUID, RequestID = uint.MaxValue });
        });
    }

    private static eCreateFriendRequestStatus CreateRequest(ClientSession s, ulong target)
    {
        ulong me = s.Account.AccountId;
        var d = SocialStore.Data;
        if (target == me) return eCreateFriendRequestStatus.CreateFriendRequestStatus_Failure;
        if (SocialStore.AreFriends(me, target)) return eCreateFriendRequestStatus.CreateFriendRequestStatus_AlreadyFriends;
        if (d.FriendRequests.Any(r => r.From == me && r.To == target)) return eCreateFriendRequestStatus.CreateFriendRequestStatus_RequestAlreadyExists;
        int max = MaxFriends();
        if (Set(me).Count >= max) return eCreateFriendRequestStatus.CreateFriendRequestStatus_OriginatorTooManyFriends;
        if (Set(target).Count >= max) return eCreateFriendRequestStatus.CreateFriendRequestStatus_RecipientTooManyFriends;

        // They already asked us: treat our request as accepting theirs.
        if (d.FriendRequests.Any(r => r.From == target && r.To == me))
        {
            MakeFriends(me, target);
            SocialStore.Save();
            AnnounceFriendship(target, me);
            return eCreateFriendRequestStatus.CreateFriendRequestStatus_Success;
        }

        d.FriendRequests.Add(new FriendRequestRecord { From = me, To = target, Created = DateTime.UtcNow });
        SocialStore.Save();
        MatchRegistry.Get(target)?.SafeSend(new FriendRequestReceived
        {
            OriginatorAccountSUID = me, OriginatorName = s.Account.Name ?? "Player", GuildTag = SocialStore.GuildTagOf(me),
        });
        return eCreateFriendRequestStatus.CreateFriendRequestStatus_Success;
    }

    private static void MakeFriends(ulong a, ulong b)
    {
        SocialStore.Data.FriendRequests.RemoveAll(r => (r.From == a && r.To == b) || (r.From == b && r.To == a));
        Set(a).Add(b);
        Set(b).Add(a);
    }

    // accepter accepted originator's request.
    private static void AnnounceFriendship(ulong accepter, ulong originator)
    {
        var acc = MatchRegistry.Get(accepter);
        var org = MatchRegistry.Get(originator);
        acc?.SafeSend(new PushFriendUpdate { UpdatedFriendItem = ToFriendItem(originator) });
        if (org != null)
        {
            org.SafeSend(new PushFriendUpdate { UpdatedFriendItem = ToFriendItem(accepter) });
            org.SafeSend(new FriendRequestAccepted { RecipientAccountSUID = accepter, RecipientName = AccountDirectory.NameOf(accepter) });
        }
    }

    // Tells the player's friends that something on their FriendItem changed (level, name, guild, nameplate).
    public static void PushUpdateToFriends(ulong accountId)
    {
        FriendItem item = null;
        foreach (ulong f in SocialStore.FriendsOf(accountId))
        {
            var s = MatchRegistry.Get(f);
            if (s == null) continue;
            item ??= ToFriendItem(accountId);
            s.SafeSend(new PushFriendUpdate { UpdatedFriendItem = item });
        }
    }

    // ---- chat helpers ----

    private static readonly Regex Profanity = new(
        @"\b(fuck\w*|shit\w*|bitch\w*|cunt\w*|asshole\w*|bastard\w*|dick\w*|piss\w*|cock\w*|whore\w*|slut\w*|fag\w*|nigg\w*|retard\w*)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Masks profanity for recipients that have the chat filter on (RequestChatFilterOptionChange stores
    // PlayerAccount.ChatFilterDisabled). GUESS: the live word list is unknown; this is a small common one.
    public static string FilterFor(ClientSession recipient, string text)
    {
        if (string.IsNullOrEmpty(text) || recipient?.Account == null || recipient.Account.ChatFilterDisabled) return text ?? string.Empty;
        return Profanity.Replace(text, mt => new string('*', mt.Value.Length));
    }

    private static ulong _globalChatId;

    // Login: global chat room plus the guild's room. Caller holds MatchState.Sync.
    public static void JoinLoginRooms(ClientSession s)
    {
        if (_globalChatId == 0 || !MatchChat.Exists(_globalChatId))
            _globalChatId = MatchChat.CreateRoom(eChatRoomType.Global, "Global", Array.Empty<ulong>()).Id;
        MatchChat.Join(_globalChatId, s.Account.AccountId, resend: true);
        var g = SocialStore.GuildOf(s.Account.AccountId);
        if (g != null) GuildSystem.JoinGuildChat(g, s.Account.AccountId);
    }
}

// Watches who is online and in which state, and tells friends (FriendPresenceChanged) and guild mates
// (GuildPresenceChanged) about every change: online, offline, in party, in lobby, in game.
public static class SocialPresence
{
    private static readonly Dictionary<ulong, ePlayerPresence> _last = new();
    private static Timer _timer;

    public static void Start() => _timer ??= new Timer(_ => Poke(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

    public static void Poke()
    {
        try
        {
            lock (MatchState.Sync)
            {
                var online = MatchRegistry.Online.Where(s => s.Account != null).Select(s => s.Account.AccountId).ToHashSet();
                foreach (ulong id in online.Union(_last.Keys).ToList())
                {
                    var now = online.Contains(id) ? SocialFriends.PresenceOf(id) : ePlayerPresence.PlayerPresence_Offline;
                    var before = _last.TryGetValue(id, out var p) ? p : ePlayerPresence.PlayerPresence_Offline;
                    if (now == before) continue;
                    if (now == ePlayerPresence.PlayerPresence_Offline) _last.Remove(id); else _last[id] = now;
                    Announce(id, now);
                }
            }
        }
        catch (Exception ex) { Log.Warn("[social] presence sweep failed: " + ex.Message); }
    }

    private static void Announce(ulong id, ePlayerPresence presence)
    {
        string name = AccountDirectory.NameOf(id);
        foreach (ulong f in SocialStore.FriendsOf(id))
            MatchRegistry.Get(f)?.SafeSend(new FriendPresenceChanged { AccountSUID = id, PlayerName = name, Presence = presence });
        var g = SocialStore.GuildOf(id);
        if (g == null) return;
        foreach (ulong mId in g.Members.Keys.Where(x => x != id))
            MatchRegistry.Get(mId)?.SafeSend(new GuildPresenceChanged { AccountSUID = id, PlayerName = name, Presence = presence });
        if (presence == ePlayerPresence.PlayerPresence_Offline) GuildSystem.OnMemberOffline(g, id);
    }
}
