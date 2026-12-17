using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Reward inbox (PushPlayerMessages / RequestClaimMessageItems). Chests are delivered as inbox messages; claiming one
// rolls its contents (StoreChests.Roll) and shows the chest-opening scene through a PlayerAwardNotification.
public static class AccountMessages
{
    public static StoredMessage Add(PlayerAccount a, string kind, ulong refId, ulong refId2, ulong chestGuid = 0,
        uint gold = 0, uint skulls = 0, uint gibs = 0, IEnumerable<ItemGrant> items = null, uint day = 0, uint stars = 0,
        eGameType gameType = eGameType.None)
    {
        var m = new StoredMessage
        {
            Id = a.NextMessageId++, Kind = kind, RefId = refId, RefId2 = refId2, ChestGuid = chestGuid,
            Gold = gold, Skulls = skulls, Gibs = gibs, Items = items?.ToList() ?? new List<ItemGrant>(), Day = day,
            Xp = stars, CreatedUtc = DateTime.UtcNow,
        };
        a.Messages.Add(m);
        return m;
    }

    private static List<BaseAwardEntry> Entries(StoredMessage m)
    {
        var l = new List<BaseAwardEntry>();
        if (m.Gold > 0) l.Add(new GoldCredit { Quantity = m.Gold, HardAwardType = HardAwardTypes.Gold });
        if (m.Skulls > 0) l.Add(new SkullsCredit { Quantity = m.Skulls, HardAwardType = HardAwardTypes.Skulls });
        if (m.Gibs > 0) l.Add(new GibsCredit { Quantity = m.Gibs, HardAwardType = HardAwardTypes.Gibs });
        foreach (var i in m.Items) l.Add(new ItemAward { AwardInventoryGUID = i.Guid, Quantity = i.Count, HardAwardType = HardAwardTypes.ItemCredit });
        if (m.ChestGuid != 0) l.Add(new ChestAward { EventChestGUID = m.ChestGuid, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
        return l;
    }

    public static NetworkPlayerMessage ToNetwork(StoredMessage m)
    {
        bool chest = m.ChestGuid != 0;
        NetworkPlayerMessage msg;
        BaseAwardItem item;
        switch (m.Kind)
        {
            case "Quest":
                msg = new NetworkQuestAwardMessage { QuestGUID = m.RefId, QuestDefinitionGUID = m.RefId2, BucketID = 0 };
                item = chest ? new QuestAwardChestItem { QuestGUID = m.RefId, QuestDefinitionGUID = m.RefId2, EventChestGUID = m.ChestGuid }
                             : new QuestAward { QuestGUID = m.RefId, QuestDefinitionGUID = m.RefId2 };
                break;
            case "Achievement":
                msg = new NetworkAchievementAwardMessage { AchievementGUID = m.RefId };
                item = chest ? new AchievementAwardChestItem { AchievementGUID = m.RefId, EventChestGUID = m.ChestGuid }
                             : new AchievementAwardItem { AchievementGUID = m.RefId };
                break;
            case "DailyLogin":
                msg = new NetworkDailyLoginAwardMessage { Day = m.Day };
                item = chest ? new DailyLoginAwardChestItem { Day = m.Day, EventChestGUID = m.ChestGuid } : new DailyLoginAward { Day = m.Day };
                break;
            case "Star":
                msg = new NetworkStarAwardMessage { GameMapID = m.RefId, BucketID = m.RefId2, StarsAwarded = m.Xp };
                item = chest ? new StarAwardChestItem { GameMapID = m.RefId, BucketID = m.RefId2, EarnedStars = m.Xp, EventChestGUID = m.ChestGuid }
                             : new StarAwards { GameMapID = m.RefId, BucketID = m.RefId2, EarnedStars = m.Xp };
                break;
            case "HeroWin":
                msg = new NetworkHeroWinAwardMessage { HeroGUID = m.RefId, MapGUID = m.RefId2 };
                item = chest ? new HeroWinAwardChestItem { HeroGUID = m.RefId, MapGUID = m.RefId2, EventChestGUID = m.ChestGuid }
                             : new HeroWinAward { HeroGUID = m.RefId, MapGUID = m.RefId2 };
                break;
            // Community events (CommunityEventProgress): RefId = event, RefId2 = goal, Day = individual contribution id.
            case "CommunityGoal":
                msg = chest ? new NetworkCommunityEventGoalAwardChestMessage { EventID = m.RefId, GoalID = m.RefId2, EventChestID = m.ChestGuid }
                            : new NetworkCommunityEventGoalAwardMessage { EventID = m.RefId, GoalID = m.RefId2 };
                item = chest ? new CommunityEventGoalAwardChestItem { EventID = m.RefId, GoalID = m.RefId2, EventChestID = m.ChestGuid }
                             : new CommunityEventGoalAwardItem { EventID = m.RefId, GoalID = m.RefId2 };
                break;
            case "CommunityIndividual":
                msg = chest ? new NetworkCommunityEventIndividualContributionAwardChestMessage { EventID = m.RefId, GoalID = m.RefId2, ContributionID = m.Day, EventChestID = m.ChestGuid }
                            : new NetworkCommunityEventIndividualContributionAwardMessage { EventID = m.RefId, GoalID = m.RefId2, ContributionID = m.Day };
                item = chest ? new CommunityEventIndividualContributionAwardChestItem { EventID = m.RefId, GoalID = m.RefId2, IndividualContributionID = m.Day, EventChestID = m.ChestGuid }
                             : new CommunityEventIndividualContributionAwardItem { EventID = m.RefId, GoalID = m.RefId2, IndividualContributionID = m.Day };
                break;
            case "CommunityFull":
                msg = chest ? new NetworkCommunityEventFullAwardChestMessage { EventID = m.RefId, EventChestID = m.ChestGuid }
                            : new NetworkCommunityEventFullAwardMessage { EventID = m.RefId };
                item = chest ? new CommunityEventFullAwardChestItem { EventID = m.RefId, EventChestID = m.ChestGuid }
                             : new CommunityEventFullAwardItem { EventID = m.RefId };
                break;
            case "CommunityPartial":
                msg = chest ? new NetworkCommunityEventPartialAwardChestMessage { EventID = m.RefId, EventChestID = m.ChestGuid }
                            : new NetworkCommunityEventPartialAwardMessage { EventID = m.RefId };
                item = chest ? new CommunityEventPartialAwardChestItem { EventID = m.RefId, EventChestID = m.ChestGuid }
                             : new CommunityEventPartialAwardItem { EventID = m.RefId };
                break;
            default: // Store, LevelUp, Keystone, Admin...
                msg = new NetworkStoreAwardMessage { OfferID = m.RefId };
                item = new StoreVirtualCurrencyPurchase { OfferID = m.RefId };
                break;
        }
        msg.PlayerMessageID = m.Id;
        item.Awards.AddRange(Entries(m));
        msg.Items.Add(item);
        return msg;
    }
}

public static class AccountTutorial
{
    public const ulong BasicsTutorialMap = 444006, SurvivalTutorialMap = 444048, SiegeTutorialMap = 444123;

    public static TutorialRecord Set(PlayerAccount a, eSceneID scene, ulong tab, bool inProgress, bool complete, ulong nextSection)
    {
        var t = a.Tutorial.FirstOrDefault(x => x.Scene == scene && x.TabId == tab);
        if (t == null) a.Tutorial.Add(t = new TutorialRecord { Scene = scene, TabId = tab });
        t.InProgress = inProgress && !complete;
        t.IsComplete |= complete;
        t.NextSection = Math.Max(t.NextSection, nextSection);
        return t;
    }

    // What the client sends when the new-player flow is finished (RHomePageMgr.NavigateToPrologue + survival tutorial).
    public static void MarkNewPlayerTutorialDone(PlayerAccount a)
    {
        Set(a, eSceneID.Campaign, 1, false, true, 3);
        for (ulong tab = 0; tab <= 2; tab++) Set(a, eSceneID.ProloguePage, tab, false, true, 2);
        a.CompletedOfflineTutorials.Add(SurvivalTutorialMap);
    }

    // Marks every mission of campaign 1 (the prologue) completed once the prologue is skipped/complete. Mission IDs come
    // from the config area's campaign list (AccountRules.Campaigns), so this is re-applied on every campaign push.
    public static void ApplyPrologueSkip(PlayerAccount a)
    {
        if (!a.PrologueComplete) return;
        foreach (var c in AccountRules.Campaigns.Where(c => c.CampaignID == 1))
            foreach (var m in c.SequentialMissions.Concat(c.NonSequentialMissions))
            {
                if (!a.Missions.TryGetValue(m.MissionID, out var rec))
                    a.Missions[m.MissionID] = rec = new MissionRecord { CampaignId = 1, MissionId = m.MissionID };
                rec.Status = eMissionStatus.Completed;
            }
        a.SurvivalUnlockedAck = true;
        a.SiegeUnlockedAck = true;
        a.WorkshopTaskCompleteAck = true;
        if (a.PrologueCraftedItemGuid == 0) a.PrologueCraftedItemGuid = AccountRules.StarterTraps[0];
        a.CampaignsStarted.Add(1);
    }
}

public static class AccountKeystones
{
    private static readonly Random Rng = new();

    public static KeystoneDetailPacket ToPacket(KeystoneRecord k) => new()
    {
        ID = k.Id, ProtoGUID = k.TemplateGuid, MapGUID = k.MapGuid, IsNew = k.IsNew, Level = k.Level,
        LivesStarting = k.LivesStarting, LivesRemaining = k.LivesRemaining, RunningScore = k.RunningScore,
        RerollsRemaining = k.RerollsRemaining, ModifierGUIDs = new List<ulong>(k.Modifiers),
        UpdatedOn = k.UpdatedUtc == default ? DateTime.UtcNow : k.UpdatedUtc,
    };

    public static KeystoneRecord Grant(PlayerAccount a, ulong templateGuid, int level, ulong mapGuid = 0)
    {
        var tpl = AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == templateGuid) ?? AccountGameData.KeystoneTemplates.First();
        level = Math.Clamp(level, 1, tpl.Levels.Length == 0 ? 1 : tpl.Levels.Max(l => l.Level));
        var k = new KeystoneRecord
        {
            Id = a.NextKeystoneId++, TemplateGuid = tpl.Guid, MapGuid = mapGuid, Level = level,
            Modifiers = RollModifiers(tpl, level), UpdatedUtc = DateTime.UtcNow,
        };
        if (k.MapGuid == 0) k.MapGuid = PickMap(tpl, k);
        a.Keystones.Add(k);
        return k;
    }

    // The key's next map: a Survival battleground of the key's difficulty, at random, and "maps will not repeat until each
    // eligible Map has been played once" [wiki War_Mage_Chaos_Key]. The pool is the bucket's map list (AccountRules.Buckets,
    // ConfigData.BuildBattlegroundBuckets) without its Endless maps: Chaos Trials are survival games with a fixed final wave
    // (the bucket list also holds the Endless maps, which used to be drawn as well).
    public static ulong PickMap(KeystoneTemplateDef tpl, KeystoneRecord k)
    {
        var pool = (AccountRules.Buckets.FirstOrDefault(b => b.BucketID == tpl.BucketId)?.GameMaps ?? new List<ulong>())
            .Where(id => MatchMaps.Find(id) is { Type: eMapGameType.MapGameType_Survival }).ToList();
        if (pool.Count == 0) return 0;
        k.PlayedMaps ??= new List<ulong>();
        var fresh = pool.Where(id => !k.PlayedMaps.Contains(id) && id != k.MapGuid).ToList();
        if (fresh.Count == 0)
        {
            k.PlayedMaps.Clear();   // every eligible map played: start a new round (still not the map just played)
            fresh = pool.Where(id => id != k.MapGuid).DefaultIfEmpty(pool[0]).ToList();
        }
        return fresh[Rng.Next(fresh.Count)];
    }

    // Weighted pick of modifiers within the level's budget and modifier cap, honouring exclusions (DataMap data).
    public static List<ulong> RollModifiers(KeystoneTemplateDef tpl, int level)
    {
        var def = tpl.Levels.FirstOrDefault(l => l.Level == level) ?? tpl.Levels.LastOrDefault() ?? new KeystoneLevelDef(level, 3, 4);
        var chosen = new List<ulong>();
        int budget = def.Budget;
        var pool = AccountGameData.KeystoneModifiers.Where(m => m.Weight > 0 && m.MinTier <= level && !m.ExcludedBuckets.Contains(tpl.BucketId)).ToList();
        while (chosen.Count < def.MaxModifiers && pool.Count > 0)
        {
            var options = pool.Where(m => m.Cost <= budget && !chosen.Contains(m.Guid) && !chosen.Any(c => m.Excluded.Contains(c))).ToList();
            if (options.Count == 0) break;
            int roll = Rng.Next(options.Sum(o => o.Weight));
            var pick = options.First(o => (roll -= o.Weight) < 0);
            chosen.Add(pick.Guid);
            budget -= pick.Cost;
            pool.Remove(pick);
        }
        return chosen;
    }

    // GUESS: a win advances the keystone one level and adds the score; a loss costs a life; no lives left = consumed.
    public static void ApplyRun(PlayerAccount a, ulong keystoneId, bool won, ulong score)
    {
        var k = a.Keystones.FirstOrDefault(x => x.Id == keystoneId && x.Active);
        if (k == null) return;
        k.IsNew = false;
        k.RunningScore += score;
        k.UpdatedUtc = DateTime.UtcNow;
        var tpl = AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == k.TemplateGuid);
        if (won)
        {
            // A win upgrades the key, picks a new map and adds modifiers; the trial ends once all 12 tiers are cleared;
            // a defeat costs a life and keeps map and conditions [wiki War_Mage_Chaos_Key].
            int max = tpl?.Levels.Max(l => l.Level) ?? k.Level;
            if (k.Level < max)
            {
                k.Level++;
                if (tpl != null)
                {
                    k.Modifiers = RollModifiers(tpl, k.Level);
                    if (k.MapGuid != 0) (k.PlayedMaps ??= new List<ulong>()).Add(k.MapGuid);
                    ulong next = PickMap(tpl, k);
                    if (next != 0) k.MapGuid = next;
                }
            }
            else
            {
                k.Active = false;
            }
        }
        else if (--k.LivesRemaining <= 0)
        {
            k.Active = false;
        }
    }
}
