using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using NetworkProtocols;

namespace OmduServer;

// Launch step: lobby -> Launching -> (ini files, optional dedicated host) -> DataStartGame per player -> InGame.
//
// The menu turns DataStartGame into
//   SpitfireGame.exe <TargetIP>:<Port>?PlayerGUID=<PlayerJoinKey> -seekfreeloadingpcconsole -writepid -PatchIsGo -Language=.. <AdditionaGameLaunchParams>
// (GameClient.LaunchGame). We cannot change the URL part, only append switches, so the game-side hook has to
// do the rest (see docs/match-design.md). Every switch we add starts with -omdu so the hook can find them.
public static partial class MatchHost
{
    private static readonly Random Rng = new();

    public static void Launch(Lobby lobby)   // caller holds MatchState.Sync
    {
        var cfg = MatchConfig.Current;
        var map = lobby.Map ?? MatchMaps.DefaultFor(lobby.Type);
        lobby.MapId = map.Id;
        lobby.GameStateId = Guid.NewGuid();
        lobby.LaunchedAt = DateTime.UtcNow;
        lobby.ResultsSent = false;

        lobby.ListenHostKey = 0;
        lobby.HostHookSeen = lobby.HostListening = false;
        foreach (var m in lobby.Members)
        {
            m.JoinKey = Rng.Next(100_000_000, 999_999_999);
            m.Net.GameSessionPlayerGUID = m.JoinKey;
            if (m.Net.SelectedCharacter == 0) m.Net.SelectedCharacter = MatchHeroes.Random().Guid;   // "random hero" card
            m.Net.IsCharacterSelected = true;
        }

        LobbyManager.SetState(lobby, eLobbyState.LobbyState_Game_Launching);
        // Sabotage: two linked worlds (MatchSabotage.cs); the ini files are written per world there.
        bool sabotageLinked = LaunchSabotage(lobby, map, cfg);
        if (!(lobby.IsSabotage && cfg.HostMode == MatchHostMode.Listen)) MatchGameFiles.WriteForLaunch(lobby, cfg);

        int humans = lobby.Humans.Count();
        // -omduplayers becomes ?PlayerReadyCount=<humans> on the host's listen URL (the hook builds that URL; the server
        // must not add it a second time). -omduresults is per player: an address that player's PC can reach.
        string common = $"-omdumatch={lobby.GameStateId:N} -omdumap={map.UMap} -omdumode={map.OfflineGameModeId} -omduplayers={humans}";
        string extra = string.IsNullOrWhiteSpace(cfg.ExtraLaunchParams) ? string.Empty : " " + cfg.ExtraLaunchParams.Trim();
        string For(LobbyMember m) => common + ResultsArg(m, cfg) + extra;

        Process dedicated = null;
        var owner = lobby.Owner ?? lobby.Humans.First();

        if (lobby.IsSabotage && cfg.HostMode == MatchHostMode.Listen)
        {
            // Per world: -omduplayers is that world's human count (MatchHost.StartSabotagePlayers).
            string SabotageCommon(LobbyMember m) => $"-omdumatch={lobby.GameStateId:N} -omdumap={map.UMap} -omdumode={map.OfflineGameModeId}" + ResultsArg(m, cfg) + extra;
            if (sabotageLinked) ReleaseSabotage(lobby, map, cfg, SabotageCommon);
            else StartSabotagePlayers(lobby, map, cfg, SabotageCommon, linked: false);
            MatchResults.Register(lobby, lobby.Sabotage?.Opponent);
            LobbyManager.SetState(lobby, eLobbyState.LobbyState_Game_InGame);
            Log.Info($"[match] {lobby.GameStateId:N} launched: {map.UMap} ({lobby.Type}), {humans} player(s), {lobby.Members.Count - humans} bot(s), "
                     + (sabotageLinked ? $"Sabotage: two linked worlds (team {lobby.Sabotage.HostSide} hosts, team {lobby.Sabotage.OpponentSide} on port {lobby.Sabotage.OpponentPort}), players start once both are up"
                                       : "Sabotage in one world (survival waves)"));
            return;
        }

        switch (cfg.HostMode)
        {
            case MatchHostMode.Dedicated:
                dedicated = StartDedicated(lobby, map, humans, cfg);
                foreach (var m in lobby.Humans.ToList())
                {
                    string addr = m == owner || IsLocal(m) ? "127.0.0.1" : ServerAddressFor(m);   // dedicated runs on this PC
                    SendStart(lobby, m, addr, cfg.GamePort, $"{For(m)} --net_mode=Client", delaySeconds: dedicated != null ? cfg.ClientLaunchDelaySeconds : 0);
                }
                break;

            case MatchHostMode.External:
                foreach (var m in lobby.Humans.ToList())
                    SendStart(lobby, m, cfg.HostAddress, cfg.GamePort, $"{For(m)} --net_mode=Client", 0);
                break;

            default: // Listen: one player's game hosts; the hook rewrites its URL to "<map>?listen?PlayerGUID=<key>".
            {
                var host = ListenHost(lobby, owner);
                lobby.ListenHostKey = host.JoinKey;
                SendStart(lobby, host, "127.0.0.1", cfg.GamePort, $"{For(host)} -omduhost --net_mode=ListenServer", 0);
                var guests = new List<(ulong account, DataStartGame msg)>();
                foreach (var m in lobby.Humans.Where(h => h != host).ToList())
                {
                    string addr = HostAddressFor(host, m, cfg);
                    if (!IsLocal(m) && IPAddress.TryParse(addr, out var a) && IPAddress.IsLoopback(a))
                        Log.Warn($"[match] {m.Net.Name} plays on another PC but would be sent to {addr}; set PublicAddress (match-config.json) or --public-address to this PC's VPN/LAN IP");
                    guests.Add((m.AccountId, StartMessage(lobby, m, addr, cfg.GamePort, $"{For(m)} --net_mode=Client")));
                }
                if (guests.Count > 0) ReleaseGuests(lobby, guests, cfg);
                break;
            }
        }

        MatchResults.Register(lobby, dedicated);
        LobbyManager.SetState(lobby, eLobbyState.LobbyState_Game_InGame);
        Log.Info($"[match] {lobby.GameStateId:N} launched: {map.UMap} ({lobby.Type}), {humans} player(s), {lobby.Members.Count - humans} bot(s), host mode {cfg.HostMode}");
    }

    private static DataStartGame StartMessage(Lobby lobby, LobbyMember m, string address, int port, string extra)
    {
        Log.Info($"[match] {m.Net.Name}: {address}:{port}?PlayerGUID={m.JoinKey} {extra}");
        return new DataStartGame
        {
            TargetIP = ToTargetIp(address),
            Port = (uint)port,
            PlayerJoinKey = m.JoinKey,
            GameStateID = lobby.GameStateId,
            AdditionaGameLaunchParams = extra,
        };
    }

    // Listen mode: the friends' games may only connect once the host's game listens. Their DataStartGame goes out
    //   * ClientLaunchAfterListenSeconds after the host's hook calls GET /match/listening, or
    //   * after ClientLaunchDelaySeconds when the host's hook never showed up (no hook / older hook: the old fixed delay), or
    //   * after ClientLaunchMaxWaitSeconds at the latest (the host's game crashed or hangs while loading).
    private static void ReleaseGuests(Lobby lobby, List<(ulong account, DataStartGame msg)> guests, MatchConfig cfg)
    {
        Guid match = lobby.GameStateId;
        var started = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            DateTime? listeningSince = null;
            while (true)
            {
                await Task.Delay(250);
                lock (MatchState.Sync)
                {
                    if (lobby.GameStateId != match || lobby.ResultsSent) return;
                    double waited = (DateTime.UtcNow - started).TotalSeconds;
                    if (lobby.HostListening) listeningSince ??= DateTime.UtcNow;
                    string why =
                        listeningSince is { } t && (DateTime.UtcNow - t).TotalSeconds >= cfg.ClientLaunchAfterListenSeconds ? "the host's game is listening"
                        : !lobby.HostHookSeen && !lobby.HostListening && waited >= cfg.ClientLaunchDelaySeconds ? $"no word from the host's hook after {cfg.ClientLaunchDelaySeconds}s"
                        : waited >= Math.Max(cfg.ClientLaunchMaxWaitSeconds, cfg.ClientLaunchDelaySeconds) ? $"the host's game did not report listening within {waited:0}s"
                        : null;
                    if (why == null) continue;
                    Log.Info($"[match] {match:N}: starting the other players' games ({why})");
                    foreach (var (account, msg) in guests) lobby.Find(account)?.Session?.SafeSend(msg);
                    return;
                }
            }
        });
    }

    // Hook calls (MatchResults HTTP, caller holds MatchState.Sync): the host's game fetched its config / is listening.
    public static void OnHookConfig(Lobby lobby, int key)
    {
        if (lobby != null && key != 0 && key == lobby.ListenHostKey) lobby.HostHookSeen = true;
    }

    public static bool OnHostListening(Lobby lobby, int key)
    {
        if (lobby == null || (key != 0 && key != lobby.ListenHostKey)) return false;
        if (!lobby.HostListening) Log.Info($"[match] {lobby.GameStateId:N}: host's game is listening");
        lobby.HostHookSeen = lobby.HostListening = true;
        return true;
    }

    private static void SendStart(Lobby lobby, LobbyMember m, string address, int port, string extra, int delaySeconds)
    {
        var msg = new DataStartGame
        {
            TargetIP = ToTargetIp(address),
            Port = (uint)port,
            PlayerJoinKey = m.JoinKey,
            GameStateID = lobby.GameStateId,
            AdditionaGameLaunchParams = extra,
        };
        Log.Info($"[match] {m.Net.Name}: {address}:{port}?PlayerGUID={m.JoinKey} {extra}" + (delaySeconds > 0 ? $" (in {delaySeconds}s)" : string.Empty));
        if (delaySeconds <= 0)
        {
            m.Session?.SafeSend(msg);
            return;
        }
        ulong acct = m.AccountId;
        Guid match = lobby.GameStateId;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
            lock (MatchState.Sync)
            {
                if (lobby.GameStateId != match || lobby.ResultsSent) return;
                lobby.Find(acct)?.Session?.SafeSend(msg);
            }
        });
    }

    // " -omduresults=http://<addr>:<ResultsPort>/match" for one player's game (the hook fetches /config and posts
    // /result there). Loopback when that player runs on this PC; else --public-address; else the address that PC's
    // menu used to reach us (/router Host header); else this server's address on that player's TCP connection.
    private static string ResultsArg(LobbyMember m, MatchConfig cfg)
    {
        if (cfg.ResultsPort <= 0) return string.Empty;
        return $" -omduresults=http://{ServerAddressFor(m)}:{cfg.ResultsPort}/match";
    }

    public static string ServerAddressFor(LobbyMember m)
    {
        if (IsLocal(m)) return "127.0.0.1";
        if (!string.IsNullOrWhiteSpace(Program.PublicAddress)) return Program.PublicAddress;
        // What that PC typed to reach us (DashboardConfig.xml -> /router): right for VPN, LAN and port forwarding.
        if (HttpFrontend.HostUsedBy(m.Session?.MatchRemoteAddress) is { } typed)
            return typed.Contains(':') ? $"[{typed}]" : typed;
        var local = m.Session?.MatchLocalAddress;
        if (local != null)
        {
            if (local.IsIPv4MappedToIPv6) local = local.MapToIPv4();
            if (!local.Equals(IPAddress.Any) && !local.Equals(IPAddress.IPv6Any))
                return local.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{local}]" : local.ToString();
        }
        return "127.0.0.1";
    }

    // RServiceLobby does new IPAddress((long)TargetIP): the low byte is the first octet.
    public static ulong ToTargetIp(string address)
    {
        IPAddress ip;
        if (!IPAddress.TryParse(address, out ip))
            ip = Dns.GetHostAddresses(address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? IPAddress.Loopback;
        if (ip.AddressFamily != AddressFamily.InterNetwork) ip = ip.MapToIPv4();
        return BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
    }

    private static bool IsLocal(LobbyMember m)
    {
        var ip = m.Session?.MatchRemoteAddress;
        return ip == null || IPAddress.IsLoopback(ip);
    }

    // The game that hosts a listen match: the player on this server's PC when there is one (in a party lobby the leader
    // may be the friend). That PC is the one the setup opened the firewall on (UDP GamePort), and the server writes the
    // loadout ini files straight into its game install. Otherwise the lobby owner (the hook then fetches /match/config).
    private static LobbyMember ListenHost(Lobby lobby, LobbyMember owner)
    {
        if (OnThisPc(owner)) return owner;
        return lobby.Humans.FirstOrDefault(OnThisPc) ?? owner;
    }

    // Listen match whose host game runs on this server's PC (MatchResults: its process can be watched).
    public static bool ListenHostOnThisPc(Lobby lobby) =>
        lobby.ListenHostKey != 0 && OnThisPc(lobby.Members.FirstOrDefault(m => m.JoinKey == lobby.ListenHostKey));

    // The player's menu runs on this server's PC (it connected over loopback; HttpFrontend keeps that menu on 127.0.0.1
    // even when a public address is configured).
    private static bool OnThisPc(LobbyMember m)
    {
        var ip = m?.Session?.MatchRemoteAddress;
        if (ip == null) return false;
        return IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
    }

    // Address player m's game uses to reach the listen host (the owner's game): the owner's address as this server
    // sees it; when the owner plays on the server PC, the configured HostAddress if it is not loopback, else the address
    // m's menu used to reach this PC (the same PC hosts the game).
    private static string HostAddressFor(LobbyMember owner, LobbyMember m, MatchConfig cfg)
    {
        var ip = owner?.Session?.MatchRemoteAddress;
        if (ip != null && !IPAddress.IsLoopback(ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }
        if (!string.IsNullOrWhiteSpace(cfg.HostAddress) && !(IPAddress.TryParse(cfg.HostAddress, out var h) && IPAddress.IsLoopback(h)))
            return cfg.HostAddress;
        return ServerAddressFor(m).Trim('[', ']');
    }

    private static Process StartDedicated(Lobby lobby, MatchMapInfo map, int humans, MatchConfig cfg)
    {
        if (!cfg.HasGameRoot || !File.Exists(cfg.GameExe))
        {
            Log.Warn("[match] Dedicated host mode needs GameRoot with Binaries\\Win64\\SpitfireGame.exe; falling back to 'someone else hosts'");
            return null;
        }
        try
        {
            // UE3 "server" commandlet; omdu-hook sets net_mode 1 (dedicated) when GEngine has no client.
            string args = $"server {map.UMap}?PlayerReadyCount={humans}?Port={cfg.GamePort} -seekfreeloadingpcconsole -unattended -log=omdu_dedicated.log"
                          + $" --net_mode=DedicatedServer -omdumatch={lobby.GameStateId:N}"
                          + (cfg.ResultsPort > 0 ? $" -omduresults=http://127.0.0.1:{cfg.ResultsPort}/match" : string.Empty);
            var psi = new ProcessStartInfo(cfg.GameExe, args)
            {
                WorkingDirectory = Path.GetDirectoryName(cfg.GameExe),
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Minimized,
            };
            var p = Process.Start(psi);
            Log.Info($"[match] dedicated host pid {p?.Id}: {args}");
            return p;
        }
        catch (Exception ex)
        {
            Log.Warn($"[match] starting dedicated host failed: {ex.Message}");
            return null;
        }
    }
}
