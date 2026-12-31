using System.Runtime.InteropServices;
using OmduSetup.Core;

namespace OmduSetup;

// OMDU.exe / OMDU-Kurulum.exe
//   (no args)            setup window (install / repair / uninstall)
//   --uninstall          setup window, uninstall pre-selected (Apps & features entry)
//   --play               start server hidden + game via Steam, tray icon (desktop shortcut)
//   --play --mod         the same in mod mode (desktop shortcut "OMDU Mod"); plain --play is the original mode
//   --background         start server hidden and exit (Windows logon, for Steam's own Play button)
//   --stop               stop the server
//   --install            install without the window; options: --game "<folder>" --no-autostart --force-unknown-build
//                        --allow-friends | --local-only (server reachable from the LAN/VPN, or this PC only)
//   --join "<ip>"        "join a friend" install without the window (menu uses the friend's server)
//   --game "<folder>"    use this game folder (also used when restarting as administrator)
//   --auto-install / --auto-uninstall / --auto-join "<ip>"   used after elevation: run the action in the window right away
internal static class Program
{
    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int pid);

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        bool Has(string a) => args.Any(x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
        string? Opt(string a)
        {
            int i = Array.FindIndex(args, x => string.Equals(x, a, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        try
        {
            if (Has("--play")) return Launcher.Play(Has("--mod"));
            if (Has("--background")) return Launcher.Background();
            if (Has("--stop")) return Launcher.Stop();
            bool? friends = Has("--allow-friends") ? true : Has("--local-only") ? false : null;
            if (Has("--install") || Has("--uninstall-quiet") || Opt("--join") != null)
                return Cli(Has("--install"), Opt("--game"), !Has("--no-autostart"), Has("--force-unknown-build"), !Has("--delete-data"), friends, Opt("--join"));

            var mode = Has("--auto-install") ? SetupForm.AutoAction.Install
                : Has("--auto-uninstall") || Has("--uninstall") ? SetupForm.AutoAction.Uninstall
                : Opt("--auto-join") != null ? SetupForm.AutoAction.JoinFriend
                : SetupForm.AutoAction.None;
            Application.Run(new SetupForm(Opt("--game"), mode, Has("--auto-uninstall") ? !Has("--delete-data") : null,
                Has("--no-autostart") ? false : null, Has("--force-unknown-build"), friends, Opt("--auto-join")));
            if (WinPlatform.PendingSelfDelete) WinPlatform.ScheduleSelfDelete(removeDir: true);
            return 0;
        }
        catch (Exception ex)
        {
            WinPlatform.Error(ex.Message);
            return 1;
        }
    }

    // Command-line install/uninstall for re-runs and scripting. Output goes to the calling console.
    private static int Cli(bool install, string? game, bool autostart, bool force, bool keepData, bool? friends = null, string? join = null)
    {
        AttachConsole(-1);
        void Log(string s) => Console.WriteLine(s);
        try
        {
            if (join != null)
            {
                game ??= WinPlatform.InstalledGameRoot() ?? WinPlatform.FindGames().FirstOrDefault()?.Path;
                if (game == null) { Log("Oyun bulunamadı / Game not found. Use --game \"<folder>\""); return 2; }
                Actions.InstallFriend(game, join, force, Log);
            }
            else if (install)
            {
                game ??= WinPlatform.InstalledGameRoot() ?? WinPlatform.FindGames().FirstOrDefault()?.Path;
                if (game == null) { Log("Oyun bulunamadı / Game not found. Use --game \"<folder>\""); return 2; }
                Log("Oyun / Game: " + game);
                Actions.Install(game, autostart, force, Log, allowFriends: friends);
            }
            else if (!Actions.Uninstall(keepData, Log)) return 3;
            if (WinPlatform.PendingSelfDelete) WinPlatform.ScheduleSelfDelete(removeDir: true);
            return 0;
        }
        catch (Exception ex)
        {
            Log("HATA / ERROR: " + ex.Message);
            return 1;
        }
    }
}
