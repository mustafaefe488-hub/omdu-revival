using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

// Feats tab (player profile -> Feats, UIAchievementTabCntr), the Sabotage lock (RCampaignPageMgr.IsSabotageUnlocked) and
// achievement reward messages in the inbox, driven through the client's own RServiceAchievement / RServiceAccount.
public static partial class Program
{
    // Live achievement GUIDs (menu text table Dashboard_en.txt, "Achievements.Achievement_{GUID}_Name").
    const ulong LocVictoryNapGuid = 1000, LocSabotage101Guid = 1121, LocExtraGuid = 1104 /* 24 Karat (Sabotage rank) */;

    static RDBAchievement FeatByIcon(string icon) =>
        DB.AchievementService.Achievements.FirstOrDefault(a => a.Icon == icon);

    static void Feats()
    {
        var all = DB.AchievementService.Achievements;
        Checks.Expect(all.Count >= 138, "feats", $"Feats tab lists {all.Count} achievements, expected the 138 of the live text table");
        Checks.Expect(all.All(a => a.Tasks.Count > 0 && a.Denominator > 0), "feats", "every achievement needs a task with a denominator (progress bar)");
        Checks.Expect(all.Select(a => a.GUID).Distinct().Count() == all.Count, "feats", "duplicate achievement GUIDs");
        Checks.Expect(all.All(a => a.Categories.Count > 0), "feats", "achievement without a category (Feats tab filters)");

        // Live GUIDs (the client's text table).
        var nap = FeatByIcon("ico_ach_complete_prologue");
        Checks.Expect(nap?.GUID == LocVictoryNapGuid, "feats", $"Victory Nap Earned GUID {nap?.GUID}, expected {LocVictoryNapGuid} (Dashboard_en.txt)");
        Checks.Expect(DB.ConfigService.DashboardConfigs.SabotageUnlockAchievementID == LocSabotage101Guid, "feats",
            $"SabotageUnlockAchievementID {DB.ConfigService.DashboardConfigs.SabotageUnlockAchievementID}, expected {LocSabotage101Guid}");
        Checks.Expect(all.Any(a => a.GUID == LocExtraGuid), "feats", $"live achievement {LocExtraGuid} (24 Karat) not listed");
        var loc = LoadClientLoc(out _);
        if (loc != null)
            foreach (var key in loc.Keys.Where(k => k.StartsWith("Achievements.Achievement_", StringComparison.OrdinalIgnoreCase) && k.EndsWith("_Name", StringComparison.OrdinalIgnoreCase)))
            {
                string id = key.Substring("Achievements.Achievement_".Length, key.Length - "Achievements.Achievement_".Length - "_Name".Length);
                if (ulong.TryParse(id, out var g)) Checks.Expect(all.Any(a => a.GUID == g), "feats", $"live achievement {g} ({loc[key]}) missing from the Feats tab");
            }

        // Sabotage opens at account level 5 (RCampaignPageMgr.IsSabotageUnlocked reads this achievement's Completed).
        ulong sabId = DB.ConfigService.DashboardConfigs.SabotageUnlockAchievementID;
        var sab = all.FirstOrDefault(a => a.GUID == sabId);
        if (Checks.Expect(sab != null, "feats", "Sabotage unlock achievement missing"))
        {
            bool unlocked = sab.Completed;
            Checks.Expect(unlocked == (Acct.Level >= 5), "feats", $"Sabotage unlocked={unlocked} at account level {Acct.Level}");
            Checks.Note($"account level {Acct.Level}: Sabotage {(unlocked ? "unlocked" : "locked")} ({sab.Numerator}/{sab.Denominator})");
        }

        Checks.Note($"Victory Nap Earned (prologue) completed={nap?.Completed}");

        var done = all.Where(a => a.Completed).ToList();
        Checks.Note($"{done.Count}/{all.Count} feats completed, {all.Count(a => !a.Completed && a.Numerator > 0)} in progress");

        // Completed feats with a reward put a message in the inbox; the inbox page claims each message. Claiming the
        // chest messages (star / hero victory chests from the games played earlier) also counts for Great Opener.
        int ev = MenuClient.EvMark();
        DB.AccountService.RequestPlayerMessages();
        MenuClient.WaitEvent("AccountService.OnReceivedPlayerMessages", ev);
        Checks.Expect(Acct.PlayerMessages.OfType<RDBAchievementRewardMessage>().Any(), "feats", "no achievement reward message in the inbox");
        var table = LoadClientLoc(out _);
        RewardMessageTextResolves(table);
        // Every quest pushed so far (replaced quests, the games' new quests) must have its text too.
        foreach (var g in TestHooks.ReceivedSince<PushActiveQuests>(0).SelectMany(p => p.Quests).Select(q => q.QuestGUID).Distinct())
            QuestTextResolves(table, g, "pushed quest");
        ulong skullsBefore = Acct.SoftCurrency;
        bool claimedFeat = false;
        foreach (var msg in Acct.PlayerMessages.ToList().Take(12))
        {
            ev = MenuClient.EvMark();
            int mark = TestHooks.Mark();
            DB.AccountService.RequestClaimAllMessageRewards(msg);
            var r = MenuClient.WaitEvent("AccountService.OnResponseClaimAllMessageRewards", ev);
            if (r == null) continue;
            Checks.Expect((eClaimMessageItemsStatus)r.Args[1] == eClaimMessageItemsStatus.Success, "feats", $"claim {msg.GetType().Name}: {r.Args[1]}");
            foreach (var n in TestHooks.ReceivedSince<PlayerAwardNotification>(mark)) ValidateAward(n, "claim " + msg.GetType().Name);
            MenuClient.WaitMsg<PushPlayerAccount>(mark, 5);   // the claim's currency update, before the next step reads it
            claimedFeat |= msg is RDBAchievementRewardMessage;
        }
        if (claimedFeat) MenuClient.WaitUntil(() => Acct.SoftCurrency > skullsBefore, 5, "skulls from the achievement reward");
        var opener = FeatByIcon("ico_ach_open_chest_100");
        MenuClient.WaitUntil(() => opener != null && opener.Numerator >= 1, 5, "Great Opener progress after opening chests", fail: false);
        Checks.Expect(opener != null && opener.Numerator >= 1, "feats", $"Great Opener progress {opener?.Numerator} after claiming chest messages");
    }
}

public static partial class Program
{
    // Community event from run-tests.sh (community_events.json, event 901): the profile's event tab
    // (RCommunityEventMgr / RDBCommunityEvent) shows it; the games won earlier count for goal 9011, which pays a chest to
    // participants and an individual reward; the XP boost shows on the post-game panel.
    static void CommunityEvent()
    {
        var mgr = RCommunityEventMgr.GetInstance();
        var ev = mgr?.FindEventByID(901);
        if (!Checks.Expect(ev != null, "events", "community event 901 from community_events.json not known to the client")) return;
        Checks.Expect(ev.Goals.Count == 2 && ev.Boosts.Count == 1, "events", $"event 901 has {ev.Goals.Count} goals / {ev.Boosts.Count} boosts");
        // Totals arrive with every finished game (PlayerCommunityEventsUpdatePush).
        var win = ev.FindGoal(9011);
        MenuClient.WaitUntil(() => win?.State != null && win.State.IsSuccessfull, 5, "goal 9011 completed", fail: false);
        Checks.Expect(win?.State != null && win.State.IsSuccessfull && win.State.CurrentProgress >= 1, "events",
            $"goal 9011 (win a game) progress {win?.State?.CurrentProgress}, success {win?.State?.IsSuccessfull}");
        Checks.Expect(win?.State?.UserIndividualContribution >= 1, "events", $"own contribution {win?.State?.UserIndividualContribution}");
        var score = ev.FindGoal(9012);
        Checks.Expect(score?.State != null && !score.State.IsComplete && score.State.CurrentProgress > 0, "events",
            $"goal 9012 (score) progress {score?.State?.CurrentProgress}, complete {score?.State?.IsComplete}");
        var boosted = TestHooks.All.Select(r => r.Msg).OfType<PlayerAwardNotification>()
            .Any(n => n.Items.Any(i => i?.Awards?.Any(e => e is CommunityEventXPBoostAward b && b.EventBoostID == 9019 && b.Quantity > 0) == true));
        Checks.Expect(boosted, "events", "no CommunityEventXPBoostAward in any post-game notification while the x2 boost runs");

        int evm = MenuClient.EvMark();
        DB.AccountService.RequestPlayerMessages();
        MenuClient.WaitEvent("AccountService.OnReceivedPlayerMessages", evm);
        var goalMsg = Acct.PlayerMessages.OfType<RDBCommunityEventGoalRewardMessage>().FirstOrDefault();
        var indMsg = Acct.PlayerMessages.OfType<RDBCommunityEventIndividualContributionRewardMessage>().FirstOrDefault();
        Checks.Expect(goalMsg != null, "events", "no goal reward message in the inbox");
        Checks.Expect(indMsg != null, "events", "no individual contribution reward message in the inbox");
        foreach (var m in new RDBPlayerMessage[] { goalMsg, indMsg }.Where(x => x != null))
        {
            evm = MenuClient.EvMark();
            int mark = TestHooks.Mark();
            DB.AccountService.RequestClaimAllMessageRewards(m);
            var r = MenuClient.WaitEvent("AccountService.OnResponseClaimAllMessageRewards", evm);
            if (r == null) continue;
            Checks.Expect((eClaimMessageItemsStatus)r.Args[1] == eClaimMessageItemsStatus.Success, "events", $"claim {m.GetType().Name}: {r.Args[1]}");
            foreach (var n in TestHooks.ReceivedSince<PlayerAwardNotification>(mark)) ValidateAward(n, "claim " + m.GetType().Name);
            MenuClient.WaitMsg<PushPlayerAccount>(mark, 5);
        }
    }
}
