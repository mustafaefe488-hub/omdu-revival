using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Shows mod mode (ProgressMod.cs) in the unmodified menu, through its community event feature:
// - the primary event "Progress+": five goals with this player's own progress bars and rewards, on the profile's event
//   tab and in the event box of the home page. It is personal: every player gets their own numbers. The contributor list
//   shows the season wins of everybody on this server.
// - one hidden event per match bonus. The post-game page names an XP boost after the event that holds it; the dates of
//   these events are over, so the event tab does not list them.
public static class ProgressModPage
{
    public const ulong EventId = 9_100_000;
    public const ulong FirstWinGoal = 9_100_001, StreakGoal = 9_100_002, SeasonGoal = 9_100_003, MasteryGoal = 9_100_004, PrestigeGoal = 9_100_005;
    private const ulong BoostEventBase = 9_100_100, BoostBase = 9_100_200;
    private const string Image = "Mod/progress.png";   // our own picture, cdn/Mod

    public static string GoalName(ulong goal) => goal switch
    {
        FirstWinGoal => "First Win of the Day",
        StreakGoal => "Win Streak",
        SeasonGoal => "Season Wins",
        MasteryGoal => "Difficulty Mastery",
        PrestigeGoal => "Prestige",
        _ => string.Empty,
    };

    private static string BonusName(ProgressMod.Bonus b) => b switch
    {
        ProgressMod.Bonus.Party => "Playing with Friends",
        ProgressMod.Bonus.Streak => "Win Streak",
        ProgressMod.Bonus.FirstWin => "First Win of the Day",
        _ => "OMDU Mod",
    };

    public static ulong BoostId(ProgressMod.Bonus b) => BoostBase + (ulong)b;

    private sealed record Goal(ulong Id, eGoalType Icon, string Text, ulong Now, ulong Target, ProgressMod.Reward Reward, bool Done);

    private static List<Goal> Goals(PlayerAccount a)
    {
        var s = ProgressMod.Settings;
        var m = ProgressMod.State(a);
        var l = new List<Goal>();

        bool ready = ProgressMod.FirstWinReady(a);
        uint top = (uint)Math.Clamp(a.CurrentBucketId, 1ul, 4ul);
        l.Add(new Goal(FirstWinGoal, eGoalType.GameWon,
            $"Your first win each day pays {s.FirstWinXpPercent}% more XP, extra Skulls and a chest of the difficulty you played. Resets at 00:00 UTC.",
            ready ? 0ul : 1ul, 1, new ProgressMod.Reward(s.FirstWinSkullsPerDifficulty * top, 0, top, 1), !ready));

        uint full = ProgressMod.StreakForMax;
        l.Add(new Goal(StreakGoal, eGoalType.Score,
            $"Every win in a row adds {s.StreakStepPercent}% XP and Skulls, up to {s.StreakMaxPercent}%. A defeat resets it. Best streak: {m.BestStreak}.",
            Math.Min(m.WinStreak, full), full, null, m.WinStreak >= full));

        int tier = (int)Math.Min(m.SeasonTiersPaid, (uint)ProgressMod.SeasonGoals.Length - 1);
        uint goal = ProgressMod.SeasonGoals[tier];
        l.Add(new Goal(SeasonGoal, eGoalType.WavesCompleted,
            $"Win {goal} games this month (step {tier + 1} of {ProgressMod.SeasonGoals.Length}). A new season starts on the first of every month.",
            Math.Min(m.SeasonWins, goal), goal, ProgressMod.SeasonReward(a, (uint)tier), m.SeasonTiersPaid >= ProgressMod.SeasonGoals.Length));

        l.Add(MasteryRow(a, m));

        bool capped = a.Level >= AccountRules.MaxLevel;
        l.Add(capped
            ? new Goal(PrestigeGoal, eGoalType.RiftPointsRemaining,
                $"Prestige {m.Prestige}. XP earned past the level cap fills this bar; every time it is full you get a Rift Lord chest and Skulls.",
                m.PrestigeXp, ProgressMod.Settings.PrestigeXp, ProgressMod.PrestigeReward, false)
            : new Goal(PrestigeGoal, eGoalType.RiftPointsRemaining,
                $"Reach account level {AccountRules.MaxLevel}. From then on your XP earns Prestige levels, each with a Rift Lord chest.",
                a.Level, AccountRules.MaxLevel, ProgressMod.PrestigeReward, false));
        return l;
    }

    // The easiest difficulty that still has a mastery reward to earn.
    private static Goal MasteryRow(PlayerAccount a, ModProgress m)
    {
        for (uint d = 1; d <= 4; d++)
        {
            var (have, all) = ProgressMod.MasteryStars(a, d);
            if (all == 0 || m.MasteryPaid.Contains($"{d}:full")) continue;
            bool full = m.MasteryPaid.Contains($"{d}:half");
            uint target = full ? all : (all + 1) / 2;
            string name = ConfigData.FindBucket(d)?.Name ?? string.Empty;
            return new Goal(MasteryGoal, eGoalType.TotalStarsEarned,
                full ? $"Earn all {all} stars on the Survival battlegrounds of {name}." : $"Earn {target} of the {all} stars on the Survival battlegrounds of {name}.",
                Math.Min(have, target), target, ProgressMod.MasteryReward(d, full), false);
        }
        return new Goal(MasteryGoal, eGoalType.TotalStarsEarned, "Every star of every difficulty is yours.", 1, 1, null, true);
    }

    private static BaseAwardItem Award(ulong goal, ProgressMod.Reward r)
    {
        var item = new CommunityEventGoalAwardItem { EventID = EventId, GoalID = goal };
        if (r == null) return item;
        if (r.Skulls > 0) item.Awards.Add(new SkullsCredit { Quantity = r.Skulls, HardAwardType = HardAwardTypes.Skulls });
        if (r.Gold > 0) item.Awards.Add(new GoldCredit { Quantity = r.Gold, HardAwardType = HardAwardTypes.Gold });
        if (r.Chests > 0) item.Awards.Add(new ChestAward { EventChestGUID = r.Chest, Quantity = r.Chests, HardAwardType = HardAwardTypes.EventChest });
        return item;
    }

    private static readonly DateTime Past = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Event definitions for one player (the texts and targets are personal), added to the login / after-game list.
    public static void AddEvents(PushPlayerCommunityEventsListForNetwork list, PlayerAccount a)
    {
        if (!ProgressMod.Enabled || a == null) return;
        lock (a)
        {
            var now = DateTime.UtcNow;
            var start = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var end = start.AddMonths(1);
            var page = new PlayerCommunityEventsForNetwork
            {
                EventID = EventId, EventName = "Progress+", SplashImageCDNPath = Image,
                EventDescription = "OMDU Mod: more rewards for every game, with friends, for winning streaks and for mastering each difficulty.",
                PreStartOn = start, StartOn = start, EndOn = end, PostEndOn = end.AddDays(1),
                // An event from community_events.json that is primary keeps the home page box.
                IsPrimary = !list.EventsInRunningStage.Concat(list.EventsInPreStartStage).Any(e => e.IsPrimary),
                FullEventRewards = new CommunityEventFullAwardItem { EventID = EventId },
                PartialEventRewards = new CommunityEventPartialAwardItem { EventID = EventId },
                EventGoals = new List<PlayerCommunityEventGoalsForNetwork>(), EventBoosts = new List<PlayerCommunityEventBoostForNetwork>(),
            };
            foreach (var g in Goals(a))
                page.EventGoals.Add(new PlayerCommunityEventGoalsForNetwork
                {
                    GoalID = g.Id, GoalName = GoalName(g.Id), GoalDescription = g.Text, GoalType = g.Icon, GameType = eGameType.All,
                    CountToReach = g.Target, StartDate = start, EndDate = end, GoalIconName = string.Empty,
                    GoalContributionTextSingular = "[ffffff]{0} [CDB908]{1} season win[-]", GoalContributionTextPlural = "[ffffff]{0} [CDB908]{1} season wins[-]",
                    GoalEventRewards = Award(g.Id, g.Reward), GoalCompletionSuccess = g.Done,
                    IndividualContributions = new List<PlayerCommunityEventsIndividualContributionsForNetwork>(),
                });
            list.EventsInRunningStage.Add(page);

            foreach (var b in Enum.GetValues<ProgressMod.Bonus>())
                list.EventsInPostEndStage.Add(new PlayerCommunityEventsForNetwork
                {
                    EventID = BoostEventBase + (ulong)b, EventName = BonusName(b), EventDescription = BonusName(b), SplashImageCDNPath = Image,
                    PreStartOn = Past, StartOn = Past, EndOn = Past.AddDays(1), PostEndOn = Past.AddDays(2),
                    FullEventRewards = new CommunityEventFullAwardItem { EventID = BoostEventBase + (ulong)b },
                    PartialEventRewards = new CommunityEventPartialAwardItem { EventID = BoostEventBase + (ulong)b },
                    EventGoals = new List<PlayerCommunityEventGoalsForNetwork>(),
                    EventBoosts = new List<PlayerCommunityEventBoostForNetwork>
                    {
                        new() { BoostID = BoostId(b), Title = BonusName(b), Description = BonusName(b), StartOn = Past, EndOn = Past.AddDays(1),
                                BoostType = eCommunityEventBoost.ExperienceBoost, Multiplier = 1m },
                    },
                });
        }
    }

    // Progress bars for one player.
    public static void AddUpdate(PlayerCommunityEventsUpdatePush push, PlayerAccount a)
    {
        if (!ProgressMod.Enabled || a == null) return;
        var info = new PlayerCommunityEventUpdateInfo { EventID = EventId };
        lock (a)
        {
            int prio = 0;
            foreach (var g in Goals(a))
            {
                var gi = new PlayerCommunityGoalUpdateInfo { GoalID = g.Id, CurrentCount = g.Now, TotalCount = g.Target, GoalPriority = prio++, GoalCompletedSuccess = g.Done };
                gi.IndividualContributions.Add(new PlayerIndividualGoalUpdateInfo { ContribID = 0, CurrentCount = g.Now, TotalCount = g.Target });
                info.GoalContributions.Add(gi);
            }
        }
        push.EventGoals.Add(info);

        var players = new CommunityContributionForEvent { EventID = EventId };
        foreach (var p in AccountStore.Instance.AllLoaded)
        {
            uint wins;
            lock (p) wins = ProgressMod.State(p).SeasonWins;
            if (wins > 0)
                players.PlayerContributionList.Add(new IndividualPlayerContributionForGoal { GoalID = SeasonGoal, ContributionValue = wins, PlayerName = p.Name ?? "Player", ContributionTime = DateTime.UtcNow });
        }
        push.CommunityContributionForEvents.Add(players);
    }
}
