using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Daily quests and achievements.
//
// QuestDefinitions.xml (client) defines four quest slots: 1 Daily (LimitPerDay 1), 2 Easy, 3 Medium, 4 Hard (each
// NumberActive 1, ReplacePerDay 1). Live rules (final patch):
// - "three daily Quests, each re-rollable once a day" [wiki Game_Mechanics; Release 2.4 notes Aug 24 2017: "Players may
//   now re-roll each quest once per day, rather than a single quest"]. So Easy/Medium/Hard (2/3/4) are the three quests
//   and the Daily definition (1) is not handed out.
// - First quest "General missions, reward: Survival Chests (highest difficulty unlocked)"; second "Kill minions
//   mission. Either in Sabotage or any mode", reward a Survival Chest; third "Hero related missions. reward: 500"
//   Skulls [wiki Coin_bags / Game_Mechanics].
//
// Quest GUIDs, names, descriptions and targets: the menu's own text table (Dashboard_en.txt, "Quests.Quest_{GUID}_Name /
// _Desc"; SOURCE: the player's install, see docs/loc-findings.md). The client builds both keys from the GUID
// (RDBQuest.Localize), so the quest box shows the live text and the targets below are the ones that text states.
// The table holds 461 quests from every era; the server hands out the ones whose objective the match report can
// measure (wins, matchmade wins, Sabotage wins, minion kills, traps placed, trap kills/damage, combo, coin, damage,
// stars, matchmade games per hero). Kill-by-enemy-type ("Bounty: Ogres"), boss, guardian and per-ability quests
// cannot be counted (the game reports totals only) and are not handed out.
// - Easy: the plain general set 1000-1016 (no difficulty tier in the name) plus 11802 "Match Made in Battle: Win 5
//   match-made Survival games" (= Release 2.2 "Win 5 Survival Matchmade Games. Reward: Chest") and 10004/10012/10014.
//   Which of them the final rotation used: GUESS (the table cannot say).
// - Medium: 11800 "Beginner Saboteur: Win 2 Sabotage games" (= Release 2.0 "win two sabotage games"), 11803
//   "Saboteur-Assassin: Kill 450 minions in Sabotage", 11804 "Orcacide: Kill 1200 minions" (the wiki's "kill minions,
//   either in Sabotage or any mode").
// - Hard: 158-171 "Quality Time with <hero>: Play 10 matchmade games as <hero>", one per hero (the hero is fixed by the
//   GUID; only owned heroes are offered).
public static class AccountQuests
{
    // Gold = SKULLS reward (field name kept for stored accounts). Chest != 0 means "Survival Chest of the highest unlocked
    // difficulty", resolved when the quest is handed out. Hero != 0: hero quest for that hero (offered when owned).
    // PerMatch: the target must be reached in one match ("in 1 match", combos, stars); otherwise progress adds up.
    public sealed record Template(ulong Guid, ulong Definition, string Kind, uint Target, uint Gold, uint Xp, ulong Chest,
        ulong Hero = 0, bool PerMatch = false);

    public const uint HeroQuestSkulls = 500;   // SOURCE: wiki Game_Mechanics "Quests"

    private static Template Easy(ulong guid, string kind, uint target, bool perMatch = false) => new(guid, 2, kind, target, 0, 0, 1, 0, perMatch);
    private static Template Medium(ulong guid, string kind, uint target) => new(guid, 3, kind, target, 0, 0, 1);
    private static Template Hero(ulong guid, ulong hero) => new(guid, 4, "HeroMatchmadeGames", 10, HeroQuestSkulls, 0, 0, hero);

    public static readonly Template[] Templates =
    {
        // Easy: general missions, Survival chest. Targets = the live descriptions.
        Easy(11802, "WinMatchmadeSurvival", 5),          // Match Made in Battle: Win 5 match-made Survival games.
        Easy(1000, "HeroDamageInMatch", 40_000, true),   // Match MVP: Deal 40,000 damage with a hero in 1 match
        Easy(1001, "Damage", 40_000),                    // Battleground Bully: Deal 40,000 damage to enemies
        Easy(1002, "TrapsBuilt", 50),                    // Gone Trapping: Place 50 traps
        Easy(1003, "Combo", 5, true),                    // The Combinator: Score a 5x combo
        Easy(1004, "KillMinions", 250),                  // Death Dealer: Kill 250 enemies
        Easy(1005, "WinGames", 1),                       // Play to Win: Win 1 match
        Easy(1009, "TrapKills", 100),                    // Sir Gibs-a-Lot: Score 100 trap kills
        Easy(1010, "TrapDamage", 10_000),                // Trap Trauma: Deal 10,000 damage with traps
        Easy(1012, "CoinInMatch", 25_000, true),         // Cash Stash: Earn 25,000 coin in one match
        Easy(10004, "WinMatchmade", 3),                  // Match Made in Win: Win 3 Matchmade matches
        Easy(10012, "StarsInMatch", 3, true),            // Good Reviews: 3-star any map
        Easy(10014, "StarsInMatch", 5, true),            // Very Good Reviews: 5-star any map
        Easy(10041, "WinGames", 3),                      // Triple Play: Win 3 matches
        // Medium: Sabotage or kill-minions quest, Survival chest.
        Medium(11800, "WinSabotage", 2),                 // Beginner Saboteur: Win 2 Sabotage games.
        Medium(11803, "KillMinionsSabotage", 450),       // Saboteur-Assassin: Kill 450 minions in Sabotage.
        Medium(11804, "KillMinions", 1200),              // Orcacide: Kill 1200 minions.
        // Hard: hero quest, 500 Skulls. "Quality Time with <hero>: Play 10 matchmade games as <hero>".
        Hero(158, 100000 /*Blackpaw*/), Hero(159, 100438 /*Zoey*/), Hero(160, 100020 /*Cygnus*/), Hero(161, 100001 /*Hogarth*/),
        Hero(162, 100003 /*Ivy*/), Hero(163, 100019 /*Dobbin*/), Hero(164, 100004 /*Gabriella*/), Hero(165, 100005 /*Maximilian*/),
        Hero(166, 100121 /*Oziel*/), Hero(167, 100408 /*Tundra*/), Hero(168, 100052 /*Stinkeye*/), Hero(169, 100119 /*Midnight*/),
        Hero(170, 100120 /*Smolder*/), Hero(171, 100173 /*Bloodspike*/),
    };

    public static Template TemplateOf(ulong guid) => Templates.FirstOrDefault(t => t.Guid == guid);

    private static readonly Random Rng = new();
    private static readonly ulong[] Definitions = { 2, 3, 4 };

    // Drops yesterday's daily/finished quests and fills empty slots. Returns true if anything changed.
    public static bool Refresh(PlayerAccount a)
    {
        bool changed = MigrateIds(a);
        var today = DateTime.UtcNow.Date;
        if (a.QuestsRefreshedUtc.Date < today)
        {
            changed |= a.Quests.RemoveAll(q => q.Completed || q.DefinitionGuid == 1) > 0;   // definition 1 is no longer handed out
            a.QuestsRefreshedUtc = DateTime.UtcNow;
            changed = true;
        }
        foreach (var def in Definitions)
        {
            if (a.Quests.Any(q => q.DefinitionGuid == def)) continue;
            a.Quests.Add(New(a, def, exclude: 0));
            changed = true;
        }
        return changed;
    }

    private static bool Owns(PlayerAccount a, ulong hero) =>
        a.Inventory.Values.Any(i => i.Owned && i.Type == eInventoryProtoType.PlayerCharacter && i.Guid == hero);

    private static QuestRecord New(PlayerAccount a, ulong def, ulong exclude)
    {
        bool Usable(Template t) => t.Definition == def && (t.Hero == 0 || Owns(a, t.Hero));
        var options = Templates.Where(t => Usable(t) && t.Guid != exclude && a.Quests.All(q => q.QuestGuid != t.Guid)).ToArray();
        if (options.Length == 0) options = Templates.Where(Usable).ToArray();
        if (options.Length == 0) options = Templates.Where(t => t.Definition == def).ToArray();
        return FromTemplate(a, options[Rng.Next(options.Length)]);
    }

    private static QuestRecord FromTemplate(PlayerAccount a, Template t)
    {
        ulong chest = t.Chest == 0 ? 0 : AccountRules.Buckets.FirstOrDefault(b => b.BucketID == a.CurrentBucketId)?.EventChestGUID ?? 1;
        return new QuestRecord
        {
            QuestGuid = t.Guid, DefinitionGuid = t.Definition, TaskKind = t.Kind, Denominator = t.Target,
            RewardGold = t.Gold, RewardXp = t.Xp, RewardChest = chest, HeroGuid = t.Hero, CreatedUtc = DateTime.UtcNow,
        };
    }

    // Quests saved before the live GUIDs (2001-4002, invented) move to the live quest with the same objective, keeping
    // progress, slot, reward and completion; objectives with no live twin get the closest live quest of the same slot
    // (progress kept, capped below the new target unless it was completed). Quest inbox messages are renamed the same
    // way. Idempotent; returns true if the account changed.
    public static bool MigrateIds(PlayerAccount a)
    {
        bool changed = false;
        foreach (var q in a.Quests.ToList())
        {
            if (TemplateOf(q.QuestGuid) != null) continue;
            var t = TemplateOf(MapOldGuid(q.QuestGuid, q.HeroGuid));
            if (t == null || a.Quests.Any(x => x != q && x.QuestGuid == t.Guid))
            {
                a.Quests.Remove(q);   // Refresh hands out a live quest for the slot
                changed = true;
                continue;
            }
            // Progress carries over when the live quest counts the same thing (kills 750 -> 1200 too); a different
            // objective starts at 0. A completed quest stays completed (its reward is already in the inbox).
            bool sameKind = t.Kind == q.TaskKind;
            uint num = q.Completed ? t.Target : sameKind ? Math.Min(q.Numerator, t.Target - 1) : 0;
            q.QuestGuid = t.Guid; q.DefinitionGuid = t.Definition; q.TaskKind = t.Kind; q.HeroGuid = t.Hero;
            q.Denominator = t.Target; q.Numerator = num;
            changed = true;
        }
        foreach (var m in a.Messages.Where(m => m.Kind == "Quest" && TemplateOf(m.RefId) == null))
        {
            ulong nw = MapOldGuid(m.RefId, 0);
            if (nw != 0) { m.RefId = nw; changed = true; }
        }
        return changed;
    }

    // Old invented GUID -> live GUID (hero quests: the Quality Time quest of the same hero, Maximilian if unknown).
    private static ulong MapOldGuid(ulong old, ulong hero) => old switch
    {
        2001 => 11802,   // Win 5 Survival matchmade games -> Match Made in Battle (same goal)
        2002 => 10041,   // Win 3 games -> Triple Play: Win 3 matches (same goal)
        2003 => 10012,   // Get 9 stars -> Good Reviews: 3-star any map
        3001 => 11800,   // Win 2 Sabotage -> Beginner Saboteur (same goal)
        3002 => 11804,   // Kill 750 minions -> Orcacide: Kill 1200 minions
        4001 or 4002 => Templates.FirstOrDefault(t => t.Definition == 4 && t.Hero == hero)?.Guid ?? 165,
        _ => 0,
    };

    public static bool CanReplace(PlayerAccount a, ulong def) =>
        def != 1 && (!a.QuestReplacedUtc.TryGetValue(def, out var when) || when.Date < DateTime.UtcNow.Date);

    public static QuestRecord Replace(PlayerAccount a, QuestRecord q)
    {
        a.Quests.Remove(q);
        var n = New(a, q.DefinitionGuid, q.QuestGuid);
        a.Quests.Add(n);
        a.QuestReplacedUtc[q.DefinitionGuid] = DateTime.UtcNow;
        return n;
    }

    // Advances quests from a match. Completed quests put their reward in the inbox (NetworkQuestAwardMessage).
    public static List<QuestRecord> OnMatch(PlayerAccount a, MatchResult r)
    {
        Refresh(a);
        bool matchmade = r.GameType is eGameType.PVEMatchmadeSurvival or eGameType.MatchmadeSabotage or eGameType.MatchmadeChallenge;
        bool sabotage = r.GameType is eGameType.MatchmadeSabotage or eGameType.DirectSabotage;
        var st = r.Stats;
        var done = new List<QuestRecord>();
        foreach (var q in a.Quests.Where(q => !q.Completed))
        {
            uint value = q.TaskKind switch
            {
                "PlayGames" => 1u,
                "PlayMatchmade" => matchmade ? 1u : 0u,
                "WinGames" => r.Won ? 1u : 0u,
                "WinMatchmade" => r.Won && matchmade ? 1u : 0u,
                "WinMatchmadeSurvival" => r.Won && r.GameType == eGameType.PVEMatchmadeSurvival ? 1u : 0u,
                "KillMinions" => r.MinionKills,
                "KillMinionsSabotage" => sabotage ? r.MinionKills : 0u,
                "WinSabotage" => r.Won && sabotage ? 1u : 0u,
                "HeroMatchmadeGames" => matchmade && HeroMatches(r, q) ? 1u : 0u,
                "TrapsBuilt" => st?.TrapsBuilt ?? 0u,
                "TrapKills" => st?.TrapKills ?? 0u,
                "TrapDamage" => st?.PlayerTrapDamage ?? 0u,
                "Damage" => st?.TotalDamageDealt ?? 0u,
                "HeroDamageInMatch" => st?.TotalDamageDealt ?? 0u,
                "Combo" => st?.PlayerBestCombo ?? 0u,
                "CoinInMatch" => st?.CoinEarned ?? 0u,
                "StarsInMatch" => r.StarsEarned,
                _ => 0u,
            };
            uint next = PerMatch(q.TaskKind) ? Math.Max(q.Numerator, value) : q.Numerator + value;
            q.Numerator = Math.Min(q.Denominator, next);
            if (q.Numerator >= q.Denominator)
            {
                q.Completed = true;
                done.Add(q);
                AccountMessages.Add(a, "Quest", q.QuestGuid, q.DefinitionGuid, chestGuid: q.RewardChest, skulls: q.RewardGold);
                if (q.RewardXp > 0) AccountProgression.AddXp(a, q.RewardXp);
            }
        }
        return done;
    }

    // Objectives that must be met within one match: the best match counts, nothing adds up.
    private static bool PerMatch(string kind) => kind is "Combo" or "CoinInMatch" or "HeroDamageInMatch" or "StarsInMatch";

    // Quest box icon: UIQuestBox sets QuestIcon.spriteName = Quest.Icon and hides it when empty [client]. The menu's
    // UI atlas (resources.assets) holds exactly these quest sprites: Ico_quest_3star_map, _add_friends_create_party,
    // _deal_damage, _deal_damage_with_traps, _get_combo, _kill_bosses, _place_guardians, _play_x_endless_waves,
    // _reach_level, _socket_traps, _upgrade_traps, _win_games. Which live quest used which: GUESS by name.
    public static string Icon(string kind) => kind switch
    {
        "GetStars" or "StarsInMatch" => "Ico_quest_3star_map",
        "KillMinions" or "KillMinionsSabotage" or "Damage" or "HeroDamageInMatch" => "Ico_quest_deal_damage",
        "TrapsBuilt" or "TrapKills" or "TrapDamage" => "Ico_quest_deal_damage_with_traps",
        "Combo" => "Ico_quest_get_combo",
        _ => "Ico_quest_win_games",
    };

    private static bool HeroMatches(MatchResult r, QuestRecord q)
    {
        if (q.HeroGuid == 0) return true;
        var d = AccountGameData.ItemOrCard(r.HeroGuid);
        return d != null && d.Guid == q.HeroGuid;
    }

    public static QuestForNetwork ToNetwork(PlayerAccount a, QuestRecord q)
    {
        uint n = q.Numerator, d = q.Denominator;
        QuestTaskForNetwork task = q.TaskKind switch
        {
            "PlayMatchmade" => new PlayMatchmadeGameTaskForNetwork { Numerator = n, Denominator = d },
            "WinGames" => new WinNumberOfGamesTaskForNetwork { Numerator = n, Denominator = d },
            "WinMatchmade" or "WinMatchmadeSurvival" => new WinMatchmadeGamesTaskForNetwork { Numerator = n, Denominator = d },
            "KillMinions" or "KillMinionsSabotage" => new KillMinionsTaskForNetwork { Numerator = n, Denominator = d },
            "WinSabotage" => new PlayGameTypeTaskForNetwork { GameType = eGameType.MatchmadeSabotage, Numerator = n, Denominator = d },
            "HeroMatchmadeGames" => new HeroMatchmadeGameTaskForNetwork { HeroGUID = q.HeroGuid, Numerator = n, Denominator = d },
            "TrapsBuilt" => new TrapTaskForNetwork { Numerator = n, Denominator = d },
            "TrapKills" => new TrapKillsTaskForNetwork { Numerator = n, Denominator = d },
            "TrapDamage" => new TrapDamageTaskForNetwork { Numerator = n, Denominator = d },
            "Damage" or "HeroDamageInMatch" => new TotalDamageDealtTaskForNetwork { Numerator = n, Denominator = d },
            "Combo" => new ComboTaskForNetwork { Numerator = n, Denominator = d },
            "CoinInMatch" => new EarnCoinTaskForNetwork { Numerator = n, Denominator = d },
            "GetStars" or "StarsInMatch" => new GetStarsTaskForNetwork { Numerator = n, Denominator = d },
            _ => new PlayGamesTaskForNetwork { Numerator = n, Denominator = d },
        };
        task.Cumulative = !PerMatch(q.TaskKind);
        task.Completed = q.Completed;
        // QuestForNetwork.AwardItem is a QuestAward; a chest reward is listed as a ChestAward entry in it.
        var award = new QuestAward { QuestGUID = q.QuestGuid, QuestDefinitionGUID = q.DefinitionGuid };
        if (q.RewardChest != 0) award.Awards.Add(new ChestAward { EventChestGUID = q.RewardChest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
        if (q.RewardGold > 0) award.Awards.Add(new SkullsCredit { Quantity = q.RewardGold, HardAwardType = HardAwardTypes.Skulls });
        if (q.RewardXp > 0) award.Awards.Add(new BaseXP { Quantity = q.RewardXp, HardAwardType = HardAwardTypes.XP });
        return new QuestForNetwork
        {
            QuestGUID = q.QuestGuid, QuestDefinitionGUID = q.DefinitionGuid, Icon = Icon(q.TaskKind),
            QuestTasksForNetwork = new List<QuestTaskForNetwork> { task }, AwardItem = award, Completed = q.Completed,
        };
    }
}

public sealed partial class ClientSession
{
    private static void RegisterQuest()
    {
        On<RequestRefreshQuests>((s, m) =>
        {
            if (AccountQuests.Refresh(s.Account)) s.SaveAccount();
            s.PushQuests();
        });

        On<RequestReplaceQuest>((s, m) =>
        {
            var statuses = new List<ReplaceQuestStatus>();
            foreach (var guid in m.QuestGUIDs)
            {
                var q = s.Account.Quests.FirstOrDefault(x => x.QuestGuid == guid);
                var st = q == null ? eQuestOperationStatus.QuestDoesNotExist
                    : q.Completed || !AccountQuests.CanReplace(s.Account, q.DefinitionGuid) ? eQuestOperationStatus.CannotReplaceQuest
                    : eQuestOperationStatus.Success;
                if (st == eQuestOperationStatus.Success) AccountQuests.Replace(s.Account, q);
                statuses.Add(new ReplaceQuestStatus { QuestGUID = guid, Status = st });
            }
            s.SaveAccount();
            s.Send(new ResponseReplaceQuest { ReplaceQuestStatus = statuses }, m);
            s.PushQuests();
        });
    }

    public void PushQuests()
    {
        AccountQuests.Refresh(Account);
        Send(new PushActiveQuests
        {
            CanReplaceQuests = new ulong[] { 1, 2, 3, 4 }.Select(d => new CanReplaceQuests { QuestDefinitionProtoGUID = d, CanReplaceQuest = AccountQuests.CanReplace(Account, d) }).ToList(),
            Quests = Account.Quests.Select(q => AccountQuests.ToNetwork(Account, q)).ToList(),
        });
    }

    // ---------------------------------------------------------------- achievements

    // Achievement definitions (ResponseAchievementsProto) belong to the config area; wire them into
    // AccountRules.Achievements so progress can be pushed. Nothing is pushed while that list is empty, because the client
    // logs an error for every achievement GUID it has no proto for.
    public void PushAchievements()
    {
        if (AccountRules.Achievements.Count == 0) return;
        bool completedNow = AchievementSystem.Evaluate(Account);   // retroactive completion (login, any refresh)
        if (completedNow) SaveAccount();
        Send(new PushPlayerAchievements
        {
            Achievements = AccountRules.Achievements.Select(p =>
            {
                Account.Achievements.TryGetValue(p.AchievementGUID, out var rec);
                return new AchievementForNetwork
                {
                    AchievementGUID = p.AchievementGUID,
                    Completed = rec?.Completed ?? false,
                    AchievementTasksForNetwork = p.TaskProtos.Select(t =>
                    {
                        ulong num = 0;
                        rec?.Tasks.TryGetValue(t.TaskGUID, out num);
                        return new AchievementTaskForNetwork { TaskGUID = t.TaskGUID, Numerator = Math.Min(num, t.Denominator), Denominator = t.Denominator, Completed = num >= t.Denominator };
                    }).ToList(),
                };
            }).ToList()
        });
        if (completedNow) PushNewMessages();   // achievement reward messages
    }

    // Advances one achievement task (for the match area or anything that tracks a feat). Completing every task grants the
    // achievement's AwardItem through the inbox. Pushes the new progress.
    public void ProgressAchievement(ulong achievementGuid, uint taskGuid, ulong amount, bool absolute = false)
    {
        var proto = AccountRules.Achievements.FirstOrDefault(p => p.AchievementGUID == achievementGuid);
        if (proto == null) return;
        if (!Account.Achievements.TryGetValue(achievementGuid, out var rec))
            Account.Achievements[achievementGuid] = rec = new AchievementRecord { Guid = achievementGuid };
        if (rec.Completed) return;
        rec.Tasks.TryGetValue(taskGuid, out var cur);
        rec.Tasks[taskGuid] = absolute ? Math.Max(cur, amount) : cur + amount;
        if (proto.TaskProtos.All(t => rec.Tasks.TryGetValue(t.TaskGUID, out var n) && n >= t.Denominator))
        {
            rec.Completed = true;
            var (gold, skulls, gibs, xp, items, chests) = AccountInventory.Unpack(proto.AwardItem);
            AccountMessages.Add(Account, "Achievement", achievementGuid, 0, chestGuid: chests.FirstOrDefault(), gold: gold, skulls: skulls, gibs: gibs, items: items);
            if (xp > 0) AccountProgression.AddXp(Account, xp);
        }
        SaveAccount();
        PushAchievements();
        PushNewMessages();
    }
}
