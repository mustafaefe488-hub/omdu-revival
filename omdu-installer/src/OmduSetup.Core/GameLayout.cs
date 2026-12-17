namespace OmduSetup.Core;

// Paths inside the game folder, always written with '/' and converted with ToLocal().
public static class GameLayout
{
    public const uint SteamAppId = 427270;
    public const string AssemblyRel = "Dashboard/Bin/SpitfireDashboard_Data/Managed/Assembly-CSharp.dll";
    public const string ConfigRel = "Dashboard/Bin/SpitfireDashboard_Data/Resources/DashboardConfig.xml";
    public const string VersionRel = "Dashboard/Bin/version.txt";
    // What Steam starts for app 427270 (SteamDB launch config 0: dashboard\bin\spitfiredashboard.exe, cwd dashboard\bin\).
    public const string MenuExeRel = "Dashboard/Bin/SpitfireDashboard.exe";
    public const string GameExeRel = "Binaries/Win64/SpitfireGame.exe";
    public const string HookDirRel = "Binaries/Win64";
    // The server's MatchGameFiles rewrites these two at match launch; back them up so uninstall restores them too.
    public static readonly string[] RuntimeIniRels =
    {
        "SpitfireGame/Config/DefaultGame.ini",
        "SpitfireGame/Config/DefaultCharacterData.ini",
    };
    public const string RuntimeIniServerBackupSuffix = ".omdu-orig";

    // Menu server address "host:port" written into DashboardConfig.xml: this PC, or a friend's server ("join a friend").
    public const int MenuHttpPort = 8080;
    public const string LocalServerHost = "127.0.0.1:8080";
    public static string ServerConfigUrlFor(string hostPort) => $"http://{hostPort}/router/pc/{{0}}";
    public static string ServerStatusUrlFor(string hostPort) => $"http://{hostPort}/status";
    public static readonly string ServerConfigUrl = ServerConfigUrlFor(LocalServerHost);
    public static readonly string ServerStatusUrl = ServerStatusUrlFor(LocalServerHost);

    public static string ToLocal(string root, string rel) =>
        Path.Combine(new[] { root }.Concat(rel.Split('/')).ToArray());

    public static bool LooksLikeGameRoot(string? dir) =>
        !string.IsNullOrWhiteSpace(dir) && File.Exists(ToLocal(dir, AssemblyRel)) && File.Exists(ToLocal(dir, ConfigRel));

    public static string? ReadBuild(string root)
    {
        string p = ToLocal(root, VersionRel);
        try { return File.Exists(p) ? File.ReadAllText(p).Trim() : null; } catch { return null; }
    }
}
