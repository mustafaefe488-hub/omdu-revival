using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using NetworkProtocols;

namespace OmduServer;

public enum MatchHostMode
{
    // The lobby owner's own SpitfireGame.exe becomes a listen server (Project Rechained model). Needs a hook DLL
    // that turns the menu's "IP:port?PlayerGUID=N" URL into "<map>?listen?PlayerGUID=N" (see docs/match-design.md).
    Listen,
    // This server starts a separate "SpitfireGame.exe server <map>" process (hook net_mode=1 path) and every
    // player's game connects to it as a plain client. Closest to the original architecture; unverified.
    Dedicated,
    // Somebody else runs the host (e.g. a manually launched Rechained host). We only hand out HostAddress:GamePort.
    External,
}

public enum MatchFallbackResult { Cancelled, Victory, Defeat }

// How the other Sabotage team's world runs (MatchSabotage.cs).
public enum SabotageOpponentMode
{
    // This server starts a second SpitfireGame.exe ("server <map>", no window) for the other team on the host's PC and
    // links both worlds through the game's own cross-server data manager. Needs the server on the host's PC (Windows)
    // with GameRoot set; otherwise the match falls back to Off.
    Auto,
    // Same link, but the server does not start the other world: it logs the command line and waits for it (testing,
    // or starting it by hand). The host's game starts once that world's hook reports listening.
    Manual,
    // No link: the host's team plays the Sabotage map alone with survival waves (the behaviour before the link existed).
    Off,
}

// match-config.json next to the server exe. All fields optional.
public sealed class MatchConfig
{
    // Game install root (folder containing Binaries, SpitfireGame, Dashboard). Empty = do not touch game files
    // and do not spawn processes; the menu still gets a GameTarget.
    public string GameRoot { get; set; } = string.Empty;
    public MatchHostMode HostMode { get; set; } = MatchHostMode.Listen;
    // Server network settings (Program.cs; command line and environment win). The installer writes Bind:
    // "127.0.0.1" (this PC only) or "0.0.0.0" (friends on a LAN/VPN may connect).
    public string Bind { get; set; } = string.Empty;
    public string PublicAddress { get; set; } = string.Empty;
    public int HttpPort { get; set; }          // 0 = 8080 (menu: /router, /status)
    public int TcpPort { get; set; }           // 0 = 2302 (menu: game protocol)
    // DataMap.xml for item templates. Empty = <GameRoot>\Dashboard\Bin\SpitfireDashboard_Data\Resources\DataMap.xml,
    // then a DataMap.xml next to the server. The game's own files are read from the player's install, never shipped.
    public string DataMapFile { get; set; } = string.Empty;
    // Address other players' games connect to (host's LAN/VPN IP). Solo play only ever uses 127.0.0.1.
    public string HostAddress { get; set; } = "127.0.0.1";
    public int GamePort { get; set; } = 7777;
    public bool WriteIniFiles { get; set; } = true;
    // Appended to every DataStartGame.AdditionaGameLaunchParams. Empty by default: UE3's "-log" opens a console window
    // (the "cmd window" players saw at match start); the game writes SpitfireGame\Logs\Launch.log without it anyway.
    public string ExtraLaunchParams { get; set; } = string.Empty;
    // Listen mode: how long non-host players wait after the host before their game is told to connect. When the host's
    // hook has been heard from (it fetched /match/config), they wait for its "listening" call instead, at most
    // ClientLaunchMaxWaitSeconds, and start ClientLaunchAfterListenSeconds after it.
    public int ClientLaunchDelaySeconds { get; set; } = 25;
    public int ClientLaunchMaxWaitSeconds { get; set; } = 150;
    // 0: the host's socket is open when its hook reports "listening", and a friend's game needs ~5 s from launch to its
    // first packet (SpitfireGame Launch.log: LoadMap of the connect URL ~5.7 s after start), so no extra wait is needed.
    public int ClientLaunchAfterListenSeconds { get; set; } = 0;
    // Local HTTP endpoint for the game-side hook (results + match config). 0 disables it.
    public int ResultsPort { get; set; } = 8081;
    // Poll for SpitfireGame.exe and finish the match when it exits without a reported result (Windows only).
    public bool WatchGameProcess { get; set; } = true;
    public MatchFallbackResult FallbackResultOnExit { get; set; } = MatchFallbackResult.Cancelled;
    // The host's hook calls GET /match/alive every 2 s while its game runs. When those calls stop for this long without
    // a result (quit mid-match, crash, Alt-F4, killed), the match is finished with FallbackResultOnExit. Works wherever
    // the server runs. Must stay below the 15 s the menu waits after the game exits ("stats have not returned").
    // 0 disables it. Hooks that never call /alive are not affected.
    public int HostHeartbeatTimeoutSeconds { get; set; } = 10;
    // UE3 log scraped when the game exits without a report. Default: Documents\My Games\...\Launch.log
    public string LaunchLogPath { get; set; } = string.Empty;
    public string LogVictoryRegex { get; set; } = string.Empty;
    public string LogDefeatRegex { get; set; } = string.Empty;
    public string LogWaveRegex { get; set; } = string.Empty;   // first capture group = wave number
    // Optional JSON { "<item guid>": "<UE3 template name>" } overriding the DataMap.xml heuristic.
    public string TemplateOverridesFile { get; set; } = "match-templates.json";
    // Matchmaking: seconds between "searching" and "game found" (there is nobody to wait for).
    public int MatchmakingFakeSearchSeconds { get; set; } = 3;
    // Fill empty seats with bots in Sabotage lobbies (3 per side).
    public int SabotageTeamSize { get; set; } = 3;
    // Sabotage: see SabotageOpponentMode. The other team's world listens on GamePort + SabotageOpponentPortOffset (UDP;
    // a friend on that team needs it open on the host's PC). The host's game starts once that world is up, at most
    // SabotageOpponentWaitSeconds after launch (else: Off for this match). Both worlds report a result; the second one
    // (its players' stats) is waited for SabotageReportMergeSeconds.
    public SabotageOpponentMode SabotageOpponent { get; set; } = SabotageOpponentMode.Auto;
    public int SabotageOpponentPortOffset { get; set; } = 1;
    public int SabotageOpponentWaitSeconds { get; set; } = 150;
    public int SabotageReportMergeSeconds { get; set; } = 5;

    private static MatchConfig _current;
    public static MatchConfig Current => _current ??= Load();

    private static MatchConfig Load()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "match-config.json");
        try
        {
            if (File.Exists(path))
            {
                var cfg = JsonSerializer.Deserialize<MatchConfig>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
                        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
                if (cfg != null)
                {
                    Log.Info($"[match] loaded {path}: host mode {cfg.HostMode}, game root '{cfg.GameRoot}'");
                    return cfg;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] bad {path}: {ex.Message}");
        }
        return new MatchConfig();
    }

    public bool HasGameRoot => !string.IsNullOrEmpty(GameRoot) && Directory.Exists(GameRoot);
    public string ConfigDir => Path.Combine(GameRoot, "SpitfireGame", "Config");
    public string DataMapPath => Path.Combine(GameRoot, "Dashboard", "Bin", "SpitfireDashboard_Data", "Resources", "DataMap.xml");

    // First existing DataMap.xml: DataMapFile, the game install, next to the server.
    public string ResolveDataMap()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(DataMapFile)) candidates.Add(Path.IsPathRooted(DataMapFile) ? DataMapFile : Path.Combine(AppContext.BaseDirectory, DataMapFile));
        if (HasGameRoot) candidates.Add(DataMapPath);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "DataMap.xml"));
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }
    public string GameExe => Path.Combine(GameRoot, "Binaries", "Win64", "SpitfireGame.exe");

    public string ResolveLaunchLogPath()
    {
        if (!string.IsNullOrEmpty(LaunchLogPath)) return LaunchLogPath;
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
        return Path.Combine(docs, "My Games", "Orcs Must Die Unchained", "SpitfireGame", "Logs", "Launch.log");
    }
}

// What a finished match means for one player. Handed to the account area to award XP / rewards.
public sealed class MatchOutcome
{
    public Guid MatchId { get; set; }
    public ulong LobbyId { get; set; }
    public ulong MapId { get; set; }
    public string UMap { get; set; }
    public eGameType GameType { get; set; }
    public bool Victory { get; set; }
    public bool Cancelled { get; set; }
    public uint WaveReached { get; set; }
    public uint Score { get; set; }
    public uint Stars { get; set; }
    public ulong DurationSeconds { get; set; }
    public uint StartingRiftPoints { get; set; }
    public uint RemainingRiftPoints { get; set; }
    public ulong HeroGuid { get; set; }
    public ulong DeckGuid { get; set; }
    public int PartySize { get; set; }
    public uint Kills { get; set; }
    public uint Deaths { get; set; }
    public uint CoinEarned { get; set; }
    public string Source { get; set; }   // "hook", "log", "process-exit", "admin"
    public DataPlayerStats Stats { get; set; }
}

// Bridge to the account and config areas. Defaults call their APIs directly (ClientSession.BuildDeckList,
// PlayerAccount.Level, ClientSession.ApplyMatchResult, ConfigData.*); the delegates let either area override
// (Handlers.Config sets CampaignMissionLookup / ActiveChallenge).
public static class MatchAccountBridge
{
    public static Func<ClientSession, List<DeckEntry>> DeckProvider;
    public static Func<ClientSession, uint> LevelProvider;
    public static Func<ClientSession, MatchOutcome, Lobby, PlayerAwardNotification> ResultApplier;
    public static Func<ulong, ulong, PacketCampaignMission> CampaignMissionLookup = ConfigData.FindCampaignMission;
    public static Func<PacketChallenge> ActiveChallenge = () => ConfigData.BuildActiveChallenge(DateTime.UtcNow);

    public static List<DeckEntry> GetDecks(ClientSession s)
    {
        List<DeckEntry> decks = null;
        try
        {
            decks = DeckProvider != null ? DeckProvider(s) : s.BuildDeckList();
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] deck list failed: {ex.Message}");
        }
        if (decks == null || decks.Count == 0)
        {
            // The hero select page indexes MyLobbyDeckList[0]; it must never be empty.
            decks = new List<DeckEntry> { new DeckEntry { DeckGUID = 1, Name = "Default Deck", DeckIcon = string.Empty } };
        }
        return decks;
    }

    public static uint GetLevel(ClientSession s)
    {
        try
        {
            if (LevelProvider != null) return LevelProvider(s);
            if (s.Account != null) return Math.Max(1u, s.Account.Level);
        }
        catch { }
        return 1;
    }

    // Applies the result to the account (XP, gold, chests, quests, stars, campaign/challenge/keystone progress).
    // ApplyMatchResult pushes the changed account state itself; we send the PlayerAwardNotification ourselves
    // (send: false) so DataGameResults goes out first.
    private static bool IsPartyLeader(ClientSession s, MatchOutcome o)
    {
        try
        {
            if (o.PartySize < 2 || s.Account == null) return false;
            var p = PartyManager.ForAccount(s.Account.AccountId);
            return p != null && p.LeaderAccountId == s.Account.AccountId && p.Members.Count >= 2;
        }
        catch { return false; }
    }

    public static PlayerAwardNotification ApplyResult(ClientSession s, MatchOutcome o, Lobby lobby)
    {
        try
        {
            if (ResultApplier != null) return ResultApplier(s, o, lobby);
            var st = o.Stats;
            var r = new MatchResult
            {
                GameType = o.GameType,
                MapGuid = o.MapId,
                HeroGuid = o.HeroGuid,
                DeckId = o.DeckGuid,
                Won = o.Victory,
                Cancelled = o.Cancelled,
                StarsEarned = Math.Min(o.Stars, 5u),
                WavesReached = o.WaveReached,
                GameSeconds = (uint)Math.Min(o.DurationSeconds, uint.MaxValue),
                PlayerKills = st?.PlayerKills ?? 0,
                PlayerDeaths = st?.PlayerDeaths ?? o.Deaths,
                MinionKills = st?.MinionKills ?? o.Kills,
                CampaignId = lobby?.CampaignId ?? 0,
                MissionId = lobby?.MissionId ?? 0,
                ChallengeId = o.GameType is eGameType.Challenge or eGameType.MatchmadeChallenge ? ActiveChallenge?.Invoke()?.ChallengeID ?? 0 : 0,
                KeystoneId = lobby?.KeystoneId ?? 0,
                RunScore = o.Score,
                GameStateId = o.MatchId,
                Stats = st,
                PartyLeader = IsPartyLeader(s, o),
                RiftPointsLeft = o.RemainingRiftPoints,
                Humans = o.PartySize,
            };
            return s.ApplyMatchResult(r, send: false);
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] applying result for {s.Account?.Name} failed: {ex}");
        }
        return null;
    }
}
