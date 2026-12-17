using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

public sealed class MatchChatRoom
{
    public ulong Id;
    public eChatRoomType Type;
    public string Name;
    public readonly HashSet<ulong> Members = new();
}

// Minimal chat rooms: party chat, whispers, ad-hoc rooms. Caller holds MatchState.Sync.
public static class MatchChat
{
    private static readonly Dictionary<ulong, MatchChatRoom> _rooms = new();
    private static ulong _nextChatId = 50001;

    public static MatchChatRoom CreateRoom(eChatRoomType type, string name, IEnumerable<ulong> members)
    {
        var room = new MatchChatRoom { Id = _nextChatId++, Type = type, Name = name };
        _rooms[room.Id] = room;
        foreach (ulong a in members) Join(room.Id, a);
        return room;
    }

    // resend: tell the player again even if already a member (a reconnecting menu has forgotten its rooms).
    public static void Join(ulong chatId, ulong accountId, ulong whisperPartner = 0, bool resend = false)
    {
        if (!_rooms.TryGetValue(chatId, out var room) || (!room.Members.Add(accountId) && !resend)) return;
        MatchRegistry.Get(accountId)?.SafeSend(new JoinChatRoomPush
        {
            ChatID = room.Id, ChatRoomType = room.Type, RoomName = room.Name ?? string.Empty, WhisperAccountSUID = whisperPartner,
        });
    }

    public static void Leave(ulong chatId, ulong accountId)
    {
        if (!_rooms.TryGetValue(chatId, out var room) || !room.Members.Remove(accountId)) return;
        foreach (ulong a in room.Members.Append(accountId).ToList())
            MatchRegistry.Get(a)?.SafeSend(new LeftChatRoomPush { ChatID = room.Id, ChatRoomType = room.Type, RoomName = room.Name ?? string.Empty, AccountSUID = accountId });
        if (room.Members.Count == 0 && room.Type != eChatRoomType.Global) _rooms.Remove(chatId);
    }

    public static bool Exists(ulong chatId) => _rooms.ContainsKey(chatId);

    public static void Close(ulong chatId)
    {
        if (!_rooms.TryGetValue(chatId, out var room)) return;
        foreach (ulong a in room.Members)
            MatchRegistry.Get(a)?.SafeSend(new ChatRoomClosed { ChatID = chatId });
        _rooms.Remove(chatId);
    }

    public static void Say(ClientSession s, RequestSendChat m)
    {
        if (!_rooms.TryGetValue(m.ChatID, out var room) || !room.Members.Contains(s.Account.AccountId)) return;
        var (_, guildName, guildTag) = SocialStore.GuildInfo(s.Account.AccountId);
        foreach (ulong a in room.Members)
        {
            var to = MatchRegistry.Get(a);
            to?.SafeSend(new BroadcastChatToRoom
            {
                ChatID = room.Id,
                ChatString = SocialFriends.FilterFor(to, m.ChatString),   // per-recipient profanity filter
                SenderName = s.Account.Name ?? "Player",
                GuildTag = guildTag,
                GuildName = guildName,
                Level = MatchAccountBridge.GetLevel(s),
            });
        }
    }

    public static void Whisper(ClientSession s, RequestCreateWhisperChatRoom m)
    {
        var other = MatchRegistry.Get(m.AccountSUID);
        if (other == null)
        {
            s.SafeSend(new ResponseCreateChatRoom { Status = eCreateChatRoomStatus.UserNotOnline, RoomType = eChatRoomType.Whisper }, m);
            return;
        }
        ulong me = s.Account.AccountId;
        var room = _rooms.Values.FirstOrDefault(r => r.Type == eChatRoomType.Whisper && r.Members.Contains(me) && r.Members.Contains(m.AccountSUID));
        if (room == null)
        {
            room = new MatchChatRoom { Id = _nextChatId++, Type = eChatRoomType.Whisper, Name = string.Empty };
            _rooms[room.Id] = room;
            Join(room.Id, me, m.AccountSUID);
            Join(room.Id, m.AccountSUID, me);
        }
        s.SafeSend(new ResponseCreateChatRoom { ChatID = room.Id, Status = eCreateChatRoomStatus.Success, RoomType = eChatRoomType.Whisper }, m);
    }

    public static void Create(ClientSession s, RequestCreateChatRoom m)
    {
        var room = _rooms.Values.FirstOrDefault(r => r.Type == eChatRoomType.Private && r.Name == m.RoomName)
                   ?? new MatchChatRoom { Id = _nextChatId++, Type = eChatRoomType.Private, Name = m.RoomName ?? string.Empty };
        _rooms[room.Id] = room;
        s.SafeSend(new ResponseCreateChatRoom { ChatID = room.Id, Status = eCreateChatRoomStatus.Success, RoomType = room.Type }, m);
        Join(room.Id, s.Account.AccountId);
    }

    public static void OnSessionGone(ulong accountId)
    {
        foreach (var room in _rooms.Values.Where(r => r.Members.Contains(accountId)).ToList())
            Leave(room.Id, accountId);
    }
}

// Friends: with no friend database, every other player connected to this server is shown as a friend, which is
// what makes the party/lobby invite UI usable for LAN/VPN co-op. Registered only if the account area does not
// handle these requests itself.
public static class MatchFriends
{
    public static FriendItem ToFriend(ClientSession s) => new()
    {
        AccountSUID = s.Account.AccountId,
        PlayerName = s.Account.Name ?? "Player",
        GuildTag = string.Empty,
        GuildName = string.Empty,
        Level = MatchAccountBridge.GetLevel(s),
        Presence = LobbyManager.ForAccount(s.Account.AccountId) is { } l
            ? (l.State >= eLobbyState.LobbyState_Game_Launching ? ePlayerPresence.PlayerPresence_InGame : ePlayerPresence.PlayerPresence_InLobby)
            : PartyManager.ForAccount(s.Account.AccountId) != null ? ePlayerPresence.PlayerPresence_InParty
            : ePlayerPresence.PlayerPresence_Online,
    };

    public static ResponseGetFriends GetFriends(ClientSession s) => new()
    {
        Status = eGetFriendsStatus.GetFriends_Success,
        Friends = MatchRegistry.Online.Where(o => o != s).Select(ToFriend).ToList(),
    };

    // Tell everybody else that someone came online / went away.
    public static void BroadcastPresence(ClientSession who, ePlayerPresence presence)
    {
        foreach (var o in MatchRegistry.Online.Where(o => o != who).ToList())
            o.SafeSend(new FriendPresenceChanged { AccountSUID = who.Account.AccountId, PlayerName = who.Account.Name ?? "Player", Presence = presence });
    }
}
