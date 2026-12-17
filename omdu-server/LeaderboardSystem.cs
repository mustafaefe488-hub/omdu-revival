using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Leaderboards (RServiceLeaderboard): per-map score boards (campaign/survival pages), weekly challenge boards and the
// profile's current/previous challenge entry, keystone boards per bucket, Sabotage player and guild MMR boards.
// Built from SocialStore.Scores / KeystoneScores (recorded when a match finishes, see RecordMatch) plus what the
// account files already hold (hero map stars, keystones, MMR), so boards are not empty for games played before.
//
// Filters: Friends / Guild / FriendsAndGuild restrict the board to the player, their friends and/or guild mates;
// ranks are then counted inside the filtered board. Search "Player" (Find me) returns the page around that player.
public static class LeaderboardSystem
{
    public const int PageSize = 100;
    private static SocialData D => SocialStore.Data;

    public static bool IsChallenge(eGameType t) => t is eGameType.Challenge or eGameType.MatchmadeChallenge;

    // ------------------------------------------------------------------ recording

    // Called once per human when a match finishes (MatchResults.Finish), after the account applied the result.
    public static void RecordMatch(ClientSession s, MatchOutcome o, Lobby lobby, PlayerAwardNotification award)
    {
        if (s?.Account == null || o == null) return;
        try
        {
            lock (MatchState.Sync)
            {
                if (!o.Cancelled)
                {
                    ulong challengeId = 0;
                    if (IsChallenge(o.GameType))
                    {
                        try { challengeId = MatchAccountBridge.ActiveChallenge?.Invoke()?.ChallengeID ?? 0; } catch { }
                    }
                    D.Scores.Add(new ScoreRecord
                    {
                        AccountId = s.Account.AccountId,
                        MapId = o.MapId,
                        GameType = o.GameType,
                        ChallengeId = challengeId,
                        PlayerCount = Math.Max(1, o.PartySize),
                        Score = o.Score,
                        Wave = o.WaveReached,
                        Stars = o.Stars,
                        Victory = o.Victory,
                        PlayedOn = DateTime.UtcNow,
                    });
                    Prune(s.Account.AccountId, o.MapId);
                    GuildSystem.CreditGame(s.Account.AccountId, o.Victory, award);
                }
                if (lobby != null && lobby.KeystoneId != 0)
                {
                    var k = s.Account.Keystones.FirstOrDefault(x => x.Id == lobby.KeystoneId);
                    if (k != null) RecordKeystone(s.Account.AccountId, BucketOf(k), k.Level, k.RunningScore);
                }
                SocialStore.Save();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("[leaderboard] recording result failed: " + ex.Message);
        }
    }

    // Keep the file small: per account and map only the best 20 and newest 20 games.
    private static void Prune(ulong accountId, ulong mapId)
    {
        var mine = D.Scores.Where(x => x.AccountId == accountId && x.MapId == mapId).ToList();
        if (mine.Count <= 40) return;
        var keep = mine.OrderByDescending(x => x.Score).ThenByDescending(x => x.Wave).Take(20)
            .Concat(mine.OrderByDescending(x => x.PlayedOn).Take(20))
            .Concat(mine.GroupBy(x => (x.PlayerCount, x.ChallengeId)).Select(g => g.OrderByDescending(x => x.Score).First()))
            .ToHashSet();
        D.Scores.RemoveAll(x => x.AccountId == accountId && x.MapId == mapId && !keep.Contains(x));
    }

    public static ulong BucketOf(KeystoneRecord k) =>
        AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == k.TemplateGuid)?.BucketId ?? 0;

    public static void RecordKeystone(ulong accountId, ulong bucketId, int level, ulong score)
    {
        var rec = D.KeystoneScores.FirstOrDefault(x => x.AccountId == accountId && x.BucketId == bucketId);
        if (rec == null) D.KeystoneScores.Add(rec = new KeystoneScoreRecord { AccountId = accountId, BucketId = bucketId });
        if (level > rec.Level || (level == rec.Level && score > rec.RunningScore))
        {
            rec.Level = level;
            rec.RunningScore = score;
            rec.UpdatedOn = DateTime.UtcNow;
        }
    }

    // ------------------------------------------------------------------ filters

    private static HashSet<ulong> Allowed(ClientSession s, eLeaderboardFilter filter)
    {
        if (filter == eLeaderboardFilter.None || s?.Account == null) return null;
        ulong me = s.Account.AccountId;
        var set = new HashSet<ulong> { me };
        if (filter is eLeaderboardFilter.Friends or eLeaderboardFilter.FriendsAndGuild)
            set.UnionWith(SocialStore.FriendsOf(me));
        if (filter is eLeaderboardFilter.Guild or eLeaderboardFilter.FriendsAndGuild)
        {
            var g = SocialStore.GuildOf(me);
            if (g != null) set.UnionWith(g.Members.Keys);
        }
        return set;
    }

    // Top: first page. Player: the page around that player (or not found).
    private static (eLeaderboardOperationResult, List<T>) Page<T>(List<T> ranked, eLeaderboardSearchType search, string playerName, Func<T, string> nameOf)
    {
        if (search == eLeaderboardSearchType.Player && !string.IsNullOrEmpty(playerName))
        {
            int idx = ranked.FindIndex(e => string.Equals(nameOf(e), playerName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return (eLeaderboardOperationResult.NoPlayerEntryFoundForFilter, new List<T>());
            int start = Math.Max(0, Math.Min(idx - PageSize / 2, ranked.Count - PageSize));
            return (eLeaderboardOperationResult.Success, ranked.Skip(start).Take(PageSize).ToList());
        }
        return (eLeaderboardOperationResult.Success, ranked.Take(PageSize).ToList());
    }

    // ------------------------------------------------------------------ map and challenge boards

    private static LeaderboardPlayerInfoForNetwork Entry(ulong accountId, uint score, uint wave, uint stars, DateTime playedOn)
    {
        var (_, gname, gtag) = SocialStore.GuildInfo(accountId);
        return new LeaderboardPlayerInfoForNetwork
        {
            AccountSUID = accountId,
            Username = AccountDirectory.NameOf(accountId),
            GuildTag = gtag,
            GuildName = gname,
            IsRobotEmployee = false,
            PlayedOn = playedOn == default ? string.Empty : playedOn.ToString("yyyy-MM-dd"),
            FounderLevel = string.Empty,
            Wave = wave,
            Score = score,
            StarsEarned = stars,
        };
    }

    private static List<LeaderboardPlayerInfoForNetwork> MapBoard(ulong mapId, eLeaderboardType type, int playerCount, ulong challengeId, HashSet<ulong> allowed)
    {
        bool challenge = challengeId != 0;
        var rows = D.Scores.Where(x => x.MapId == mapId && IsChallenge(x.GameType) == challenge && (!challenge || x.ChallengeId == challengeId)
                                       && (playerCount <= 0 || x.PlayerCount == playerCount)
                                       && (allowed == null || allowed.Contains(x.AccountId)))
            .Select(x => (x.AccountId, x.Score, x.Wave, x.Stars, x.PlayedOn)).ToList();

        // Games from before scores were recorded: the account's best stars on that map (solo board only).
        if (!challenge && playerCount <= 1)
        {
            var have = rows.Select(r => r.AccountId).ToHashSet();
            foreach (var a in AccountDirectory.All())
            {
                if (have.Contains(a.AccountId) || (allowed != null && !allowed.Contains(a.AccountId))) continue;
                var best = (a.Heroes?.Values ?? Enumerable.Empty<HeroRecord>())
                    .SelectMany(h => h.Maps?.Values ?? Enumerable.Empty<HeroMapRecord>())
                    .Where(mr => mr.MapGuid == mapId && (mr.HighestStars > 0 || mr.Won))
                    .OrderByDescending(mr => mr.HighestStars).FirstOrDefault();
                uint stars = best?.HighestStars ?? 0;
                if (best == null && a.StarsByMap != null && a.StarsByMap.TryGetValue(mapId, out int st) && st > 0) stars = (uint)st;
                if (best == null && stars == 0) continue;
                rows.Add((a.AccountId, 0u, 0u, stars, best?.PlayedOn ?? default));
            }
        }

        var bestPerAccount = rows.GroupBy(r => r.AccountId).Select(g => type == eLeaderboardType.ByWave
                ? g.OrderByDescending(r => r.Wave).ThenByDescending(r => r.Score).ThenBy(r => r.PlayedOn).First()
                : g.OrderByDescending(r => r.Score).ThenByDescending(r => r.Stars).ThenByDescending(r => r.Wave).ThenBy(r => r.PlayedOn).First());
        var ordered = type == eLeaderboardType.ByWave
            ? bestPerAccount.OrderByDescending(r => r.Wave).ThenByDescending(r => r.Score).ThenBy(r => r.PlayedOn)
            : bestPerAccount.OrderByDescending(r => r.Score).ThenByDescending(r => r.Stars).ThenByDescending(r => r.Wave).ThenBy(r => r.PlayedOn);
        uint rank = 0;
        return ordered.Select(r =>
        {
            var e = Entry(r.AccountId, r.Score, r.Wave, r.Stars, r.PlayedOn);
            e.Rank = ++rank;
            return e;
        }).ToList();
    }

    private static PacketChallenge Challenge(int weeksAgo)
    {
        try
        {
            if (weeksAgo == 0) return MatchAccountBridge.ActiveChallenge?.Invoke() ?? ConfigData.BuildActiveChallenge(DateTime.UtcNow);
            return ConfigData.BuildActiveChallenge(DateTime.UtcNow.AddDays(-7 * weeksAgo));
        }
        catch { return null; }
    }

    // The player's own entry on a weekly challenge board (profile page "weekly challenge" carousel).
    private static (eLeaderboardOperationResult, LeaderboardPlayerInfoForNetwork) MyChallengeEntry(ClientSession s, PacketChallenge c, ushort playerCount)
    {
        var empty = new LeaderboardPlayerInfoForNetwork { Username = s.Account?.Name ?? string.Empty };
        if (c == null) return (eLeaderboardOperationResult.ActiveChallengeNotFound, empty);
        var board = MapBoard(c.GameMapID, eLeaderboardType.ByScore, playerCount, c.ChallengeID, null);
        var mine = board.FirstOrDefault(e => e.AccountSUID == s.Account.AccountId);
        if (mine == null && playerCount != 0) mine = MapBoard(c.GameMapID, eLeaderboardType.ByScore, 0, c.ChallengeID, null).FirstOrDefault(e => e.AccountSUID == s.Account.AccountId);
        if (mine == null && s.Account.Challenges != null && s.Account.Challenges.TryGetValue(c.ChallengeID, out var rec) && rec.Stars > 0)
            mine = Entry(s.Account.AccountId, 0, 0, (uint)rec.Stars, default);   // played before scores were recorded (unranked)
        return mine == null ? (eLeaderboardOperationResult.NoPlayerEntryFoundForFilter, empty) : (eLeaderboardOperationResult.Success, mine);
    }

    // ------------------------------------------------------------------ keystone

    private static List<KeystonePlayerInfoForNetwork> KeystoneBoard(ulong bucketId, HashSet<ulong> allowed)
    {
        var best = new Dictionary<ulong, (int Level, ulong Score)>();
        void Offer(ulong acct, int level, ulong score)
        {
            if (allowed != null && !allowed.Contains(acct)) return;
            if (!best.TryGetValue(acct, out var b) || level > b.Level || (level == b.Level && score > b.Score)) best[acct] = (level, score);
        }
        foreach (var r in D.KeystoneScores.Where(x => x.BucketId == bucketId)) Offer(r.AccountId, r.Level, r.RunningScore);
        foreach (var a in AccountDirectory.All())
            foreach (var k in a.Keystones ?? new List<KeystoneRecord>())
                if (BucketOf(k) == bucketId && (k.RunningScore > 0 || k.Level > 1)) Offer(a.AccountId, k.Level, k.RunningScore);
        uint rank = 0;
        return best.OrderByDescending(kv => kv.Value.Level).ThenByDescending(kv => kv.Value.Score).Select(kv =>
        {
            var (_, gname, gtag) = SocialStore.GuildInfo(kv.Key);
            return new KeystonePlayerInfoForNetwork
            {
                AccountSUID = kv.Key, BucketID = bucketId, Username = AccountDirectory.NameOf(kv.Key), GuildTag = gtag, GuildName = gname,
                Level = (uint)Math.Max(0, kv.Value.Level), RunningScore = kv.Value.Score, Rank = ++rank,
            };
        }).ToList();
    }

    // ------------------------------------------------------------------ sabotage

    private static readonly eGameType[] SabotageTypes = { eGameType.MatchmadeSabotage, eGameType.DirectSabotage };

    private static MmrRecord SabotageMmr(PlayerAccount a) =>
        a?.Mmr == null ? null : SabotageTypes.Select(t => a.Mmr.TryGetValue(t, out var r) ? r : null).FirstOrDefault(r => r != null);

    private static bool PlayedSabotage(PlayerAccount a) =>
        SabotageMmr(a) != null || (a?.Stats != null && a.Stats.SiegeGames > 0) ||
        D.Scores.Any(x => x.AccountId == a.AccountId && SabotageTypes.Contains(x.GameType));

    private static List<SabotagePlayerInfoForNetwork> SabotagePlayers(HashSet<ulong> allowed) =>
        AccountDirectory.All().Where(a => (allowed == null || allowed.Contains(a.AccountId)) && PlayedSabotage(a))
            .Select(a =>
            {
                var (_, gname, gtag) = SocialStore.GuildInfo(a.AccountId);
                return new SabotagePlayerInfoForNetwork { AccountSUID = a.AccountId, PlayerName = a.Name ?? "Player", GuildName = gname, GuildTag = gtag, MMRValue = SabotageMmr(a)?.Mmr ?? 1500 };
            })
            .OrderByDescending(p => p.MMRValue).ThenBy(p => p.PlayerName).ToList();

    private static List<SabotageGuildInfoForNetwork> SabotageGuilds() =>
        D.Guilds.Values.Select(g =>
        {
            var vals = g.Members.Keys.Select(AccountDirectory.Get).Where(PlayedSabotage).Select(a => SabotageMmr(a)?.Mmr ?? 1500).ToList();
            return vals.Count == 0 ? null : new SabotageGuildInfoForNetwork { GuildID = g.Id, GuildName = g.Name, GuildTag = g.Tag, MMRValue = vals.Average() };
        }).Where(x => x != null).OrderByDescending(x => x.MMRValue).ToList();

    // ------------------------------------------------------------------ handlers

    public static void Register()
    {
        ClientSession.OnSocial<RequestLeaderboardInfo>((s, m) =>
        {
            var board = MapBoard(m.MapID, m.LeaderboardType, m.PlayerCount, 0, Allowed(s, m.Filter));
            var (st, page) = Page(board, m.SearchType, m.PlayerName, e => e.Username);
            s.SafeSend(new ResponseLeaderboardInfo { Status = st, PlayerList = page }, m);
        });

        ClientSession.OnSocial<RequestChallengeLeaderboardInfo>((s, m) =>
        {
            var c = Challenge(0);
            ulong challengeId = c?.ChallengeID ?? 0;
            // The challenge page shows the current week's board for the challenge map.
            var board = challengeId == 0 ? new List<LeaderboardPlayerInfoForNetwork>()
                : MapBoard(m.MapID != 0 ? m.MapID : c.GameMapID, eLeaderboardType.ByScore, m.PlayerCount, challengeId, Allowed(s, m.Filter));
            var (st, page) = Page(board, m.SearchType, m.PlayerName, e => e.Username);
            s.SafeSend(new ResponseChallengeLeaderboardInfo { Status = challengeId == 0 ? eLeaderboardOperationResult.ActiveChallengeNotFound : st, PlayerList = page }, m);
        });

        ClientSession.OnSocial<RequestCurrentChallengeLeaderboardInfo>((s, m) =>
        {
            var c = Challenge(0);
            var (st, entry) = MyChallengeEntry(s, c, m.PlayerCount);
            s.SafeSend(new ResponseCurrentChallengeLeaderboardInfo { Status = st, Player = entry, CurrentChallengeDefinition = c ?? new PacketChallenge() }, m);
        });

        ClientSession.OnSocial<RequestPreviousChallengeLeaderboardInfo>((s, m) =>
        {
            var c = Challenge(1);
            var (st, entry) = MyChallengeEntry(s, c, m.PlayerCount);
            s.SafeSend(new ResponsePreviousChallengeLeaderboardInfo
            {
                Status = c == null ? eLeaderboardOperationResult.PreviousChallengeNotFound : st, Player = entry, PreviousChallengeDefinition = c ?? new PacketChallenge(),
            }, m);
        });

        ClientSession.OnSocial<RequestKeystoneLeaderboardInfo>((s, m) =>
        {
            var board = KeystoneBoard(m.BucketID, Allowed(s, m.Filter));
            var (st, page) = Page(board, m.SearchType, m.PlayerName, e => e.Username);
            s.SafeSend(new ResponseKeystoneLeaderboardInfo { Status = st, PlayerList = page }, m);
        });

        // Sent by the game side in the live service; also accepted from a menu so a hook can report keystone runs.
        ClientSession.OnSocial<RequestUpdatePlayerKeystoneLeaderboardInfo>((s, m) =>
        {
            ulong acct = m.AccountSUID != 0 ? m.AccountSUID : s.Account.AccountId;
            ulong bucket = m.BucketID;
            if (bucket == 0)
            {
                var k = AccountDirectory.Get(acct)?.Keystones?.FirstOrDefault(x => x.Id == m.KeystoneID);
                if (k != null) bucket = BucketOf(k);
            }
            RecordKeystone(acct, bucket, m.Level, m.RunningScore);
            SocialStore.Save();
        });

        ClientSession.OnSocial<RequestSabotagePlayerInfo>((s, m) =>
        {
            var board = SabotagePlayers(Allowed(s, m.Filter));
            var (st, page) = Page(board, m.SearchType, s.Account.Name, p => p.PlayerName);
            s.SafeSend(new ResponseSabotagePlayerInfo { Status = st, PlayerList = page }, m);
        });

        ClientSession.OnSocial<RequestSabotageGuildInfo>((s, m) =>
        {
            var board = SabotageGuilds();
            var myGuild = SocialStore.GuildOf(s.Account.AccountId);
            var (st, page) = m.SearchType == eLeaderboardSearchType.Player && myGuild == null
                ? (eLeaderboardOperationResult.GuildNotFound, new List<SabotageGuildInfoForNetwork>())
                : Page(board, m.SearchType, myGuild?.Name, g => g.GuildName);
            s.SafeSend(new ResponseSabotageGuildInfo { Status = st, GuildList = page }, m);
        });
    }
}
