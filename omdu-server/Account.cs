using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OmduServer;

// Persistent player account (one JSON file per Steam ID). Everything the live game tracked per account lives here.
// Behaviour (granting, upgrades, decks, progression) is in AccountInventory.cs / AccountProgression.cs and the handler files.
public sealed class PlayerAccount
{
    public const int CurrentVersion = 1;

    public int Version { get; set; }
    public ulong SteamId { get; set; }
    public ulong AccountId { get; set; }
    public string Name { get; set; } = "Player";
    public bool NameChosen { get; set; }   // false until the player picked a nickname (RequestValidateAccountForSteam)
    public DateTime CreatedUtc { get; set; }
    public DateTime LastLoginUtc { get; set; }

    // Level / XP. Xp is the XP earned inside the current level (what PushPlayerAccount.ExperiencePoints shows).
    public uint Level { get; set; } = 1;
    public uint Xp { get; set; }
    public ulong TotalXp { get; set; }

    // Currencies: soft = gold, hard = skulls, gibs = crafting/salvage currency.
    public uint Gold { get; set; }
    public uint Skulls { get; set; }
    public uint Gibs { get; set; }

    public Dictionary<ulong, OwnedItem> Inventory { get; set; } = new();
    public List<PlayerDeck> Decks { get; set; } = new();
    public ulong NextDeckId { get; set; } = 1;
    public Dictionary<ulong, HeroRecord> Heroes { get; set; } = new();   // key: hero item GUID (what the client calls HeroCardGUID)

    public Nameplate Nameplate { get; set; } = new();
    public bool ChatFilterDisabled { get; set; }

    public List<TutorialRecord> Tutorial { get; set; } = new();
    public HashSet<ulong> CompletedOfflineTutorials { get; set; } = new();

    // Campaign / prologue (campaign 1 = prologue).
    public Dictionary<ulong, MissionRecord> Missions { get; set; } = new();   // key: mission ID
    public bool PrologueComplete { get; set; }
    public ulong PrologueCraftedItemGuid { get; set; }
    public HashSet<ulong> CampaignsStarted { get; set; } = new();
    public bool SurvivalUnlockedAck { get; set; }
    public bool SiegeUnlockedAck { get; set; }
    public bool WorkshopTaskCompleteAck { get; set; }

    // Battleground buckets, weekly challenges, stars per map.
    public Dictionary<ulong, BucketRecord> Buckets { get; set; } = new();
    public ulong CurrentBucketId { get; set; } = 1;
    public Dictionary<ulong, ChallengeRecord> Challenges { get; set; } = new();
    public Dictionary<ulong, int> StarsByMap { get; set; } = new();

    public Dictionary<eGameType, MmrRecord> Mmr { get; set; } = new();
    public AccountStats Stats { get; set; } = new();
    public List<PlayerBoostRecord> Boosts { get; set; } = new();

    public List<StoredMessage> Messages { get; set; } = new();
    public ulong NextMessageId { get; set; } = 1;

    public List<KeystoneRecord> Keystones { get; set; } = new();
    public ulong NextKeystoneId { get; set; } = 1;

    public List<QuestRecord> Quests { get; set; } = new();
    public ulong NextQuestId { get; set; } = 1;
    public DateTime QuestsRefreshedUtc { get; set; }
    public Dictionary<ulong, DateTime> QuestReplacedUtc { get; set; } = new();   // per quest definition
    public Dictionary<ulong, AchievementRecord> Achievements { get; set; } = new();
    public Dictionary<string, ulong> FeatCounters { get; set; } = new();   // AchievementSystem counters (chests opened...)

    // Daily login streak.
    public DateTime LastDailyRewardUtc { get; set; }
    public uint DailyLoginDay { get; set; }

    public HashSet<ulong> PurchasedOffers { get; set; } = new();
    public HashSet<ulong> UnlockedVipSlots { get; set; } = new();

    // Mod mode only (ProgressMod.cs); original accounts never get this field.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ModProgress Mod { get; set; }
}

public sealed class OwnedItem
{
    public ulong Guid { get; set; }
    public eInventoryProtoType Type { get; set; }
    public ulong Count { get; set; }
    public bool Owned { get; set; }
    public bool AlwaysOwned { get; set; }
    public bool New { get; set; }
    public uint Strength { get; set; }               // traps: tier - 1
    public List<ulong> Slots { get; set; } = new();  // traps: part GUID per slot index (index 0 unused, TS_None)
}

public sealed class PlayerDeck
{
    public ulong Id { get; set; }
    public ulong ProtoGuid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    public bool Locked { get; set; }
    public bool IsDesignerDeck { get; set; }
    public Dictionary<uint, ulong> Slots { get; set; } = new();   // slot index -> inventory (item) GUID
}

public sealed class HeroRecord
{
    public ulong HeroCardGuid { get; set; }       // hero ITEM GUID, e.g. 100005 Maximilian (client compares it to card.ItemGUID)
    public uint Level { get; set; } = 1;
    public uint Xp { get; set; }                  // XP inside the current hero level
    public ulong Wins { get; set; }
    public ulong Games { get; set; }
    public ulong PlayerKills { get; set; }
    public ulong PlayerDeaths { get; set; }
    public ulong MinionKills { get; set; }
    public ulong Assists { get; set; }
    public ulong SelectedSkinGuid { get; set; }
    public ulong SelectedDyeId { get; set; }
    public Dictionary<ulong, HeroMapRecord> Maps { get; set; } = new();
}

public sealed class HeroMapRecord
{
    public ulong MapGuid { get; set; }
    public uint HighestStars { get; set; }
    public bool Won { get; set; }
    public DateTime PlayedOn { get; set; }
    public uint BestTimeSeconds { get; set; }
}

public sealed class Nameplate
{
    public ulong Avatar { get; set; }
    public ulong Badge { get; set; }
    public ulong Background { get; set; }
    public ulong Title { get; set; }
}

public sealed class TutorialRecord
{
    public eSceneID Scene { get; set; }
    public ulong TabId { get; set; }
    public bool InProgress { get; set; }
    public bool IsComplete { get; set; }
    public ulong NextSection { get; set; }
}

public sealed class MissionRecord
{
    public ulong CampaignId { get; set; }
    public ulong MissionId { get; set; }
    public ulong DeckId { get; set; }
    public int Stars { get; set; }
    public eMissionStatus Status { get; set; }
}

public sealed class BucketRecord
{
    public ulong BucketId { get; set; }
    public uint Stars { get; set; }
    public bool Unlocked { get; set; }
}

public sealed class ChallengeRecord
{
    public ulong ChallengeId { get; set; }
    public eChallengeStatus Status { get; set; }
    public int Stars { get; set; }
    public bool Viewed { get; set; }
}

public sealed class MmrRecord
{
    public double Mmr { get; set; } = 1500;
    public bool Ranked { get; set; }
}

public sealed class AccountStats
{
    public ulong Wins { get; set; }
    public ulong Games { get; set; }
    public ulong PlayerKills { get; set; }
    public ulong PlayerDeaths { get; set; }
    public ulong MinionKills { get; set; }
    public uint SurvivalGames { get; set; }
    public uint SurvivalWins { get; set; }
    public uint SiegeGames { get; set; }
    public uint SiegeWins { get; set; }
}

public sealed class PlayerBoostRecord
{
    public ePlayerBoostType Type { get; set; }
    public DateTime ExpiresUtc { get; set; }
}

// A reward message waiting in the player's inbox. Kind picks the NetworkPlayerMessage subclass.
public sealed class StoredMessage
{
    public ulong Id { get; set; }
    public string Kind { get; set; } = "Store";      // Store, Quest, Achievement, DailyLogin, Star, HeroWin, Keystone
    public ulong RefId { get; set; }                 // offer / quest / achievement / map id
    public ulong RefId2 { get; set; }                // quest definition / bucket / hero
    public uint Day { get; set; }
    public ulong ChestGuid { get; set; }             // 0 = plain rewards
    public uint Gold { get; set; }
    public uint Skulls { get; set; }
    public uint Gibs { get; set; }
    public uint Xp { get; set; }
    public List<ItemGrant> Items { get; set; } = new();
    public DateTime CreatedUtc { get; set; }
}

public sealed class ItemGrant
{
    public ulong Guid { get; set; }
    public uint Count { get; set; }
    public ItemGrant() { }
    public ItemGrant(ulong guid, uint count) { Guid = guid; Count = count; }
}

public sealed class KeystoneRecord
{
    public ulong Id { get; set; }
    public ulong TemplateGuid { get; set; }
    public ulong MapGuid { get; set; }
    public bool IsNew { get; set; } = true;
    public int Level { get; set; } = 1;
    public int LivesStarting { get; set; } = 3;
    public int LivesRemaining { get; set; } = 3;
    public ulong RunningScore { get; set; }
    public uint RerollsRemaining { get; set; } = 3;
    public List<ulong> Modifiers { get; set; } = new();
    public List<ulong> PendingModifiers { get; set; }   // reroll result waiting for RequestAcceptKeystoneRollResult
    public List<ulong> PlayedMaps { get; set; } = new();   // maps this key has been won on (no repeats until all were played)
    public bool Active { get; set; } = true;
    public DateTime UpdatedUtc { get; set; }
}

public sealed class QuestRecord
{
    public ulong QuestGuid { get; set; }
    public ulong DefinitionGuid { get; set; }
    public string TaskKind { get; set; } = "PlayGames";
    public uint Numerator { get; set; }
    public uint Denominator { get; set; }
    public bool Completed { get; set; }
    public uint RewardGold { get; set; }
    public uint RewardXp { get; set; }
    public ulong RewardChest { get; set; }
    public ulong HeroGuid { get; set; }          // hero quests: the hero to play
    public DateTime CreatedUtc { get; set; }
}

public sealed class AchievementRecord
{
    public ulong Guid { get; set; }
    public bool Completed { get; set; }
    public Dictionary<uint, ulong> Tasks { get; set; } = new();   // task GUID -> numerator
}

// Thrown when an account file exists but cannot be read at all (locked, access denied, disk error). The login is
// refused instead of making a new account that would later be saved over the real one.
public sealed class AccountUnavailableException : Exception
{
    public AccountUnavailableException(string message) : base(message) { }
}

// One JSON file per Steam ID in accounts\. Every account is loaded once and the same object is shared by all sessions
// of that player (a menu that reconnects, or two menus at once): a stale copy can never be saved over newer progress.
// Saves are atomic (SafeFile) and serialized per account; failed saves are retried by Maintenance().
public sealed class AccountStore
{
    private readonly string _dir, _seedDir;
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, PlayerAccount> _live = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, PlayerAccount> _liveByAccountId = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, object> _locks = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, string> _lastWritten = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, bool> _unsaved = new();

    public static AccountStore Instance { get; private set; }

    // seedDir: where a player's account is copied from when this folder has none yet (mod mode starts from the original
    // account). Only ever read.
    public AccountStore(string dir, string seedDir = null)
    {
        _dir = dir;
        _seedDir = seedDir;
        System.IO.Directory.CreateDirectory(dir);
        Instance = this;
    }

    private object LockFor(ulong steamId) => _locks.GetOrAdd(steamId, _ => new object());
    private string PathFor(ulong steamId) => Path.Combine(_dir, steamId + ".json");

    // The account object a session already holds for this account id (null when nobody loaded it in this run).
    public PlayerAccount Loaded(ulong accountId) => _liveByAccountId.TryGetValue(accountId, out var a) ? a : null;
    public IEnumerable<PlayerAccount> AllLoaded => _live.Values.ToList();

    public PlayerAccount LoadOrCreate(ulong steamId)
    {
        if (_live.TryGetValue(steamId, out var known)) return known;
        lock (LockFor(steamId))
        {
            if (_live.TryGetValue(steamId, out known)) return known;
            string path = PathFor(steamId);
            var candidates = new List<string> { path, path + ".bak" };
            candidates.AddRange(DailyBackup.CopiesOf(Path.GetFileName(_dir) + "/" + steamId + ".json"));
            string seed = _seedDir == null ? null : Path.Combine(_seedDir, steamId + ".json");
            if (seed != null) { candidates.Add(seed); candidates.Add(seed + ".bak"); }
            var acct = SafeFile.ReadFirstValid(candidates, text => Parse(text, steamId), out string used, out bool ioFailure, out var corrupt);
            bool existed = candidates.Take(2).Any(File.Exists);
            if (acct == null && ioFailure)
                throw new AccountUnavailableException($"account {steamId}: the file exists but cannot be read (in use by another program?)");
            bool created = false;
            if (acct == null)
            {
                foreach (string c in corrupt.Where(InThisStore)) SafeFile.SetAside(c);
                if (existed)
                    Log.Warn($"[save] ACCOUNT {steamId}: no readable copy of {path} (also tried .bak and {DailyBackup.FolderName}); " +
                             "the damaged files were kept next to it (*.damaged-*), starting a new account / HESAP DOSYASI BOZUK, kopyası saklandı");
                acct = new PlayerAccount { SteamId = steamId, AccountId = steamId & 0xFFFFFFFFul | 0x1_0000_0000ul };
                AccountStarter.Initialize(acct);
                created = true;
            }
            else if (seed != null && !existed && used.StartsWith(seed, StringComparison.Ordinal))
                Log.Info($"[mod] account {steamId}: copied from the original account ({used})");
            else if (used != path)
            {
                foreach (string c in corrupt.Where(InThisStore)) SafeFile.SetAside(c);
                Log.Warn($"[save] account {steamId}: {Path.GetFileName(path)} was missing or damaged, restored from {used}");
            }
            if (acct.SteamId == 0) acct.SteamId = steamId;
            bool upgraded = acct.Version < PlayerAccount.CurrentVersion;
            if (upgraded) AccountStarter.Initialize(acct);   // accounts written by the original stub (no Version) get the starter contents
            // Quest / achievement GUIDs saved before the live IDs were known move to the live ones (progress kept).
            bool migrated = AccountQuests.MigrateIds(acct) | AchievementSystem.MigrateIds(acct);
            _live[steamId] = acct;
            if (acct.AccountId != 0) _liveByAccountId[acct.AccountId] = acct;
            if (created || upgraded || migrated || used != path) Save(acct);
            else _lastWritten[steamId] = Serialize(acct);
            if (created) Log.Info($"created account {acct.AccountId} for steam id {steamId}");
            return acct;
        }
    }

    private bool InThisStore(string file) => _seedDir == null || !file.StartsWith(_seedDir + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static PlayerAccount Parse(string text, ulong steamId)
    {
        var a = JsonSerializer.Deserialize<PlayerAccount>(text, Opts);
        if (a == null) return null;
        if (a.SteamId != 0 && a.SteamId != steamId) throw new InvalidDataException($"file holds steam id {a.SteamId}");
        return a;
    }

    // Never throws: a failed save is logged and retried later (Maintenance / shutdown).
    public bool Save(PlayerAccount acct)
    {
        if (acct == null) return false;
        if (_live.TryGetValue(acct.SteamId, out var live) && !ReferenceEquals(live, acct))
        {
            Log.Warn($"[save] refused to save a stale copy of account {acct.SteamId}");
            return false;
        }
        lock (LockFor(acct.SteamId))
        {
            try
            {
                string json = Serialize(acct);
                SafeFile.WriteAllTextAtomic(PathFor(acct.SteamId), json);
                _lastWritten[acct.SteamId] = json;
                _unsaved.TryRemove(acct.SteamId, out _);
                return true;
            }
            catch (Exception ex)
            {
                _unsaved[acct.SteamId] = true;
                Log.Warn($"[save] SAVING ACCOUNT {acct.SteamId} FAILED (will retry): {ex.Message}");
                return false;
            }
        }
    }

    // Handlers on other threads may change the account while it is written: snapshot under the account's lock and
    // retry when a collection changed mid-way.
    private static string Serialize(PlayerAccount acct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { lock (acct) return JsonSerializer.Serialize(acct, Opts); }
            catch (InvalidOperationException) when (attempt < 20) { Thread.Sleep(5); }
        }
    }

    // Saves accounts that changed since their last write (and retries failed saves). Called by a timer and at shutdown.
    public void SaveAll(bool onlyChanged = true)
    {
        foreach (var kv in _live.ToList())
        {
            try
            {
                if (onlyChanged && !_unsaved.ContainsKey(kv.Key) && _lastWritten.TryGetValue(kv.Key, out string last) && last != null &&
                    Serialize(kv.Value) == last) continue;
                Save(kv.Value);
            }
            catch (Exception ex) { Log.Warn($"[save] autosave {kv.Key}: {ex.Message}"); }
        }
    }
}
