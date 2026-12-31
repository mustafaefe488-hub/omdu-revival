using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OmduServer;

public static class Program
{
    public const int HttpPort = 8080;
    public const int GamePort = 2302;

    // Effective network settings (set once in Main): other areas use them to build addresses for game-side tools.
    public static IPAddress BindAddress { get; private set; } = IPAddress.Loopback;
    public static string PublicAddress { get; private set; }
    // Base64 RSA modulus the menu must carry (public part of server_key.xml); served at /omdu/key for "join a friend".
    public static string ClientModulus { get; private set; }

    public static async Task Main(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        Log.Init(Path.Combine(baseDir, "server.log"));
        Log.Info("OMDU emulator starting");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Warn("FATAL unhandled exception: " + e.ExceptionObject);
            Shutdown.SaveEverything("crash");
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Warn("background task failed: " + e.Exception?.GetBaseException()); e.SetObserved(); };

        // One server per folder: a second copy would write the same account files.
        if (!Shutdown.TakeInstanceLock(baseDir))
        {
            Log.Warn("Sunucu bu klasörde zaten çalışıyor, ikinci kopya kapanıyor. / The server is already running from this folder; this copy exits.");
            Environment.Exit(3);
        }

        var keys = KeyStore.LoadOrCreate(Path.Combine(baseDir, "server_key.xml"));
        Log.Info("Client public modulus (patch this into Assembly-CSharp.dll): " + keys.ModulusBase64);

        string accountsDir = Path.Combine(baseDir, "accounts");
        DailyBackup.Init(baseDir, accountsDir);
        DailyBackup.RunIfDue(atStartup: true);   // before anyone logs in: the state the last session left
        // Mod mode keeps its own accounts, copied from the original ones when a player first logs in (ProgressMod.cs).
        ProgressMod.Init(baseDir);
        string originalAccounts = accountsDir;
        if (ProgressMod.Enabled) accountsDir = Path.Combine(baseDir, ProgressMod.AccountsFolder);
        var db = new AccountStore(accountsDir, ProgressMod.Enabled ? originalAccounts : null);
        SocialStore.Init(baseDir, db, accountsDir);
        CommunityEvents.Init(baseDir);
        CdnContent.Init(baseDir);      // optional "cdn" folder next to the server, over the files compiled in
        SceneContent.Init(baseDir);    // optional scene_content.json (home/store page tiles)

        // Settings: command line > environment > match-config.json (written by the installer) > defaults.
        // Bind address: loopback by default. For friends on a LAN/VPN use --bind 0.0.0.0 (or OMDU_BIND_ADDRESS, or
        // "Bind" in match-config.json); --public-address (OMDU_PUBLIC_ADDRESS / "PublicAddress") is what /router tells
        // clients to connect to (default: the host name the client used for the HTTP request).
        var cfg = MatchConfig.Current;
        IPAddress bind = IPAddress.Loopback;
        string bindText = Arg(args, "--bind") ?? Environment.GetEnvironmentVariable("OMDU_BIND_ADDRESS") ?? cfg.Bind;
        if (!string.IsNullOrWhiteSpace(bindText) && !IPAddress.TryParse(bindText.Trim(), out bind))
        {
            Log.Warn($"bad bind address '{bindText}', using 127.0.0.1");
            bind = IPAddress.Loopback;
        }
        string publicAddress = Arg(args, "--public-address") ?? Environment.GetEnvironmentVariable("OMDU_PUBLIC_ADDRESS") ?? cfg.PublicAddress;
        if (string.IsNullOrWhiteSpace(publicAddress)) publicAddress = null;

        int gamePort = int.TryParse(Arg(args, "--game-port") ?? Environment.GetEnvironmentVariable("OMDU_GAME_PORT"), out int gp) ? gp : cfg.TcpPort > 0 ? cfg.TcpPort : GamePort;
        int httpPort = int.TryParse(Arg(args, "--http-port") ?? Environment.GetEnvironmentVariable("OMDU_HTTP_PORT"), out int hp) ? hp : cfg.HttpPort > 0 ? cfg.HttpPort : HttpPort;
        string gameRoot = Arg(args, "--game-root") ?? Environment.GetEnvironmentVariable("OMDU_GAME_ROOT");
        if (!string.IsNullOrWhiteSpace(gameRoot)) cfg.GameRoot = gameRoot.Trim();
        BindAddress = bind;
        PublicAddress = publicAddress?.Trim();
        ClientModulus = keys.ModulusBase64;
        if (!cfg.HasGameRoot) Log.Warn($"[match] GameRoot not set or missing ('{cfg.GameRoot}'): loadout ini files will not be written by the server");
        // Both ports first: when one is taken (usually another copy of the server) stop with a clear message.
        var http = new HttpFrontend(httpPort, gamePort, bind, publicAddress, keys.ModulusBase64);
        LocTable.ReportMissing();
        var listener = new TcpListener(bind, gamePort);
        try
        {
            http.Bind();
            listener.Start();
        }
        catch (SocketException ex)
        {
            Log.Warn($"PORT KULLANIMDA: {httpPort} (HTTP) veya {gamePort} (oyun) portu başka bir program tarafından kullanılıyor. " +
                     $"OMDU sunucusu zaten açık olabilir; görev yöneticisinden OmduServer.exe'yi kapatıp tekrar deneyin. / " +
                     $"PORT IN USE: port {httpPort} or {gamePort} is used by another program (is the server already running?): {ex.Message}");
            Environment.Exit(2);
        }
        Shutdown.Start(db);
        MatchResults.StartServices();
        _ = Task.Run(http.Run);
        Log.Info($"Listening on {bind}:{gamePort}, HTTP on {bind}:{httpPort}" + (string.IsNullOrWhiteSpace(publicAddress) ? string.Empty : $", advertising {publicAddress}"));
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                Log.Warn("accept failed: " + ex.Message);
                await Task.Delay(200);
                continue;
            }
            try
            {
                var session = new ClientSession(client, keys.Rsa, db);
                _ = Task.Run(session.Run);
            }
            catch (Exception ex)
            {
                Log.Warn("could not start a session: " + ex.Message);
                try { client.Close(); } catch { }
            }
        }
    }

    // "--name value" or "--name=value".
    private static string Arg(string[] args, string name)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == name && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal)) return args[i][(name.Length + 1)..];
        }
        return null;
    }
}

public sealed class KeyStore
{
    public RSA Rsa { get; private set; }
    public string ModulusBase64 { get; private set; }

    public static KeyStore LoadOrCreate(string path)
    {
        var rsa = RSA.Create();
        bool loaded = false;
        if (File.Exists(path))
        {
            // A file that exists but cannot be read right now (antivirus, another program, access denied) is not a bad
            // key: replacing it would lock out every menu patched with it (friends' too). Retry, then stop.
            string xml = null;
            for (int attempt = 0; xml == null; attempt++)
            {
                try { xml = File.ReadAllText(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= 9)
                    {
                        Log.Warn($"server_key.xml cannot be read ({ex.Message}); not replacing it, the server stops. / SUNUCU ANAHTARI OKUNAMADI");
                        throw;
                    }
                    Thread.Sleep(300);
                }
            }
            try { rsa.FromXmlString(xml); loaded = true; }
            catch (Exception ex)
            {
                // Same as the installer's ServerKey: keep the bad file, make a new key (the launcher re-patches the menu).
                Log.Warn($"server_key.xml unreadable ({ex.Message}); creating a new key");
                try { File.Move(path, path + ".invalid-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true); } catch { }
                rsa.Dispose();
                rsa = RSA.Create();
            }
        }
        if (!loaded)
        {
            // Must be 3072-bit so the base64 modulus is the same length as the original one in the client.
            rsa.KeySize = 3072;
            SafeFile.WriteAllTextAtomic(path, rsa.ToXmlString(true));
        }
        var p = rsa.ExportParameters(false);
        return new KeyStore { Rsa = rsa, ModulusBase64 = Convert.ToBase64String(p.Modulus) };
    }
}

public static class Log
{
    private static readonly object Lock = new();
    private static StreamWriter _w;
    private static string _path;
    private static long _written;
    public const long MaxBytes = 8 * 1024 * 1024;   // server.log -> server.log.1 .. .3 beyond this
    private const int KeepOld = 3;

    public static void Init(string path)
    {
        lock (Lock)
        {
            _path = path;
            try { if (File.Exists(path) && new FileInfo(path).Length > MaxBytes / 2) Rotate(); } catch { }
            Open();
        }
    }

    private static void Open()
    {
        try
        {
            var fs = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            _w = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
            _written = fs.Length;
        }
        catch { _w = null; }   // no log file is no reason to stop the server
    }

    private static void Rotate()
    {
        for (int i = KeepOld; i >= 1; i--)
        {
            string from = i == 1 ? _path : _path + "." + (i - 1);
            string to = _path + "." + i;
            try { if (File.Exists(from)) File.Move(from, to, true); } catch { }
        }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);

    private static void Write(string level, string msg)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {msg}";
        lock (Lock)
        {
            try { Console.WriteLine(line); } catch { }
            if (_w == null) return;
            try
            {
                _w.WriteLine(line);
                _written += line.Length + 2;
                if (_written > MaxBytes)
                {
                    _w.Dispose();
                    _w = null;
                    Rotate();
                    Open();
                }
            }
            catch { }
        }
    }

    public static void Flush()
    {
        lock (Lock) { try { _w?.Flush(); } catch { } }
    }
}

// Clean stop and crash insurance: autosave every minute, save everything on exit (Ctrl+C, SIGTERM, Windows shutdown,
// POST /omdu/shutdown from the launcher) and on a crash.
public static class Shutdown
{
    private static AccountStore _db;
    private static Timer _timer;
    private static Mutex _instance;
    private static int _saving;

    public static bool TakeInstanceLock(string baseDir)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(baseDir).TrimEnd('/', '\\').ToLowerInvariant())))[..16];
        try
        {
            _instance = new Mutex(false, "OMDU-Server-" + key);
            try { return _instance.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }   // the previous server was killed: fine
        }
        catch (Exception ex)
        {
            Log.Warn("instance check unavailable: " + ex.Message);
            return true;
        }
    }

    public static void Start(AccountStore db)
    {
        _db = db;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveEverything("exit");
        Console.CancelKeyPress += (_, e) => { SaveEverything("Ctrl+C"); };
        _timer = new Timer(_ => Tick(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private static void Tick()
    {
        try
        {
            _db?.SaveAll(onlyChanged: true);
            DailyBackup.RunIfDue(atStartup: false);
        }
        catch (Exception ex) { Log.Warn("[save] maintenance failed: " + ex.Message); }
    }

    public static void SaveEverything(string why)
    {
        if (Interlocked.Exchange(ref _saving, 1) == 1) return;
        try
        {
            Log.Info($"saving everything ({why})");
            _db?.SaveAll(onlyChanged: true);
            if (Monitor.TryEnter(MatchState.Sync, TimeSpan.FromSeconds(3)))
            {
                try { SocialStore.Save(); }
                finally { Monitor.Exit(MatchState.Sync); }
            }
        }
        catch (Exception ex) { Log.Warn("saving on " + why + " failed: " + ex.Message); }
        finally
        {
            Log.Flush();
            Interlocked.Exchange(ref _saving, 0);
        }
    }

    // Launcher / installer ask the server to stop (instead of killing it mid-save).
    public static void StopSoon()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(200);   // let the HTTP answer go out
            SaveEverything("stop request");
            Log.Info("server stopped by request");
            Environment.Exit(0);
        });
    }
}
