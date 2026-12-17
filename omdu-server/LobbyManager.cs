using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// One seat in a lobby: a connected player or a bot.
public sealed class LobbyMember
{
    public ClientSession Session;          // null for bots
    public GameLobbyMember Net = new();    // what the client sees (kept up to date in place)
    public bool IsBot => Session == null;
    public ulong AccountId => Net.AccountSUID;
    public int JoinKey;                    // PlayerGUID on the game URL / RCharacterData_<JoinKey> ini section
    public ulong HeroicDyeId;              // RDBHeroicDye GUID from RequestLobbySelectPlayerSkin (0 = default colours)
}

public sealed class Lobby
{
    public ulong Id;
    public eGameType Type;
    public string Name = string.Empty;
    public string Description = string.Empty;
    public string Password = string.Empty;
    public bool IsPublic;
    public ulong MapId;
    public eLobbyState State = eLobbyState.LobbyState_Setup;
    public ulong OwnerAccountId;
    public ulong PartyId;
    public eBotDifficulty BotDifficulty;
    public ulong KeystoneId;
    public PacketCampaignMission Mission;
    public ulong CampaignId;
    public ulong MissionId;
    public DateTime Created = DateTime.UtcNow;
    public readonly List<LobbyMember> Members = new();
    public uint NextMemberId = 1;

    // Set at launch.
    public Guid GameStateId;
    public DateTime LaunchedAt;
    public bool ResultsSent;
    // Listen mode: the hosting player's join key, and what its hook has told us (GET /match/config, GET /match/listening).
    // The other players' DataStartGame waits for HostListening (see MatchHost.ReleaseGuests).
    public int ListenHostKey;
    public bool HostHookSeen;
    public bool HostListening;
    // Sabotage: the two linked game worlds of this match (MatchSabotage.cs); null for every other match, and for a
    // Sabotage match that runs in the single-world fallback.
    public SabotageLink Sabotage;

    public MatchMapInfo Map => MatchMaps.Find(MapId);
    public IEnumerable<LobbyMember> Humans => Members.Where(m => !m.IsBot);
    public LobbyMember Owner => Members.FirstOrDefault(m => !m.IsBot && m.AccountId == OwnerAccountId);
    public bool IsMatchmade => Type is eGameType.PVEMatchmadeSurvival or eGameType.MatchmadeSabotage or eGameType.MatchmadeChallenge;
    public bool IsSabotage => Type is eGameType.MatchmadeSabotage or eGameType.DirectSabotage;
    public int TeamCapacity => IsSabotage ? MatchConfig.Current.SabotageTeamSize : 3;
    public int TeamCount => IsSabotage ? 2 : 1;
    public LobbyMember Find(ulong accountId) => Members.FirstOrDefault(m => m.AccountId == accountId);
}

// All lobbies. Every method expects the caller to hold MatchState.Sync.
public static class LobbyManager
{
    private static readonly Dictionary<ulong, Lobby> _lobbies = new();
    private static ulong _nextLobbyId = 70001;
    private static ulong _nextBotSuid = 0xB07_0000_0001ul;
    private static readonly HashSet<ulong> _listSubscribers = new();   // account ids subscribed to custom game list updates

    public static IEnumerable<Lobby> All => _lobbies.Values;
    public static Lobby Get(ulong id) => _lobbies.TryGetValue(id, out var l) ? l : null;
    public static Lobby ForAccount(ulong accountId) => _lobbies.Values.FirstOrDefault(l => l.Find(accountId) is { IsBot: false });

    public static Lobby Create(ClientSession owner, eGameType type, ulong mapId, string name, bool isPublic, eLobbyState state)
    {
        var lobby = new Lobby
        {
            Id = _nextLobbyId++,
            Type = type,
            Name = string.IsNullOrEmpty(name) ? $"{owner.Account.Name}'s game" : name,
            IsPublic = isPublic,
            MapId = mapId,
            State = state,
            OwnerAccountId = owner.Account.AccountId,
        };
        _lobbies[lobby.Id] = lobby;
        Log.Info($"[lobby] created {lobby.Id} type {type} map {mapId} ({lobby.Map?.UMap ?? "?"}) state {state} public {isPublic}");
        return lobby;
    }

    public static LobbyMember AddHuman(Lobby lobby, ClientSession s, uint team, ulong partyId = 0)
    {
        // A player is only ever in one lobby; drop stale memberships (e.g. a lobby left over from a crashed game).
        var old = ForAccount(s.Account.AccountId);
        if (old != null && old != lobby) RemoveMember(old, s.Account.AccountId, eLobbyEventCodes.LobbyLeft, notifyLeaver: true);

        var existing = lobby.Find(s.Account.AccountId);
        if (existing != null)
        {
            existing.Session = s;
            existing.Net.SessionToken = s.SessionId;
            return existing;
        }
        var m = new LobbyMember { Session = s };
        m.Net.SessionToken = s.SessionId;
        m.Net.MemberID = lobby.NextMemberId++;
        m.Net.Name = s.Account.Name ?? "Player";
        m.Net.AccountSUID = s.Account.AccountId;
        m.Net.Team = team;
        m.Net.Level = MatchAccountBridge.GetLevel(s);
        m.Net.PartyID = partyId;
        (m.Net.GuildID, m.Net.GuildName, m.Net.GuildTag) = SocialStore.GuildInfo(s.Account.AccountId);
        // Nameplate and boosts: RLobbyEntry copies them and hero select (UISelectPlayerSlot.SetPlayer) resolves the
        // avatar/backplate ids through the DataMap ("Failed to find background for ID: 0" when left at 0) and shows the
        // Battle Pass icon from PlayerBoosts (RLobbyEntry.IsBoostActive). Post-game stats copy them from here.
        var plate = s.Account.Nameplate;
        if (plate != null)
            (m.Net.Avatar, m.Net.Badge, m.Net.Background, m.Net.Title) = (plate.Avatar, plate.Badge, plate.Background, plate.Title);
        m.Net.PlayerBoosts = (s.Account.Boosts ?? new List<PlayerBoostRecord>()).Where(b => b.ExpiresUtc > DateTime.UtcNow)
            .Select(b => new PlayerBoostStatus { BoostType = b.Type, IsActive = true, Expiration = b.ExpiresUtc }).ToList();
        var decks = MatchAccountBridge.GetDecks(s);
        m.Net.SelectedDeck = decks[0];
        m.Net.SelectedDeckGUID = decks[0].DeckGUID;
        lobby.Members.Add(m);
        return m;
    }

    public static LobbyMember AddBot(Lobby lobby, ulong heroGuid, uint team)
    {
        var hero = MatchHeroes.Find(heroGuid) ?? MatchHeroes.Random();
        var m = new LobbyMember();
        m.Net.MemberID = lobby.NextMemberId++;
        m.Net.Name = hero.Name + " (Bot)";
        (m.Net.Avatar, m.Net.Background) = AccountStarter.DefaultNameplate();   // 0 makes hero select log errors
        m.Net.AccountSUID = _nextBotSuid++;
        m.Net.Team = team;
        m.Net.Level = (uint)Math.Max(1, lobby.Map?.SuggestedLevel ?? 1);
        m.Net.SelectedCharacter = hero.Guid;
        m.Net.IsCharacterSelected = true;
        m.Net.Ready = true;
        lobby.Members.Add(m);
        return m;
    }

    // Seats bots in empty slots for modes that need a full roster (Sabotage = two teams).
    public static void FillBots(Lobby lobby)
    {
        if (!lobby.IsSabotage) return;
        for (uint team = 1; team <= lobby.TeamCount; team++)
        {
            int have = lobby.Members.Count(m => m.Net.Team == team);
            for (int i = have; i < lobby.TeamCapacity; i++)
                AddBot(lobby, 0, team);
        }
    }

    public static uint PickTeam(Lobby lobby)
    {
        for (uint team = 1; team <= lobby.TeamCount; team++)
            if (lobby.Members.Count(m => m.Net.Team == team) < lobby.TeamCapacity)
                return team;
        return 0;
    }

    public static DataLobbyDetail ToDetail(Lobby lobby)
    {
        var owner = lobby.Owner;
        return new DataLobbyDetail
        {
            LobbyID = lobby.Id,
            GameType = lobby.Type,
            OwnerSessionToken = owner?.Session?.SessionId ?? 0,
            Name = lobby.Name,
            CurrentState = lobby.State,
            Members = lobby.Members.Select(m => m.Net).ToList(),
            GameMapGUID = lobby.MapId,
            Description = lobby.Description,
            IsPublicLobby = lobby.IsPublic,
        };
    }

    public static void Broadcast(Lobby lobby)
    {
        foreach (var m in lobby.Humans.ToList())
            m.Session.SafeSend(ToDetail(lobby));
        NotifyListSubscribers(lobby, closed: false);
    }

    public static void SendEvent(Lobby lobby, eLobbyEventCodes code, ulong value = 0, LobbyMember only = null)
    {
        foreach (var m in lobby.Humans.ToList())
            if (only == null || m == only)
                m.Session.SafeSend(new DataLobbyEvent { LobbyID = lobby.Id, EventCode = code, Value = value });
    }

    public static void SetState(Lobby lobby, eLobbyState state)
    {
        if (lobby.State == state) return;
        Log.Info($"[lobby] {lobby.Id} state {lobby.State} -> {state}");
        lobby.State = state;
        if (state == eLobbyState.LobbyState_Game_SelectCharacters) FillBots(lobby);
        Broadcast(lobby);
    }

    // Removes a member. notifyLeaver sends the event the client needs to drop its lobby
    // (RServiceLobby only leaves on LobbyLeft/LobbyClosed/PlayerKicked/... events).
    public static void RemoveMember(Lobby lobby, ulong accountId, eLobbyEventCodes leaverEvent, bool notifyLeaver)
    {
        var m = lobby.Find(accountId);
        if (m == null) return;
        if (notifyLeaver && !m.IsBot)
            m.Session.SafeSend(new DataLobbyEvent { LobbyID = lobby.Id, EventCode = leaverEvent });
        lobby.Members.Remove(m);
        Log.Info($"[lobby] {lobby.Id}: {m.Net.Name} left ({leaverEvent})");

        if (!lobby.Humans.Any())
        {
            Close(lobby, eLobbyEventCodes.LobbyClosed);
            return;
        }
        if (!m.IsBot && accountId == lobby.OwnerAccountId)
        {
            if (lobby.State is eLobbyState.LobbyState_Game_SelectTeam && !lobby.IsMatchmade)
            {
                // Custom lobby: the owner leaving closes it, like the live service did.
                Close(lobby, eLobbyEventCodes.LeaderClosedLobby);
                return;
            }
            lobby.OwnerAccountId = lobby.Humans.First().AccountId;
        }
        if (!m.IsBot && lobby.State < eLobbyState.LobbyState_Game_Launching)
            SendEvent(lobby, eLobbyEventCodes.APlayerLeftLobby, accountId);
        Broadcast(lobby);
    }

    public static void Close(Lobby lobby, eLobbyEventCodes code)
    {
        foreach (var m in lobby.Humans.ToList())
            m.Session.SafeSend(new DataLobbyEvent { LobbyID = lobby.Id, EventCode = code });
        lobby.Members.Clear();
        _lobbies.Remove(lobby.Id);
        MatchResults.Forget(lobby);
        NotifyListSubscribers(lobby, closed: true);
        Log.Info($"[lobby] {lobby.Id} closed ({code})");
    }

    public static void OnSessionGone(ulong accountId)
    {
        _listSubscribers.Remove(accountId);
        var lobby = ForAccount(accountId);
        // Keep in-game seats: the menu may reconnect while the game is running.
        if (lobby != null && lobby.State < eLobbyState.LobbyState_Game_Launching)
            RemoveMember(lobby, accountId, eLobbyEventCodes.LobbyLeft, notifyLeaver: false);
    }

    // ---- custom game list ----

    public static LobbyListEntry ToListEntry(Lobby l) => new()
    {
        TimeCreated = l.Created,
        LobbyID = l.Id,
        OwnerSessionToken = l.Owner?.Session?.SessionId ?? 0,
        MemberCount = (uint)l.Humans.Count(),
        LobbyCapacity = l.TeamCapacity * l.TeamCount,
        GameMapGUID = l.MapId,
        LobbyGameType = l.Type,
        IsPasswordProtected = !string.IsNullOrEmpty(l.Password),
        OwnerName = l.Owner?.Net.Name ?? string.Empty,
        OwnerGuildTag = l.Owner?.Net.GuildTag ?? string.Empty,
        LobbyDescription = l.Description,
        KeystoneProtoGUID = 0,
    };

    public static bool IsListed(Lobby l) => l.IsPublic && l.State == eLobbyState.LobbyState_Game_SelectTeam;

    public static void Subscribe(ulong accountId, bool on)
    {
        if (on) _listSubscribers.Add(accountId); else _listSubscribers.Remove(accountId);
    }

    private static void NotifyListSubscribers(Lobby l, bool closed)
    {
        if (_listSubscribers.Count == 0 || !l.IsPublic) return;
        var data = new LobbyListUpdateData();
        if (closed || !IsListed(l)) data.ClosedLobbies.Add(l.Id);
        else data.ModifiedEntries.Add(ToListEntry(l));
        foreach (ulong acct in _listSubscribers.ToList())
            MatchRegistry.Get(acct)?.SafeSend(new PushLobbyListUpdate { UpdateData = data });
    }
}

// Heroes, for bots and "random" picks. GUIDs are the RDBHero GUIDs from the client's DataMap.xml.
public static class MatchHeroes
{
    public sealed record Hero(ulong Guid, string Name);

    public static readonly Hero[] All =
    {
        new(100020, "Cygnus"), new(100001, "Hogarth"), new(100003, "Ivy"), new(100019, "Dobbin"),
        new(100004, "Gabriella"), new(100005, "Maximilian"), new(100121, "Oziel"), new(100122, "Temper"),
        new(100408, "Tundra"), new(100438, "Zoey"), new(101125, "Yi-Lin"), new(102595, "Brass"),
        new(100000, "Blackpaw"), new(100052, "Stinkeye"), new(100115, "Bionka"), new(100119, "Midnight"),
        new(100120, "Smolder"), new(100173, "Bloodspike"), new(101058, "Deadeye"),
    };

    private static readonly Random Rng = new();
    public static Hero Find(ulong guid) => All.FirstOrDefault(h => h.Guid == guid);
    public static Hero Random() => All[Rng.Next(All.Length)];
}
