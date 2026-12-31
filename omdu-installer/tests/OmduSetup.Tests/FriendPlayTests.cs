using OmduSetup.Core;
using Xunit;

namespace OmduSetup.Tests;

public class FriendPlayTests
{
    [Fact]
    public void FirewallRulesOpenTheFourPortsForBothProgramsOnAllProfiles()
    {
        var cmds = FirewallRules.AddCommands(@"C:\Users\a b\AppData\Local\OMDU-Server\OmduServer.exe", @"D:\Steam\OMDU\Binaries\Win64\SpitfireGame.exe");
        // Prompt-made block rules for the two programs go first (a block rule beats an allow rule).
        Assert.StartsWith("advfirewall firewall delete rule name=all dir=in program=\"C:\\Users\\a b\\", cmds[0]);
        Assert.Contains("program=\"D:\\Steam\\OMDU\\Binaries\\Win64\\SpitfireGame.exe\"", cmds[1]);
        string server = cmds.Single(c => c.Contains("add rule") && c.Contains("OmduServer.exe"));
        Assert.Contains("protocol=TCP localport=2302,8080,8081", server);
        Assert.Contains("action=allow", server);
        Assert.Contains("profile=any", server);
        string game = cmds.Single(c => c.Contains("add rule") && c.Contains("SpitfireGame.exe"));
        Assert.Contains("protocol=UDP localport=7777", game);
        Assert.Contains("dir=in", game);
        Assert.Contains("profile=any", game);
        Assert.True(Array.IndexOf(cmds.ToArray(), server) > 1 && Array.IndexOf(cmds.ToArray(), game) > 1);

        string script = FirewallRules.Script(cmds);
        Assert.Equal(cmds.Count, script.Split("\r\n").Count(l => l.StartsWith("netsh ")));
        Assert.EndsWith("exit /b 0\r\n", script);
        Assert.All(FirewallRules.RemoveCommands(), c => Assert.Contains("OMDU", c));
    }

    [Fact]
    public void HostInfoParsesTheServerAnswer()
    {
        var i = HostInfo.Parse("{\"protocol\":\"2.7.11118.0\",\"gamePort\":7777,\"hook\":\"ab\",\"gameExe\":\"CD\"}");
        Assert.NotNull(i);
        Assert.Equal(7777, i!.GamePort);
        Assert.Empty(i.Differences("AB", "cd"));   // hashes compare case-insensitively
        Assert.Null(HostInfo.Parse("not json"));
    }

    [Fact]
    public void HostInfoWarnsAboutEveryMismatch()
    {
        var i = new HostInfo { Protocol = "2.7.9999.0", Hook = "aa", GameExe = "11" };
        var w = i.Differences("bb", "22");
        Assert.Equal(3, w.Count);
        Assert.Contains(w, x => x.Contains("SpitfireGame.exe"));
        Assert.Contains(w, x => x.Contains("hook"));
        // Unknown values on either side are not reported as differences.
        Assert.Empty(new HostInfo { Protocol = KnownBuild.ProtocolVersion }.Differences(null, null));
        // Host has no hook but we ship one: the host cannot run a listen server.
        Assert.Single(new HostInfo { Protocol = KnownBuild.ProtocolVersion, GameExe = "11" }.Differences("bb", "11"));
    }
    [Fact]
    public void JoinConnectionTestFindsAnOpenAndAClosedPort()
    {
        Assert.Equal("26.12.34.56", HostInfo.HostOnly("26.12.34.56:8080"));
        Assert.Equal("26.12.34.56", HostInfo.HostOnly("26.12.34.56"));
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        int open = ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        try { Assert.True(HostInfo.TcpReachable("127.0.0.1", open)); }
        finally { l.Stop(); }
        Assert.False(HostInfo.TcpReachable("127.0.0.1", open, TimeSpan.FromSeconds(2)));
    }

}
