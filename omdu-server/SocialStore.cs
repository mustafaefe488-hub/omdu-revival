using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OmduServer;

// Server-wide social data (guilds, friends, leaderboard scores) in one small JSON file next to the accounts folder.
// Per-player data stays in the account files; this holds what is shared between players.
//
// Locking: every read and write of SocialStore.Data happens under MatchState.Sync (the one lock the match area
// already uses), so social handlers can call MatchChat/LobbyManager freely. Monitor is re-entrant, so helpers
// called from match code that already holds the lock are fine.
public sealed class SocialData
{
    public int Version { get; set; } = 1;
    public ulong NextGuildId { get; set; } = 1001;
    public ulong NextInviteId { get; set; } = 1;
    public ulong NextApplicationId { get; set; } = 1;
    public Dictionary<ulong, GuildRecord> Guilds { get; set; } = new();
    public Dictionary<ulong, HashSet<ulong>> Friends { get; set; } = new();       // symmetric
    public List<FriendRequestRecord> FriendRequests { get; set; } = new();
    public List<GuildInviteRecord> GuildInvites { get; set; } = new();
    public List<GuildApplicationRecord> GuildApplications { get; set; } = new();
    public List<ScoreRecord> Scores { get; set; } = new();
    public List<KeystoneScoreRecord> KeystoneScores { get; set; } = new();
    public Dictionary<ulong, LeaverRecord> Leavers { get; set; } = new();
    public Dictionary<string, EmailLoginRecord> EmailLogins { get; set; } = new();   // lower-case user name -> account
}

// Non-Steam (e-mail) login: the client sends a password digest; the first login sets it.
public sealed class EmailLoginRecord
{
    public ulong PseudoSteamId { get; set; }
    public string PasswordDigest { get; set; } = string.Empty;
}

public sealed class GuildRecord
{
    public ulong Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string Motd { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool AcceptingApplications { get; set; } = true;
    public DateTime FoundedOn { get; set; }
    public ulong LifetimePoints { get; set; }
    public ulong SeasonId { get; set; }              // ISO-week style season number the ActivePoints belong to
    public ulong BestSeasonId { get; set; }
    public uint BestSeasonPoints { get; set; }
    public ulong ChatId { get; set; }                // runtime only (rooms do not survive a restart)
    public Dictionary<ulong, GuildMemberRecord> Members { get; set; } = new();
    public List<GuildLogRecord> Log { get; set; } = new();

    public ulong ActivePoints => (ulong)Members.Values.Sum(m => (long)m.ActivePoints);
    public GuildMemberRecord Leader => Members.Values.FirstOrDefault(m => m.Rank == eGuildMemberRank.Leader);
}

public sealed class GuildMemberRecord
{
    public ulong AccountId { get; set; }
    public eGuildMemberRank Rank { get; set; } = eGuildMemberRank.Member;
    public DateTime Joined { get; set; }
    public uint ActivePoints { get; set; }
    public uint LifetimePoints { get; set; }
}

public sealed class GuildLogRecord
{
    public DateTime CreatedOn { get; set; }
    public eGuildTransactionLogEvent Event { get; set; }
    public ulong Actor { get; set; }
    public ulong Target { get; set; }
}

public sealed class FriendRequestRecord
{
    public ulong From { get; set; }
    public ulong To { get; set; }
    public DateTime Created { get; set; }
}

public sealed class GuildInviteRecord
{
    public ulong Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong AccountId { get; set; }
    public ulong InvitedBy { get; set; }
    public DateTime Created { get; set; }
}

public sealed class GuildApplicationRecord
{
    public ulong Id { get; set; }
    public ulong GuildId { get; set; }
    public ulong AccountId { get; set; }
    public string Message { get; set; } = string.Empty;
    public eApplicationStatus Status { get; set; } = eApplicationStatus.Pending;
    public DateTime Created { get; set; }
}

// One finished game of one player (best entries are picked at query time).
public sealed class ScoreRecord
{
    public ulong AccountId { get; set; }
    public ulong MapId { get; set; }
    public eGameType GameType { get; set; }
    public ulong ChallengeId { get; set; }
    public int PlayerCount { get; set; }
    public uint Score { get; set; }
    public uint Wave { get; set; }
    public uint Stars { get; set; }
    public bool Victory { get; set; }
    public DateTime PlayedOn { get; set; }
}

// Best keystone run per account and bucket (keystones are consumed, so the account file alone forgets them).
public sealed class KeystoneScoreRecord
{
    public ulong AccountId { get; set; }
    public ulong BucketId { get; set; }
    public int Level { get; set; }
    public ulong RunningScore { get; set; }
    public DateTime UpdatedOn { get; set; }
}

public static class SocialStore
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };
    private static string _path;
    private static readonly object _fileLock = new();
    public static SocialData Data { get; private set; } = new();
    public static AccountStore Accounts { get; private set; }

    // True when social.json exists but could not be read: nothing is written over it until the next start.
    private static bool _readOnly;

    public static void Init(string baseDir, AccountStore accounts, string accountsDir)
    {
        Accounts = accounts;
        AccountDirectory.Init(accountsDir);
        _path = Path.Combine(baseDir, "social.json");
        var candidates = new List<string> { _path, _path + ".bak" };
        candidates.AddRange(DailyBackup.CopiesOf("social.json"));
        var data = SafeFile.ReadFirstValid(candidates, text => JsonSerializer.Deserialize<SocialData>(text, Opts), out string used, out bool ioFailure, out var corrupt);
        if (data == null && ioFailure)
        {
            _readOnly = true;
            Log.Warn("[save] social.json cannot be read (in use by another program?): friends/guilds are not saved until the server restarts");
        }
        else if (data == null && corrupt.Count > 0)
        {
            foreach (string c in corrupt) SafeFile.SetAside(c);
            Log.Warn("[save] social.json and its backups are damaged; starting with empty friends/guilds (damaged files kept)");
        }
        else if (data != null && used != _path)
        {
            foreach (string c in corrupt) SafeFile.SetAside(c);
            Log.Warn($"[save] social.json was missing or damaged, restored from {used}");
        }
        Data = data ?? new SocialData();
        Data.Guilds ??= new();
        Data.Friends ??= new();
        Data.Scores ??= new();
        foreach (var g in Data.Guilds.Values) g.ChatId = 0;
        Log.Info($"social store: {Data.Guilds.Count} guilds, {Data.Friends.Count} players with friends, {Data.Scores.Count} scores");
        if (data != null && used != _path && !_readOnly) Save();
    }

    // Caller holds MatchState.Sync (or nothing else changes Data at the same time). Never throws.
    public static void Save()
    {
        if (_path == null) return;
        if (_readOnly) { Log.Warn("[save] social.json not saved (it could not be read at start)"); return; }
        try
        {
            string json;
            lock (MatchState.Sync) json = JsonSerializer.Serialize(Data, Opts);
            lock (_fileLock) SafeFile.WriteAllTextAtomic(_path, json);
        }
        catch (Exception ex) { Log.Warn($"[save] SAVING social.json FAILED: {ex.Message}"); }
    }

    // ---- guild lookups used by other areas (account push, lobby, party, chat) ----

    public static GuildRecord GuildOf(ulong accountId)
    {
        lock (MatchState.Sync) return Data.Guilds.Values.FirstOrDefault(g => g.Members.ContainsKey(accountId));
    }

    public static (ulong Id, string Name, string Tag) GuildInfo(ulong accountId)
    {
        var g = GuildOf(accountId);
        return g == null ? (0, string.Empty, string.Empty) : (g.Id, g.Name ?? string.Empty, g.Tag ?? string.Empty);
    }

    public static string GuildTagOf(ulong accountId) => GuildInfo(accountId).Tag;
    public static string GuildNameOf(ulong accountId) => GuildInfo(accountId).Name;

    public static bool AreFriends(ulong a, ulong b)
    {
        lock (MatchState.Sync) return Data.Friends.TryGetValue(a, out var set) && set.Contains(b);
    }

    public static IEnumerable<ulong> FriendsOf(ulong a)
    {
        lock (MatchState.Sync) return Data.Friends.TryGetValue(a, out var set) ? set.ToList() : new List<ulong>();
    }
}

// Every account the server knows, online or not. Online sessions give the live object; offline accounts are read
// from their JSON files (cached, refreshed at most every 30 s or on demand).
public static class AccountDirectory
{
    private static string _dir;
    private static readonly object _lock = new();
    private static Dictionary<ulong, PlayerAccount> _byAccountId = new();
    private static DateTime _loaded = DateTime.MinValue;
    private static readonly JsonSerializerOptions Opts = new();

    public static void Init(string dir) => _dir = dir;

    // Live objects of online players also replace the cached copy, so a player who just logged out keeps the
    // state they had (name, level...) until the next refresh reads the file they saved on disconnect.
    public static IEnumerable<PlayerAccount> All()
    {
        Refresh(false);
        lock (_lock)
        {
            foreach (var s in MatchRegistry.Online)
                if (s.Account != null) _byAccountId[s.Account.AccountId] = s.Account;
            return _byAccountId.Values.ToList();
        }
    }

    public static PlayerAccount Get(ulong accountId)
    {
        var live = MatchRegistry.Get(accountId)?.Account ?? AccountStore.Instance?.Loaded(accountId);
        if (live != null)
        {
            lock (_lock) _byAccountId[accountId] = live;
            return live;
        }
        Refresh(false);
        lock (_lock)
            if (_byAccountId.TryGetValue(accountId, out var a)) return a;
        Refresh(true);
        lock (_lock) return _byAccountId.TryGetValue(accountId, out var b) ? b : null;
    }

    public static PlayerAccount FindByName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        name = name.Trim();
        var hit = All().Where(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.NameChosen).ThenByDescending(a => a.LastLoginUtc).FirstOrDefault();
        if (hit != null) return hit;
        Refresh(true);
        return All().Where(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.NameChosen).ThenByDescending(a => a.LastLoginUtc).FirstOrDefault();
    }

    // Nicknames are unique among accounts that picked one.
    public static bool IsNameTaken(string name, ulong exceptAccountId = 0)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        Refresh(true);
        return All().Any(a => a.NameChosen && a.AccountId != exceptAccountId && string.Equals(a.Name?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static string NameOf(ulong accountId) => Get(accountId)?.Name ?? "Player";

    private static void Refresh(bool force)
    {
        if (_dir == null || !Directory.Exists(_dir)) return;
        lock (_lock)
        {
            if (!force && DateTime.UtcNow - _loaded < TimeSpan.FromSeconds(30)) return;
            if (force && DateTime.UtcNow - _loaded < TimeSpan.FromSeconds(2)) return;
            var map = new Dictionary<ulong, PlayerAccount>();
            foreach (var a in AccountStore.Instance?.AllLoaded ?? Enumerable.Empty<PlayerAccount>())
                if (a.AccountId != 0) map[a.AccountId] = a;
            foreach (var s in MatchRegistry.Online)
                if (s.Account != null) map[s.Account.AccountId] = s.Account;
            foreach (string f in Directory.GetFiles(_dir, "*.json"))
            {
                try
                {
                    var a = JsonSerializer.Deserialize<PlayerAccount>(File.ReadAllText(f), Opts);
                    if (a != null && a.AccountId != 0 && !map.ContainsKey(a.AccountId)) map[a.AccountId] = a;
                }
                catch (Exception ex)
                {
                    Log.Warn($"account directory: {Path.GetFileName(f)} unreadable: {ex.Message}");
                }
            }
            _byAccountId = map;
            _loaded = DateTime.UtcNow;
        }
    }
}
