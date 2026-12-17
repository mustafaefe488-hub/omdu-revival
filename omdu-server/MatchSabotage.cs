using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using NetworkProtocols;

namespace OmduServer;

// Sabotage (the game's "HeadToHead" mode): two teams, each defending its own rift in its own copy of the map, sending
// minions and spells to the other team's copy.
//
// How live ran it (SpitfireGame.exe / SpitfireGame.upk, docs/match-design.md "Sabotage"):
//   * One game server process PER TEAM. RSingletonManager.PreBeginPlay creates an RCrossServerDataManager (CSDM)
//     when RServerManager.HeadToHeadDataName is set (LobbyType "MatchmadeSabotage": the GameSessionName), and
//     CSDM.Init(name) (URCrossServerDataManager::Init, rva 0xdcdc70; IPC setup rva 0xdb3a70) opens a named shared-memory
//     block (CreateFileMappingW(<name>)) guarded by a semaphore ("Global\<name>_Sema"). The first process to create it is
//     side 0, the second side 1 (ERROR_ALREADY_EXISTS). Both processes therefore ran on the SAME machine.
//   * Through that block each world sees the other's wave, rift points, go-break state, 3 player names/heroes/health
//     (mRemotePlayer*[3]: 3 players per team), the tactical map, and the consumables sent across
//     (TriggerRemoteConsumable). The CSDM tick (rva 0xdbb450) ends the match on both sides
//     (RGameReplicationInfo.TriggerHeadToHeadEndGame(1 = this world won, 2 = lost)).
//   * Waves: ROnslaught*.GetHeadToHeadLevel() (rva 0xfa0a20) returns GRI.SabotageLevel only while a CSDM exists, which
//     selects the maps' "Head to Head Bucket" wave blocks; GRI.SabotageLevel comes from
//     [SpitfireGame.RGameReplicationInfo] DefaultOfflineHeadToHeadLevel when there is no ServerManager (our case).
//   * The shipped exe is a client build without the ServerManager ("ServerManagerClass is NOT used in this target"), so
//     nothing creates the CSDM by itself: the hook calls RSingletonManager.InitHeadToHead(<name>) (-omduh2h=<name>).
//
// What we run: the host's own game is a listen server for its team (as for every other mode) and this server starts a
// second SpitfireGame.exe for the other team ("server <map>", no window, hook net_mode 1) on the same PC; both get the
// same -omduh2h name, so the game's own CSDM links them exactly as live did. Bots fill each team's empty seats in its
// own world ([SpitfireGame.RGameState] .DebugBotPlayerIDs, per world). A friend on the other team connects to that
// second world (GamePort + SabotageOpponentPortOffset).
public sealed class SabotageLink
{
    public string Name;            // shared-memory name (-omduh2h=), no backslash
    public uint HostSide;          // lobby team (1/2) whose world is the host's listen server
    public uint OpponentSide;      // the other team; its world is the second process
    public int OpponentPort;
    public Process Opponent;       // null in Manual mode
    public bool OpponentConfigSeen;
    public bool OpponentListening;
    public DateTime? OpponentBeat; // heartbeats of the second world (the match's own heartbeat follows the host's game)
    public MatchReport Pending;    // first report, waiting for the other world's
    public bool Linked = true;     // false once the match fell back to a single world
}

public static partial class MatchHost
{
    public static string SabotageName(Lobby l) => "OMDUH2H" + l.GameStateId.ToString("N");

    // Listen host mode only (the other modes have no host game on this PC). Returns false when the match must run in
    // the single-world fallback (SabotageOpponent Off, or the second world cannot be started here).
    private static bool LaunchSabotage(Lobby lobby, MatchMapInfo map, MatchConfig cfg)
    {
        lobby.Sabotage = null;
        if (!lobby.IsSabotage || cfg.HostMode != MatchHostMode.Listen) return false;
        var mode = cfg.SabotageOpponent;
        var owner = lobby.Owner ?? lobby.Humans.First();
        var host = ListenHost(lobby, owner);
        uint hostSide = host.Net.Team is 1 or 2 ? host.Net.Team : 1;
        var link = new SabotageLink
        {
            Name = SabotageName(lobby),
            HostSide = hostSide,
            OpponentSide = 3 - hostSide,
            OpponentPort = cfg.GamePort + Math.Max(1, cfg.SabotageOpponentPortOffset),
        };
        if (mode == SabotageOpponentMode.Off)
        {
            Log.Info($"[sabotage] {lobby.GameStateId:N}: SabotageOpponent is Off: one world, survival waves");
            return false;
        }
        int oppHumans = lobby.Humans.Count(m => m.Net.Team == link.OpponentSide);
        string oppArgs = $"server {map.UMap}?PlayerReadyCount={oppHumans}?Port={link.OpponentPort} -seekfreeloadingpcconsole -unattended"
                         + $" --net_mode=DedicatedServer -omdumatch={lobby.GameStateId:N} -omdumap={map.UMap} -omduh2h={link.Name} -omduside={link.OpponentSide}"
                         + (cfg.ResultsPort > 0 ? $" -omduresults=http://127.0.0.1:{cfg.ResultsPort}/match" : string.Empty);
        if (mode == SabotageOpponentMode.Auto)
        {
            string why = !OperatingSystem.IsWindows() ? "the server does not run on Windows"
                : !cfg.HasGameRoot || !File.Exists(cfg.GameExe) ? "GameRoot (Binaries\\Win64\\SpitfireGame.exe) is not set"
                : !OnThisPc(host) ? "no player of this match plays on the server's PC"
                : null;
            if (why != null)
            {
                Log.Warn($"[sabotage] {lobby.GameStateId:N}: cannot start the other team's world ({why}); this match runs as one world with survival waves");
                return false;
            }
            lobby.Sabotage = link;
            MatchGameFiles.WriteForLaunch(lobby, cfg, link.OpponentSide);   // its hook rewrites the same from /match/config
            lobby.Sabotage = null;
            try
            {
                var psi = new ProcessStartInfo(cfg.GameExe, oppArgs)
                {
                    WorkingDirectory = Path.GetDirectoryName(cfg.GameExe),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                link.Opponent = Process.Start(psi);
                Log.Info($"[sabotage] {lobby.GameStateId:N}: other team's world (team {link.OpponentSide}) pid {link.Opponent?.Id}: {oppArgs}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[sabotage] {lobby.GameStateId:N}: starting the other team's world failed ({ex.Message}); one world, survival waves");
                return false;
            }
            if (link.Opponent == null) return false;
        }
        else
        {
            Log.Info($"[sabotage] {lobby.GameStateId:N}: SabotageOpponent is Manual: start the other team's world (team {link.OpponentSide}) with");
            Log.Info($"[sabotage]   SpitfireGame.exe {oppArgs}");
        }
        lobby.Sabotage = link;
        return true;
    }

    // Holds every player's DataStartGame until the other team's world listens (its hook: GET /match/listening?side=N),
    // so the shared-memory link and the ini files of that world are in place before the host's game reads its own. If
    // that world never comes up, the match falls back to one world (survival waves) instead of hanging in PreMatch.
    private static void ReleaseSabotage(Lobby lobby, MatchMapInfo map, MatchConfig cfg, Func<LobbyMember, string> common)
    {
        var link = lobby.Sabotage;
        Guid match = lobby.GameStateId;
        var started = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(250);
                lock (MatchState.Sync)
                {
                    if (lobby.GameStateId != match || lobby.ResultsSent || lobby.Sabotage != link) return;
                    double waited = (DateTime.UtcNow - started).TotalSeconds;
                    bool exited = link.Opponent != null && SafeHasExited(link.Opponent);
                    if (!link.OpponentListening && !exited && waited < Math.Max(10, cfg.SabotageOpponentWaitSeconds)) continue;
                    if (link.OpponentListening && !exited)
                    {
                        Log.Info($"[sabotage] {match:N}: the other team's world is listening after {waited:0}s; starting the players' games");
                        StartSabotagePlayers(lobby, map, cfg, common, linked: true);
                    }
                    else
                    {
                        Log.Warn($"[sabotage] {match:N}: the other team's world " + (exited ? "exited" : $"did not come up within {waited:0}s")
                                 + "; this match runs as one world with survival waves");
                        link.Linked = false;
                        try { if (link.Opponent is { } p && !SafeHasExited(p)) p.Kill(); } catch { }
                        lobby.Sabotage = null;
                        StartSabotagePlayers(lobby, map, cfg, common, linked: false);
                    }
                    return;
                }
            }
        });
    }

    private static bool SafeHasExited(Process p)
    {
        try { return p.HasExited; } catch { return true; }
    }

    // caller holds MatchState.Sync
    private static void StartSabotagePlayers(Lobby lobby, MatchMapInfo map, MatchConfig cfg, Func<LobbyMember, string> common, bool linked)
    {
        var link = lobby.Sabotage;
        var owner = lobby.Owner ?? lobby.Humans.First();
        var host = ListenHost(lobby, owner);
        uint hostSide = linked ? link.HostSide : (host.Net.Team is 1 or 2 ? host.Net.Team : 1);
        // The host's world: its own team's humans (all humans when not linked) and bots; its ini files now (the other
        // world read its own long ago).
        MatchGameFiles.WriteForLaunch(lobby, cfg, hostSide);
        bool Mine(LobbyMember m) => !linked || m.Net.Team == hostSide;
        int hostHumans = lobby.Humans.Count(Mine);
        string h2h = linked ? $" -omduh2h={link.Name} -omduside={hostSide}" : string.Empty;
        lobby.ListenHostKey = host.JoinKey;
        SendStart(lobby, host, "127.0.0.1", cfg.GamePort, $"{common(host)} -omduplayers={hostHumans}{h2h} -omduhost --net_mode=ListenServer", 0);
        var guests = new List<(ulong account, DataStartGame msg)>();
        foreach (var m in lobby.Humans.Where(h => h != host && Mine(h)).ToList())
            guests.Add((m.AccountId, StartMessage(lobby, m, HostAddressFor(host, m, cfg), cfg.GamePort, $"{common(m)} -omduplayers={hostHumans} --net_mode=Client")));
        if (guests.Count > 0) ReleaseGuests(lobby, guests, cfg);
        if (!linked) return;
        // The other team's humans join the second world, which already listens.
        int oppHumans = lobby.Humans.Count(m => m.Net.Team == link.OpponentSide);
        foreach (var m in lobby.Humans.Where(h => h.Net.Team == link.OpponentSide).ToList())
        {
            string addr = HostAddressFor(host, m, cfg);
            if (!IsLocal(m) && IPAddress.TryParse(addr, out var a) && IPAddress.IsLoopback(a))
                Log.Warn($"[sabotage] {m.Net.Name} plays on another PC but would be sent to {addr}; set PublicAddress or --public-address");
            SendStart(lobby, m, addr, link.OpponentPort, $"{common(m)} -omduplayers={oppHumans} --net_mode=Client", 0);
        }
    }

    // ---- hook calls (MatchResults HTTP, caller holds MatchState.Sync) ----

    public static void OnSabotageConfig(Lobby lobby, uint side)
    {
        if (lobby?.Sabotage is { } link && side == link.OpponentSide && !link.OpponentConfigSeen)
        {
            link.OpponentConfigSeen = true;
            Log.Info($"[sabotage] {lobby.GameStateId:N}: the other team's world fetched its config");
        }
    }

    public static bool OnSabotageListening(Lobby lobby, uint side)
    {
        if (lobby?.Sabotage is not { } link) return false;
        if (side == link.OpponentSide)
        {
            if (!link.OpponentListening) Log.Info($"[sabotage] {lobby.GameStateId:N}: the other team's world (team {side}) is listening on port {link.OpponentPort}");
            link.OpponentListening = true;
            return true;
        }
        return side == link.HostSide && OnHostListening(lobby, lobby.ListenHostKey);
    }
}

public static class MatchSabotage
{
    // GRI.SabotageLevel (DefaultOfflineHeadToHeadLevel): picks each map's "Head to Head Bucket" wave block (levels 1-10,
    // 11-25, 26-45, 46-100 in ROnslaught*.uc). The Sabotage map's bucket level, as live's ServerManager.SabotageLevel.
    public static int HeadToHeadLevel(Lobby l) => Math.Max(1, l?.Map?.SuggestedLevel ?? 1);

    // Slots 17..21 of a deck are the VIP consumable slots (AccountRules.DeckSlotLayout; hero select's
    // UIDeckDisplayHeroSelectVIPSlots shows them only in Sabotage).
    public const uint FirstVipSlot = 17;

    // [RCharacterData] HeadToHeadConsumableList=(ItemTemplateName, ItemCount, ItemUseCount, VIP): the pool the game
    // offers the player's 2 Sabotage slots from (RPlayerController.SetHeadToHeadConsumableList, 6 picks + rerolls).
    // ItemCount -1 = unlimited (ARPlayerReplicationInfo::GetConsumableInventoryCount, rva 0xfa7d50: -1 stays -1, else
    // ItemCount - used). GUESS (live's list is not documented): the base set (unlimited, PushBaseSabotageItems) + every
    // owned "HeadToHeadInfinite" consumable (unlimited) + every owned Sabotage consumable card (SourceMask Sabotage,
    // ItemCount = copies owned); VIP = the card sits in one of the deck's VIP slots. Bots get the base set.
    public static List<string> ConsumableList(LobbyMember m)
    {
        var t = MatchTemplates.Instance;
        var lines = new List<string>();
        var seen = new HashSet<ulong>();
        var account = m.Session?.Account;
        var vip = new HashSet<ulong>((m.Net.SelectedDeck?.Items ?? new List<DeckItem>()).Where(d => d.DeckSlot >= FirstVipSlot).Select(d => d.InventoryProtoGUID));

        void Add(ulong guid, long count)
        {
            if (!seen.Add(guid)) return;
            var e = t.Get(guid);
            if (e?.Template == null) return;
            int use = Math.Max(1, e.UsageLimit);
            lines.Add($"(ItemTemplateName=\"{e.Template}\",ItemCount={count.ToString(CultureInfo.InvariantCulture)},ItemUseCount={use},VIP={(vip.Contains(guid) ? "True" : "False")})");
        }

        foreach (ulong g in ConfigData.BaseSabotageItems) Add(g, -1);
        if (account != null)
        {
            foreach (var item in account.Inventory.Values.OrderBy(i => i.Guid))
            {
                var def = AccountGameData.Item(item.Guid);
                if (def == null || def.Type != eInventoryProtoType.Consumable) continue;
                if (def.Infinite && (item.Owned || item.Count > 0)) Add(item.Guid, -1);
                else if ((def.SourceMask & (uint)AccountSource.Sabotage) != 0 && item.Count > 0) Add(item.Guid, (long)Math.Min(item.Count, 999));
            }
        }
        return lines;
    }

    // Both worlds report (each from its own view: victory = this world's team won). The first report waits up to
    // SabotageReportMergeSeconds for the other one so every player's stats row is filled; then the match finishes.
    public static void OnReport(Lobby lobby, MatchReport report)   // caller holds MatchState.Sync
    {
        var link = lobby.Sabotage;
        if (link == null || report.Cancelled || report.SabotageSide is not (1 or 2))
        {
            MatchResults.Finish(lobby, report);
            return;
        }
        if (link.Pending == null)
        {
            link.Pending = report;
            Log.Info($"[sabotage] {lobby.GameStateId:N}: team {report.SabotageSide}'s world reports victory={report.Victory}; waiting for the other world");
            Guid match = lobby.GameStateId;
            int wait = Math.Max(0, MatchConfig.Current.SabotageReportMergeSeconds);
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(wait));
                lock (MatchState.Sync)
                    if (lobby.GameStateId == match && !lobby.ResultsSent && lobby.Sabotage?.Pending is { } p) MatchResults.Finish(lobby, p);
            });
            return;
        }
        var first = link.Pending;
        if (first.SabotageSide == report.SabotageSide) { Log.Info($"[sabotage] duplicate report from team {report.SabotageSide}'s world ignored"); return; }
        if (first.Victory == report.Victory)
            Log.Warn($"[sabotage] {lobby.GameStateId:N}: both worlds report victory={report.Victory}; using team {first.SabotageSide}'s world");
        // The host's world is authoritative for the outcome (its players' rewards); the other world adds its players.
        var main = first.SabotageSide == link.HostSide ? first : report;
        var other = main == first ? report : first;
        foreach (var p in other.Players ?? new List<MatchReportPlayer>())
            if (p != null && !main.Players.Any(q => q != null && q.JoinKey == p.JoinKey)) main.Players.Add(p);
        MatchResults.Finish(lobby, main);
    }

    // The match result for one player: each world reports from its own team's side.
    public static bool Won(Lobby lobby, MatchReport report, LobbyMember m)
    {
        if (report.Cancelled) return false;
        if (lobby == null || !lobby.IsSabotage || report.SabotageSide is not (1 or 2)) return report.Victory;
        return report.Victory == (m.Net.Team == report.SabotageSide);
    }
}
