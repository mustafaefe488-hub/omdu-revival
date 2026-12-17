namespace OmduSetup.Core;

// Windows Firewall rules for "friends may connect" (host PC only). Built here as netsh argument lists so they are
// unit-tested on Linux; WinPlatform runs them (elevated).
//
// Inbound, all profiles (a Radmin VPN / ZeroTier adapter is usually a "Public" network):
//   OmduServer.exe     TCP 2302 (menu protocol), 8080 (/router, /status, /omdu/key), 8081 (the game hook's /match)
//   SpitfireGame.exe   UDP 7777 (the host's game is the listen server the friend's game connects to)
// Before adding them, every inbound rule for those two programs is deleted: clicking "Cancel" on Windows' "allow
// access?" prompt leaves a BLOCK rule for the program, and a block rule beats any allow rule.
// The friend's PC needs no rule: its game only connects out, and the replies are allowed by the stateful firewall.
public static class FirewallRules
{
    public const string ServerRuleName = "OMDU Sunucu (TCP 2302, 8080, 8081)";
    public const string GameRuleName = "OMDU Oyun (UDP 7777)";
    public const string ServerTcpPorts = "2302,8080,8081";
    public const int GameUdpPort = 7777;

    public static IReadOnlyList<string> AddCommands(string serverExe, string gameExe) => new[]
    {
        $"advfirewall firewall delete rule name=all dir=in program=\"{serverExe}\"",
        $"advfirewall firewall delete rule name=all dir=in program=\"{gameExe}\"",
        $"advfirewall firewall add rule name=\"{ServerRuleName}\" dir=in action=allow program=\"{serverExe}\" protocol=TCP localport={ServerTcpPorts} profile=any enable=yes",
        $"advfirewall firewall add rule name=\"{GameRuleName}\" dir=in action=allow program=\"{gameExe}\" protocol=UDP localport={GameUdpPort} profile=any enable=yes",
    };

    public static IReadOnlyList<string> RemoveCommands() => new[]
    {
        $"advfirewall firewall delete rule name=\"{ServerRuleName}\"",
        $"advfirewall firewall delete rule name=\"{GameRuleName}\"",
    };

    // "show rule" works without admin rights: exit code 0 when the rule exists.
    public static IReadOnlyList<string> ShowCommands() => new[]
    {
        $"advfirewall firewall show rule name=\"{ServerRuleName}\"",
        $"advfirewall firewall show rule name=\"{GameRuleName}\"",
    };

    // One .cmd file for a single elevated run (one UAC prompt). "delete" lines may fail when nothing matches; that is fine.
    public static string Script(IEnumerable<string> netshArgs) =>
        "@echo off\r\nchcp 65001 >nul\r\n" + string.Concat(netshArgs.Select(a => "netsh " + a + " >nul 2>&1\r\n")) + "exit /b 0\r\n";
}
