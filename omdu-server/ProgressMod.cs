using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetworkProtocols;

namespace OmduServer;

// Optional "mod mode": better account progression on top of the original rules. Everything here is OUR design, not live
// behaviour, and nothing in it runs unless progress-mod.json next to the server says "Enabled": true (the launcher's
// "OMDU Mod" shortcut writes that). Accounts of mod mode live in accounts-mod\, seeded from accounts\ the first time a
// player logs in; the original files are never written in mod mode (AccountStore). Docs: docs/progress-mod.md.
//
// The server applies all of it, so everyone who plays on the host's PC gets it, each on their own account.
// ProgressModPage.cs shows it in the unmodified menu.
public sealed class ProgressModSettings
{
    public bool Enabled { get; set; }

    // Bonuses of a finished game, in percent of what the game itself paid. They add up, they do not multiply.
    public uint XpPercent { get; set; } = 50;             // every game: XP x1.5
    public uint SkullPercent { get; set; } = 100;         // every game: skulls x2
    public uint PartyPercent { get; set; } = 20;          // two or more people in the game: XP and skulls
    public uint StreakStepPercent { get; set; } = 5;      // per win in a row after the first: XP and skulls
    public uint StreakMaxPercent { get; set; } = 25;
    public uint FirstWinXpPercent { get; set; } = 100;    // first win of the (UTC) day
    public uint FirstWinSkullsPerDifficulty { get; set; } = 150;   // x1 Apprentice .. x4 Rift Lord, plus that difficulty's chest

    // Card chests: at the latest every Nth chest holds a card of that rarity (0 = off).
    public uint RareChestEvery { get; set; } = 3;         // 3 stars or better
    public uint EpicChestEvery { get; set; } = 10;        // 4 stars
    // How much likelier cards are that a trap still needs for its next tier.
    public uint NeededCardWeight { get; set; } = 2;
    public uint DeckCardWeight { get; set; } = 4;         // ... of a trap that is in one of the player's decks

    public uint PrestigeXp { get; set; } = 2400;          // XP per prestige level (about one level at the level cap)

    public ProgressModSettings Clamped()
    {
        XpPercent = Math.Min(XpPercent, 1000); SkullPercent = Math.Min(SkullPercent, 1000); PartyPercent = Math.Min(PartyPercent, 1000);
        StreakStepPercent = Math.Min(StreakStepPercent, 100); StreakMaxPercent = Math.Min(StreakMaxPercent, 1000);
        FirstWinXpPercent = Math.Min(FirstWinXpPercent, 1000); FirstWinSkullsPerDifficulty = Math.Min(FirstWinSkullsPerDifficulty, 100_000);
        NeededCardWeight = Math.Clamp(NeededCardWeight, 1, 100); DeckCardWeight = Math.Clamp(DeckCardWeight, 1, 100);
        PrestigeXp = Math.Max(PrestigeXp, 100);
        return this;
    }
}

// Per-account state of mod mode (PlayerAccount.Mod; null, and not written to the file, in original mode).
public sealed class ModProgress
{
    public DateTime FirstWinDay { get; set; }             // UTC date of the last "first win" reward
    public uint WinStreak { get; set; }
    public uint BestStreak { get; set; }
    public string Season { get; set; } = string.Empty;    // "2026-12"
    public uint SeasonWins { get; set; }
    public uint SeasonTiersPaid { get; set; }
    public uint ChestsSinceRare { get; set; }
    public uint ChestsSinceEpic { get; set; }
    public uint Prestige { get; set; }
    public uint PrestigeXp { get; set; }                  // XP inside the current prestige level
    public HashSet<string> MasteryPaid { get; set; } = new();   // "<difficulty>:half", "<difficulty>:full"
}

public static class ProgressMod
{
    public const string FileName = "progress-mod.json";
    public const string AccountsFolder = "accounts-mod";

    public static ProgressModSettings Settings { get; private set; } = new();
    public static bool Enabled => Settings.Enabled;

    public static void Init(string baseDir)
    {
        string path = Path.Combine(baseDir, FileName);
        try
        {
            if (File.Exists(path))
                Settings = (JsonSerializer.Deserialize<ProgressModSettings>(File.ReadAllText(path), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
                }) ?? new ProgressModSettings()).Clamped();
        }
        catch (Exception ex)
        {
            Settings = new ProgressModSettings();   // original mode: never guess that somebody wanted the mod
            Log.Warn($"[mod] {path} is unreadable, starting in ORIGINAL mode: {ex.Message}");
        }
        Log.Info(Enabled ? $"[mod] MOD MODE: better progression, accounts in {AccountsFolder}" : "[mod] original mode");
    }

    // ---------------------------------------------------------------- season and mastery tables

    // Wins to reach in a calendar month. Rewards: SeasonReward.
    public static readonly uint[] SeasonGoals = { 5, 15, 30 };

    public sealed record Reward(uint Skulls, uint Gold, ulong Chest, uint Chests);

    public static Reward SeasonReward(PlayerAccount a, uint tier) => tier switch
    {
        0 => new Reward(500, 0, TopChest(a), 1),
        1 => new Reward(1500, 0, TopChest(a), 2),
        _ => new Reward(3000, 250, 4, 2),
    };

    // One-time rewards for the stars of a whole difficulty's Survival battlegrounds: half of them, then all.
    public static Reward MasteryReward(uint difficulty, bool full) => full
        ? new Reward(2000 * difficulty, 250 * difficulty, difficulty, 3)
        : new Reward(500 * difficulty, 0, difficulty, 1);

    public static Reward PrestigeReward => new(500, 0, 4, 1);

    // Chest of the highest difficulty the player has open.
    private static ulong TopChest(PlayerAccount a) => Math.Clamp(a.CurrentBucketId, 1ul, 4ul);

    public static string SeasonOf(DateTime utc) => utc.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    public static ModProgress State(PlayerAccount a)
    {
        var m = a.Mod ??= new ModProgress();
        m.MasteryPaid ??= new HashSet<string>();
        string season = SeasonOf(DateTime.UtcNow);
        if (m.Season != season) { m.Season = season; m.SeasonWins = 0; m.SeasonTiersPaid = 0; }
        return m;
    }

    public static bool FirstWinReady(PlayerAccount a) => State(a).FirstWinDay.Date < DateTime.UtcNow.Date;

    // Percent the next win in a row adds; the first win of a streak adds nothing.
    public static uint StreakPercent(uint streak) =>
        streak < 2 ? 0 : (uint)Math.Min((ulong)Settings.StreakMaxPercent, (ulong)(streak - 1) * Settings.StreakStepPercent);

    // Wins in a row that give the full streak bonus.
    public static uint StreakForMax => Settings.StreakStepPercent == 0 ? 2 : 1 + (Settings.StreakMaxPercent + Settings.StreakStepPercent - 1) / Settings.StreakStepPercent;

    private static ulong[] SurvivalMaps(uint difficulty) => ConfigData.Maps
        .Where(m => m.BucketId == difficulty && m.Type == eMapGameType.MapGameType_Survival && m.Id != ConfigData.SurvivalTutorialMapId)
        .Select(m => (ulong)m.Id).ToArray();
    private static readonly ulong[][] MasteryMaps = Enumerable.Range(1, 4).Select(d => SurvivalMaps((uint)d)).ToArray();

    public static (uint have, uint all) MasteryStars(PlayerAccount a, uint difficulty)
    {
        var maps = MasteryMaps[difficulty - 1];
        long have = maps.Sum(id => a.StarsByMap.TryGetValue(id, out int s) ? Math.Clamp(s, 0, 5) : 0);
        return ((uint)have, (uint)maps.Length * 5);
    }

    // ---------------------------------------------------------------- a finished game

    public enum Bonus { Reward, Party, Streak, FirstWin }

    public sealed class GameBonus
    {
        public List<(Bonus Kind, uint Xp)> Xp = new();
        public uint Skulls;
        public bool FirstWin;
        public uint TotalXp => (uint)Xp.Sum(x => (long)x.Xp);
    }

    // What this game adds on top of the original rewards. Updates streak, season and first win; pays the first win chest.
    // gameXp / gameSkulls: what the original rules paid for the game itself (no milestones, no Battle Pass).
    public static GameBonus OnGame(PlayerAccount a, MatchResult r, uint gameXp, uint gameSkulls, uint difficulty)
    {
        var b = new GameBonus();
        bool campaign = r.GameType is eGameType.PVECampaign or eGameType.Tutorial;
        if (!Enabled || r.Cancelled || r.LeftEarly || campaign) return b;
        var m = State(a);
        difficulty = Math.Clamp(difficulty, 1u, 4u);

        // Endless cannot be won: a run past wave 5 (the original hero-victory rule) is good enough for the first win of
        // the day, but it neither feeds nor breaks the streak and does not count as a season win.
        bool endless = r.GameType == eGameType.PVERift || ConfigData.FindMap(r.MapGuid)?.Type == eMapGameType.MapGameType_Rift;
        if (r.Won && !endless)
        {
            m.WinStreak++;
            m.BestStreak = Math.Max(m.BestStreak, m.WinStreak);
            m.SeasonWins++;
        }
        else if (!endless) m.WinStreak = 0;

        uint Part(uint of, uint percent) => (uint)Math.Min(uint.MaxValue, (ulong)of * percent / 100);
        void Add(Bonus kind, uint xpPercent, uint skullPercent)
        {
            uint xp = Part(gameXp, xpPercent);
            if (xp > 0) b.Xp.Add((kind, xp));
            b.Skulls += Part(gameSkulls, skullPercent);
        }

        Add(Bonus.Reward, Settings.XpPercent, Settings.SkullPercent);
        if (r.Humans >= 2) Add(Bonus.Party, Settings.PartyPercent, Settings.PartyPercent);
        if (r.Won && !endless) Add(Bonus.Streak, StreakPercent(m.WinStreak), StreakPercent(m.WinStreak));
        if ((r.Won || (endless && r.WavesReached > 5)) && m.FirstWinDay.Date < DateTime.UtcNow.Date)
        {
            m.FirstWinDay = DateTime.UtcNow.Date;
            b.FirstWin = true;
            Add(Bonus.FirstWin, Settings.FirstWinXpPercent, 0);
            b.Skulls += Settings.FirstWinSkullsPerDifficulty * difficulty;
            Pay(a, ProgressModPage.FirstWinGoal, new Reward(0, 0, difficulty, 1));
        }
        return b;
    }

    // Season tiers and difficulty mastery that are reached and not paid yet. Run after a game's stars are stored and at
    // login (an account copied from original mode may already have the stars). Returns true if anything was paid.
    public static bool PayMilestones(PlayerAccount a)
    {
        if (!Enabled || a == null) return false;
        var m = State(a);
        bool paid = false;
        while (m.SeasonTiersPaid < SeasonGoals.Length && m.SeasonWins >= SeasonGoals[m.SeasonTiersPaid])
        {
            Pay(a, ProgressModPage.SeasonGoal, SeasonReward(a, m.SeasonTiersPaid));
            m.SeasonTiersPaid++;
            paid = true;
        }
        for (uint d = 1; d <= 4; d++)
        {
            var (have, all) = MasteryStars(a, d);
            if (all == 0) continue;
            if (have * 2 >= all && m.MasteryPaid.Add($"{d}:half")) { Pay(a, ProgressModPage.MasteryGoal, MasteryReward(d, false)); paid = true; }
            if (have >= all && m.MasteryPaid.Add($"{d}:full")) { Pay(a, ProgressModPage.MasteryGoal, MasteryReward(d, true)); paid = true; }
        }
        return paid;
    }

    // Into the inbox, like every other reward: one message per chest, the currencies on the first one.
    private static void Pay(PlayerAccount a, ulong goal, Reward r)
    {
        for (uint i = 0; i < Math.Max(1, r.Chests); i++)
            AccountMessages.Add(a, "CommunityGoal", ProgressModPage.EventId, goal, r.Chests > 0 ? r.Chest : 0,
                gold: i == 0 ? r.Gold : 0, skulls: i == 0 ? r.Skulls : 0);
        Log.Info($"[mod] {a.Name}: {ProgressModPage.GoalName(goal)}: {r.Skulls} skulls, {r.Gold} gold, {r.Chests} x chest {r.Chest}");
    }

    // ---------------------------------------------------------------- prestige: XP past the level cap

    // Called by AccountProgression.AddXp with the XP a max-level account earns.
    public static void AddPrestigeXp(PlayerAccount a, uint xp)
    {
        if (!Enabled) return;
        var m = State(a);
        ulong total = (ulong)m.PrestigeXp + xp;
        while (total >= Settings.PrestigeXp)
        {
            total -= Settings.PrestigeXp;
            m.Prestige++;
            Pay(a, ProgressModPage.PrestigeGoal, PrestigeReward);
        }
        m.PrestigeXp = (uint)total;
    }

    // ---------------------------------------------------------------- chests

    // Lowest rarity (CardDatabase stars) the first card of this chest must have; 0 = no guarantee.
    public static int GuaranteedStars(PlayerAccount a)
    {
        if (!Enabled) return 0;
        var m = State(a);
        if (Settings.EpicChestEvery > 0 && m.ChestsSinceEpic + 1 >= Settings.EpicChestEvery) return 4;
        if (Settings.RareChestEvery > 0 && m.ChestsSinceRare + 1 >= Settings.RareChestEvery) return 3;
        return 0;
    }

    public static void OnCardChest(PlayerAccount a, int bestStars)
    {
        if (!Enabled) return;
        var m = State(a);
        m.ChestsSinceRare = bestStars >= 3 ? 0 : m.ChestsSinceRare + 1;
        m.ChestsSinceEpic = bestStars >= 4 ? 0 : m.ChestsSinceEpic + 1;
    }

    // Weight factor of a card: copies a trap still needs for its next tier are likelier, most of all for traps in a deck.
    public static int CardWeight(PlayerAccount a, ItemDef d)
    {
        if (!Enabled || !d.IsTrap) return 1;
        var item = a.Find(d.Guid);
        if (item == null || !item.Owned) return 1;
        if (!AccountGameData.UpgradeRecipes.TryGetValue((d.Guid, item.Strength + 2), out var next) || item.Count >= next.MaterialCount) return 1;
        return (int)(a.Decks.Any(k => k.Slots.Values.Contains(d.Guid)) ? Settings.DeckCardWeight : Settings.NeededCardWeight);
    }

    // ---------------------------------------------------------------- GET /omdu/progress

    // For the menu (this PC, or a friend's): the progress of the accounts that are online on this server. Names and
    // progress only, no Steam IDs.
    public static string Json() => JsonSerializer.Serialize(new
    {
        mode = Enabled ? "mod" : "original",
        players = !Enabled ? new List<object>() : MatchRegistry.Online.Where(s => s.Account != null).Select(s => s.Account).Distinct().Select(a =>
        {
            lock (a)
            {
                var m = State(a);
                return (object)new
                {
                    name = a.Name,
                    level = a.Level,
                    maxLevel = AccountRules.MaxLevel,
                    firstWinReady = FirstWinReady(a),
                    winStreak = m.WinStreak,
                    bestStreak = m.BestStreak,
                    streakBonusPercent = StreakPercent(m.WinStreak),
                    nextStreakBonusPercent = StreakPercent(m.WinStreak + 1),
                    season = m.Season,
                    seasonWins = m.SeasonWins,
                    seasonGoals = SeasonGoals,
                    prestige = m.Prestige,
                    prestigeXp = m.PrestigeXp,
                    prestigeXpNeeded = Settings.PrestigeXp,
                    mastery = Enumerable.Range(1, 4).Select(d =>
                    {
                        var (have, all) = MasteryStars(a, (uint)d);
                        return new { difficulty = ConfigData.FindBucket((ulong)d)?.Name, stars = have, maxStars = all };
                    }).ToList(),
                };
            }
        }).ToList(),
    });
}
