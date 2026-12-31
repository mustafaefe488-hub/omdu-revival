using System.Drawing;
using OmduSetup.Core;

namespace OmduSetup;

// The setup window. Built in code (no designer files) and laid out with a TableLayoutPanel so it scales with DPI.
public sealed class SetupForm : Form
{
    public enum AutoAction { None, Install, Uninstall, JoinFriend }

    private readonly TextBox _game = new() { ReadOnly = true, Dock = DockStyle.Fill };
    private readonly Button _change = new() { Text = "Değiştir… / Change…", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 6) };
    private readonly CheckBox _autostart = new()
    {
        Text = "Steam'deki 'Oyna' düğmesi de çalışsın (sunucu Windows açılışında arka planda başlar)\n" +
               "Make Steam's 'Play' button work too (server starts in the background at Windows logon)",
        AutoSize = true, Checked = true,
    };
    private readonly CheckBox _friends = new()
    {
        Text = "Arkadaşlarım bu bilgisayardaki sunucuya bağlanabilsin (LAN / Radmin VPN / ZeroTier)\n" +
               "Friends may connect to the server on this PC (LAN / Radmin VPN / ZeroTier)",
        AutoSize = true, Checked = false,
    };
    private readonly Button _install = new() { Text = "Kur / Install", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _join = new() { Text = "Arkadaşa bağlan / Join a friend…", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _uninstall = new() { Text = "Kaldır ve orijinalleri geri yükle / Uninstall && restore", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Button _close = new() { Text = "Kapat / Close", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font(FontFamily.GenericMonospace, 9f) };
    private readonly bool _force;
    private readonly AutoAction _auto;
    private readonly bool? _keepData;
    private readonly string? _joinHost;

    public SetupForm(string? game, AutoAction auto, bool? keepData, bool? autostart, bool force, bool? allowFriends = null, string? joinHost = null)
    {
        _joinHost = joinHost;
        _force = force;
        _auto = auto;
        _keepData = keepData;
        Text = "OMDU Sunucu Kurulumu / Server Setup";
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(760, 520);
        MinimumSize = new Size(640, 440);
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(WinPlatform.SelfExe); } catch { }

        var title = new Label
        {
            Text = "Orcs Must Die! Unchained — yerel sunucu / local server",
            Font = new Font(Font.FontFamily, 13f, FontStyle.Bold), AutoSize = true, Padding = new Padding(0, 0, 0, 6),
        };
        var info = new Label
        {
            AutoSize = true, MaximumSize = new Size(730, 0),
            Text = "Bu program oyunun menüsünü bilgisayarınızdaki sunucuya bağlar. Değiştirilen 2 dosya yedeklenir; 'Kaldır' ile birebir geri yüklenir.\n" +
                   "This connects the game's menu to a server on this PC. The 2 changed files are backed up and restored exactly by 'Uninstall'.",
        };
        var gameRow = new TableLayoutPanel { ColumnCount = 3, Dock = DockStyle.Fill, AutoSize = true };
        gameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        gameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        gameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        gameRow.Controls.Add(new Label { Text = "Oyun klasörü / Game folder:", AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(0, 6, 0, 0) }, 0, 0);
        gameRow.Controls.Add(_game, 1, 0);
        gameRow.Controls.Add(_change, 2, 0);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.AddRange(new Control[] { _install, _join, _uninstall, _close });

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.Controls.Add(title);
        root.Controls.Add(info);
        root.Controls.Add(gameRow);
        root.Controls.Add(_status);
        root.Controls.Add(_autostart);
        root.Controls.Add(_friends);
        root.Controls.Add(buttons);
        root.Controls.Add(_log);
        Controls.Add(root);

        _change.Click += (_, _) => PickFolder();
        _install.Click += (_, _) => RunInstall();
        _join.Click += (_, _) => RunJoin(null);
        _uninstall.Click += (_, _) => RunUninstall();
        _close.Click += (_, _) => Close();

        var settings = Settings.Load();
        _autostart.Checked = autostart ?? settings.Autostart;
        _friends.Checked = allowFriends ?? SetupEngine.AllowsFriends(WinPlatform.InstallDir);
        Shown += (_, _) => Init(game);
    }

    private void Init(string? game)
    {
        Log("Kurulum klasörü / Install folder: " + WinPlatform.InstallDir);
        if (game != null) SetGame(WinPlatform.NormalizeGameFolder(game) ?? game);
        else
        {
            string? installed = WinPlatform.InstalledGameRoot();
            if (installed != null && GameLayout.LooksLikeGameRoot(installed)) SetGame(installed);
            else
            {
                Log("Oyun aranıyor… / Looking for the game…");
                var found = WinPlatform.FindGames();
                foreach (var c in found.Skip(1))
                    Log("Başka bir kopya da var (kullanılmayacak) / Another copy exists (not used): " + c.Path + (c.HasAppManifest ? "" : "  [Steam'e kayıtlı değil / not registered in Steam]"));
                if (found.Count > 0) SetGame(found[0].Path);
                else Log("Oyun bulunamadı. 'Değiştir' ile klasörü seçin. / Game not found. Pick the folder with 'Change'.");
            }
        }
        RefreshStatus();
        var friend = FriendLink.Load(WinPlatform.InstallDir);
        if (friend != null) Log("Arkadaş modu: sunucu " + friend.Host + " / Join-a-friend mode: server " + friend.Host + "  ('Kur' kendi sunucunuza döner / 'Install' switches back to a server on this PC)");
        if (_auto == AutoAction.Install) RunInstall();
        else if (_auto == AutoAction.Uninstall) RunUninstall();
        else if (_auto == AutoAction.JoinFriend) RunJoin(_joinHost);
    }

    private void SetGame(string path)
    {
        _game.Text = path;
        Log("Oyun / Game: " + path + "  (sürüm / build " + (GameLayout.ReadBuild(path) ?? "?") + ")");
    }

    private void RefreshStatus()
    {
        bool hasManifest = WinPlatform.InstalledGameRoot() != null;
        string g = _game.Text;
        var st = string.IsNullOrEmpty(g) ? InstallState.NoGame : WinPlatform.SafeStatus(g);
        (string text, Color color) = st switch
        {
            InstallState.NotInstalled => ("Durum: kurulu değil (orijinal dosyalar) / Status: not installed (original files)", Color.DimGray),
            InstallState.Installed => ("Durum: KURULU ✓  / Status: INSTALLED ✓", Color.DarkGreen),
            InstallState.NeedsRepair => ("Durum: onarım gerekli (dosyalar sıfırlanmış) / Status: needs repair (files were reset)", Color.DarkOrange),
            InstallState.UnknownBuild => ("Durum: tanınmayan oyun sürümü — sadece 11118 desteklenir / Status: unknown game build — only 11118 is supported", Color.Firebrick),
            _ => ("Durum: oyun klasörü seçilmedi / Status: no game folder selected", Color.Firebrick),
        };
        var friend = FriendLink.Load(WinPlatform.InstallDir);
        if (friend != null && st is InstallState.Installed or InstallState.NeedsRepair)
            text += $"  —  arkadaş modu / join-a-friend: {friend.Host}";
        _status.Text = text;
        _status.ForeColor = color;
        _install.Text = st is InstallState.Installed or InstallState.NeedsRepair ? "Onar / Güncelle — Repair / Update" : "Kur / Install";
        _install.Enabled = st is InstallState.NotInstalled or InstallState.Installed or InstallState.NeedsRepair || (st == InstallState.UnknownBuild && _force);
        _join.Enabled = _install.Enabled;
        _uninstall.Enabled = hasManifest || File.Exists(WinPlatform.ServerExe);
    }

    private void PickFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "OrcsMustDieUnchained klasörünü seçin / Select the OrcsMustDieUnchained folder",
            UseDescriptionForTitle = true,
        };
        if (Directory.Exists(_game.Text)) dlg.InitialDirectory = _game.Text;
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string? root = WinPlatform.NormalizeGameFolder(dlg.SelectedPath);
        if (root == null)
        {
            WinPlatform.Error("Bu klasörde oyun yok (Dashboard\\Bin\\…\\Assembly-CSharp.dll bulunamadı). / No game in this folder.");
            return;
        }
        SetGame(root);
        RefreshStatus();
    }

    private void RunInstall()
    {
        string game = _game.Text;
        bool autostart = _autostart.Checked;
        bool friends = _friends.Checked;
        Busy(true);
        Task.Run(() =>
        {
            try
            {
                Actions.Install(game, autostart, _force, Log, allowFriends: friends);
                Ui(() => WinPlatform.Info("Kurulum tamam! Masaüstündeki 'OMDU' simgesiyle oynayın.\nSetup complete! Play with the 'OMDU' icon on your desktop.\n\n" +
                                          "'OMDU Mod' simgesi: daha iyi ilerleme, ayrı hesap.\n'OMDU Mod' icon: better progression, separate account."));
            }
            catch (Actions.NeedsElevationException) { Ui(() => Elevate("--auto-install", game)); }
            catch (Exception ex) { Log("HATA / ERROR: " + ex.Message); Ui(() => WinPlatform.Error(ex.Message)); }
            finally { Ui(() => { Busy(false); RefreshStatus(); }); }
        });
    }

    // "Join a friend": ask for the friend's IP, fetch their server's key, patch the menu to use their server.
    private void RunJoin(string? host)
    {
        string game = _game.Text;
        if (!GameLayout.LooksLikeGameRoot(game)) { WinPlatform.Error("Önce oyun klasörünü seçin / Select the game folder first."); return; }
        host ??= AskHost();
        if (string.IsNullOrWhiteSpace(host)) return;
        Busy(true);
        Task.Run(() =>
        {
            try
            {
                Actions.InstallFriend(game, host, _force, Log);
                string warn = Actions.JoinWarnings.Count == 0 ? "" : "\n\nDİKKAT / NOTE:\n" + string.Join("\n", Actions.JoinWarnings);
                Ui(() => WinPlatform.Info("Hazır! Arkadaşınızın OMDU'su açıkken masaüstündeki 'OMDU' simgesiyle oynayın.\n" +
                                          "Ready! Play with the 'OMDU' desktop icon while your friend's OMDU is running." + warn));
            }
            catch (Actions.NeedsElevationException) { Ui(() => Elevate("--auto-join \"" + host + "\"", game)); }
            catch (Exception ex) { Log("HATA / ERROR: " + ex.Message); Ui(() => WinPlatform.Error(ex.Message)); }
            finally { Ui(() => { Busy(false); RefreshStatus(); }); }
        });
    }

    private string? AskHost()
    {
        using var dlg = new Form
        {
            Text = "Arkadaşa bağlan / Join a friend", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12),
        };
        var label = new Label
        {
            AutoSize = true, MaximumSize = new Size(520, 0),
            Text = "Sunucuyu çalıştıran arkadaşınızın IP adresi (Radmin VPN / ZeroTier IP'si, ör. 26.12.34.56).\n" +
                   "Arkadaşınızın kurulumunda 'Arkadaşlarım bağlanabilsin' işaretli ve OMDU'su açık olmalı.\n\n" +
                   "IP address of the friend who runs the server (their Radmin VPN / ZeroTier IP). Their setup must have " +
                   "'friends may connect' ticked and their OMDU must be running.",
        };
        var box = new TextBox { Width = 320, Text = FriendLink.Load(WinPlatform.InstallDir)?.Host ?? "" };
        var ok = new Button { Text = "Bağlan / Connect", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "İptal / Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        row.Controls.AddRange(new Control[] { ok, cancel });
        var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill };
        panel.Controls.AddRange(new Control[] { label, box, row });
        dlg.Controls.Add(panel);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;
        return dlg.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    private void RunUninstall()
    {
        bool keep;
        if (_keepData.HasValue) keep = _keepData.Value;
        else
        {
            var answer = MessageBox.Show(this,
                "Oyun dosyaları orijinal haline döndürülecek ve sunucu kaldırılacak.\n" +
                "Oyuncu verilerinizi (hesap, ilerleme) saklamak ister misiniz?\n\n" +
                "Game files will be restored and the server removed.\nKeep your player data (account, progress)?\n\n" +
                "Evet/Yes = sakla/keep    Hayır/No = sil/delete",
                "OMDU", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel) return;
            keep = answer == DialogResult.Yes;
            int accounts = SetupEngine.CountAccounts(WinPlatform.InstallDir);
            if (!keep && accounts > 0)
            {
                // Weeks of progress: deleting it takes a second, explicit "yes" (default button: No).
                var sure = MessageBox.Show(this,
                    $"{accounts} oyuncu hesabı ve tüm ilerleme (seviye, kartlar, altın, yedekler) KALICI OLARAK SİLİNECEK.\n" +
                    "Emin misiniz? 'Hayır' derseniz veriler saklanır.\n\n" +
                    $"{accounts} player account(s) and all progress (levels, cards, gold, backups) will be PERMANENTLY DELETED.\n" +
                    "Are you sure? 'No' keeps the data.",
                    "OMDU", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (sure != DialogResult.Yes) keep = true;
            }
        }
        Busy(true);
        Task.Run(() =>
        {
            try
            {
                if (Actions.Uninstall(keep, Log))
                    Ui(() =>
                    {
                        WinPlatform.Info("Kaldırıldı. Oyun dosyaları orijinal haline döndü.\nUninstalled. The game files are original again.");
                        if (WinPlatform.PendingSelfDelete) Close(); // lets the installed OMDU.exe delete itself
                    });
                else
                    Ui(() => WinPlatform.Error("Bazı dosyalar geri yüklenemedi; ayrıntılar pencerede. Steam'de 'Oyun dosyalarının bütünlüğünü doğrula' da kullanabilirsiniz.\n" +
                                                "Some files could not be restored; see the window. You can also use Steam's 'Verify integrity of game files'."));
            }
            catch (Actions.NeedsElevationException) { Ui(() => Elevate("--auto-uninstall" + (keep ? "" : " --delete-data"), null)); }
            catch (Exception ex) { Log("HATA / ERROR: " + ex.Message); Ui(() => WinPlatform.Error(ex.Message)); }
            finally { Ui(() => { Busy(false); RefreshStatus(); }); }
        });
    }

    private void Elevate(string args, string? game)
    {
        var ok = MessageBox.Show(this,
            "Oyun klasörüne yazmak için yönetici izni gerekiyor. Devam edilsin mi?\nAdministrator rights are needed to write to the game folder. Continue?",
            "OMDU", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (ok != DialogResult.OK) return;
        try
        {
            string a = args + (game != null ? $" --game \"{game.TrimEnd('\\', '/')}\"" : "") + (_autostart.Checked ? "" : " --no-autostart") + (_force ? " --force-unknown-build" : "")
                       + (_friends.Checked ? " --allow-friends" : " --local-only");
            WinPlatform.RestartElevated(a);
            Close();
        }
        catch (Exception ex) { Log("Yönetici izni verilmedi / Elevation cancelled: " + ex.Message); }
    }

    private void Busy(bool on)
    {
        _install.Enabled = _join.Enabled = _uninstall.Enabled = _change.Enabled = _close.Enabled = !on;
        UseWaitCursor = on;
    }

    private void Log(string s) => Ui(() => _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  " + s + Environment.NewLine));

    private void Ui(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(a); else a();
    }
}
