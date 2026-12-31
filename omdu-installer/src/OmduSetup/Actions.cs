using System.Diagnostics;
using OmduSetup.Core;

namespace OmduSetup;

// Install / uninstall steps shared by the window, the command line and the launcher's self-repair.
public static class Actions
{
    public sealed class NeedsElevationException : Exception
    {
        public NeedsElevationException() : base("Yönetici izni gerekiyor / Administrator rights needed") { }
    }

    public static void Install(string gameRoot, bool autostart, bool force, Action<string> log, bool fullSetup = true, bool? allowFriends = null)
    {
        if (WinPlatform.GameRunning())
            throw new SetupException("Önce oyunu kapatın / Close the game first (SpitfireDashboard / SpitfireGame).");
        if (!WinPlatform.CanWriteGame(gameRoot))
        {
            if (!WinPlatform.IsElevated()) throw new NeedsElevationException();
            throw new SetupException("Oyun klasörüne yazılamıyor / Cannot write to the game folder: " + gameRoot);
        }
        byte[]? server = WinPlatform.EmbeddedServer();
        if (server == null && !File.Exists(WinPlatform.ServerExe))
            throw new SetupException("Bu kurulum dosyasında sunucu yok (derleme hatası) / This setup has no server inside (build problem).");
        var hooks = WinPlatform.HookFiles();
        log(hooks.Count > 0
            ? "Oyun eklentisi (hook) kurulacak / Hook DLL(s) to install: " + string.Join(", ", hooks.Select(h => h.name))
            : "Oyun eklentisi (hook) yok, sadece menü/sunucu kurulacak / No hook DLL in this build; menu + server only");

        // The server may be running from an earlier install (it holds its exe and its key).
        WinPlatform.StopAll(log);
        try
        {
            SetupEngine.Install(new InstallOptions
            {
                GameRoot = gameRoot,
                InstallDir = WinPlatform.InstallDir,
                ServerExe = server,
                HookFiles = hooks,
                ForceUnknownBuild = force,
                AllowFriends = allowFriends,
                Log = log,
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SetupException("Dosyaya yazılamadı (antivirüs engellemiş olabilir) / Could not write a file (antivirus may have blocked it): " + ex.Message);
        }
        if (!fullSetup) return;

        WinPlatform.InstallSelf(log);
        WinPlatform.CreateShortcuts(gameRoot, log);
        new Settings { Autostart = autostart }.Save();
        try { WinPlatform.SetAutostart(autostart); } catch (Exception ex) { log("Otomatik başlatma ayarlanamadı / Could not set autostart: " + ex.Message); }
        try { WinPlatform.RegisterUninstall(); } catch (Exception ex) { log("Programlar listesine eklenemedi / Could not register in Apps list: " + ex.Message); }
        if (autostart)
        {
            try
            {
                WinPlatform.StartBackground();
                log("Sunucu arka planda başlatıldı / Server started in the background");
            }
            catch (Exception ex) { log(ex.Message); }
        }
        bool friends = allowFriends == true || (allowFriends == null && SetupEngine.AllowsFriends(WinPlatform.InstallDir));
        if (friends)
        {
            if (!WinPlatform.FirewallRulesPresent()) WinPlatform.EnsureFirewall(gameRoot, log);
            else log("Güvenlik duvarı izinleri zaten var / Firewall rules already in place");
            LogAddresses(log);
        }
        else if (allowFriends == false) WinPlatform.RemoveFirewall(log);
        log("KURULUM TAMAM / SETUP COMPLETE. Masaüstündeki 'OMDU' simgesiyle oynayın / Play with the 'OMDU' desktop icon.");
        log("'OMDU Mod' simgesi: daha iyi ilerleme, ayrı hesap / 'OMDU Mod' icon: better progression, separate account");
    }

    // Tells the host which address to give a friend.
    public static void LogAddresses(Action<string> log)
    {
        var ips = NetInfo.LocalIPv4();
        if (ips.Count == 0) return;
        log("Arkadaşınıza vereceğiniz IP (VPN varsa onunki) / IP to give your friend (the VPN one if you use a VPN):");
        foreach (var (adapter, ip, vpn) in ips) log($"   {ip}   {(vpn ? "[VPN] " : "")}{adapter}");
        if (!ips.Any(x => x.vpn))
            log("Not: Radmin VPN bulunamadı. İnternet üzerinden oynamak için ikiniz de Radmin VPN kurup aynı ağa girin (Kurulum.txt'ye bakın), " +
                "sonra bu pencereyi tekrar açıp 'Onar / Güncelle' deyin; [VPN] yazan IP'yi arkadaşınıza verin. / " +
                "Note: no Radmin VPN found. To play over the internet both install Radmin VPN and join the same network (see Kurulum.txt).");
    }

    // "Join a friend": the menu connects to the friend's server (its IP and key); nothing runs on this PC except the game.
    public static void InstallFriend(string gameRoot, string hostInput, bool force, Action<string> log)
    {
        if (WinPlatform.GameRunning())
            throw new SetupException("Önce oyunu kapatın / Close the game first (SpitfireDashboard / SpitfireGame).");
        if (!WinPlatform.CanWriteGame(gameRoot))
        {
            if (!WinPlatform.IsElevated()) throw new NeedsElevationException();
            throw new SetupException("Oyun klasörüne yazılamıyor / Cannot write to the game folder: " + gameRoot);
        }
        string host = FriendLink.NormalizeHost(hostInput);
        log("Arkadaşın sunucusuna soruluyor / Asking the friend's server: http://" + host + "/omdu/key");
        string modulus = FriendLink.FetchModulus(host);
        log("Anahtar alındı / Key received");
        var hooks = WinPlatform.HookFiles();
        CompareWithHost(gameRoot, host, hooks, log);
        // A server of our own from an earlier install would answer on 127.0.0.1 and is not used in this mode.
        WinPlatform.StopAll(log);
        try { WinPlatform.SetAutostart(false); } catch { }
        try
        {
            SetupEngine.Install(new InstallOptions
            {
                GameRoot = gameRoot,
                InstallDir = WinPlatform.InstallDir,
                ServerExe = null,
                HookFiles = hooks,
                ForceUnknownBuild = force,
                Friend = new FriendLink { Host = host, Modulus = modulus },
                Log = log,
            });
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SetupException("Dosyaya yazılamadı (antivirüs engellemiş olabilir) / Could not write a file (antivirus may have blocked it): " + ex.Message);
        }
        WinPlatform.InstallSelf(log);
        WinPlatform.CreateShortcuts(gameRoot, log);
        new Settings { Autostart = false }.Save();
        try { WinPlatform.RegisterUninstall(); } catch (Exception ex) { log("Programlar listesine eklenemedi / Could not register in Apps list: " + ex.Message); }
        log("KURULUM TAMAM (arkadaş modu) / SETUP COMPLETE (join a friend). Arkadaşınızın OMDU'su açıkken 'OMDU' simgesiyle oynayın / " +
            "Play with the 'OMDU' icon while your friend's OMDU is running.");
    }

    // Warnings collected by the last "join a friend" (shown in the final message box).
    public static List<string> JoinWarnings { get; } = new();

    // Same game exe, same hook, same menu as the host? A different SpitfireGame.exe cannot join the host's game at all.
    private static void CompareWithHost(string gameRoot, string host, List<(string name, byte[] data)> hooks, Action<string> log)
    {
        JoinWarnings.Clear();
        var info = HostInfo.Fetch(host);
        int gamePort = info != null && info.GamePort > 0 ? info.GamePort : 2302;
        string hostName = HostInfo.HostOnly(host);
        if (HostInfo.TcpReachable(hostName, gamePort))
            log($"Bağlantı testi tamam: {hostName}:{gamePort} (TCP) açık / Connection test OK: {hostName}:{gamePort} (TCP) is reachable");
        else
        {
            string w = $"Arkadaşınızın sunucusuna ({hostName}:{gamePort} TCP) bağlanılamadı: menü giriş yapamaz. Ev sahibi OMDU-Kurulum.exe'de " +
                       "'Arkadaşlarım bağlanabilsin' işaretliyken 'Onar / Güncelle' desin ve izin sorusuna 'Evet' desin; ikiniz de Radmin VPN'de yeşil olun. / " +
                       $"Could not reach the host's server ({hostName}:{gamePort} TCP), the menu cannot log in. The host should tick 'Friends may connect', " +
                       "click Repair and accept the prompt; both must be online in the VPN.";
            JoinWarnings.Add(w); log("UYARI / WARNING: " + w);
        }
        if (info == null) { log("Not: arkadaşınızın sunucusu sürüm bilgisi vermedi (eski sürüm?) / Note: the friend's server sent no version info (older setup?)"); return; }
        var hook = hooks.FirstOrDefault(h => h.name.Equals(HostInfo.HookFileName, StringComparison.OrdinalIgnoreCase));
        string? myHook = hook.data != null ? Hashing.Sha256(hook.data) : null;
        string exe = GameLayout.ToLocal(gameRoot, GameLayout.GameExeRel);
        string? myExe = File.Exists(exe) ? Hashing.Sha256File(exe) : null;
        foreach (string w in info.Differences(myHook, myExe)) { JoinWarnings.Add(w); log("UYARI / WARNING: " + w); }
        if (JoinWarnings.Count == 0) log("Sürüm kontrolü tamam: oyun, menü ve eklenti arkadaşınızınkiyle aynı / Versions match the host (game, menu, hook)");
    }

    // Returns true when everything was restored and removed.
    public static bool Uninstall(bool keepData, Action<string> log)
    {
        if (WinPlatform.GameRunning())
            throw new SetupException("Önce oyunu kapatın / Close the game first (SpitfireDashboard / SpitfireGame).");
        string? root = WinPlatform.InstalledGameRoot();
        if (root != null && Directory.Exists(root) && !WinPlatform.CanWriteGame(root))
        {
            if (!WinPlatform.IsElevated()) throw new NeedsElevationException();
        }
        WinPlatform.StopAll(log);
        var r = SetupEngine.Uninstall(WinPlatform.InstallDir, log);
        if (r.Ok) WinPlatform.RemoveFirewall(log);
        if (!r.Ok)
        {
            foreach (string p in r.Problems) log("SORUN / PROBLEM: " + p);
            log("Kısayollar ve sunucu yerinde bırakıldı, tekrar deneyebilirsiniz / Shortcuts and server left in place so you can retry.");
            return false;
        }
        WinPlatform.SetAutostart(false);
        WinPlatform.RemoveShortcuts(log);
        WinPlatform.UnregisterUninstall();
        SetupEngine.RemoveInstallFiles(WinPlatform.InstallDir, keepData, WinPlatform.RunningInstalledCopy ? WinPlatform.SelfExe : null, log);
        if (keepData) log("Oyuncu verileri saklandı / Player data kept in " + WinPlatform.InstallDir);
        // The running OMDU.exe is removed after the window closes (Program.Main).
        if (WinPlatform.RunningInstalledCopy) WinPlatform.PendingSelfDelete = true;
        else if (!keepData) { try { Directory.Delete(WinPlatform.InstallDir, false); } catch { } }
        log("KALDIRMA TAMAM: oyun dosyaları orijinal haline döndü / UNINSTALL COMPLETE: game files are original again.");
        return true;
    }
}
