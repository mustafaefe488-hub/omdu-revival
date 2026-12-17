using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Builders that turn the persisted PlayerAccount into the client's push messages, plus the Push* helpers other areas
// (match results, lobby) can call after changing the account.
public sealed partial class ClientSession
{
    public void SaveAccount()
    {
        if (Account != null) _db.Save(Account);
    }

    public PushPlayerAccount BuildPlayerAccount() => new()
    {
        AccountSUID = Account.AccountId,
        Name = Account.Name,
        GuildID = SocialStore.GuildInfo(Account.AccountId).Id,        // guilds live in SocialStore (GuildSystem.cs)
        GuildName = SocialStore.GuildInfo(Account.AccountId).Name,
        GuildTag = SocialStore.GuildInfo(Account.AccountId).Tag,
        SoftCurrency = Account.Skulls,   // client: SoftCurrency is shown with the skull icon (RNavPanel2.ProfileSkullLabel)
        HardCurrency = Account.Gold,     // and checked against ePriceCurrencyType.Skulls prices; HardCurrency = Gold
        GibsCurrency = Account.Gibs,
        PlayerLevel = Account.Level,
        ExperiencePoints = Account.Xp,
        EventCode = eAccountDataEventCodes.AccountDataEventCodes_None,
        IsRobotEmployee = false,
        Avatar = Account.Nameplate.Avatar,
        Badge = Account.Nameplate.Badge,
        Background = Account.Nameplate.Background,
        Title = Account.Nameplate.Title,
        IsDeckEditorAvailable = true,   // GUESS: the deck editor was open to everyone (RHomePageMgr only uses level 3 for its intro tutorial)
        PlayerMMR = BuildMmr(),
        IsCertifiedStreamer = false,
    };

    private List<MMREntry> BuildMmr() =>
        Account.Mmr.Select(kv => new MMREntry { GameType = kv.Key, MMR = kv.Value.Mmr, IsRanked = kv.Value.Ranked }).ToList();

    public void PushAccount() => Send(BuildPlayerAccount());

    public void PushInventory(IEnumerable<ulong> onlyGuids = null)
    {
        var items = onlyGuids == null
            ? Account.FullInventory()
            : onlyGuids.Distinct().Select(g => Account.Find(g)).Where(i => i != null).Select(i => i.ToEntry()).ToList();
        if (items.Count == 0) items = Account.FullInventory();   // the client treats an empty push as a failure
        Send(new PushPlayerInventoryUpdate { Items = items });
        RefreshAchievements();   // trap tiers, parts, chests opened...
    }

    public void PushHeroStats(IEnumerable<ulong> onlyHeroes = null)
    {
        var heroes = Account.Heroes.Values.Where(h => onlyHeroes == null || onlyHeroes.Contains(h.HeroCardGuid));
        Send(new PushHeroStats
        {
            HeroStats = heroes.Select(h => new PlayerHeroStats
            {
                HeroCardGUID = h.HeroCardGuid,
                Win = h.Wins,
                Games = h.Games,
                PlayerKills = h.PlayerKills,
                PlayerDeaths = h.PlayerDeaths,
                MinionKills = h.MinionKills,
                AssistKills = h.Assists,
                SelectedSkinGUID = h.SelectedSkinGuid,
                SelectedHeroicDyeID = h.SelectedDyeId,
                Level = h.Level,
                ExperiencePoints = h.Xp,
                MapStats = h.Maps.Values.Select(m => new PlayerHeroMapStat
                {
                    MapGUID = m.MapGuid,
                    HighestStarsEarned = m.HighestStars,
                    IsWinner = m.Won,
                    PlayedOn = m.PlayedOn == default ? DateTime.UtcNow : m.PlayedOn,
                    GameTimeSeconds = m.BestTimeSeconds,
                }).ToList(),
            }).ToList()
        });
    }

    public void PushTutorialProgress() => Send(new PushTutorialProgress
    {
        TutorialProgress = Account.Tutorial.Select(t => new PacketTutorialProgress
        {
            SceneID = t.Scene, InProgress = t.InProgress, IsComplete = t.IsComplete, NextSection = t.NextSection, TabID = t.TabId
        }).ToList()
    });

    public void PushBoosts()
    {
        var now = DateTime.UtcNow;
        Send(new PushPlayerBoostStatus
        {
            PlayerBoosts = Account.Boosts.Select(b => new PlayerBoostStatus { BoostType = b.Type, IsActive = b.ExpiresUtc > now, Expiration = b.ExpiresUtc }).ToList()
        });
    }

    public void PushCampaignProgress()
    {
        AccountTutorial.ApplyPrologueSkip(Account);
        // One push carries every mission; the client merges entries by MissionID.
        Send(new PushPlayerCampaignProgress
        {
            CampaignID = 1,
            CraftedItemGUID = Account.PrologueCraftedItemGuid,
            IsSurvivalUnlocked = Account.SurvivalUnlockedAck,
            IsSiegeUnlocked = Account.SiegeUnlockedAck,
            IsWorkshopTaskComplete = Account.WorkshopTaskCompleteAck,
            MissionProgress = Account.Missions.Values.Select(m => new PlayerMissionProgressForNetwork
            {
                CampaignID = m.CampaignId, MissionID = m.MissionId, DeckID = m.DeckId, StarsEarned = m.Stars, Status = m.Status
            }).ToList(),
        });
    }

    public void PushBucketProgress()
    {
        AccountProgression.RefreshBucketUnlocks(Account);
        Send(new PushPlayerBucketProgress
        {
            CurrentBucketID = Account.CurrentBucketId,
            Buckets = Account.Buckets.Values.OrderBy(b => b.BucketId).Select(b => new PlayerBucketProgress
            {
                BucketID = b.BucketId, StarsObtained = b.Stars, IsUnlocked = b.Unlocked
            }).ToList()
        });
    }

    public void PushChallengeProgress()
    {
        var ch = AccountRules.ActiveChallenge;
        if (ch == null) return;
        Account.Challenges.TryGetValue(ch.ChallengeID, out var rec);
        Send(new PushPlayerChallengeProgress
        {
            ChallengeID = ch.ChallengeID,
            Status = rec?.Status ?? eChallengeStatus.None,
            StarsEarned = rec?.Stars ?? 0,
            ViewedChallenge = rec?.Viewed ?? false,
        });
    }

    public void PushMmr() => Send(new PushPlayerMMR { PlayerMMR = BuildMmr() });

    // The progress packets carry their own award classes; copy the entries of the level-up / hero award into them.
    private static T Wrap<T>(BaseAwardItem src) where T : BaseAwardItem, new()
    {
        if (src is T t) return t;
        var w = new T();
        if (src != null) w.Awards.AddRange(src.Awards);
        return w;
    }

    public void PushProgress(ulong heroGuid = 0, BaseAwardItem levelAward = null, BaseAwardItem heroAward = null)
    {
        var h = heroGuid != 0 ? Account.HeroFor(heroGuid) : null;
        Send(new PushPlayerProgress
        {
            LevelProgress = new LevelProgress
            {
                CurrentLevel = Account.Level,
                MaxLevel = Account.Level >= AccountRules.MaxLevel,
                AwardItem = Wrap<LevelProgressAward>(levelAward),
            },
            HeroProgress = new HeroProgress
            {
                HeroGUID = heroGuid,
                CurrentExp = h?.Xp ?? 0,
                ExpToNextLevel = h == null ? 0 : AccountProgression.HeroXpForNextLevel(h.Level),
                AwardItem = Wrap<HeroProgressAward>(heroAward),
            },
        });
    }

    public void PushStars()
    {
        Send(new ResponseStarAwardsEarnedList
        {
            EarnedStars = Account.StarsByMap.Select(kv => new StarAwardEarnedEntry { GameMapID = kv.Key, StarAwardsEarned = kv.Value }).ToList()
        });
    }

    public void PushKeystones() => Send(new PushPlayerKeystone
    {
        Keystones = Account.Keystones.Where(k => k.Active).Select(AccountKeystones.ToPacket).ToList()
    });

    public void PushMessages(IEnumerable<StoredMessage> msgs = null) => Send(new PushPlayerMessages
    {
        Messages = (msgs ?? Account.Messages).Select(AccountMessages.ToNetwork).ToList()
    });

    public DeckEntry BuildDeckEntry(PlayerDeck d, bool withItems = true) => new()
    {
        DeckGUID = d.Id,
        DeckProtoGUID = d.ProtoGuid,
        Name = d.Name ?? string.Empty,
        DeckIcon = d.Icon ?? string.Empty,
        Locked = d.Locked,
        IsDesignerDeck = d.IsDesignerDeck,
        Items = withItems ? d.Slots.OrderBy(s => s.Key).Select(s =>
        {
            var inv = Account.Find(s.Value);
            return new DeckItem
            {
                InventoryProtoGUID = s.Value,
                DeckSlot = (int)s.Key,
                Tier = (inv?.Strength ?? 0) + 1,
                Slots = inv != null ? new List<ulong>(inv.Slots) : new List<ulong>(),
            };
        }).ToList() : new List<DeckItem>(),
    };

    // Decks in the shape the lobby/hero select wants (RequestLobbyDeckList -> ResponseLobbyDeckList.Decks).
    public List<DeckEntry> BuildDeckList() => Account.Decks.Select(d => BuildDeckEntry(d)).ToList();

    public PlayerDeck FindDeck(ulong deckId) => Account?.Decks.FirstOrDefault(d => d.Id == deckId);
}
