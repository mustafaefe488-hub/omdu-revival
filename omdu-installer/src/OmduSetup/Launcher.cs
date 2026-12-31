using System.Diagnostics;
using System.Drawing;
using OmduSetup.Core;

namespace OmduSetup;

// "OMDU" shortcut (--play): make sure the game is still patched, start the server hidden, start the game through
// Steam, show a tray icon, and stop the server again when the game is closed (only if this launcher started it).
// "OMDU Mod" shortcut (--play --mod): the same with the server in mod mode (progress-mod.json, see ProgressMod).
// --background (Windows logon, when "Steam Play" support is on): start the server hidden and exit.
public static class Launcher
{
    public static int Background()
    {
        if (FriendLink.Load(WinPlatform.InstallDir) != null) return 0;   // "join a friend": no server on this PC
        var (ok, started, error) = WinPlatform.EnsureServer();
        if (!ok) return Fail(error!);
        if (started != null) Supervise(started);
        return 0;
    }

    // Logon autostart keeps watching the server it started (this process has no window): if the server dies (crash,
    // killed) Steam's "Play" button would find no server, so it is started again. A clean stop (exit code 0: the
    // launcher/installer asked it to stop) ends the watch. At most 5 restarts in 10 minutes.
    private static void Supervise(Process server)
    {
        var restarts = new List<DateTime>();
        while (true)
        {
            try { server.WaitForExit(); } catch { return; }
            int code;
            try { code = server.ExitCode; } catch { code = -1; }
            if (code == 0 || code == 3) return;   // asked to stop / another copy already runs
            Thread.Sleep(3000);
            if (WinPlatform.Probe() != WinPlatform.ServerProbe.Down) return;   // someone else started one
            restarts.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(10));
            if (restarts.Count >= 5) return;
            restarts.Add(DateTime.UtcNow);
            try { server = WinPlatform.StartServerHidden(); }
            catch { return; }
        }
    }

    public static int Stop()
    {
        WinPlatform.StopAll();
        return 0;
    }

    public static int Play(bool mod)
    {
        string? root = WinPlatform.InstalledGameRoot();
        var friend = FriendLink.Load(WinPlatform.InstallDir);
        if (friend != null) return PlayWithFriend(root, friend);
        if (root == null || !File.Exists(WinPlatform.ServerExe))
            return Fail("OMDU sunucusu kurulu değil. Kurulum programını çalıştırın. / The OMDU server is not installed. Run the setup.");

        // Steam "verify integrity" (or an update) puts the original files back: patch again silently.
        var state = WinPlatform.SafeStatus(root);
        if (state == InstallState.NeedsRepair)
        {
            try { Actions.Install(root, Settings.Load().Autostart, force: false, _ => { }, fullSetup: false); }
            catch (Exception ex)
            {
                return Fail("Oyun dosyaları sıfırlanmış ve yeniden yamalanamadı. Başlat menüsünden 'OMDU Kurulum' çalıştırın. / " +
                            "The game files were reset and could not be patched again. Run 'OMDU Setup' from the Start menu.\n\n" + ex.Message);
            }
        }
        else if (state == InstallState.UnknownBuild)
        {
            return Fail("Oyun dosyaları değişmiş (güncelleme?). Kurulumu tekrar çalıştırın. / The game files changed (update?). Run the setup again.");
        }
        else if (state == InstallState.NoGame)
        {
            return Fail("Oyun klasörü bulunamadı / Game folder not found: " + root);
        }

        string? modeError = SelectMode(mod, out bool switched);
        if (modeError != null) return Fail(modeError);
        var (ok, started, error) = WinPlatform.EnsureServer();
        if (!ok) return Fail(error!);
        // The switch ended the logon autostart's server and its watch: give it back when this launcher is done, or
        // Steam's own "Play" button would find no server until the next logon.
        bool giveBack = switched && Settings.Load().Autostart;

        try { WinPlatform.LaunchGame(root); }
        catch (Exception ex)
        {
            if (started != null)
            {
                WinPlatform.StopServer(started);
                if (giveBack) try { WinPlatform.StartBackground(); } catch { }
            }
            return Fail(ex.Message);
        }

        if (started == null) return 0; // someone else (autostart / another launcher) owns the server
        Application.Run(new TrayContext(started, root, WinPlatform.RunningServerIsMod() ?? mod, giveBack));
        return 0;
    }

    // Writes the mode for the next server start and stops a server that runs in the other mode (EnsureServer then starts
    // it again). Never while the game is open: its menu or match belongs to the account of the current mode.
    // Returns an error text, or null.
    private static string? SelectMode(bool mod, out bool switched)
    {
        switched = false;
        bool online = WinPlatform.Probe() == WinPlatform.ServerProbe.Online;
        bool? now = online ? WinPlatform.RunningServerIsMod() : ProgressMod.IsEnabled(WinPlatform.InstallDir);
        if (now != mod && WinPlatform.GameRunning())
            return "Oyun şu anda diğer modda açık. Önce oyunu kapatın, sonra bu simgeye tekrar tıklayın. / " +
                   "The game is open in the other mode. Close the game first, then click this icon again.";
        // Written before the stop: whoever starts the next server, it is in the wanted mode.
        try { ProgressMod.SetEnabled(WinPlatform.InstallDir, mod); }
        catch (Exception ex)
        {
            return "Oyun modu ayarlanamadı / Could not set the game mode (" + ProgressMod.FileName + "): " + ex.Message;
        }
        if (!online || now == mod) return null;
        switched = true;
        return WinPlatform.StopServerForModeSwitch() ? null
            : "Çalışan sunucu durdurulamadı, mod değiştirilemedi. Başlat menüsü > OMDU > 'OMDU Sunucuyu durdur' deyip tekrar deneyin. / " +
              "The running server did not stop, so the mode was not changed. Use Start menu > OMDU > 'Stop server' and try again.";
    }

    // "Join a friend" install: no local server. Re-patch if Steam reset the files, check the friend's server, start the game.
    private static int PlayWithFriend(string? root, FriendLink friend)
    {
        if (root == null) return Fail("Oyun klasörü bulunamadı. Kurulumu tekrar çalıştırın. / Game folder not found. Run the setup again.");
        var state = WinPlatform.SafeStatus(root);
        if (state == InstallState.NeedsRepair)
        {
            try
            {
                SetupEngine.Install(new InstallOptions
                {
                    GameRoot = root, InstallDir = WinPlatform.InstallDir, HookFiles = WinPlatform.HookFiles(), Friend = friend,
                });
            }
            catch (Exception ex)
            {
                return Fail("Oyun dosyaları sıfırlanmış ve yeniden yamalanamadı. Başlat menüsünden 'OMDU Kurulum' çalıştırın. / " +
                            "The game files were reset and could not be patched again. Run 'OMDU Setup' from the Start menu.\n\n" + ex.Message);
            }
        }
        else if (state != InstallState.Installed)
        {
            return Fail("Oyun dosyaları değişmiş (güncelleme?). Kurulumu tekrar çalıştırın. / The game files changed (update?). Run the setup again.");
        }

        bool online = false;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) };
            online = http.GetStringAsync(GameLayout.ServerStatusUrlFor(friend.Host)).GetAwaiter().GetResult().Trim() == "ONLINE";
        }
        catch { }
        if (!online)
        {
            var answer = MessageBox.Show(
                $"Arkadaşınızın sunucusuna ({friend.Host}) ulaşılamıyor. Onun OMDU'su açık mı, aynı VPN ağında mısınız?\n" +
                "Yine de oyunu başlatayım mı?\n\n" +
                $"Your friend's server ({friend.Host}) does not answer. Is their OMDU running, are you on the same VPN?\nStart the game anyway?",
                "OMDU", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer != DialogResult.Yes) return 1;
        }
        try { WinPlatform.LaunchGame(root); }
        catch (Exception ex) { return Fail(ex.Message); }
        return 0;
    }

    private static int Fail(string msg)
    {
        WinPlatform.Error(msg);
        return 1;
    }

    private sealed class TrayContext : ApplicationContext
    {
        private readonly NotifyIcon _icon;
        private readonly System.Windows.Forms.Timer _timer;
        private readonly string _root;
        private Process _server;
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private bool _seenGame;
        private int _goneTicks;
        private bool _warnedCrash;
        private readonly bool _giveBack;

        // giveBack: start the logon autostart's server again when the game is closed.
        public TrayContext(Process server, string root, bool mod, bool giveBack)
        {
            _giveBack = giveBack;
            _server = server;
            _root = root;
            Icon icon = SystemIcons.Application;
            try
            {
                string menuExe = GameLayout.ToLocal(root, GameLayout.MenuExeRel);
                if (File.Exists(menuExe)) icon = Icon.ExtractAssociatedIcon(menuExe) ?? icon;
            }
            catch { }
            var menu = new ContextMenuStrip();
            menu.Items.Add("Oyunu başlat / Start game", null, (_, _) => { try { WinPlatform.LaunchGame(_root); } catch { } });
            menu.Items.Add("Sunucu günlüğü / Server log", null, (_, _) => OpenLog());
            menu.Items.Add("Sunucuyu yeniden başlat / Restart server", null, (_, _) => Restart());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sunucuyu durdur ve çık / Stop server and exit", null, (_, _) => Quit());
            _icon = new NotifyIcon
            {
                Icon = icon,
                Text = mod ? "OMDU Mod sunucusu çalışıyor / mod server running" : "OMDU sunucusu çalışıyor / server running",
                ContextMenuStrip = menu,
                Visible = true,
            };
            _icon.DoubleClick += (_, _) => OpenLog();
            _icon.ShowBalloonTip(4000, mod ? "OMDU Mod" : "OMDU", "Sunucu çalışıyor, oyun Steam ile açılıyor. / Server running, starting the game through Steam.", ToolTipIcon.Info);
            _timer = new System.Windows.Forms.Timer { Interval = 5000 };
            _timer.Tick += (_, _) => Tick();
            _timer.Start();
        }

        private void Tick()
        {
            bool game = WinPlatform.GameRunning();
            if (game) { _seenGame = true; _goneTicks = 0; }
            else if (_seenGame) _goneTicks++;

            if (_server.HasExited && _server.ExitCode == 0)
            {
                // Stopped on purpose, not by this tray: the other shortcut switched the mode and has its own tray.
                if (WinPlatform.Probe() == WinPlatform.ServerProbe.Online) { Quit(); return; }
            }
            else if (_server.HasExited && !_warnedCrash)
            {
                _warnedCrash = true;
                _icon.ShowBalloonTip(6000, "OMDU", "Sunucu kapandı. Sağ tık > Sunucuyu yeniden başlat / The server stopped. Right-click > Restart server.", ToolTipIcon.Warning);
            }
            // Game closed for ~15 s, or never showed up within 10 minutes (Steam login/update can be slow).
            if ((_seenGame && _goneTicks >= 3) || (!_seenGame && DateTime.UtcNow - _startedAt > TimeSpan.FromMinutes(10)))
            {
                bool giveBack = _giveBack && !(_server.HasExited && _server.ExitCode == 0);   // 0: another launcher took over
                Quit();
                if (giveBack) try { WinPlatform.StartBackground(); } catch { }
            }
        }

        private void Restart()
        {
            try
            {
                WinPlatform.StopServer(_server);
                var (ok, started, error) = WinPlatform.EnsureServer();
                if (!ok) { WinPlatform.Error(error!); return; }
                if (started != null) _server = started;
                _warnedCrash = false;
            }
            catch (Exception ex) { WinPlatform.Error(ex.Message); }
        }

        private static void OpenLog()
        {
            try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{WinPlatform.ServerLog}\"") { UseShellExecute = true }); } catch { }
        }

        private void Quit()
        {
            _timer.Stop();
            WinPlatform.StopServer(_server);   // saves every account before it exits
            _icon.Visible = false;
            _icon.Dispose();
            ExitThread();
        }
    }
}
