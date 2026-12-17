using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using NetworkProtocols;

namespace OmduServer;

// What the game side reports (POST /match/result). Every field optional; matchId or joinKey identifies the match.
// Parsing is lenient (LenientJson): numbers may arrive negative, fractional or quoted and are clamped, so a stray
// value from the game can never make the server reject (and the hook drop) a finished match.
public sealed class MatchReport
{
    public string MatchId { get; set; }
    public int JoinKey { get; set; }
    public bool Victory { get; set; }
    public bool Cancelled { get; set; }
    public uint Wave { get; set; }                 // waves cleared (GRI.WaveCount - 1)
    public uint Score { get; set; }                // GRI.TotalDynamicScore
    public uint Stars { get; set; }                // GRI.GetSurvivalStarRating(false)
    public ulong DurationSeconds { get; set; }         // whole match (hook: since RGameState.InGame began)
    public ulong FirstWaveSeconds { get; set; }        // since the first wave launched (0: unknown); the par-time clock
    public uint RiftPoints { get; set; }           // GRI.RiftPoints[0] (human team's remaining rift points)
    public uint StartingRiftPoints { get; set; }   // GRI.StartingRiftPoints
    public uint ParTimeSeconds { get; set; }       // GRI.ParTimeForStar (informational)
    public uint GameEndingWave { get; set; }       // GRI.GameEndingWave (informational)
    public uint SabotageSide { get; set; }         // Sabotage: the lobby team whose world reports (victory = that team won)
    public List<MatchReportPlayer> Players { get; set; } = new();
    public string Source { get; set; } = "hook";
}

public sealed class MatchReportPlayer
{
    public int JoinKey { get; set; }
    public string Name { get; set; }
    public uint Kills { get; set; }                // PRI.MinionKills (enemies killed)
    public uint PlayerKills { get; set; }          // PRI.Kills (Sabotage: enemy heroes)
    public uint Deaths { get; set; }
    public uint Assists { get; set; }
    public uint Score { get; set; }                // int(PRI.ContributionScore)
    public uint TrapKills { get; set; }
    public uint CoinEarned { get; set; }           // PRI.TotalCoin
    public uint DamageDealt { get; set; }          // Player + Mob + Misc damage dealt
    public uint TrapDamage { get; set; }
    public uint BestCombo { get; set; }
    public uint Combos { get; set; }               // PRI.CombosEarned
    public uint ComboCoinEarned { get; set; }
    public uint TrapsBuilt { get; set; }
    public uint TrapsSold { get; set; }
    public uint PeakTraps { get; set; }
    public uint ShotsFired { get; set; }
    public uint ShotsHit { get; set; }
    public uint MeleeSwings { get; set; }
    public uint MeleeHits { get; set; }
    public uint HealingDone { get; set; }
    public uint DamageTaken { get; set; }
    public uint DamageTakenActual { get; set; }
    public uint DamageMitigated { get; set; }
    public uint PrimaryAbilityUses { get; set; }
    public uint SecondaryAbilityUses { get; set; }
}

// Collects match results and turns them into what the menu's post-game flow waits for:
// DataGameResults + PlayerAwardNotification (RHeroSelectPageMgr3.GotoPostGameifReady needs both, in any order).
// Sources, best first: the game hook (HTTP), the UE3 log (regexes), "the host game went away" (hook heartbeat
// stopped, or SpitfireGame.exe vanished on this PC) -> FallbackResultOnExit.
public static class MatchResults
{
    private sealed class Active
    {
        public Lobby Lobby;
        public Process Dedicated;
        public bool SawGame;
        public DateTime LastSeen;
        public DateTime? LastBeat;   // last GET /match/alive from the host's hook (null: that hook does not send any)
    }

    private static readonly Dictionary<Guid, Active> _active = new();
    private static int _started;
    private static Timer _watcher;

    public static void Register(Lobby lobby, Process dedicated)
    {
        _active[lobby.GameStateId] = new Active { Lobby = lobby, Dedicated = dedicated, LastSeen = DateTime.UtcNow };
        StartServices();
    }

    public static void Forget(Lobby lobby)
    {
        if (lobby.GameStateId == Guid.Empty || !_active.Remove(lobby.GameStateId, out var a)) return;
        try { if (a.Dedicated is { HasExited: false }) a.Dedicated.Kill(); } catch { }
    }

    // matchId wins; else the active match holding joinKey; the newest active match only when the caller gave neither
    // (manual /match/finish from a browser). A matchId or key that names no active match finds nothing, so a late or
    // repeated report can never finish somebody else's game.
    private static Lobby Find(string matchId, int joinKey)
    {
        if (!string.IsNullOrEmpty(matchId) && Guid.TryParse(matchId, out Guid g))
        {
            if (_active.TryGetValue(g, out var a)) return a.Lobby;
            if (joinKey == 0) return null;
        }
        if (joinKey != 0) return _active.Values.Select(x => x.Lobby).FirstOrDefault(l => l.Members.Any(m => m.JoinKey == joinKey));
        if (!string.IsNullOrEmpty(matchId)) return null;
        return _active.Values.OrderByDescending(x => x.Lobby.LaunchedAt).Select(x => x.Lobby).FirstOrDefault();
    }

    // ---- finishing a match ----

    public static void Finish(Lobby lobby, MatchReport report)   // caller holds MatchState.Sync
    {
        if (lobby == null || lobby.ResultsSent) return;
        lobby.ResultsSent = true;
        report.Players ??= new List<MatchReportPlayer>();
        ulong duration = CompletionSeconds(report, lobby);
        if (AlignClockWithGame(lobby, report, duration) is ulong aligned)
        {
            Log.Info($"[match] stars: the game's own clock decided the par star ({report.Stars} stars); completion time {duration}s -> {aligned}s so the post-game rows agree");
            duration = aligned;
            report.FirstWaveSeconds = aligned;   // GameLengthInSeconds reads it through CompletionSeconds
        }
        report.Stars = ComputeStars(lobby, report, duration);
        Log.Info($"[match] {lobby.GameStateId:N} finished via {report.Source}: victory={report.Victory} cancelled={report.Cancelled} wave={report.Wave} " +
                 $"stars={report.Stars} rift={report.RiftPoints}/{report.StartingRiftPoints} ({duration}s)");

        Dictionary<LobbyMember, DataPlayerStats> stats;
        try { stats = lobby.Members.ToDictionary(m => m, m => BuildPlayerStats(lobby, m, report)); }
        catch (Exception ex)
        {
            Log.Warn($"[match] building player stats failed: {ex}");
            stats = lobby.Members.ToDictionary(m => m, m => new DataPlayerStats { Name = m.Net.Name, IsBot = m.IsBot, CharacterGUID = m.Net.SelectedCharacter });
        }
        MarkBestOf(stats.Values.ToList());

        // Apply every human's rewards first (their XP/skulls show in everybody's stats rows), then send.
        var outcomes = new List<(LobbyMember m, MatchOutcome o, PlayerAwardNotification award)>();
        foreach (var m in lobby.Humans.ToList())
        {
            var outcome = new MatchOutcome
            {
                MatchId = lobby.GameStateId,
                LobbyId = lobby.Id,
                MapId = lobby.MapId,
                UMap = lobby.Map?.UMap,
                GameType = lobby.Type,
                Victory = MatchSabotage.Won(lobby, report, m) && !report.Cancelled,
                Cancelled = report.Cancelled,
                WaveReached = report.Wave,
                Score = report.Score,
                Stars = report.Stars,
                DurationSeconds = duration,
                StartingRiftPoints = report.StartingRiftPoints,
                RemainingRiftPoints = report.RiftPoints,
                HeroGuid = m.Net.SelectedCharacter,
                DeckGuid = m.Net.SelectedDeckGUID,
                PartySize = lobby.Humans.Count(),
                Kills = stats[m].PlayerKills + stats[m].MinionKills,
                Deaths = stats[m].PlayerDeaths,
                CoinEarned = stats[m].CoinEarned,
                Source = report.Source,
                Stats = stats[m],
            };
            PlayerAwardNotification award = null;
            try
            {
                award = outcome.Cancelled ? null : MatchAccountBridge.ApplyResult(m.Session, outcome, lobby);
                award ??= DefaultAward(m.Session, outcome);
                award.GameStateID = lobby.GameStateId;
                award.Items ??= new List<BaseAwardItem>();
                stats[m].ExperiencePointsGained = (uint)award.Items.SelectMany(i => i.Awards ?? new List<BaseAwardEntry>()).Where(e => e.HardAwardType == HardAwardTypes.XP).Sum(e => (long)e.Quantity);
                stats[m].SoftCurrencyWon = (uint)award.Items.SelectMany(i => i.Awards ?? new List<BaseAwardEntry>()).Where(e => e.HardAwardType == HardAwardTypes.Skulls).Sum(e => (long)e.Quantity);
                LeaderboardSystem.RecordMatch(m.Session, outcome, lobby, award);   // leaderboards + guild points
            }
            catch (Exception ex)
            {
                Log.Warn($"[match] rewards for {m.Net.Name} failed: {ex}");
                award ??= DefaultAward(m.Session, outcome);
                award.GameStateID = lobby.GameStateId;
            }
            outcomes.Add((m, outcome, award));
        }
        // The menu only leaves its "game running" page once BOTH packets arrived (any order); never skip one.
        foreach (var (m, outcome, award) in outcomes)
        {
            DataGameResults results;
            try { results = BuildGameResults(outcome, lobby, stats, m); }
            catch (Exception ex)
            {
                Log.Warn($"[match] building results for {m.Net.Name} failed: {ex}");
                results = BuildGameResults(outcome, null);
            }
            m.Session.SafeSend(results);
            m.Session.SafeSend(award);
        }
        LobbyManager.SetState(lobby, eLobbyState.LobbyState_Game_PostGame);
        Forget(lobby);
    }

    // DataGameResults.GameLengthInSeconds ("COMPLETION TIME" on the map summary panel, and the clock its par-time row
    // compares with GameMap.NormalParTime). The game rates its par star on GetTimeInGameFromFirstWave, so the hook's
    // first-wave clock is used when it sent one; else the whole match; else the time since launch.
    public static ulong CompletionSeconds(MatchReport report, Lobby lobby) =>
        report.FirstWaveSeconds != 0 ? report.FirstWaveSeconds
        : report.DurationSeconds != 0 ? report.DurationSeconds
        : lobby == null ? 0 : (ulong)Math.Max(0, (DateTime.UtcNow - lobby.LaunchedAt).TotalSeconds);

    // Survival victory with known rift points: rated exactly like the menu's MapSummaryData rows (match won, >=40%,
    // >=75%, 100% rift points left, completion time <= the map's par with rift points left, all in float like the
    // client), so the stars, "RIFT POINTS REMAINING" and the ticked rows always agree. The game's own rating
    // (GetSurvivalStarRating) uses the same thresholds but the par it was given: offline (no ServerManager)
    // RGameState sets SetStarRatingInfo(false, 300, ..) whatever the map's par, so it is only kept when the rift
    // points are unknown. Endless: offline the game always reports 5 stars: rate it here from waves cleared and the
    // map's thresholds (stars = number of thresholds <= WaveCount-1, RGameReplicationInfo.GetSurvivalStarRating).
    public static uint ComputeStars(Lobby lobby, MatchReport report) => ComputeStars(lobby, report, CompletionSeconds(report, null));

    public static uint ComputeStars(Lobby lobby, MatchReport report, ulong completionSeconds)
    {
        if (report.Cancelled) return 0;
        var map = lobby?.Map;
        bool endless = lobby?.Type == eGameType.PVERift || map?.Type == eMapGameType.MapGameType_Rift;
        if (endless)
        {
            int[] th = map?.EndlessThresholds is { Length: > 0 } t ? t : new[] { 5, 10, 15, 20, 25 };
            return (uint)Math.Min(5, th.Count(x => x > 0 && x <= report.Wave));
        }
        if (!report.Victory) return 0;   // a lost survival match keeps no rift points: no stars (the game agrees)
        if (report.StartingRiftPoints > 0 && report.RiftPoints > 0)
        {
            uint stars = MenuStarRating(report.RiftPoints, report.StartingRiftPoints, completionSeconds, map?.ParTimeSeconds ?? 0);
            if (report.Stars > 0 && report.Stars != stars)
                Log.Info($"[match] stars: game rated {report.Stars} (its par {report.ParTimeSeconds}s), post-game rows give {stars} " +
                         $"(rift {report.RiftPoints}/{report.StartingRiftPoints}, {completionSeconds}s, map par {map?.ParTimeSeconds ?? 0}s); using {stars}");
            return stars;
        }
        if (report.Stars > 0) return Math.Min(report.Stars, 5u);
        return 1;   // won, rift points unknown: only the "match won" row can be shown as met
    }

    // Live rated a survival match on the game server (GetSurvivalStarRating: useTime = int(GetTimeInGameFromFirstWave())
    // <= ParTimeForStar). The hook's first-wave clock is a wall-clock approximation that can be a second off, so when
    // the game was given the map's real par its par-star verdict wins: the completion time is nudged to the par (or
    // one second past it) so "COMPLETION TIME", the ticked rows and the stars all match what the game decided.
    public static ulong? AlignClockWithGame(Lobby lobby, MatchReport report, ulong seconds)
    {
        var map = lobby?.Map;
        if (report.Cancelled || !report.Victory || map == null || map.Type == eMapGameType.MapGameType_Rift || lobby.Type == eGameType.PVERift) return null;
        ulong par = map.ParTimeSeconds;
        if (par == 0 || report.ParTimeSeconds != par || report.Stars == 0 || report.StartingRiftPoints == 0 || report.RiftPoints == 0) return null;
        uint withoutTime = MenuStarRating(report.RiftPoints, report.StartingRiftPoints, seconds, 0);
        long gameTimeStar = (long)report.Stars - withoutTime;
        if (gameTimeStar == 1 && seconds > par) return par;
        if (gameTimeStar == 0 && seconds <= par) return par + 1;
        return null;
    }

    // MapSummaryData (client) star rows for a won survival match, same float arithmetic.
    public static uint MenuStarRating(uint remaining, uint starting, ulong seconds, ulong parSeconds)
    {
        if (starting == 0) return 1;
        float frac = (float)remaining / (float)starting;
        uint stars = 1;                       // PostGameRewardPage2_MatchWon
        if (frac >= 0.4f) stars++;            // RiftFractionals { 0.4f, 0.75f }
        if (frac >= 0.75f) stars++;
        if (frac >= 1f) stars++;              // PostGameRewardPage2_AllRiftPointsRemaining
        if (parSeconds > 0 && seconds <= parSeconds && frac > 0f) stars++;   // PostGameRewardPage2_ParCompletionTime
        return stars;
    }

    private static PlayerAwardNotification DefaultAward(ClientSession s, MatchOutcome o)
    {
        uint level = s != null ? MatchAccountBridge.GetLevel(s) : 1;
        uint xp = s?.Account?.Xp ?? 0;
        return new PlayerAwardNotification
        {
            RewardPercentage = 100,
            StartingLevel = level,
            EndingLevel = level,
            StartingXP = xp,
            EndingXP = xp,
            ShowPostGameRewards = !o.Cancelled,
        };
    }

    private static DataPlayerStats BuildPlayerStats(Lobby lobby, LobbyMember m, MatchReport report)
    {
        var p = report.Players?.FirstOrDefault(x => x != null && x.JoinKey != 0 && x.JoinKey == m.JoinKey)
                ?? report.Players?.FirstOrDefault(x => x != null && !string.IsNullOrEmpty(x.Name) && x.Name == m.Net.Name);
        return new DataPlayerStats
        {
            Name = m.Net.Name ?? string.Empty,
            GuildID = m.Net.GuildID,
            GuildTag = m.Net.GuildTag ?? string.Empty,
            GuildName = m.Net.GuildName ?? string.Empty,
            PlayerID = m.Net.MemberID,
            IsBot = m.IsBot,
            CharacterGUID = m.Net.SelectedCharacter,
            PlayerLevel = m.Net.Level,
            SelectedPlayerSkin = m.Net.SelectedPlayerSkin,
            SelectedAvatar = m.Net.Avatar,
            SelectedBadge = m.Net.Badge,
            SelectedBackground = m.Net.Background,
            SelectedTitle = m.Net.Title,
            PlayerBoosts = m.Net.PlayerBoosts?.ToList() ?? new List<PlayerBoostStatus>(),
            PlayerKills = p?.PlayerKills ?? 0,
            MinionKills = p?.Kills ?? 0,
            PlayerDeaths = p?.Deaths ?? 0,
            Assists = p?.Assists ?? 0,
            Score = p?.Score ?? (m.IsBot ? 0 : report.Score),
            TrapKills = p?.TrapKills ?? 0,
            CoinEarned = p?.CoinEarned ?? 0,
            ComboCoinEarned = p?.ComboCoinEarned ?? 0,
            TotalDamageDealt = p?.DamageDealt ?? 0,
            ActualTotalDamageDealt = p?.DamageDealt ?? 0,
            DamageDealtMobs = p?.DamageDealt ?? 0,
            PlayerTrapDamage = p?.TrapDamage ?? 0,
            PlayerBestCombo = p?.BestCombo ?? 0,
            PlayerCombos = p?.Combos ?? 0,
            TrapsBuilt = p?.TrapsBuilt ?? 0,
            TrapsSold = p?.TrapsSold ?? 0,
            PeakGlyphs = p?.PeakTraps ?? 0,
            ShotsFired = p?.ShotsFired ?? 0,
            ShotsHit = p?.ShotsHit ?? 0,
            MeleeSwings = p?.MeleeSwings ?? 0,
            MeleeHits = p?.MeleeHits ?? 0,
            PlayerHealingDone = p?.HealingDone ?? 0,
            PlayerDamageTaken = p?.DamageTaken ?? 0,
            PlayerDamageTakenActual = p?.DamageTakenActual ?? 0,
            DamageMitigated = p?.DamageMitigated ?? 0,
            PrimaryAbilityUsed = p?.PrimaryAbilityUses ?? 0,
            SecondaryAbilityUsed = p?.SecondaryAbilityUses ?? 0,
            PlayerBattleLevel = m.Net.Level,
        };
    }

    // UIPostGamePlayerSlot shows a badge for the best player in each of these (only when someone did any).
    private static void MarkBestOf(List<DataPlayerStats> all)
    {
        void Best(Func<DataPlayerStats, uint> f, Action<DataPlayerStats> set)
        {
            var top = all.Where(x => f(x) > 0).OrderByDescending(f).FirstOrDefault();
            if (top != null) set(top);
        }
        Best(x => x.TotalDamageDealt, x => x.MostDamageCaused = true);
        Best(x => x.PlayerDamageTaken, x => x.MostDamageTaken = true);
        Best(x => x.PlayerHealingDone, x => x.MostHealingDone = true);
        Best(x => x.PlayerTrapDamage, x => x.MostTrapDamageCaused = true);
    }

    // RPostGameRewardDataSource / RPostGameStatsPage2Mgr index TeamStats[0] and [1] and look for the local player by
    // name in one of them; MapSummaryData reads StartingRiftPoints and the player's team RemainingRiftPoints.
    public static DataGameResults BuildGameResults(MatchOutcome o, Lobby lobby, Dictionary<LobbyMember, DataPlayerStats> stats = null, LobbyMember me = null)
    {
        var mapType = lobby?.Map?.Type ?? MatchMaps.MapTypeFor(o.GameType);
        var results = new DataGameResults
        {
            Winner = o.Victory,
            GameLengthInSeconds = o.DurationSeconds,
            PVEMaxWaveReached = o.WaveReached,
            PVEScore = o.Score,
            StarsEarned = o.Stars,
            StartingRiftPoints = o.StartingRiftPoints,
            GameWasCancelled = o.Cancelled,
            GameMapID = o.MapId,
            GameType = o.GameType,
            // MapSummaryData (stars, rift points, waves, par time): every finished star-rated PvE match. Never for
            // Sabotage (the client ignores it there) or a cancelled game (nothing was rated).
            DisplayStarResults = !o.Cancelled && mapType is eMapGameType.MapGameType_Survival or eMapGameType.MapGameType_Rift or eMapGameType.MapGameType_Challenge,
        };
        var mine = new DataTeamStats { IsWinner = o.Victory, RemainingRiftPoints = o.Victory ? o.RemainingRiftPoints : 0 };
        var foes = new DataTeamStats { IsWinner = !o.Victory && !o.Cancelled && lobby != null && lobby.IsSabotage };
        if (lobby != null)
        {
            uint myTeam = me?.Net.Team ?? 1;
            foreach (var m in lobby.Members)
            {
                var ps = stats != null && stats.TryGetValue(m, out var s) ? s : new DataPlayerStats { Name = m.Net.Name, IsBot = m.IsBot, CharacterGUID = m.Net.SelectedCharacter };
                (m.Net.Team == myTeam || m.Net.Team == 0 ? mine : foes).PlayerStats.Add(ps);
            }
        }
        else if (o.Stats != null)
        {
            mine.PlayerStats.Add(o.Stats);
        }
        foreach (var t in new[] { mine, foes }) FillTeamTotals(t);
        results.TeamStats = new List<DataTeamStats> { mine, foes };
        return results;
    }

    private static void FillTeamTotals(DataTeamStats t)
    {
        var ps = t.PlayerStats;
        t.PlayerKills = (uint)ps.Sum(p => (long)p.PlayerKills);
        t.MinionKills = (uint)ps.Sum(p => (long)p.MinionKills);
        t.PlayerDeaths = (uint)ps.Sum(p => (long)p.PlayerDeaths);
        t.TotalAssists = (int)ps.Sum(p => (long)p.Assists);
        t.TeamCoinEarned = (int)ps.Sum(p => (long)p.CoinEarned);
        t.ComboCoinEarned = (int)ps.Sum(p => (long)p.ComboCoinEarned);
        t.TeamTrapKills = (int)ps.Sum(p => (long)p.TrapKills);
        t.TeamCombosEarned = (int)ps.Sum(p => (long)p.PlayerCombos);
        t.TeamBestCombo = ps.Count == 0 ? 0 : (int)ps.Max(p => p.PlayerBestCombo);
        t.TeamContributionScore = (uint)ps.Sum(p => (long)p.Score);
    }

    // ---- background services: HTTP endpoint for the hook, host watchdog ----

    public static void StartServices()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        ConfigPackets.StartWarmUp();   // not match related: the login config packets, built before the first client
        var cfg = MatchConfig.Current;
        if (cfg.ResultsPort > 0) _ = Task.Run(() => RunHttp(cfg.ResultsPort));
        _watcher = new Timer(_ => Watch(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1));
    }

    // Records a heartbeat from the host's hook (GET /match/alive). Returns false for an unknown/finished match.
    public static bool Heartbeat(string matchId, int joinKey, uint sabotageSide = 0)   // caller holds MatchState.Sync
    {
        var lobby = Find(matchId, joinKey);
        if (lobby == null || lobby.ResultsSent || !_active.TryGetValue(lobby.GameStateId, out var a)) return false;
        // Sabotage: the other team's world beats too, but the match lives and dies with the host's game.
        if (lobby.Sabotage is { } link && sabotageSide != 0 && sabotageSide == link.OpponentSide)
        {
            link.OpponentBeat = DateTime.UtcNow;
            return true;
        }
        a.LastBeat = DateTime.UtcNow;
        return true;
    }

    // A match whose host game is gone without a result must still end, or the menu sits on "game running" and then
    // offers to "rejoin" a game that no longer exists (RHeroSelectPageMgr3.DoRejoinTask: 15 s after the game exits,
    // CanJoinGame() is true while the lobby is InGame). Two detectors:
    //  * heartbeat (any platform, server anywhere): the host hook's GET /match/alive calls stopped;
    //  * process (Windows, server on the game PC, hooks without heartbeat): no SpitfireGame.exe for 3 s.
    private static void Watch()
    {
        try
        {
            lock (MatchState.Sync)
            {
                if (_active.Count == 0) return;
                var cfg = MatchConfig.Current;
                var now = DateTime.UtcNow;
                Process[] procs = null;
                foreach (var a in _active.Values.ToList())
                {
                    if (a.Lobby.ResultsSent) continue;
                    string why = null;
                    bool watchProcess = cfg.WatchGameProcess && OperatingSystem.IsWindows();
                    TimeSpan? goneFor = null;   // a game ran on this PC and no SpitfireGame.exe is left since
                    if (watchProcess)
                    {
                        procs ??= Process.GetProcessesByName("SpitfireGame");
                        int dedicatedPid = a.Dedicated is { HasExited: false } ? a.Dedicated.Id : -1;
                        if (procs.Any(p => p.Id != dedicatedPid))
                        {
                            a.SawGame = true;
                            a.LastSeen = now;
                        }
                        else if (a.SawGame) goneFor = now - a.LastSeen;
                    }
                    if (a.LastBeat is DateTime beat)
                    {
                        // The heartbeat is authoritative when the hook sends one (another player's game on this PC
                        // may come and go while the host keeps running).
                        if (cfg.HostHeartbeatTimeoutSeconds > 0 && now - beat > TimeSpan.FromSeconds(cfg.HostHeartbeatTimeoutSeconds))
                            why = $"host-lost ({(int)(now - beat).TotalSeconds}s without heartbeat)";
                        // The host's game runs on this PC, no game process is left and the heartbeat has stopped too
                        // (it beats every 2 s): finish now instead of after the full timeout, so a player who quits
                        // mid-match is not kept ~10 s on the post-game screen.
                        else if (goneFor > TimeSpan.Zero && now - beat > TimeSpan.FromSeconds(3) && MatchHost.ListenHostOnThisPc(a.Lobby))
                            why = "host-lost (game process exited)";
                    }
                    else if (goneFor > TimeSpan.FromSeconds(3))
                        why = "process-exit";
                    if (why == null) continue;
                    Log.Warn($"[match] {a.Lobby.GameStateId:N}: game ended without a result ({why}); using {cfg.FallbackResultOnExit}");
                    var report = ScrapeLog(cfg) ?? FallbackReport(cfg, why.StartsWith("host-lost") ? "host-lost" : "process-exit");
                    Finish(a.Lobby, report);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] watcher: {ex.Message}");
        }
    }

    private static MatchReport FallbackReport(MatchConfig cfg, string source) => new()
    {
        Victory = cfg.FallbackResultOnExit == MatchFallbackResult.Victory,
        Cancelled = cfg.FallbackResultOnExit == MatchFallbackResult.Cancelled,
        Source = source,
    };

    // Optional: derive the outcome from the UE3 log with user-supplied regexes (what the game logs is not known yet).
    private static MatchReport ScrapeLog(MatchConfig cfg)
    {
        if (string.IsNullOrEmpty(cfg.LogVictoryRegex) && string.IsNullOrEmpty(cfg.LogDefeatRegex)) return null;
        try
        {
            string path = cfg.ResolveLaunchLogPath();
            if (!File.Exists(path)) return null;
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(Math.Max(0, fs.Length - 4 * 1024 * 1024), SeekOrigin.Begin);
                text = new StreamReader(fs).ReadToEnd();
            }
            bool victory = !string.IsNullOrEmpty(cfg.LogVictoryRegex) && Regex.IsMatch(text, cfg.LogVictoryRegex);
            bool defeat = !string.IsNullOrEmpty(cfg.LogDefeatRegex) && Regex.IsMatch(text, cfg.LogDefeatRegex);
            if (!victory && !defeat) return null;
            uint wave = 0;
            if (!string.IsNullOrEmpty(cfg.LogWaveRegex))
            {
                var last = Regex.Matches(text, cfg.LogWaveRegex).LastOrDefault();
                if (last is { Groups.Count: > 1 }) uint.TryParse(last.Groups[1].Value, out wave);
            }
            return new MatchReport { Victory = victory && !defeat, Wave = wave, Source = "log" };
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] reading game log failed: {ex.Message}");
            return null;
        }
    }

    private static async Task RunHttp(int port)
    {
        TcpListener listener;
        try
        {
            // Same interface(s) as the menu ports: a host PC on the LAN/VPN must reach /match/config and /match/result.
            var bind = Program.BindAddress ?? IPAddress.Loopback;
            listener = new TcpListener(bind, port);
            listener.Start();
            Log.Info($"[match] results endpoint on http://{bind}:{port}/match");
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] cannot listen on {port}: {ex.Message}");
            return;
        }
        while (true)
        {
            var client = await listener.AcceptTcpClientAsync();
            _ = Task.Run(() => HandleHttp(client));
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        AllowTrailingCommas = true,
        Converters = { new LenientUInt(), new LenientULong(), new LenientInt(), new LenientBool() },
    };

    // Lenient readers for game-reported numbers: negative -> 0, fractions truncated, quoted numbers and booleans accepted.
    private static double ReadNumber(ref Utf8JsonReader r) => r.TokenType switch
    {
        JsonTokenType.Number => r.TryGetDouble(out double d) ? d : 0,
        JsonTokenType.String => double.TryParse(r.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d) ? d : 0,
        JsonTokenType.True => 1,
        _ => 0,
    };
    private static double Clamp(double v, double lo, double hi) => double.IsNaN(v) ? 0 : Math.Min(hi, Math.Max(lo, v));

    private sealed class LenientUInt : System.Text.Json.Serialization.JsonConverter<uint>
    {
        public override uint Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => (uint)Clamp(ReadNumber(ref r), 0, uint.MaxValue);
        public override void Write(Utf8JsonWriter w, uint v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }
    private sealed class LenientULong : System.Text.Json.Serialization.JsonConverter<ulong>
    {
        public override ulong Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => (ulong)Clamp(ReadNumber(ref r), 0, 1e18);
        public override void Write(Utf8JsonWriter w, ulong v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }
    private sealed class LenientInt : System.Text.Json.Serialization.JsonConverter<int>
    {
        public override int Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => (int)Clamp(ReadNumber(ref r), int.MinValue, int.MaxValue);
        public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) => w.WriteNumberValue(v);
    }
    private sealed class LenientBool : System.Text.Json.Serialization.JsonConverter<bool>
    {
        public override bool Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False or JsonTokenType.Null => false,
            JsonTokenType.String => r.GetString() is string s && (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s == "1"),
            JsonTokenType.Number => r.TryGetDouble(out double d) && d != 0,
            _ => false,
        };
        public override void Write(Utf8JsonWriter w, bool v, JsonSerializerOptions o) => w.WriteBooleanValue(v);
    }

    private static void HandleHttp(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                stream.ReadTimeout = 5000;
                var reader = new StreamReader(stream, Encoding.UTF8, false, 8192, leaveOpen: true);
                string requestLine = reader.ReadLine() ?? string.Empty;
                int contentLength = 0;
                string line;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line.Substring(15).Trim(), out contentLength);
                // Content-Length counts UTF-8 BYTES; the reader yields chars. Reading Content-Length chars blocked
                // until the 5 s timeout (and dropped the result) whenever the JSON held a non-ASCII player name.
                var body = new char[Math.Min(contentLength, 1 << 20)];
                int read = 0, bytes = 0;
                var counter = Encoding.UTF8.GetEncoder();
                while (bytes < body.Length)
                {
                    int n = reader.Read(body, read, Math.Min(body.Length - read, body.Length - bytes));
                    if (n <= 0) break;
                    bytes += counter.GetByteCount(body, read, n, flush: false);
                    read += n;
                }

                string[] parts = requestLine.Split(' ');
                string method = parts.Length > 0 ? parts[0] : "GET";
                var uri = new Uri("http://localhost" + (parts.Length > 1 ? parts[1] : "/"));
                var q = HttpUtility.ParseQueryString(uri.Query);
                int status; object payload;
                try { (status, payload) = Route(method, uri.AbsolutePath.TrimEnd('/'), q, new string(body, 0, read)); }
                catch (Exception ex)
                {
                    Log.Warn($"[match] http {requestLine}: {ex}");
                    (status, payload) = (500, new { error = ex.Message });
                }

                byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, Json));
                string head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n";
                stream.Write(Encoding.ASCII.GetBytes(head));
                stream.Write(data);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] http: {ex.Message}");
        }
    }

    private static (int, object) Route(string method, string path, System.Collections.Specialized.NameValueCollection q, string body)
    {
        lock (MatchState.Sync)
        {
            int.TryParse(q["key"] ?? q["joinKey"], out int key);
            uint.TryParse(q["side"], out uint side);   // Sabotage: which team's world is calling
            switch (path)
            {
                case "/match/active":
                    return (200, _active.Values.Select(a => Describe(a.Lobby)).ToList());

                case "/match/config":
                {
                    var lobby = Find(q["match"], key);
                    MatchHost.OnHookConfig(lobby, key);   // co-op: the host's hook is alive (MatchHost.ReleaseGuests)
                    MatchHost.OnSabotageConfig(lobby, side);
                    return lobby == null ? (404, new { error = "no such match" }) : (200, Describe(lobby, side));
                }

                case "/match/alive":
                    return Heartbeat(q["match"], key, side) ? (200, new { ok = true }) : (404, new { error = "no such match" });

                // The host's hook: its listen server is up, the other players' games may connect now.
                case "/match/listening":
                {
                    var lobby = Find(q["match"], key);
                    bool known = lobby?.Sabotage != null && side != 0 ? MatchHost.OnSabotageListening(lobby, side) : MatchHost.OnHostListening(lobby, key);
                    return known ? (200, new { ok = true }) : (404, new { error = "no such match" });
                }

                case "/match/result" when method == "POST":
                {
                    MatchReport report;
                    try { report = JsonSerializer.Deserialize<MatchReport>(string.IsNullOrWhiteSpace(body) ? "{}" : body, Json) ?? new MatchReport(); }
                    catch (Exception ex)
                    {
                        // Not retryable: answer 400 (the hook stops on any 4xx) and say why in the log.
                        Log.Warn($"[match] unreadable result report ({ex.Message}): {(body.Length > 500 ? body.Substring(0, 500) : body)}");
                        return (400, new { error = "bad report: " + ex.Message });
                    }
                    var lobby = Find(report.MatchId, report.JoinKey != 0 ? report.JoinKey : key);
                    if (lobby == null)
                    {
                        Log.Info($"[match] result for unknown or finished match {report.MatchId} (key {report.JoinKey}) ignored");
                        return (404, new { error = "no such match" });
                    }
                    if (lobby.IsSabotage) MatchSabotage.OnReport(lobby, report);
                    else Finish(lobby, report);
                    return (200, new { ok = true });
                }

                // Manual/testing: GET /match/finish?result=victory|defeat|cancel&wave=N[&match=..]
                case "/match/finish":
                {
                    var lobby = Find(q["match"], key);
                    if (lobby == null) return (404, new { error = "no active match" });
                    string r = (q["result"] ?? "victory").ToLowerInvariant();
                    uint.TryParse(q["wave"], out uint wave);
                    Finish(lobby, new MatchReport { Victory = r.StartsWith("v") || r == "win", Cancelled = r.StartsWith("c"), Wave = wave, Source = "admin" });
                    return (200, new { ok = true });
                }

                default:
                    return (404, new { error = "unknown path", paths = new[] { "/match/active", "/match/config?key=N", "/match/alive?match=ID", "POST /match/result", "/match/finish?result=victory" } });
            }
        }
    }

    // JSON view of a match for the game-side hook: everything needed to apply loadouts without ini files.
    // side: the Sabotage team whose world asks (0 = the host's world; unlinked Sabotage: everybody plays there).
    private static object Describe(Lobby l, uint side = 0)
    {
        uint world = !l.IsSabotage ? 0 : l.Sabotage == null ? HostTeam(l) : side is 1 or 2 ? side : l.Sabotage.HostSide;
        return new
        {
            matchId = l.GameStateId.ToString("N"),
            lobbyId = l.Id,
            gameType = l.Type.ToString(),
            mapId = l.MapId,
            umap = l.Map?.UMap,
            gameModeId = l.Map?.OfflineGameModeId ?? 1,
            suggestedLevel = MatchModes.KeystoneSuggestedLevel(l) ?? l.Map?.SuggestedLevel ?? 1,
            // DefaultOfflineWeeklyChallenge (always written, "" clears an earlier challenge) and the wave the game should end on.
            weeklyChallenge = l.Map?.ChallengeCode ?? "",
            gameEndingWave = l.Map?.ExpectedGameEndingWave ?? 0u,
            // What Robot's ServerManager passed to GRI.SetStarRatingInfo (NormalParTime, EndlessWaveRatingThresholds). Offline the
            // game uses a 300 s par time for every map and Endless thresholds of 0; the hook calls SetStarRatingInfo with these.
            parTimeSeconds = l.Map?.ParTimeSeconds ?? 0ul,
            endlessWaveRatingThresholds = l.Map?.EndlessThresholds ?? System.Array.Empty<int>(),
            // Mode parameters of the live ServerManager (par time, Endless star thresholds, Chaos Trial key): MatchModes.
            modes = MatchModes.Describe(l),
            // DefaultOfflinePlayerLevel (the hook writes it into DefaultGame.ini): average human account level.
            playerLevel = l.Humans.Any() ? (uint)Math.Max(1, Math.Round(l.Humans.Average(h => (double)Math.Max(1u, h.Net.Level)))) : 1u,
            // This game's world: the bots it spawns (.DebugBotPlayerIDs) and the humans it waits for (PlayerCountOverride).
            worldBots = MatchGameFiles.WorldBots(l, world).Select(b => b.JoinKey).ToList(),
            worldHumans = MatchGameFiles.WorldHumans(l, world),
            // Sabotage link: shared-memory name and GRI.SabotageLevel (DefaultOfflineHeadToHeadLevel); 0 = not Sabotage.
            sabotage = new
            {
                name = l.Sabotage?.Name ?? "",
                side = world,
                headToHeadLevel = l.IsSabotage ? MatchSabotage.HeadToHeadLevel(l) : 0,
                linked = l.Sabotage != null,
            },
            players = l.Members.Select(m => new
            {
                joinKey = m.JoinKey,
                name = m.Net.Name,
                team = m.Net.Team,
                isBot = m.IsBot,
                hero = m.Net.SelectedCharacter,
                playerLevel = Math.Max(1u, m.Net.Level),
                characterData = MatchGameFiles.BuildCharacter(l, m).Select(kv => new[] { kv.key, kv.value }).ToList(),
            }).ToList(),
        };
    }

    private static uint HostTeam(Lobby l)
    {
        var host = l.Members.FirstOrDefault(m => m.JoinKey != 0 && m.JoinKey == l.ListenHostKey) ?? l.Owner;
        return host?.Net.Team is 1 or 2 ? host.Net.Team : 1;
    }
}
