using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using OmduSetup.Core;

namespace OmduSetup;

public sealed class Settings
{
    public bool Autostart { get; set; } = true;

    public static string PathOf => Path.Combine(WinPlatform.InstallDir, "settings.json");
    public static Settings Load()
    {
        try { return File.Exists(PathOf) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(PathOf)) ?? new() : new(); }
        catch { return new(); }
    }
    public void Save() => AtomicFile.WriteAllBytes(PathOf, JsonSerializer.SerializeToUtf8Bytes(this));
}

// Everything Windows-specific: install folder, payload, Steam/registry, processes, shortcuts, elevation, server.
public static class WinPlatform
{
    public const string AppName = "OMDU";
    public const string RunValueName = "OMDU-Server";
    public const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\OMDU-Server";
    public const string StatusUrl = "http://127.0.0.1:8080/status";
    public const int HttpPort = 8080;

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OMDU-Server");
    public static string InstalledExe => Path.Combine(InstallDir, "OMDU.exe");
    public static string ServerExe => Path.Combine(InstallDir, SetupEngine.ServerExeName);
    public static string ServerLog => Path.Combine(InstallDir, "server.log");
    public static string SelfExe => Environment.ProcessPath!;
    public static bool RunningInstalledCopy => string.Equals(Path.GetFullPath(SelfExe), Path.GetFullPath(InstalledExe), StringComparison.OrdinalIgnoreCase);
    public static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "OMDU.lnk");
    public static string DesktopModShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "OMDU Mod.lnk");
    public static string StartMenuDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "OMDU");

    // ---------------- payload ----------------

    public static byte[]? EmbeddedServer() => ReadResource("payload/" + SetupEngine.ServerExeName);

    // Hook files (DLLs, plus any config file listed in the hook's install-files.txt), all installed into Binaries\Win64.
    // A "hook" folder next to the setup exe wins (lets a new hook be dropped in without rebuilding),
    // otherwise the ones embedded at build time.
    public static List<(string name, byte[] data)> HookFiles()
    {
        string side = Path.Combine(Path.GetDirectoryName(SelfExe)!, "hook");
        if (!RunningInstalledCopy && Directory.Exists(side))
        {
            var files = Directory.GetFiles(side).Where(f => !Path.GetFileName(f).StartsWith('.')).Select(f => (Path.GetFileName(f), File.ReadAllBytes(f))).ToList();
            if (files.Count > 0) return files;
        }
        var asm = Assembly.GetExecutingAssembly();
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith("payload/hook/", StringComparison.OrdinalIgnoreCase) && n.IndexOf('/', "payload/hook/".Length) < 0)
            .Select(n => (n.Substring("payload/hook/".Length), ReadResource(n)!))
            .ToList();
    }

    private static byte[]? ReadResource(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s == null) return null;
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ---------------- game location ----------------

    public static List<GameCandidate> FindGames()
    {
        var steamRoots = new List<string>();
        void Reg(RegistryKey hive, string key, string value)
        {
            try
            {
                using var k = hive.OpenSubKey(key);
                if (k?.GetValue(value) is string s && s.Length > 0) steamRoots.Add(s.Replace('/', '\\'));
            }
            catch { }
        }
        Reg(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
        Reg(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
        Reg(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");

        var extra = new List<string>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var k = hklm.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App {GameLayout.SteamAppId}");
                if (k?.GetValue("InstallLocation") is string s && s.Length > 0) extra.Add(s);
            }
            catch { }
        }
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            string r = d.RootDirectory.FullName;
            foreach (string sub in new[] { @"SteamLibrary", @"Steam", @"Program Files (x86)\Steam", @"Program Files\Steam", @"Games\Steam", @"Games\SteamLibrary" })
                extra.Add(Path.Combine(r, sub, "steamapps", "common", "OrcsMustDieUnchained"));
        }
        var found = SteamLocator.FindCandidates(steamRoots.Distinct(StringComparer.OrdinalIgnoreCase), extra);
        // Same rank: prefer a copy whose DLL we recognise (original or patched by us) over e.g. an old modded leftover.
        return found
            .OrderByDescending(c => c.Rank)
            .ThenBy(c => SafeStatus(c.Path) == InstallState.UnknownBuild ? 1 : 0)
            .ToList();
    }

    public static InstallState SafeStatus(string root)
    {
        try { return SetupEngine.Status(root, InstallDir); } catch { return InstallState.UnknownBuild; }
    }

    // The game folder the current backup belongs to, if installed.
    public static string? InstalledGameRoot()
    {
        try { return BackupManifest.Load(SetupEngine.BackupDir(InstallDir))?.GameRoot; } catch { return null; }
    }

    // Accepts the game folder itself or a parent such as steamapps\common.
    public static string? NormalizeGameFolder(string picked)
    {
        foreach (string c in new[] { picked, Path.Combine(picked, "OrcsMustDieUnchained"), Path.Combine(picked, "common", "OrcsMustDieUnchained"),
                     Path.Combine(picked, "steamapps", "common", "OrcsMustDieUnchained") })
            if (GameLayout.LooksLikeGameRoot(c)) return c;
        // Picked a sub folder (e.g. Dashboard\Bin): walk up.
        for (var d = new DirectoryInfo(picked); d != null; d = d.Parent)
            if (GameLayout.LooksLikeGameRoot(d.FullName)) return d.FullName;
        return null;
    }

    // ---------------- permissions / processes ----------------

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool CanWriteGame(string root)
    {
        foreach (string rel in new[] { "Dashboard/Bin/SpitfireDashboard_Data/Managed", "Dashboard/Bin/SpitfireDashboard_Data/Resources", GameLayout.HookDirRel, "SpitfireGame/Config" })
        {
            string dir = GameLayout.ToLocal(root, rel);
            if (!Directory.Exists(dir)) continue;
            string probe = Path.Combine(dir, ".omdu-write-test");
            try { File.WriteAllText(probe, "x"); File.Delete(probe); }
            catch (UnauthorizedAccessException) { return false; }
            catch (IOException) { return false; }
        }
        // Files themselves may be read-only (copied from a DVD/backup).
        foreach (string rel in new[] { GameLayout.AssemblyRel, GameLayout.ConfigRel })
        {
            try { using var _ = File.Open(GameLayout.ToLocal(root, rel), FileMode.Open, FileAccess.ReadWrite, FileShare.Read); }
            catch (UnauthorizedAccessException) { if (!IsElevated()) return false; }
            catch (IOException) { /* locked: reported separately (game running) */ }
        }
        return true;
    }

    public static void RestartElevated(string args)
    {
        Process.Start(new ProcessStartInfo(SelfExe, args) { UseShellExecute = true, Verb = "runas" });
    }

    // ---------------- Windows Firewall ("friends may connect") ----------------

    public static bool FirewallRulesPresent() =>
        FirewallRules.ShowCommands().All(a => Netsh(a, out _) == 0);

    // Opens TCP 2302/8080/8081 (server) and UDP 7777 (game) for all network types. Asks for administrator rights once
    // (UAC) when this process is not elevated. Returns false when the rules could not be added (UAC declined...).
    public static bool EnsureFirewall(string gameRoot, Action<string> log)
    {
        string gameExe = GameLayout.ToLocal(gameRoot, GameLayout.GameExeRel);
        bool ok = RunNetshElevated(FirewallRules.AddCommands(ServerExe, gameExe), log) && FirewallRulesPresent();
        log(ok
            ? "Güvenlik duvarı izinleri eklendi: TCP 2302, 8080, 8081 ve UDP 7777 / Firewall rules added: TCP 2302, 8080, 8081 and UDP 7777"
            : "UYARI: güvenlik duvarı izinleri eklenemedi. Oyun açılınca Windows sorarsa 'Özel' ve 'Ortak' ağları işaretleyip 'Erişime izin ver' deyin. / " +
              "WARNING: could not add the firewall rules. When Windows asks, tick Private and Public and click 'Allow access'.");
        return ok;
    }

    public static void RemoveFirewall(Action<string> log)
    {
        if (FirewallRules.ShowCommands().All(a => Netsh(a, out _) != 0)) return;   // none of ours is there
        if (RunNetshElevated(FirewallRules.RemoveCommands(), log) && FirewallRules.ShowCommands().All(a => Netsh(a, out _) != 0))
            log("Güvenlik duvarı izinleri kaldırıldı / Firewall rules removed");
        else
            log("Güvenlik duvarı izinleri kaldırılamadı ('OMDU' adlı kuralları elle silebilirsiniz) / Could not remove the 'OMDU' firewall rules");
    }

    private static int Netsh(string args, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo("netsh", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(15000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch (Exception ex) { output = ex.Message; return -1; }
    }

    private static bool RunNetshElevated(IReadOnlyList<string> commands, Action<string> log)
    {
        if (IsElevated())
        {
            foreach (string c in commands) Netsh(c, out _);
            return true;
        }
        string script = Path.Combine(Path.GetTempPath(), "omdu-firewall.cmd");
        try
        {
            File.WriteAllText(script, FirewallRules.Script(commands));
            log("Güvenlik duvarı için yönetici izni isteniyor (UAC) / Asking for administrator rights for the firewall (UAC)");
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{script}\"\"")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit(60000);
            return p != null;
        }
        catch (Exception ex)
        {
            log("Yönetici izni verilmedi / Administrator rights not given: " + ex.Message);
            return false;
        }
        finally { try { File.Delete(script); } catch { } }
    }

    public static bool GameRunning() =>
        Process.GetProcessesByName("SpitfireDashboard").Length > 0 || Process.GetProcessesByName("SpitfireGame").Length > 0;

    private static IEnumerable<Process> ProcessesAt(string exePath)
    {
        string name = Path.GetFileNameWithoutExtension(exePath);
        foreach (var p in Process.GetProcessesByName(name))
        {
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(exePath), StringComparison.OrdinalIgnoreCase)) yield return p;
            else p.Dispose();
        }
    }

    // Asks the running server to save every account and exit (POST /omdu/shutdown, this PC only). True when it agreed.
    public static bool AskServerToStop()
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{HttpPort}/omdu/shutdown");
            req.Headers.Add("X-OMDU-Shutdown", "1");
            req.Content = new StringContent("");
            using var resp = http.Send(req);
            return resp.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // Clean stop first (the server saves, then exits); kill only if it does not exit in time.
    public static void StopServer(Process server, int waitMs = 8000)
    {
        try
        {
            if (server.HasExited) return;
            if (AskServerToStop()) server.WaitForExit(waitMs);
            if (!server.HasExited) { server.Kill(true); server.WaitForExit(5000); }
        }
        catch { }
    }

    // Clean stop before the server is started again in the other mode. It exits with code 0, so whoever watches it (logon
    // autostart, another tray) lets go. Never kills it: false = it did not stop.
    public static bool StopServerForModeSwitch()
    {
        var servers = ProcessesAt(ServerExe).ToList();
        if (!AskServerToStop()) return false;
        foreach (var p in servers) { try { p.WaitForExit(8000); } catch { } }
        var until = DateTime.UtcNow.AddSeconds(8);
        do
        {
            Thread.Sleep(300);
            if (Probe() == ServerProbe.Down) return true;
        } while (DateTime.UtcNow < until);
        return false;
    }

    // Stops the server and any other OMDU.exe (tray) running from the install folder.
    public static void StopAll(Action<string>? log = null)
    {
        int me = Environment.ProcessId;
        var servers = ProcessesAt(ServerExe).ToList();
        if (servers.Count > 0 && AskServerToStop())
            foreach (var p in servers) { try { p.WaitForExit(8000); } catch { } }
        foreach (var p in ProcessesAt(InstalledExe).Where(p => p.Id != me).Concat(servers.Where(p => { try { return !p.HasExited; } catch { return false; } })))
        {
            try { p.Kill(true); p.WaitForExit(5000); log?.Invoke("Durduruldu / Stopped: " + p.ProcessName + " (" + p.Id + ")"); }
            catch { }
        }
    }

    // ---------------- server ----------------

    public enum ServerProbe { Online, Down, PortBusy }

    public static ServerProbe Probe()
    {
        try
        {
            // UseProxy=false: a system proxy must never see (or break) the loopback probe.
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(2) };
            string s = http.GetStringAsync(StatusUrl).GetAwaiter().GetResult();
            if (s.Trim() == "ONLINE") return ServerProbe.Online;
            return ServerProbe.PortBusy;
        }
        catch
        {
            try
            {
                using var c = new TcpClient();
                if (c.ConnectAsync("127.0.0.1", HttpPort).Wait(500) && c.Connected) return ServerProbe.PortBusy;
            }
            catch { }
            return ServerProbe.Down;
        }
    }

    // Mode of the running server: true = mod, false = original (also an older server that has no /omdu/mode: 404),
    // null = no answer.
    public static bool? RunningServerIsMod()
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
            using var resp = http.GetAsync($"http://127.0.0.1:{HttpPort}/omdu/mode").GetAwaiter().GetResult();
            return resp.IsSuccessStatusCode && resp.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim() == "mod";
        }
        catch { return null; }
    }

    // Logon autostart's process: starts the server when none runs and watches it.
    public static void StartBackground() =>
        Process.Start(new ProcessStartInfo(InstalledExe, "--background") { UseShellExecute = false, WorkingDirectory = InstallDir });

    // Starts the server hidden. Returns the process, or throws with a readable message.
    public static Process StartServerHidden()
    {
        if (!File.Exists(ServerExe)) throw new SetupException("Sunucu kurulu değil / Server not installed: " + ServerExe);
        var p = Process.Start(new ProcessStartInfo(ServerExe)
        {
            WorkingDirectory = InstallDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        }) ?? throw new SetupException("Sunucu başlatılamadı / Could not start server");
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            if (p.HasExited)
                throw new SetupException("Sunucu hemen kapandı / Server exited at once. " + LogTail());
            if (Probe() == ServerProbe.Online) return p;
            Thread.Sleep(300);
        }
        throw new SetupException("Sunucu yanıt vermiyor / Server does not answer on 127.0.0.1:8080. " + LogTail());
    }

    // Ensures a server answers on 8080. startedByUs = we launched it now.
    public static (bool ok, Process? started, string? error) EnsureServer()
    {
        switch (Probe())
        {
            case ServerProbe.Online: return (true, null, null);
            case ServerProbe.PortBusy:
                return (false, null, "8080 numaralı port başka bir program tarafından kullanılıyor. O programı kapatın. / " +
                                     "Port 8080 is used by another program. Close it and try again.");
        }
        try { return (true, StartServerHidden(), null); }
        catch (Exception ex) { return (false, null, ex.Message); }
    }

    public static string LogTail()
    {
        try
        {
            using var fs = new FileStream(ServerLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            var lines = sr.ReadToEnd().Split('\n');
            return "\n\n" + string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 8)));
        }
        catch { return ""; }
    }

    // Steam starts dashboard\bin\spitfiredashboard.exe for app 427270; going through Steam keeps the Steam login the
    // menu needs. Fallback: start the menu directly.
    public static void LaunchGame(string? gameRoot)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{GameLayout.SteamAppId}") { UseShellExecute = true });
            return;
        }
        catch { }
        if (gameRoot == null) throw new SetupException("Steam bulunamadı / Steam not found");
        string exe = GameLayout.ToLocal(gameRoot, GameLayout.MenuExeRel);
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
    }

    // ---------------- shortcuts / registry ----------------

    public static void CreateShortcuts(string? gameRoot, Action<string> log)
    {
        string icon = gameRoot != null && File.Exists(GameLayout.ToLocal(gameRoot, GameLayout.MenuExeRel))
            ? GameLayout.ToLocal(gameRoot, GameLayout.MenuExeRel) : InstalledExe;
        void Make(string lnk, string args, string desc, string? iconPath = null)
        {
            try
            {
                ShellLink.Create(lnk, InstalledExe, args, InstallDir, desc, iconPath ?? icon);
                log("Kısayol / Shortcut: " + lnk);
            }
            catch (Exception ex)
            {
                // e.g. Defender "Controlled folder access" protects the Desktop.
                log("Kısayol oluşturulamadı / Could not create shortcut " + lnk + ": " + ex.Message);
            }
        }
        Make(DesktopShortcut, "--play", "Orcs Must Die! Unchained (yerel sunucu / local server)");
        Directory.CreateDirectory(StartMenuDir);
        Make(Path.Combine(StartMenuDir, "OMDU.lnk"), "--play", "Orcs Must Die! Unchained (yerel sunucu / local server)");
        foreach (string lnk in new[] { DesktopModShortcut, Path.Combine(StartMenuDir, "OMDU Mod.lnk") })
        {
            // "Join a friend": the host's PC decides the mode, so no mod shortcut here (and none left from an earlier install).
            if (FriendLink.Load(InstallDir) == null) Make(lnk, "--play --mod", "Orcs Must Die! Unchained - mod modu, ayrı hesap / mod mode, separate account");
            else try { File.Delete(lnk); } catch (Exception ex) { log(ex.Message); }
        }
        Make(Path.Combine(StartMenuDir, "OMDU Kurulum - Kaldır (Setup - Uninstall).lnk"), "", "OMDU Kurulum / Setup", InstalledExe);
        Make(Path.Combine(StartMenuDir, "OMDU Sunucuyu durdur (Stop server).lnk"), "--stop", "OMDU sunucusunu durdur / Stop the OMDU server", InstalledExe);
    }

    public static void RemoveShortcuts(Action<string> log)
    {
        try { if (File.Exists(DesktopShortcut)) File.Delete(DesktopShortcut); } catch (Exception ex) { log(ex.Message); }
        try { if (File.Exists(DesktopModShortcut)) File.Delete(DesktopModShortcut); } catch (Exception ex) { log(ex.Message); }
        try { if (Directory.Exists(StartMenuDir)) Directory.Delete(StartMenuDir, true); } catch (Exception ex) { log(ex.Message); }
    }

    public static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (on) k.SetValue(RunValueName, $"\"{InstalledExe}\" --background");
        else if (k.GetValue(RunValueName) != null) k.DeleteValue(RunValueName);
    }

    public static void RegisterUninstall()
    {
        using var k = Registry.CurrentUser.CreateSubKey(UninstallKey);
        k.SetValue("DisplayName", "OMDU Sunucu / Server (Orcs Must Die! Unchained, yerel / local)");
        k.SetValue("DisplayVersion", "1.0.0");
        k.SetValue("Publisher", "OMDU preservation (unofficial)");
        k.SetValue("InstallLocation", InstallDir);
        k.SetValue("DisplayIcon", InstalledExe);
        k.SetValue("UninstallString", $"\"{InstalledExe}\" --uninstall");
        k.SetValue("NoModify", 1, RegistryValueKind.DWord);
        k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        try
        {
            long kb = Directory.EnumerateFiles(InstallDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024;
            k.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, kb), RegistryValueKind.DWord);
        }
        catch { }
    }

    public static void UnregisterUninstall()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
    }

    // Copies this exe to the install folder as OMDU.exe. Stream copy so the downloaded file's
    // "Mark of the Web" (Zone.Identifier stream) is not carried over: the shortcut then starts without warnings.
    public static void InstallSelf(Action<string> log)
    {
        if (RunningInstalledCopy) return;
        Directory.CreateDirectory(InstallDir);
        string tmp = InstalledExe + ".new";
        using (var src = new FileStream(SelfExe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            src.CopyTo(dst);
        File.Move(tmp, InstalledExe, overwrite: true);
        log("Başlatıcı kuruldu / Launcher installed: " + InstalledExe);
    }

    // The running exe cannot delete itself: a hidden cmd waits a moment, then removes it and the folder if empty.
    public static bool PendingSelfDelete;

    public static void ScheduleSelfDelete(bool removeDir)
    {
        string cmd = $"/c ping -n 4 127.0.0.1 >nul & del /f /q \"{SelfExe}\"" + (removeDir ? $" & rmdir \"{InstallDir}\"" : "");
        Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
    }

    // ---------------- message boxes ----------------

    public static void Info(string text) => MessageBox.Show(text, "OMDU", MessageBoxButtons.OK, MessageBoxIcon.Information);
    public static void Error(string text) => MessageBox.Show(text, "OMDU", MessageBoxButtons.OK, MessageBoxIcon.Error);
}

// IShellLink via COM (no WSH/PowerShell, which antivirus heuristics dislike).
internal static class ShellLink
{
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cch, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    public static void Create(string lnkPath, string target, string args, string workDir, string description, string iconPath)
    {
        var link = (IShellLinkW)new CShellLink();
        try
        {
            link.SetPath(target);
            link.SetArguments(args);
            link.SetWorkingDirectory(workDir);
            link.SetDescription(description);
            link.SetIconLocation(iconPath, 0);
            ((IPersistFile)link).Save(lnkPath, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
}
