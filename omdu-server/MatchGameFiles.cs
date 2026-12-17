using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using NetworkProtocols;

namespace OmduServer;

// Turns item GUIDs from the menu's world (DataMap.xml RDB* GUIDs, as used in decks) into the UE3 template names
// the game's RCharacterData config understands. Heuristic from DataMap "Name" localisation paths:
//   "RItemTrapBarricade.ItemName"                    -> "SpitfireGame.RItemTrapBarricade"
//   "Pawn_GuardianBear.Placeable_Bear.DisplayName"   -> "Pawn_GuardianBear.Placeable_Bear"
//   "PawnWeapon_Cygnus.Pawn_cygnus.MenuName" (hero)  -> pawn "PawnWeapon_Cygnus.Pawn_cygnus", weapon from WeaponText1Name
// These agree with Project Rechained's hand-made tables for traps, parts, traits, guardians, consumables and
// heroes, but NOT for gear (e.g. Flame Bracers is "SpitfireGame.RItemWeaponFlameWallBracers") or skins, so a
// GUID -> template override file (MatchConfig.TemplateOverridesFile) wins over the heuristic.
public sealed class MatchTemplates
{
    public enum Kind { Unknown, Hero, Item, Trap, Guardian, Consumable, Trait, Part, Skin, BonusTrait, Dye }

    public sealed class Entry
    {
        public ulong Guid;
        public Kind Kind;
        public string Template;        // pawn template for heroes
        public string Weapon;          // heroes only
        public ulong LinkedGuid;
        public int UsageLimit;         // consumables
        public string ToolName;
        public string TraitType;       // traits: "A" | "B" | "C"
        public ulong BonusUpgradeGuid; // traits: RDBWeaverUpgrade granted when the trait sits in its matching slot
        public int DyeIndex;           // heroic dyes: HeroicDyeIdx (0 default, 1, 2)
    }

    private readonly Dictionary<ulong, Entry> _byGuid = new();
    private readonly Dictionary<ulong, string> _overrides = new();

    private static MatchTemplates _instance;
    private static DateTime _loadedAt;
    public static MatchTemplates Instance
    {
        get
        {
            if (_instance == null || DateTime.UtcNow - _loadedAt > TimeSpan.FromMinutes(10))
            {
                _instance = Load(MatchConfig.Current);
                _loadedAt = DateTime.UtcNow;
            }
            return _instance;
        }
    }

    public bool Loaded => _byGuid.Count > 0;

    public static MatchTemplates Load(MatchConfig cfg)
    {
        var t = new MatchTemplates();
        try
        {
            string path = cfg.ResolveDataMap();
            if (File.Exists(path)) t.LoadDataMap(path);
            else Log.Warn($"[match] DataMap.xml not found at {path} (set GameRoot in match-config.json); loadouts will only contain heroes from match-templates.json");

            // match-templates.json next to the server, else the copy compiled into the exe (single-file publish).
            string ovName = string.IsNullOrWhiteSpace(cfg.TemplateOverridesFile) ? "match-templates.json" : cfg.TemplateOverridesFile;
            string ov = Path.IsPathRooted(ovName) ? ovName : Path.Combine(AppContext.BaseDirectory, ovName);
            string json = File.Exists(ov) ? File.ReadAllText(ov) : EmbeddedTemplates();
            if (json != null)
            {
                foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, string>>(json))
                    if (ulong.TryParse(kv.Key, out ulong g)) t._overrides[g] = kv.Value;
            }
            else Log.Warn($"[match] {ov} not found and no embedded copy");
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] loading templates failed: {ex.Message}");
        }
        return t;
    }

    private static string EmbeddedTemplates()
    {
        using var st = typeof(MatchTemplates).Assembly.GetManifestResourceStream("match-templates.json");
        return st == null ? null : new StreamReader(st).ReadToEnd();
    }

    private void LoadDataMap(string path)
    {
        var doc = XDocument.Load(path);
        void Add(string element, Kind kind)
        {
            foreach (var e in doc.Descendants(element))
            {
                if (!ulong.TryParse((string)e.Element("GUID"), out ulong guid)) continue;
                var entry = new Entry
                {
                    Guid = guid,
                    Kind = kind,
                    Template = FromLocPath((string)e.Element("Name")),
                    ToolName = (string)e.Element("ToolName"),
                };
                ulong.TryParse((string)e.Element("LinkedGUID"), out entry.LinkedGuid);
                int.TryParse((string)e.Element("UsageLimit"), out entry.UsageLimit);
                if (kind == Kind.Hero) entry.Weapon = FromLocPath((string)e.Element("WeaponText1Name"));
                entry.TraitType = (string)e.Element("TraitType");
                ulong.TryParse((string)e.Element("BonusUpgradeGUID"), out entry.BonusUpgradeGuid);
                int.TryParse((string)e.Element("DyeIndex"), out entry.DyeIndex);
                if (kind == Kind.Item && entry.Template != null && entry.Template.Contains("RItemTrap", StringComparison.OrdinalIgnoreCase))
                    entry.Kind = Kind.Trap;
                _byGuid[guid] = entry;
            }
        }
        Add("RDBHero", Kind.Hero);
        Add("RDBItem", Kind.Item);
        Add("RDBGuardian", Kind.Guardian);
        Add("RDBConsumable", Kind.Consumable);
        Add("RDBTrait", Kind.Trait);
        Add("RDBPart", Kind.Part);
        Add("RDBSkin", Kind.Skin);
        Add("RDBWeaverUpgrade", Kind.BonusTrait);
        Add("RDBHeroicDye", Kind.Dye);
        Log.Info($"[match] DataMap: {_byGuid.Count} item templates");
    }

    // "A.B.Prop" -> "A.B" ; "A.B.C.Prop" -> "A.B.C" (all but the last part) ; "A.Prop" -> "SpitfireGame.A"
    public static string FromLocPath(string locPath)
    {
        if (string.IsNullOrWhiteSpace(locPath)) return null;
        string[] p = locPath.Trim().Split('.');
        if (p.Length >= 3) return string.Join(".", p[..^1]);
        if (p.Length == 2) return "SpitfireGame." + p[0];
        return null;
    }

    public Entry Get(ulong guid)
    {
        _byGuid.TryGetValue(guid, out var e);
        if (_overrides.TryGetValue(guid, out string ov))
        {
            e = e == null ? new Entry { Guid = guid, Kind = GuessKind(ov) }
                          : new Entry { Guid = e.Guid, Kind = e.Kind, Weapon = e.Weapon, LinkedGuid = e.LinkedGuid, UsageLimit = e.UsageLimit, ToolName = e.ToolName,
                                        TraitType = e.TraitType, BonusUpgradeGuid = e.BonusUpgradeGuid, DyeIndex = e.DyeIndex };
            e.Template = ov;
        }
        return e;
    }

    // Kind of a template known only from match-templates.json (no DataMap.xml).
    private static Kind GuessKind(string template)
    {
        string t = template ?? string.Empty;
        if (t.Contains(".RItemTrap", StringComparison.OrdinalIgnoreCase)) return Kind.Trap;
        if (t.Contains(".RTrapTinkeringEffect", StringComparison.OrdinalIgnoreCase)) return Kind.Part;
        if (t.Contains(".RWeaverBonusTrait", StringComparison.OrdinalIgnoreCase)) return Kind.BonusTrait;
        if (t.Contains(".RTrait", StringComparison.OrdinalIgnoreCase) || t.StartsWith("Trait.", StringComparison.OrdinalIgnoreCase)) return Kind.Trait;
        if (t.Contains(".RPlayerSkin", StringComparison.OrdinalIgnoreCase)) return Kind.Skin;
        if (t.StartsWith("Consumable_", StringComparison.OrdinalIgnoreCase)) return Kind.Consumable;
        if (t.StartsWith("Pawn_Guardian", StringComparison.OrdinalIgnoreCase)) return Kind.Guardian;
        return Kind.Item;
    }
}

// The ini side of a match: what Project Rechained proved the game reads for offline/listen games.
//   SpitfireGame\Config\DefaultCharacterData.ini  [RCharacterData_<PlayerGUID> RCharacterData]  (one per player/bot)
//   SpitfireGame\Config\DefaultGame.ini           [SpitfireGame.RGameReplicationInfo] mode/level/player count
// UE3 rebuilds the per-user ini in Documents\My Games from these when they are newer.
public static class MatchGameFiles
{
    public const string CharacterDataIni = "DefaultCharacterData.ini";
    public const string GameIni = "DefaultGame.ini";

    public static string CharacterSection(int joinKey) => $"RCharacterData_{joinKey} RCharacterData";

    // Builds the RCharacterData lines for one seat (players and bots).
    public static List<(string key, string value)> BuildCharacter(Lobby lobby, LobbyMember m)
    {
        var t = MatchTemplates.Instance;
        var lines = new List<(string, string)>();
        ulong heroGuid = m.Net.SelectedCharacter != 0 ? m.Net.SelectedCharacter : MatchHeroes.Random().Guid;
        var hero = t.Get(heroGuid);
        var account = m.Session?.Account;

        if (hero?.Template != null) lines.Add(("PawnTemplateName", hero.Template));
        if (m.Net.SelectedPlayerSkin != 0 && t.Get(m.Net.SelectedPlayerSkin) is { Template: { } skin } && skin.Contains("RPlayerSkin"))
            lines.Add(("PlayerSkinName", skin));
        lines.Add(("HeroicDyeIdx", DyeIndex(t, m.HeroicDyeId).ToString(CultureInfo.InvariantCulture)));
        lines.Add(("PlayerName", Quote(m.Net.Name)));
        lines.Add(("GuildTag", Quote(m.Net.GuildTag ?? string.Empty)));
        lines.Add(("GuildName", Quote(m.Net.GuildName ?? string.Empty)));
        // Sabotage: every team defends its own world as team 1 (the other team only exists across the link).
        lines.Add(("Team", (lobby?.IsSabotage == true ? 1u : Math.Max(1u, m.Net.Team)).ToString(CultureInfo.InvariantCulture)));
        // Level -> PRI.Level -> RPawnPlayer.AccountLevel (native SetCharacterData 0xda852b, possess 0x102d620). It drives
        // LevelScalingDamageBonus = 1.014^(Level-1) * PlayerCountPVEDamageBonus * map-level penalty, and Level > 0 is what
        // makes SetCharacterData add RWeaverUpgradePlayerByLevel (the buff that applies that bonus, survival only).
        // Read the account now, not the lobby-join snapshot. OriginalLevel (PRI.OriginalLevel: info screen, stats) is the
        // undownscaled level; we never downscale, so both are the account level. XP/CharacterGUID/AccountSUID only feed
        // PRI fields for stats; CharacterGUID is the section's GUID like the URL's PlayerGUID.
        uint level = Math.Max(1u, m.Session != null ? MatchAccountBridge.GetLevel(m.Session) : m.Net.Level);
        string lv = level.ToString(CultureInfo.InvariantCulture);
        lines.Add(("Level", lv));
        lines.Add(("OriginalLevel", lv));
        lines.Add(("XP", (account?.Xp ?? 0u).ToString(CultureInfo.InvariantCulture)));
        lines.Add(("CharacterGUID", m.JoinKey.ToString(CultureInfo.InvariantCulture)));
        lines.Add(("AccountSUID", m.Net.AccountSUID.ToString(CultureInfo.InvariantCulture)));
        // PRI flags (native copies them from here): Battle Pass active, lobby owner.
        bool pass = account?.Boosts?.Any(b => b.Type == ePlayerBoostType.SurvivalBonus && b.ExpiresUtc > DateTime.UtcNow)
                    ?? m.Net.PlayerBoosts?.Any(b => b.BoostType == ePlayerBoostType.SurvivalBonus && b.IsActive && b.Expiration > DateTime.UtcNow) ?? false;
        if (pass) lines.Add(("SurvivalPassActive", "True"));
        if (!m.IsBot && m.AccountId == lobby?.OwnerAccountId) lines.Add(("PartyLeader", "True"));

        if (hero?.Weapon != null) lines.Add(("EquippableInventory", Item(hero.Weapon)));

        var guardians = new List<string>();
        var consumables = new List<string>();
        var traits = new string[4];
        var bonus = new string[4];
        foreach (var di in (m.Net.SelectedDeck?.Items ?? new List<DeckItem>()).OrderBy(d => d.DeckSlot))
        {
            var e = t.Get(di.InventoryProtoGUID);
            if (e?.Template == null) continue;
            switch (e.Kind)
            {
                case MatchTemplates.Kind.Guardian:
                    guardians.Add(Item(e.Template, useCount: 1));
                    break;
                case MatchTemplates.Kind.Consumable:
                    // Sabotage cards in the VIP slots go into HeadToHeadConsumableList (below), not the potion slots.
                    if (lobby?.IsSabotage == true && di.DeckSlot >= MatchSabotage.FirstVipSlot) break;
                    consumables.Add(Item(e.Template, useCount: Math.Max(1, e.UsageLimit)));
                    break;
                case MatchTemplates.Kind.Trait:
                {
                    // Trait slots are deck slots 11..14 (AccountRules.DeckSlotLayout); slot i of A/B/C gives the trait's
                    // bonus (weaver) trait in PassiveUpgrades[4+i] when its TraitType matches the slot.
                    int slot = di.DeckSlot - TraitFirstSlot;
                    if (slot < 0 || slot > 3 || traits[slot] != null) slot = Array.IndexOf(traits, null);
                    if (slot < 0) break;
                    traits[slot] = e.Template;
                    if (slot < 3 && e.BonusUpgradeGuid != 0 && string.Equals(e.TraitType, ((char)('A' + slot)).ToString(), StringComparison.OrdinalIgnoreCase)
                        && t.Get(e.BonusUpgradeGuid)?.Template is { } b)
                        bonus[slot] = b;
                    break;
                }
                case MatchTemplates.Kind.Trap:
                {
                    // Strength is 0-based (menu shows tier = Strength + 1). The owned item's current tier and parts win
                    // (live built this from the inventory at match start): the deck in the lobby is a snapshot, and the
                    // hero-select deck editor (RequestLobbyUpdateDeck) sends neither tier nor parts. DeckItem.Tier/Slots
                    // are only used without an account (bots).
                    var owned = Owned(account, di.InventoryProtoGUID);
                    int strength = owned != null ? (int)owned.Strength : di.Tier != 0 ? (int)di.Tier - 1 : 0;
                    strength = Math.Clamp(strength, 0, 6);
                    var slots = owned != null ? owned.Slots : di.Slots;
                    var parts = (slots ?? new List<ulong>()).Where(p => p != 0).Select(p => t.Get(p)).Where(p => p?.Kind == MatchTemplates.Kind.Part && p.Template != null).Select(p => p.Template).ToList();
                    lines.Add(("EquippableInventory", Item(e.Template, strength, parts)));
                    break;
                }
                case MatchTemplates.Kind.Item:
                    lines.Add(("EquippableInventory", Item(e.Template)));
                    break;
            }
        }
        foreach (string g in guardians) lines.Add(("PlaceableGuardians", g));
        foreach (string c in consumables) lines.Add(("Consumables", c));
        for (int i = 0; i < 8; i++) lines.Add(("PassiveUpgrades", (i < 4 ? traits[i] : bonus[i - 4]) ?? string.Empty));
        if (lobby?.IsSabotage == true)
            foreach (string c in MatchSabotage.ConsumableList(m)) lines.Add(("HeadToHeadConsumableList", c));
        return lines;
    }

    private const int TraitFirstSlot = 11;

    private static OwnedItem Owned(PlayerAccount account, ulong guid)
    {
        if (account == null) return null;
        try
        {
            var def = AccountGameData.ItemOrCard(guid);
            return account.Find(def?.Guid ?? guid);
        }
        catch { return null; }
    }

    // RDBHeroicDye.DyeIndex of the chosen dye; without DataMap the dye's name ends in its index ("Heroic Dye Cygnus 2").
    private static int DyeIndex(MatchTemplates t, ulong dyeGuid)
    {
        if (dyeGuid == 0) return 0;
        if (t.Get(dyeGuid) is { Kind: MatchTemplates.Kind.Dye } d) return Math.Clamp(d.DyeIndex, 0, 2);
        string name = AccountGameData.ItemOrCard(dyeGuid) is { Type: eInventoryProtoType.HeroicDye } def ? def.Name : null;
        return name != null && name.Length > 0 && char.IsDigit(name[^1]) ? Math.Clamp(name[^1] - '0', 0, 2) : 0;
    }

    // Rechained writes these unquoted; keep values single-line and free of characters UE3's ini parser treats specially.
    private static string Quote(string s) => new string((s ?? string.Empty).Where(c => !char.IsControl(c) && c != '"' && c != '=' && c != ';').ToArray()).Trim();

    private static string Item(string template, int? strength = null, List<string> parts = null, int? useCount = null)
    {
        var sb = new StringBuilder($"(ItemTemplateName=\"{template}\"");
        if (strength.HasValue) sb.Append($", Strength={strength.Value}");
        if (parts is { Count: > 0 }) sb.Append(", ItemTinkerEffects=(" + string.Join(", ", parts.Select(p => $"\"{p}\"")) + ")");
        if (useCount.HasValue) sb.Append($", ItemUseCount={useCount.Value}");
        return sb.Append(')').ToString();
    }

    // Writes everything the host needs for this lobby. Returns false (and logs) when game files are not reachable.
    // World of a match: the members whose bots this game spawns and the human count it waits for. Sabotage: one world
    // per team (sabotageSide; while the two worlds are not linked, the host's world holds every human).
    public static List<LobbyMember> WorldBots(Lobby lobby, uint sabotageSide) =>
        lobby.Members.Where(b => b.IsBot && (sabotageSide == 0 || !lobby.IsSabotage || b.Net.Team == sabotageSide)).ToList();
    public static int WorldHumans(Lobby lobby, uint sabotageSide) =>
        lobby.Humans.Count(h => sabotageSide == 0 || !lobby.IsSabotage || lobby.Sabotage == null || h.Net.Team == sabotageSide);

    public static bool WriteForLaunch(Lobby lobby, MatchConfig cfg, uint sabotageSide = 0)
    {
        if (!cfg.HasGameRoot || !cfg.WriteIniFiles)
        {
            Log.Info("[match] GameRoot not set: not writing ini files (the host must already have its loadouts)");
            return false;
        }
        try
        {
            string charPath = Path.Combine(cfg.ConfigDir, CharacterDataIni);
            string gamePath = Path.Combine(cfg.ConfigDir, GameIni);
            var charIni = IniDoc.Load(charPath);
            // Drop seats from earlier matches (our join keys are 9-digit numbers).
            charIni.RemoveSections(n => n.StartsWith("RCharacterData_") && n.EndsWith(" RCharacterData")
                                       && n.Length == "RCharacterData_".Length + 9 + " RCharacterData".Length);
            foreach (var m in lobby.Members)
                charIni.ReplaceSection(CharacterSection(m.JoinKey), BuildCharacter(lobby, m));
            charIni.Save(charPath);

            var map = lobby.Map;
            var gameIni = IniDoc.Load(gamePath);
            const string gri = "SpitfireGame.RGameReplicationInfo";
            int humans = WorldHumans(lobby, sabotageSide);
            uint avgLevel = humans == 0 ? 1 : (uint)lobby.Humans.Average(h => (double)h.Net.Level);
            gameIni.Set(gri, "DefaultOfflineDifficulty", (map?.OfflineGameModeId ?? 1).ToString(CultureInfo.InvariantCulture));
            gameIni.Set(gri, "DefaultOfflineSuggestedLevel", Math.Max(1, MatchModes.KeystoneSuggestedLevel(lobby) ?? map?.SuggestedLevel ?? 1).ToString(CultureInfo.InvariantCulture));
            gameIni.Set(gri, "DefaultOfflineWeeklyChallenge", map?.ChallengeCode ?? "");   // "" clears an earlier challenge
            gameIni.Set(gri, "DefaultOfflinePlayerLevel", Math.Max(1u, avgLevel).ToString(CultureInfo.InvariantCulture));
            gameIni.Set(gri, "PlayerCountOverride", Math.Max(1, humans).ToString(CultureInfo.InvariantCulture));
            gameIni.Set(gri, "DefaultOfflinePauseTimerDurationInSeconds", "999999");
            // Chaos Trial: RGameState.PreMatch (offline branch) passes these to GRI.SetKeystoneInformation (MatchModes).
            if (MatchModes.Keystone(lobby) is { } key)
            {
                gameIni.Set(gri, "DefaultOfflineKeystoneTier", Math.Max(1, key.Level).ToString(CultureInfo.InvariantCulture));
                gameIni.Set(gri, "DefaultOfflineKeystoneBucketNameLocKey", MatchModes.KeystoneBucketName(MatchModes.KeystoneTemplate(key)));
                gameIni.Set(gri, "DefaultOfflineKeystoneAttemptsRemaining", Math.Max(0, key.LivesRemaining).ToString(CultureInfo.InvariantCulture));
                gameIni.Set(gri, "DefaultOfflineKeystoneAttemptsAllowed", Math.Max(1, key.LivesStarting).ToString(CultureInfo.InvariantCulture));
            }
            // GRI.SabotageLevel (only read while the Sabotage link exists); 0 leaves it unset for every other mode.
            gameIni.Set(gri, "DefaultOfflineHeadToHeadLevel", (lobby.IsSabotage ? MatchSabotage.HeadToHeadLevel(lobby) : 0).ToString(CultureInfo.InvariantCulture));
            // Bots of this world (RGameState.PreMatch adds one per id; Sabotage: this team's bots only).
            var bots = WorldBots(lobby, sabotageSide).Select(b => b.JoinKey.ToString(CultureInfo.InvariantCulture)).ToList();
            gameIni.SetList("SpitfireGame.RGameState", ".DebugBotPlayerIDs", bots);
            gameIni.Save(gamePath);
            Log.Info($"[match] wrote {lobby.Members.Count} RCharacterData sections and game mode settings to {cfg.ConfigDir}"
                     + (lobby.IsSabotage && sabotageSide != 0 ? $" (Sabotage world of team {sabotageSide}: {bots.Count} bot(s), {humans} player(s))" : string.Empty));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] writing ini files failed: {ex.Message}");
            return false;
        }
    }
}

// Small order-preserving UE3 ini editor (repeated keys = arrays). Keeps the original encoding and makes a
// one-time backup "<file>.omdu-orig".
public sealed class IniDoc
{
    private readonly List<(string name, List<string> lines)> _sections = new();   // name null = preamble
    private Encoding _encoding = new UTF8Encoding(false);

    public static IniDoc Load(string path)
    {
        var doc = new IniDoc();
        var current = (name: (string)null, lines: new List<string>());
        doc._sections.Add(current);
        if (File.Exists(path))
        {
            byte[] head = new byte[3];
            int n;
            using (var f = File.OpenRead(path)) n = f.Read(head, 0, 3);
            bool bom = (n >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF)))
                       || (n >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF);
            using var reader = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = reader.ReadToEnd();
            // No BOM (the stock DefaultGame.ini is plain ASCII): write it back without one. UE3 reads BOM-less files as
            // ANSI, so a UTF-8 BOM would end up in front of "[Configuration]" and break that section.
            doc._encoding = bom ? reader.CurrentEncoding : new UTF8Encoding(false);
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string trimmed = line.Trim();
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    current = (trimmed.Substring(1, trimmed.Length - 2), new List<string>());
                    doc._sections.Add(current);
                }
                else
                {
                    current.lines.Add(line);
                }
            }
        }
        return doc;
    }

    public void Save(string path)
    {
        if (File.Exists(path) && !File.Exists(path + ".omdu-orig")) File.Copy(path, path + ".omdu-orig");
        var sb = new StringBuilder();
        foreach (var (name, lines) in _sections)
        {
            if (name != null) sb.Append('[').Append(name).Append("]\r\n");
            var trimmed = lines.ToList();
            while (trimmed.Count > 0 && string.IsNullOrWhiteSpace(trimmed[^1])) trimmed.RemoveAt(trimmed.Count - 1);
            foreach (string l in trimmed) sb.Append(l).Append("\r\n");
            sb.Append("\r\n");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        // Temp file + move: a crash mid-write must not leave the game a truncated ini.
        string tmp = path + ".omdu-tmp";
        File.WriteAllText(tmp, sb.ToString(), _encoding);
        File.Move(tmp, path, true);
    }

    private List<string> Section(string name, bool create)
    {
        foreach (var s in _sections)
            if (string.Equals(s.name, name, StringComparison.OrdinalIgnoreCase)) return s.lines;
        if (!create) return null;
        var lines = new List<string>();
        _sections.Add((name, lines));
        return lines;
    }

    public void RemoveSections(Func<string, bool> predicate) => _sections.RemoveAll(s => s.name != null && predicate(s.name));

    public void ReplaceSection(string name, IEnumerable<(string key, string value)> entries)
    {
        RemoveSections(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        _sections.Add((name, entries.Select(e => $"{e.key}={e.value}").ToList()));
    }

    private static bool IsKey(string line, string key)
    {
        string t = line.TrimStart();
        if (t.StartsWith("+") || t.StartsWith("-")) t = t.Substring(1);
        int eq = t.IndexOf('=');
        return eq > 0 && string.Equals(t.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase);
    }

    public void Set(string section, string key, string value)
    {
        var lines = Section(section, create: true);
        int idx = lines.FindIndex(l => IsKey(l, key));
        lines.RemoveAll(l => IsKey(l, key));
        if (idx < 0 || idx > lines.Count) idx = lines.Count;
        lines.Insert(idx, $"{key}={value}");
    }

    public void SetList(string section, string key, IEnumerable<string> values)
    {
        var lines = Section(section, create: true);
        lines.RemoveAll(l => IsKey(l, key));
        lines.AddRange(values.Select(v => $"{key}={v}"));
    }
}
