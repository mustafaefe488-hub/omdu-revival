using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// What the match area reports after a game, for ClientSession.ApplyMatchResult.
public sealed class MatchResult
{
    public eGameType GameType { get; set; }
    public ulong MapGuid { get; set; }
    public ulong HeroGuid { get; set; }          // hero ITEM GUID (e.g. 100005 Maximilian); card GUIDs are accepted too
    public ulong DeckId { get; set; }
    public bool Won { get; set; }
    public bool Cancelled { get; set; }          // cancelled / crashed games award nothing
    public bool LeftEarly { get; set; }          // leaver: participation XP only, no skulls/chest (GUESS (searched: leaver rules not documented))
    public uint StarsEarned { get; set; }        // 0-5
    public uint WavesReached { get; set; }
    public uint GameSeconds { get; set; }
    public uint PlayerKills { get; set; }
    public uint PlayerDeaths { get; set; }
    public uint MinionKills { get; set; }
    public uint Assists { get; set; }
    // Extra account XP from another source, added on top. NOT DataPlayerStats.ExperiencePointsGained: the client labels
    // that stat "PostGameStatsPage_HeroLevelCAPS" (UIPostPlayerStatRow), i.e. the in-match battle level (1-20).
    public uint ExtraXp { get; set; }
    public uint ExtraGold { get; set; }          // SKULLS the game itself reports (DataPlayerStats.SoftCurrencyWon; soft currency = Skulls), added on top
    public ulong CampaignId { get; set; }        // campaign / prologue missions
    public ulong MissionId { get; set; }
    public ulong ChallengeId { get; set; }       // weekly challenge
    public ulong KeystoneId { get; set; }        // keystone (chaos) runs
    public ulong RunScore { get; set; }
    public ulong BucketId { get; set; }          // optional; otherwise looked up from AccountRules.Buckets[].GameMaps
    public Guid GameStateId { get; set; }
    public DataPlayerStats Stats { get; set; }   // this player's post-game stats row (feats: coin, combo, traps built...)
    public bool PartyLeader { get; set; }        // led a party of 2+ in this game (feat "Fearless Leader")
    public uint RiftPointsLeft { get; set; }     // rift points the team kept (community goal RiftPointsRemaining)
    public int Humans { get; set; } = 1;         // people in the game, bots not counted (ProgressMod party bonus)
}

public static class AccountProgression
{
    // ---------------------------------------------------------------- account XP / levels

    // Adds XP; returns one LevelUpAward per level gained, with that level's PacketLevelUnlock.PlayerAward applied.
    public static List<BaseAwardItem> AddXp(PlayerAccount a, uint xp)
    {
        var awards = new List<BaseAwardItem>();
        a.TotalXp += xp;
        if (a.Level >= AccountRules.MaxLevel) { a.Xp += xp; ProgressMod.AddPrestigeXp(a, xp); return awards; }
        a.Xp += xp;
        while (a.Level < AccountRules.MaxLevel)
        {
            uint need = AccountRules.XpNeededForLevel(a.Level + 1);
            if (need == 0 || a.Xp < need) break;
            a.Xp -= need;
            a.Level++;
            awards.Add(GrantLevelUnlock(a, a.Level));
        }
        if (a.Level >= AccountRules.MaxLevel) { ProgressMod.AddPrestigeXp(a, a.Xp); a.Xp = 0; }
        RefreshBucketUnlocks(a);
        return awards;
    }

    public static LevelUpAward GrantLevelUnlock(PlayerAccount a, uint level)
    {
        var award = new LevelUpAward { Level = level };
        var unlock = AccountRules.LevelUnlocks.FirstOrDefault(u => u.PlayerLevel == level);
        if (unlock?.PlayerAward != null)
        {
            var (gold, skulls, gibs, _, items, chests) = AccountInventory.Unpack(unlock.PlayerAward);
            award.Awards.AddRange(a.ApplyGrants(gold, skulls, gibs, items));
            foreach (var c in chests) AccountMessages.Add(a, "LevelUp", level, 0, chestGuid: c);
            foreach (var h in items.Select(i => AccountGameData.ItemOrCard(i.Guid)).Where(d => d?.Type == eInventoryProtoType.PlayerCharacter))
                a.HeroFor(h.Guid);
        }
        return award;
    }

    // ---------------------------------------------------------------- hero XP / levels

    // PacketHeroLevelReward.ExperiencePoints is read as the XP needed to go from level-1 to level (GUESS (searched)).
    public static uint HeroXpForNextLevel(uint level) =>
        AccountRules.HeroLevelRewards.FirstOrDefault(r => r.Level == level + 1)?.ExperiencePoints ?? 0;

    public static List<BaseAwardEntry> AddHeroXp(PlayerAccount a, ulong heroGuid, uint xp, out bool leveled)
    {
        leveled = false;
        var entries = new List<BaseAwardEntry>();
        var h = a.HeroFor(heroGuid);
        h.Xp += xp;
        while (true)
        {
            uint need = HeroXpForNextLevel(h.Level);
            if (need == 0 || h.Xp < need) break;
            h.Xp -= need;
            h.Level++;
            leveled = true;
            var reward = AccountRules.HeroLevelRewards.FirstOrDefault(r => r.Level == h.Level);
            if (reward != null)
            {
                var (gold, skulls, rxp, items, chests) = AccountInventory.Unpack(reward.Awards);
                entries.AddRange(a.ApplyGrants(gold, skulls, 0, items));
                if (rxp > 0) AddXp(a, rxp);
                foreach (var c in chests) AccountMessages.Add(a, "HeroWin", heroGuid, 0, chestGuid: c);
            }
        }
        if (HeroXpForNextLevel(h.Level) == 0) h.Xp = 0;   // max hero level
        return entries;
    }

    // ---------------------------------------------------------------- buckets

    public static void RefreshBucketUnlocks(PlayerAccount a)
    {
        foreach (var b in AccountRules.Buckets.OrderBy(b => b.LevelRequired).ThenBy(b => b.BucketID))
        {
            if (!a.Buckets.TryGetValue(b.BucketID, out var rec)) a.Buckets[b.BucketID] = rec = new BucketRecord { BucketId = b.BucketID };
            bool prereq = b.PrerequisiteBucketID == 0 || (a.Buckets.TryGetValue(b.PrerequisiteBucketID, out var p) && p.Unlocked);
            if (!rec.Unlocked && prereq && a.Level >= b.LevelRequired) rec.Unlocked = true;
        }
        var top = a.Buckets.Values.Where(b => b.Unlocked).Select(b => b.BucketId).DefaultIfEmpty(1ul).Max();
        a.CurrentBucketId = top;
    }

    private static readonly Random Rng = new();
    public static bool Roll(int percent) { lock (Rng) return Rng.Next(100) < percent; }
    public static int RollIndex(int count) { lock (Rng) return Rng.Next(count); }

    public static ulong BucketForMap(ulong mapGuid, ulong fallback) =>
        AccountRules.Buckets.FirstOrDefault(b => b.GameMaps.Contains(mapGuid))?.BucketID ?? fallback;
}

public sealed partial class ClientSession
{
    // Applies a finished game to this player's account and pushes every changed piece of state to the client.
    // Returns the PlayerAwardNotification describing the rewards (sent to the client too when send == true).
    public PlayerAwardNotification ApplyMatchResult(MatchResult r, bool send = true)
    {
        var a = Account;
        var note = new PlayerAwardNotification { StartingLevel = a.Level, StartingXP = a.Xp, RewardPercentage = 100, GameStateID = r.GameStateId, ShowPostGameRewards = true };
        if (r.Cancelled)
        {
            note.EndingLevel = a.Level; note.EndingXP = a.Xp;
            if (send) Send(note);
            return note;
        }

        var hero = AccountGameData.ItemOrCard(r.HeroGuid);
        ulong heroGuid = hero?.Type == eInventoryProtoType.PlayerCharacter ? hero.Guid : 0;
        bool rewarded = !r.LeftEarly;
        bool isCampaign = r.GameType == eGameType.PVECampaign || r.GameType == eGameType.Tutorial;

        bool isSabotage = r.GameType is eGameType.MatchmadeSabotage or eGameType.DirectSabotage;
        // Endless never ends in victory; its stars come from waves survived (5/10/15/20/25). The star milestones and the
        // hero victory chest ("the first time a battleground is defeated or wave 5 is surpassed in endless with a new
        // hero" [Steam "Chest Guide" 907776348, wiki Chest]) count for Endless without a win.
        bool isEndless = r.GameType == eGameType.PVERift || ConfigData.FindMap(r.MapGuid)?.Type == eMapGameType.MapGameType_Rift;
        bool starsCount = r.Won || isEndless;
        bool heroVictory = r.Won || (isEndless && r.WavesReached > 5);
        ulong bucket = r.BucketId != 0 ? r.BucketId : AccountProgression.BucketForMap(r.MapGuid, a.CurrentBucketId);
        var bucketsBefore = a.Buckets.Values.Where(b => b.Unlocked).Select(b => b.BucketId).ToHashSet();

        // XP and skulls (the soft currency: the post-game screen sums HardAwardTypes.Skulls entries, GameSummaryData).
        uint baseXp = AccountRules.XpPerMatch + AccountRules.XpPerWave * r.WavesReached + r.ExtraXp;
        uint winXp = r.Won ? AccountRules.XpPerWin : 0;
        uint starPercent = starsCount ? Math.Min(AccountRules.StarBonusPercentPerStar * Math.Min(r.StarsEarned, 5u), AccountRules.StarBonusPercentMax) : 0;
        uint starXp = (baseXp + winXp) * starPercent / 100;   // "Get more XP with every star you earn (up to +30%)!"
        uint skulls = rewarded
            ? (AccountRules.SkullsPerMatch + (r.Won ? AccountRules.SkullsPerWin : 0)) * AccountRules.SkullDifficultyFactor(bucket) + r.ExtraGold
            : 0;

        // First-time star milestones on this map: 1/2/4 stars pay skulls, 3/5 stars a victory chest (AccountRules).
        // Each one is its own StarAwards item (EarnedStars = that star, its skulls/chest as entries): the map summary
        // panel (MapSummaryData) puts a StarAwards with entries under star N of its star row ("new star reward"),
        // sums them into the cumulative reward and plays a chest into the inventory; entry-less ones it skips.
        var newMilestoneChests = new List<uint>();
        var starRewards = new List<StarAwards>();
        uint milestoneSkulls = 0;
        ulong starChest = AccountRules.Buckets.FirstOrDefault(x => x.BucketID == bucket)?.EventChestGUID ?? bucket;
        if (starsCount && rewarded && r.MapGuid != 0 && !isCampaign)
        {
            a.StarsByMap.TryGetValue(r.MapGuid, out int prevStars);
            for (uint st = (uint)Math.Max(prevStars, 0) + 1; st <= Math.Min(r.StarsEarned, 5u); st++)
            {
                var star = new StarAwards { GameMapID = r.MapGuid, GameType = r.GameType, BucketID = bucket, EarnedStars = st, GameStateID = r.GameStateId };
                uint sk = AccountRules.StarMilestoneSkulls[st];
                if (sk > 0) star.Awards.Add(new SkullsCredit { Quantity = sk, HardAwardType = HardAwardTypes.Skulls });
                milestoneSkulls += sk;
                if (AccountRules.StarMilestoneGivesChest(st))
                {
                    newMilestoneChests.Add(st);
                    if (starChest != 0) star.Awards.Add(new ChestAward { EventChestGUID = starChest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
                }
                if (star.Awards.Count > 0) starRewards.Add(star);
            }
        }

        uint gameSkulls = skulls;
        var results = new GameResultsAward();
        results.Awards.Add(new BaseXP { Quantity = baseXp, HardAwardType = HardAwardTypes.XP });
        if (winXp > 0) results.Awards.Add(new WinningXP { Quantity = winXp, HardAwardType = HardAwardTypes.XP });
        if (starXp > 0) results.Awards.Add(new BonusXP { Quantity = starXp, HardAwardType = HardAwardTypes.XP });
        if (skulls > 0) results.Awards.Add(new BonusSkulls { Quantity = skulls, HardAwardType = HardAwardTypes.Skulls });
        uint totalXp = baseXp + winXp + starXp;
        uint earnedXp = totalXp;   // bonuses below are percentages of the game's own XP
        uint mmPercent = AccountRules.MatchmakingBonusPercent(r.GameType);
        if (mmPercent > 0 && rewarded)
        {
            uint mmXp = earnedXp * mmPercent / 100;
            if (mmXp > 0) { results.Awards.Add(new MatchmakingBonusXP { Quantity = mmXp, HardAwardType = HardAwardTypes.XP }); totalXp += mmXp; }
        }
        bool ownsHero = heroGuid != 0 && a.Inventory.Values.Any(i => i.Owned && i.Type == eInventoryProtoType.PlayerCharacter && i.Guid == heroGuid);
        uint ownedXp = ownsHero && rewarded ? earnedXp * AccountRules.OwnedHeroBonusPercent / 100 : 0;
        if (ownedXp > 0) { results.Awards.Add(new OwnedHeroBonusXPAward { Quantity = ownedXp, HardAwardType = HardAwardTypes.XP }); totalXp += ownedXp; }
        if (a.Boosts.Any(b => b.Type == ePlayerBoostType.SurvivalBonus && b.ExpiresUtc > DateTime.UtcNow))
        {
            uint passXp = earnedXp * AccountRules.BattlePassXpPercent / 100, passSkulls = (skulls + milestoneSkulls) * AccountRules.BattlePassSkullPercent / 100;
            if (passXp > 0) results.Awards.Add(new PlayerBoostBonusXPEntry { BoostType = ePlayerBoostType.SurvivalBonus, Quantity = passXp, HardAwardType = HardAwardTypes.XP });
            if (passSkulls > 0) results.Awards.Add(new PlayerBoostBonusSkullsEntry { BoostType = ePlayerBoostType.SurvivalBonus, Quantity = passSkulls, HardAwardType = HardAwardTypes.Skulls });
            totalXp += passXp; skulls += passSkulls;
        }
        // Mod mode: percentages of the game's own XP and skulls, before milestones and Battle Pass. Smallest boost last: the
        // reward page's running XP counter skips the last boost when the player has no Battle Pass (its total is right).
        var mod = ProgressMod.OnGame(a, r, earnedXp, gameSkulls, (uint)Math.Clamp(bucket, 1ul, 4ul));
        foreach (var (kind, xp) in mod.Xp.OrderByDescending(x => x.Xp))
            results.Awards.Add(new CommunityEventXPBoostAward { EventBoostID = ProgressModPage.BoostId(kind), Quantity = xp, HardAwardType = HardAwardTypes.XP });
        if (mod.Skulls > 0) results.Awards.Add(new BonusSkulls { Quantity = mod.Skulls, HardAwardType = HardAwardTypes.Skulls });
        totalXp += mod.TotalXp; skulls += mod.Skulls;
        skulls += milestoneSkulls;   // their entries are on the StarAwards items (GameSummaryData sums every Skulls entry)
        a.Skulls += skulls;
        note.Items.Add(results);
        var levelUps = AccountProgression.AddXp(a, totalXp);
        note.Items.AddRange(levelUps);
        // A level-up that opens a difficulty shows the client's "difficulty unlocked" post-game page (BucketUnlockData).
        foreach (var b in a.Buckets.Values.Where(b => b.Unlocked && !bucketsBefore.Contains(b.BucketId)).OrderBy(b => b.BucketId))
            note.Items.Add(new BucketUnlockAward { BucketID = (uint)b.BucketId });

        // Sabotage consumable chest (AccountRules.SabotageChest), shown on the post-game panel and claimed from the inbox.
        if (isSabotage && rewarded)
        {
            ulong sabChest = AccountRules.SabotageChest(r.WavesReached, r.Won);
            results.Awards.Add(new ChestAward { EventChestGUID = sabChest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
            AccountMessages.Add(a, "Sabotage", r.MapGuid, 0, chestGuid: sabChest, gameType: r.GameType);
        }

        // Chaos Trials win chest for the tier just beaten (AccountRules.ChaosChestSkullsPerTierPerDifficulty). The skulls
        // and items are rolled here and sent as one inbox message: opening chest 41xx-44xx through StoreChests would also
        // hand out a new key.
        if (r.KeystoneId != 0 && r.Won && rewarded)
        {
            var k = a.Keystones.FirstOrDefault(x => x.Id == r.KeystoneId && x.Active);
            var tpl = k == null ? null : AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == k.TemplateGuid);
            if (k != null)
            {
                uint diff = (uint)Math.Clamp(tpl?.BucketId ?? bucket, 1ul, 4ul);
                uint chaosSkulls = AccountRules.ChaosChestSkullsPerTierPerDifficulty * diff * (uint)Math.Max(1, k.Level);
                var cards = StoreChests.Open(a, diff);   // bucket chest N rolls N+1 items = 2/3/4/5, the Chaos chest counts
                AccountMessages.Add(a, "Keystone", k.Id, 0, skulls: chaosSkulls + cards.Skulls, items: cards.Items);
                var win = new KeystoneWinAward { KeystoneID = k.Id, BucketID = diff, Level = k.Level };
                win.Awards.Add(new SkullsCredit { Quantity = chaosSkulls + cards.Skulls, HardAwardType = HardAwardTypes.Skulls });
                win.Awards.AddRange(cards.Items.Select(i => new ItemAward { AwardInventoryGUID = i.Guid, Quantity = i.Count, HardAwardType = HardAwardTypes.ItemCredit }));
                note.Items.Add(win);
            }
        }

        // Random Chaos Key discovery in other modes (AccountRules.ChaosKeyDropPercent).
        if (r.KeystoneId == 0 && rewarded && !isCampaign && r.GameType != eGameType.Tutorial
            && AccountProgression.Roll(AccountRules.ChaosKeyDropPercent) && AccountGameData.KeystoneTemplates.Length > 0)
        {
            var unlocked = a.Buckets.Values.Where(b => b.Unlocked).Select(b => b.BucketId).DefaultIfEmpty(1ul).ToList();
            ulong keyBucket = unlocked[AccountProgression.RollIndex(unlocked.Count)];
            var tpl = AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.BucketId == keyBucket) ?? AccountGameData.KeystoneTemplates[0];
            var ks = AccountKeystones.Grant(a, tpl.Guid, 1);
            var keyAward = new KeystoneAward { KeystoneDetailID = ks.Id };
            keyAward.Awards.Add(new KeystoneGrantEntry
            {
                KeystoneDetailID = ks.Id, TemplateProtoGUID = ks.TemplateGuid, Level = ks.Level, MapGUID = ks.MapGuid,
                LivesStarting = ks.LivesStarting, LivesRemaining = ks.LivesRemaining, RerollsRemaining = ks.RerollsRemaining,
                ModifierGUIDs = new List<ulong>(ks.Modifiers), Quantity = 1, HardAwardType = HardAwardTypes.KeystoneGrant,
            });
            note.Items.Add(keyAward);
        }

        // Stats.
        a.Stats.Games++; if (r.Won) a.Stats.Wins++;
        a.Stats.PlayerKills += r.PlayerKills; a.Stats.PlayerDeaths += r.PlayerDeaths; a.Stats.MinionKills += r.MinionKills;
        if (r.GameType is eGameType.PVEMatchmadeSurvival or eGameType.PVEDirectSurvival) { a.Stats.SurvivalGames++; if (r.Won) a.Stats.SurvivalWins++; }
        if (r.GameType is eGameType.MatchmadeSabotage or eGameType.DirectSabotage) { a.Stats.SiegeGames++; if (r.Won) a.Stats.SiegeWins++; }

        // Hero.
        BaseAwardItem heroAward = null;
        if (heroGuid != 0)
        {
            var h = a.HeroFor(heroGuid);
            h.Games++; if (r.Won) h.Wins++;
            h.PlayerKills += r.PlayerKills; h.PlayerDeaths += r.PlayerDeaths; h.MinionKills += r.MinionKills; h.Assists += r.Assists;
            uint heroXp = AccountRules.HeroXpPerMatch + (r.Won ? AccountRules.HeroXpPerWin : 0);
            var heroEntries = AccountProgression.AddHeroXp(a, heroGuid, heroXp, out bool heroLeveled);
            heroAward = heroLeveled ? new HeroLevelUpAward() : new HeroProgressAward();
            heroAward.Awards.Add(new BaseXP { Quantity = heroXp, HardAwardType = HardAwardTypes.XP });
            heroAward.Awards.AddRange(heroEntries);
            note.Items.Add(heroAward);
            if (r.MapGuid != 0)
            {
                if (!h.Maps.TryGetValue(r.MapGuid, out var m)) h.Maps[r.MapGuid] = m = new HeroMapRecord { MapGuid = r.MapGuid };
                bool firstWin = heroVictory && !m.Won;
                m.PlayedOn = DateTime.UtcNow;
                m.HighestStars = Math.Max(m.HighestStars, r.StarsEarned);
                if (r.Won && (m.BestTimeSeconds == 0 || r.GameSeconds < m.BestTimeSeconds)) m.BestTimeSeconds = r.GameSeconds;
                m.Won |= heroVictory;
                if (firstWin && !isCampaign)
                {
                    // SOURCE: Release 1.6 notes "By beating a battleground or weekly challenge for the first time with each
                    // hero" earns that difficulty's hero victory chest (EventChests.xml 201-204 "HeroicChest").
                    ulong heroBucket = r.BucketId != 0 ? r.BucketId : AccountProgression.BucketForMap(r.MapGuid, a.CurrentBucketId);
                    ulong heroChest = AccountRules.Buckets.FirstOrDefault(x => x.BucketID == heroBucket)?.HeroEventChestGUID ?? 0;
                    if (heroChest != 0 && rewarded)
                    {
                        AccountMessages.Add(a, "HeroWin", heroGuid, r.MapGuid, chestGuid: heroChest);
                        // Only WITH its chest entry: MapSummaryAnimation shows a HeroWinAward ("new hero victory") and
                        // waits for its chest to fly into the inventory before it reveals the star rows; one without a
                        // chest left the battleground summary stuck half-drawn (empty rows, no rewards, Next dead).
                        var win = new HeroWinAward { HeroGUID = heroGuid, MapGUID = r.MapGuid };
                        win.Awards.Add(new ChestAward { EventChestGUID = heroChest, Quantity = 1, HardAwardType = HardAwardTypes.EventChest });
                        note.Items.Add(win);
                    }
                }
            }
        }

        // Stars per map, bucket stars and the bucket chest.
        if (r.MapGuid != 0 && !isCampaign)
        {
            a.StarsByMap.TryGetValue(r.MapGuid, out int oldStars);
            if (r.StarsEarned > oldStars)
            {
                a.StarsByMap[r.MapGuid] = (int)r.StarsEarned;
                if (a.Buckets.TryGetValue(bucket, out var b)) b.Stars += r.StarsEarned - (uint)oldStars;
                Send(new PushStarAwardEarnedEntry { EarnedStar = new StarAwardEarnedEntry { GameMapID = r.MapGuid, StarAwardsEarned = (int)r.StarsEarned } });
            }
            if (starRewards.Count > 0) note.Items.AddRange(starRewards);
            else note.Items.Add(new StarAwards { GameMapID = r.MapGuid, GameType = r.GameType, BucketID = bucket, EarnedStars = r.StarsEarned, GameStateID = r.GameStateId });
            // First 3-star and first 5-star result on a battleground each drop that bucket's victory chest.
            // SOURCE: https://orcsmustdieunchained.gamepedia.com/Survival (see AccountRules.StarMilestoneSkulls).
            foreach (uint st in newMilestoneChests)
                if (starChest != 0) AccountMessages.Add(a, "Star", r.MapGuid, bucket, chestGuid: starChest, stars: st, gameType: r.GameType);
        }

        // Campaign / prologue mission.
        if (r.MissionId != 0)
        {
            if (!a.Missions.TryGetValue(r.MissionId, out var mission))
                a.Missions[r.MissionId] = mission = new MissionRecord { MissionId = r.MissionId, CampaignId = r.CampaignId != 0 ? r.CampaignId : 1 };
            mission.DeckId = r.DeckId;
            mission.Stars = Math.Max(mission.Stars, (int)r.StarsEarned);
            bool firstClear = r.Won && mission.Status != eMissionStatus.Completed;
            mission.Status = r.Won ? eMissionStatus.Completed : (mission.Status == eMissionStatus.Completed ? eMissionStatus.Completed : eMissionStatus.Started);
            if (firstClear) note.Items.AddRange(GrantMissionAwards(mission.CampaignId, r.MissionId));
        }

        // Weekly challenge.
        if (r.ChallengeId != 0)
        {
            if (!a.Challenges.TryGetValue(r.ChallengeId, out var c)) a.Challenges[r.ChallengeId] = c = new ChallengeRecord { ChallengeId = r.ChallengeId };
            c.Stars = Math.Max(c.Stars, (int)r.StarsEarned);
            c.Status = r.Won || c.Status == eChallengeStatus.Completed ? eChallengeStatus.Completed : eChallengeStatus.Attempted;
        }

        // Keystone run.
        if (r.KeystoneId != 0) AccountKeystones.ApplyRun(a, r.KeystoneId, r.Won, r.RunScore);

        // MMR (simple Elo-ish step, GUESS (searched: the live rating formula was never published)).
        if (r.GameType is eGameType.PVEMatchmadeSurvival or eGameType.MatchmadeSabotage or eGameType.MatchmadeChallenge)
        {
            if (!a.Mmr.TryGetValue(r.GameType, out var mmr)) a.Mmr[r.GameType] = mmr = new MmrRecord();
            mmr.Mmr = Math.Max(0, mmr.Mmr + (r.Won ? 25 : -15));
        }

        // Quests / achievements.
        var completedQuests = AccountQuests.OnMatch(a, r);
        AchievementSystem.OnMatch(a, r);
        CommunityEventProgress.OnMatch(this, r, note);
        ProgressMod.PayMilestones(a);   // after the stars are stored
        AchievementSystem.Evaluate(a);

        note.EndingLevel = a.Level;
        note.EndingXP = a.Xp;
        SaveAccount();

        PushAccount();
        PushInventory();
        PushHeroStats(heroGuid != 0 ? new[] { heroGuid } : null);
        PushProgress(heroGuid, levelUps.LastOrDefault(), heroAward);
        PushBucketProgress();
        if (r.MissionId != 0) PushCampaignProgress();
        if (r.ChallengeId != 0) PushChallengeProgress();
        if (r.KeystoneId != 0 || note.Items.Any(i => i is KeystoneAward)) PushKeystones();
        PushMmr();
        if (completedQuests.Count > 0) Send(new PushCompletedQuests { Quests = completedQuests.Select(q => AccountQuests.ToNetwork(a, q)).ToList() });
        PushQuests();
        PushAchievements();
        PushNewMessages();
        PartyManager.BroadcastMemberUpdate(a.AccountId);   // party panel shows the new level
        if (ProgressMod.Enabled) Send(CommunityEvents.BuildList(a));   // goal texts and targets move on
        CommunityEventProgress.BroadcastUpdate();           // community goal totals
        if (send) Send(note);
        return note;
    }

    // Applies PacketCampaignMission.MissionAwards of a mission (from AccountRules.Campaigns) the first time it is cleared.
    private List<BaseAwardItem> GrantMissionAwards(ulong campaignId, ulong missionId)
    {
        var list = new List<BaseAwardItem>();
        var mission = AccountRules.Campaigns.Where(c => campaignId == 0 || c.CampaignID == campaignId)
            .SelectMany(c => c.SequentialMissions.Concat(c.NonSequentialMissions)).FirstOrDefault(m => m.MissionID == missionId);
        if (mission == null) return list;
        foreach (var award in mission.MissionAwards)
        {
            var (gold, skulls, gibs, xp, items, chests) = AccountInventory.Unpack(award);
            var granted = new GameResultsAward();
            granted.Awards.AddRange(Account.ApplyGrants(gold, skulls, gibs, items));
            if (xp > 0) list.AddRange(AccountProgression.AddXp(Account, xp));
            foreach (var c in chests) AccountMessages.Add(Account, "Store", missionId, 0, chestGuid: c);
            list.Add(granted);
        }
        return list;
    }

    // Sends PushPlayerMessages with any inbox messages the client has not seen yet in this session.
    private readonly HashSet<ulong> _messagesSent = new();
    public void PushNewMessages()
    {
        var fresh = Account.Messages.Where(m => !_messagesSent.Contains(m.Id)).ToList();
        if (fresh.Count == 0) return;
        foreach (var m in fresh) _messagesSent.Add(m.Id);
        PushMessages(fresh);
    }
}
