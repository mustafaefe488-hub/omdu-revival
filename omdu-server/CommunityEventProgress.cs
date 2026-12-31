using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OmduServer;

// Progress, completion and rewards of the community events defined in community_events.json (CommunityEvents.cs).
// Live model (SOURCE: Steam news "Orc Invasion Weekend Event!" / "Unchained Invasion!" / "Wu Xing Invasion Event Live",
// 2017; client RCommunityEventMgr / UICommunityEventGoalDisplay / RCommunityEventState): every player's games add to
// community goals (eGoalType: kills, score, games won, waves, rift points, stars; optionally only one game type); a goal
// reached before its end date succeeds and "each successfully completed challenge will award a chest to participants";
// completing every goal pays the full-event reward, enough of them (PercentCompletionForPartialReward) the partial one;
// each goal can also carry individual thresholds (IndividualContributions) paid to the player who reaches them. Event XP
// boosts multiply the XP of games played while they run (post-game CommunityEventXPBoostAward).
// "Community" here = every player of this server. Rewards go through the inbox (NetworkCommunityEvent*AwardMessage),
// granted when the player next finishes a game or logs in. State: community_progress.json next to the server.
public static class CommunityEventProgress
{
    public sealed class GoalState
    {
        public ulong Total { get; set; }
        public Dictionary<ulong, ulong> ByPlayer { get; set; } = new();
        public Dictionary<ulong, string> Names { get; set; } = new();
        public Dictionary<ulong, DateTime> LastTime { get; set; } = new();
    }

    public sealed class EventState
    {
        public Dictionary<ulong, GoalState> Goals { get; set; } = new();
        public HashSet<string> Granted { get; set; } = new();   // "{kind}:{goal}:{contrib}:{account}"
    }

    private static readonly object Sync = new();
    private static Dictionary<ulong, EventState> _state;
    private static string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "community_progress.json");

    private static Dictionary<ulong, EventState> State
    {
        get
        {
            if (_state != null) return _state;
            try
            {
                if (File.Exists(Path)) _state = JsonSerializer.Deserialize<Dictionary<ulong, EventState>>(File.ReadAllText(Path));
            }
            catch (Exception ex) { Log.Warn("community_progress.json unreadable: " + ex.Message); }
            return _state ??= new Dictionary<ulong, EventState>();
        }
    }

    private static void Save()
    {
        try
        {
            string tmp = Path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, Path, overwrite: true);
        }
        catch (Exception ex) { Log.Warn("community_progress.json not saved: " + ex.Message); }
    }

    private static EventState For(ulong eventId) => State.TryGetValue(eventId, out var s) ? s : State[eventId] = new EventState();
    private static GoalState For(EventState e, ulong goalId) => e.Goals.TryGetValue(goalId, out var g) ? g : e.Goals[goalId] = new GoalState();

    private static DateTime GoalStart(PlayerCommunityEventsForNetwork e, PlayerCommunityEventGoalsForNetwork g) => g.StartDate == default ? e.StartOn : g.StartDate;
    private static DateTime GoalEnd(PlayerCommunityEventsForNetwork e, PlayerCommunityEventGoalsForNetwork g) => g.EndDate == default ? e.EndOn : g.EndDate;

    private static bool GoalSucceeded(PlayerCommunityEventsForNetwork e, PlayerCommunityEventGoalsForNetwork g, EventState s) =>
        g.CountToReach > 0 && s.Goals.TryGetValue(g.GoalID, out var gs) && gs.Total >= g.CountToReach;

    private static bool GoalFailed(PlayerCommunityEventsForNetwork e, PlayerCommunityEventGoalsForNetwork g, EventState s, DateTime now) =>
        !GoalSucceeded(e, g, s) && now >= GoalEnd(e, g);

    private static (bool full, bool partial, bool over) Outcome(PlayerCommunityEventsForNetwork e, EventState s, DateTime now)
    {
        int n = e.EventGoals.Count;
        int ok = e.EventGoals.Count(g => GoalSucceeded(e, g, s));
        bool full = n > 0 && ok == n;
        bool partial = !full && n > 0 && e.PercentCompletionForPartialReward > 0 && ok * 100 >= e.PercentCompletionForPartialReward * n;
        return (full, partial, now >= e.EndOn);
    }

    private static bool GameTypeMatches(eGameType want, eGameType played)
    {
        if (want is eGameType.None or eGameType.All) return true;
        if (want == played) return true;
        // GUESS: a Survival goal counts both direct and matchmade Survival, a Sabotage goal both Sabotage kinds.
        bool Surv(eGameType t) => t is eGameType.PVEDirectSurvival or eGameType.PVEMatchmadeSurvival;
        bool Sab(eGameType t) => t is eGameType.DirectSabotage or eGameType.MatchmadeSabotage;
        bool Chal(eGameType t) => t is eGameType.Challenge or eGameType.MatchmadeChallenge;
        return (Surv(want) && Surv(played)) || (Sab(want) && Sab(played)) || (Chal(want) && Chal(played));
    }

    private static ulong Contribution(PlayerCommunityEventGoalsForNetwork g, MatchResult r, uint riftPointsLeft) => g.GoalType switch
    {
        // The game reports total minion kills only (no per-unit counts): GUESS "kill X of unit Y" counts every kill.
        eGoalType.KillXofYUnit => r.MinionKills,
        eGoalType.Score => r.RunScore,
        eGoalType.GameWon => r.Won ? 1ul : 0,
        eGoalType.WavesCompleted => r.WavesReached,
        eGoalType.RiftPointsRemaining => r.Won ? riftPointsLeft : 0,
        eGoalType.TotalStarsEarned => r.StarsEarned,
        _ => 0,
    };

    // Adds this game to the running events, applies running XP boosts (post-game step) and grants what the player has
    // earned. Called from ClientSession.ApplyMatchResult before the notification is finished.
    public static void OnMatch(ClientSession s, MatchResult r, PlayerAwardNotification note)
    {
        var a = s.Account;
        if (a == null || r == null || r.Cancelled || r.LeftEarly) return;
        var events = CommunityEvents.Events;
        if (events.Count == 0) return;
        var now = DateTime.UtcNow;
        lock (Sync)
        {
            bool changed = false;
            foreach (var e in events.Where(e => now >= e.StartOn && now < e.EndOn))
            {
                var es = For(e.EventID);
                foreach (var g in e.EventGoals ?? new List<PlayerCommunityEventGoalsForNetwork>())
                {
                    if (now < GoalStart(e, g) || now >= GoalEnd(e, g) || !GameTypeMatches(g.GameType, r.GameType)) continue;
                    ulong add = Contribution(g, r, r.RiftPointsLeft);
                    if (add == 0) continue;
                    var gs = For(es, g.GoalID);
                    gs.Total += add;
                    gs.ByPlayer.TryGetValue(a.AccountId, out ulong mine);
                    gs.ByPlayer[a.AccountId] = mine + add;
                    gs.Names[a.AccountId] = a.Name ?? "Player";
                    gs.LastTime[a.AccountId] = now;
                    changed = true;
                }
            }
            if (changed) Save();
        }

        // XP boosts running now: extra XP on top of the game's own XP.
        var results = note.Items.OfType<GameResultsAward>().FirstOrDefault();
        if (results != null)
        {
            uint gameXp = (uint)results.Awards.Where(x => x.HardAwardType == HardAwardTypes.XP).Sum(x => (long)x.Quantity);
            foreach (var b in events.Where(e => now >= e.StartOn && now < e.EndOn).SelectMany(e => e.EventBoosts ?? new List<PlayerCommunityEventBoostForNetwork>())
                         .Where(b => b.BoostType == eCommunityEventBoost.ExperienceBoost && b.Multiplier > 1m
                                     && (b.StartOn == default || now >= b.StartOn) && (b.EndOn == default || now < b.EndOn)))
            {
                uint extra = (uint)Math.Min(uint.MaxValue, Math.Round(gameXp * (b.Multiplier - 1m)));
                if (extra == 0) continue;
                results.Awards.Add(new CommunityEventXPBoostAward { EventBoostID = b.BoostID, Quantity = extra, HardAwardType = HardAwardTypes.XP });
                note.Items.AddRange(AccountProgression.AddXp(a, extra));
            }
        }
        GrantPending(a);
    }

    // Puts every reward the player has earned and not yet received into the inbox. Returns true if any was added.
    public static bool GrantPending(PlayerAccount a)
    {
        if (a == null) return false;
        var events = CommunityEvents.Events;
        if (events.Count == 0) return false;
        var now = DateTime.UtcNow;
        bool added = false;
        lock (Sync)
        {
            foreach (var e in events.Where(e => now >= e.StartOn))
            {
                var es = For(e.EventID);
                bool participant = es.Goals.Values.Any(g => g.ByPlayer.ContainsKey(a.AccountId));
                if (!participant) continue;
                foreach (var g in e.EventGoals ?? new List<PlayerCommunityEventGoalsForNetwork>())
                {
                    es.Goals.TryGetValue(g.GoalID, out var gs);
                    ulong mine = gs != null && gs.ByPlayer.TryGetValue(a.AccountId, out var v) ? v : 0;
                    if (mine > 0 && GoalSucceeded(e, g, es))
                        added |= Grant(a, es, "CommunityGoal", e.EventID, g.GoalID, 0, g.GoalEventRewards);
                    foreach (var ic in g.IndividualContributions ?? new List<PlayerCommunityEventsIndividualContributionsForNetwork>())
                        if (ic.CountToReach > 0 && mine >= ic.CountToReach)
                            added |= Grant(a, es, "CommunityIndividual", e.EventID, g.GoalID, ic.ContributionID, ic.IndividualContributionRewards);
                }
                var (full, partial, over) = Outcome(e, es, now);
                if (full) added |= Grant(a, es, "CommunityFull", e.EventID, 0, 0, e.FullEventRewards);
                else if (partial && over) added |= Grant(a, es, "CommunityPartial", e.EventID, 0, 0, e.PartialEventRewards);
            }
            if (added) Save();
        }
        return added;
    }

    private static bool Grant(PlayerAccount a, EventState es, string kind, ulong eventId, ulong goalId, ulong contribId, BaseAwardItem reward)
    {
        string key = $"{kind}:{goalId}:{contribId}:{a.AccountId}";
        if (reward == null || es.Granted.Contains(key)) return false;
        es.Granted.Add(key);
        var (gold, skulls, gibs, xp, items, chests) = AccountInventory.Unpack(reward);
        if (gold == 0 && skulls == 0 && gibs == 0 && items.Count == 0 && chests.Count == 0 && xp == 0) return false;
        var m = AccountMessages.Add(a, kind, eventId, goalId, chests.FirstOrDefault(), gold, skulls, gibs, items, day: (uint)contribId);
        foreach (var extra in chests.Skip(1)) AccountMessages.Add(a, kind, eventId, goalId, extra, day: (uint)contribId);
        if (xp > 0) AccountProgression.AddXp(a, xp);
        Log.Info($"[events] {a.Name}: {kind} reward for event {eventId} goal {goalId}");
        return m != null;
    }

    // PlayerCommunityEventsUpdatePush: goal totals/flags and the contributor list of every event shown.
    public static PlayerCommunityEventsUpdatePush BuildUpdate(PlayerAccount viewer = null)
    {
        var push = new PlayerCommunityEventsUpdatePush();
        var now = DateTime.UtcNow;
        lock (Sync)
        {
            foreach (var e in CommunityEvents.Events.Where(e => now >= e.PreStartOn || now >= e.StartOn))
            {
                var es = For(e.EventID);
                var (full, partial, over) = Outcome(e, es, now);
                var info = new PlayerCommunityEventUpdateInfo
                {
                    EventID = e.EventID, FullEventCompletedSuccess = full, FullEventCompletedFailure = over && !full,
                    PartialEventCompletedSuccess = partial, PartialEventCompletedFailure = over && !partial && !full,
                };
                int prio = 0;
                foreach (var g in e.EventGoals ?? new List<PlayerCommunityEventGoalsForNetwork>())
                {
                    es.Goals.TryGetValue(g.GoalID, out var gs);
                    ulong mine = viewer != null && gs != null && gs.ByPlayer.TryGetValue(viewer.AccountId, out var v) ? v : 0;
                    var gi = new PlayerCommunityGoalUpdateInfo
                    {
                        GoalID = g.GoalID, CurrentCount = gs?.Total ?? 0, TotalCount = g.CountToReach, GoalPriority = prio++,
                        GoalCompletedSuccess = GoalSucceeded(e, g, es), GoalCompletedFailure = GoalFailed(e, g, es, now),
                    };
                    foreach (var ic in g.IndividualContributions ?? new List<PlayerCommunityEventsIndividualContributionsForNetwork>())
                        gi.IndividualContributions.Add(new PlayerIndividualGoalUpdateInfo { ContribID = ic.ContributionID, CurrentCount = mine, TotalCount = ic.CountToReach });
                    // RCommunityEventGoalState shows the player's own contribution as the largest CurrentCount of this list.
                    if (gi.IndividualContributions.Count == 0 && viewer != null)
                        gi.IndividualContributions.Add(new PlayerIndividualGoalUpdateInfo { ContribID = 0, CurrentCount = mine, TotalCount = g.CountToReach });
                    info.GoalContributions.Add(gi);
                }
                push.EventGoals.Add(info);
                var contrib = new CommunityContributionForEvent { EventID = e.EventID };
                foreach (var (goalId, gs) in es.Goals)
                    foreach (var (acct, val) in gs.ByPlayer.OrderByDescending(kv => kv.Value).Take(50))
                        contrib.PlayerContributionList.Add(new IndividualPlayerContributionForGoal
                        {
                            GoalID = goalId, ContributionValue = val, PlayerName = gs.Names.TryGetValue(acct, out var n) ? n : "Player",
                            ContributionTime = gs.LastTime.TryGetValue(acct, out var t) ? t : now,
                        });
                push.CommunityContributionForEvents.Add(contrib);
            }
        }
        ProgressModPage.AddUpdate(push, viewer);
        return push;
    }

    // After a game: everyone online sees the new totals.
    public static void BroadcastUpdate()
    {
        if (CommunityEvents.Events.Count == 0 && !ProgressMod.Enabled) return;
        foreach (var s in MatchRegistry.Online.ToList())
            if (s.Account != null) s.SafeSend(BuildUpdate(s.Account));
    }
}
