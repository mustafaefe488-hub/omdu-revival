using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace OmduServer;

// Tiny HTTP server for everything the menu fetches over HTTP:
//   ServerConfigURL  -> /router/pc/{build}  : XML with the TCP server address
//   ServerStatusURL  -> /status             : the text ONLINE
//   /omdu/key                               : base64 RSA modulus of this server's key (public part only). The setup's
//                                             "join a friend" mode patches it into the friend's menu.
//   BaseCDNContentURL -> /cdn/...           : images, text blocks and videos (CdnContent.cs)
//   /forums /support /report /leaderboards /chests /refer /eula /tos : the dashboard's web links (LinkPages.cs)
//   /omdu/mode                              : "mod" or "original" (ProgressMod.cs; the launcher's two shortcuts)
//   /omdu/progress                          : JSON with the mod-mode progress of the players online here
//   /omdu/info                              : JSON {protocol, gamePort, hook, gameExe}: what the friend's setup compares
//                                             with its own install (same menu protocol, same game exe, same hook DLL).
// Plain TcpListener so it needs no admin rights or URL ACL on Windows.
public sealed class HttpFrontend
{
    private readonly int _port;
    private readonly int _gamePort;
    private readonly IPAddress _bind;
    private readonly string _publicAddress;
    private readonly string _modulus;

    // Host name/IP each client PC used to reach us (from the Host header of /router), by the client's address. A friend
    // behind port forwarding typed our public IP, which no local interface has; MatchHost hands that back to them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<IPAddress, string> HostSeenFrom = new();

    public static string HostUsedBy(IPAddress client)
    {
        if (client == null) return null;
        if (client.IsIPv4MappedToIPv6) client = client.MapToIPv4();
        return HostSeenFrom.TryGetValue(client, out string h) ? h : null;
    }

    // Port this process serves HTTP on (set by the constructor; 8080 unless --http-port / match-config.json say otherwise).
    public static int Port { get; private set; } = 8080;

    // Base URL ("http://host:port/") a given game client reaches this HTTP server at: the configured public address,
    // else the host it used for /router (a friend's typed IP / VPN address), else 127.0.0.1. ResponseDashboardConfigs
    // carries URLs built from it (BaseCDNContentURL and the web links), so they work on a friend's PC too.
    public static string BaseUrlFor(IPAddress client)
    {
        string host = Program.PublicAddress ?? HostUsedBy(client);
        if (string.IsNullOrEmpty(host))
        {
            var b = Program.BindAddress;
            host = b == null || b.Equals(IPAddress.Any) || b.Equals(IPAddress.IPv6Any) ? "127.0.0.1" : b.ToString();
        }
        if (host.Contains(':') && !host.StartsWith("[")) host = "[" + host + "]";
        return $"http://{host}:{Port}/";
    }

    public HttpFrontend(int port, int gamePort, IPAddress bind = null, string publicAddress = null, string clientModulus = null)
    {
        Port = port;
        _modulus = clientModulus;
        _port = port;
        _gamePort = gamePort;
        _bind = bind ?? IPAddress.Loopback;
        _publicAddress = string.IsNullOrWhiteSpace(publicAddress) ? null : publicAddress.Trim();
    }

    // Address the client is told to connect to: configured public address, else the host the client used to reach
    // this HTTP server, else the bind address (loopback when bound to all interfaces).
    private static string HostOnly(string hostHeader)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return null;
        string h = hostHeader.Trim();
        if (h.StartsWith("[")) h = h[1..Math.Max(1, h.IndexOf(']'))];   // [ipv6]:port
        else if (h.Count(c => c == ':') == 1) h = h[..h.IndexOf(':')];
        return h.Length > 0 && h != "localhost" ? h : null;
    }

    private string Advertised(string hostHeader, bool loopbackClient = false)
    {
        // The menu on this PC asked for 127.0.0.1: keep it on loopback even with a public address set (the server must
        // see the host's own menu as local; MatchHost makes that player's game the listen server).
        if (loopbackClient && HostOnly(hostHeader) is null or "127.0.0.1") return "127.0.0.1";
        if (_publicAddress != null) return _publicAddress;
        if (HostOnly(hostHeader) is { } h) return h;
        return _bind.Equals(IPAddress.Any) || _bind.Equals(IPAddress.IPv6Any) ? "127.0.0.1" : _bind.ToString();
    }

    private TcpListener _listener;

    // Separate from Run so Program can report a taken port before anything else starts.
    public void Bind()
    {
        _listener = new TcpListener(_bind, _port);
        _listener.Start();
    }

    public async Task Run()
    {
        if (_listener == null) Bind();
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                Log.Warn("HTTP accept failed: " + ex.Message);
                await Task.Delay(200);
                continue;
            }
            _ = Task.Run(() => Handle(client));
        }
    }

    private void Handle(TcpClient client)
    {
        try
        {
            using (client)
            using (var stream = client.GetStream())
            {
                // A client that connects and never finishes its request must not hold a thread forever.
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 30000;
                var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                string requestLine = reader.ReadLine() ?? string.Empty;
                string line, host = null, range = null;
                bool stopHeader = false;
                int headerLines = 0;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()) && ++headerLines < 200)
                {
                    if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim();
                    else if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) range = line[6..].Trim();
                    else if (line.StartsWith("X-OMDU-Shutdown:", StringComparison.OrdinalIgnoreCase)) stopHeader = true;
                }
                bool loopbackClient = client.Client.RemoteEndPoint is IPEndPoint lep && IPAddress.IsLoopback(lep.Address.IsIPv4MappedToIPv6 ? lep.Address.MapToIPv4() : lep.Address);
                string addr = Advertised(host, loopbackClient);
                string typed = HostOnly(host);
                if (typed != null && client.Client.RemoteEndPoint is IPEndPoint rep)
                    HostSeenFrom[rep.Address.IsIPv4MappedToIPv6 ? rep.Address.MapToIPv4() : rep.Address] = typed;

                string[] parts = requestLine.Split(' ');
                string method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "GET";
                string path = parts.Length > 1 ? parts[1] : "/";
                bool headOnly = method == "HEAD";
                bool cdn = path.StartsWith("/cdn/", StringComparison.OrdinalIgnoreCase) || path.Equals("/cdn", StringComparison.OrdinalIgnoreCase);
                Log.Info("HTTP " + requestLine);

                if (cdn)
                {
                    string rel = path.Length > 5 ? path[5..] : string.Empty;
                    var entry = CdnContent.Find(rel);
                    if (entry == null)
                    {
                        CdnContent.NoteMiss(rel);
                        WriteText(stream, 404, "text/plain", "not found", headOnly);
                    }
                    else WriteFile(stream, entry, range, headOnly);
                    return;
                }

                string body;
                string contentType = "text/plain";
                int status = 200;
                if (path.StartsWith("/router/", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = "text/xml";
                    body = "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
                           $"<root><ServerIPAddr>{addr}</ServerIPAddr>" +
                           $"<ServerPort>{_gamePort}</ServerPort>" +
                           $"<ServerStatusURL>http://{addr}:{_port}/status</ServerStatusURL></root>";
                }
                else if (path.Equals("/omdu/shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    // The launcher's clean stop (saves everything first). This PC only, POST with a custom header, so a
                    // web page cannot trigger it.
                    if (loopbackClient && method == "POST" && stopHeader)
                    {
                        body = "STOPPING";
                        Shutdown.StopSoon();
                    }
                    else { status = 403; body = "forbidden"; }
                }
                else if (path.StartsWith("/status", StringComparison.OrdinalIgnoreCase))
                {
                    body = "ONLINE";
                }
                else if (path.StartsWith("/omdu/key", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(_modulus))
                {
                    body = _modulus;
                }
                else if (LinkPages.TryGet(path, out string page))
                {
                    contentType = "text/html; charset=utf-8";
                    body = page;
                }
                else if (path == "/favicon.ico")
                {
                    status = 404;   // browsers ask for it when a link page opens
                    body = "not found";
                }
                else if (path.Equals("/omdu/mode", StringComparison.OrdinalIgnoreCase))
                {
                    body = ProgressMod.Enabled ? "mod" : "original";
                }
                else if (path.Equals("/omdu/progress", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = "application/json; charset=utf-8";
                    body = ProgressMod.Json();
                }
                else if (path.StartsWith("/omdu/info", StringComparison.OrdinalIgnoreCase))
                {
                    contentType = "application/json";
                    body = InstallInfo.Json();
                }
                else
                {
                    status = 404;
                    body = "not found";
                    Log.Warn("HTTP unhandled path " + path);
                }
                WriteText(stream, status, contentType, body, headOnly);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("HTTP error: " + ex.Message);
        }
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK", 206 => "Partial Content", 403 => "Forbidden", 404 => "Not Found", 416 => "Range Not Satisfiable", _ => "Error",
    };

    private static void WriteHead(Stream stream, int status, string contentType, long length, string extra = "")
    {
        string header = $"HTTP/1.1 {status} {Reason(status)}\r\n" +
                        $"Content-Type: {contentType}\r\nContent-Length: {length}\r\n{extra}Connection: close\r\n\r\n";
        byte[] head = Encoding.ASCII.GetBytes(header);
        stream.Write(head, 0, head.Length);
    }

    private static void WriteText(Stream stream, int status, string contentType, string body, bool headOnly)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        WriteHead(stream, status, contentType, payload.Length);
        if (!headOnly) stream.Write(payload, 0, payload.Length);
    }

    // Whole file, or one "bytes=a-b" range (GStreamer's HTTP source seeks with Range requests).
    private static void WriteFile(Stream stream, CdnContent.Entry e, string range, bool headOnly)
    {
        long start = 0, end = e.Length - 1;
        int status = 200;
        string extra = "Accept-Ranges: bytes\r\nCache-Control: max-age=3600\r\n";
        if (range != null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && !range.Contains(','))
        {
            string[] r = range[6..].Split('-');
            bool ok = r.Length == 2;
            if (ok && r[0].Length == 0 && long.TryParse(r[1], out long suffix)) { start = Math.Max(0, e.Length - suffix); }
            else if (ok && long.TryParse(r[0], out long a)) { start = a; if (r[1].Length > 0 && long.TryParse(r[1], out long b)) end = Math.Min(b, e.Length - 1); }
            else ok = false;
            if (ok && start <= end && start < e.Length)
            {
                status = 206;
                extra += $"Content-Range: bytes {start}-{end}/{e.Length}\r\n";
            }
            else if (ok)
            {
                WriteHead(stream, 416, "text/plain", 0, $"Content-Range: bytes */{e.Length}\r\n");
                return;
            }
            else { start = 0; end = e.Length - 1; }
        }
        long count = Math.Max(0, end - start + 1);
        WriteHead(stream, status, e.ContentType, count, extra);
        if (headOnly || count == 0) return;
        using var src = e.Open();
        if (start > 0)
        {
            if (src.CanSeek) src.Seek(start, SeekOrigin.Begin);
            else { byte[] skip = new byte[81920]; long left = start; int n; while (left > 0 && (n = src.Read(skip, 0, (int)Math.Min(skip.Length, left))) > 0) left -= n; }
        }
        byte[] buf = new byte[81920];
        while (count > 0)
        {
            int n = src.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n <= 0) break;
            stream.Write(buf, 0, n);
            count -= n;
        }
    }
}

// What the host's install looks like, for the friend's setup to compare against its own ("join a friend"): a guest whose
// game exe differs cannot join the host's listen server (UE3 refuses mismatched packages), and the hook must match so
// both sides agree on the URL/ini conventions. Hashes are of the files on this PC (GameRoot), "" when unknown.
public static class InstallInfo
{
    private static string _cached;
    private static DateTime _cachedAt;

    public static string Json()
    {
        if (_cached != null && DateTime.UtcNow - _cachedAt < TimeSpan.FromMinutes(1)) return _cached;
        var cfg = MatchConfig.Current;
        string hook = string.Empty, exe = string.Empty;
        if (cfg.HasGameRoot)
        {
            string bin = Path.Combine(cfg.GameRoot, "Binaries", "Win64");
            hook = Sha256(Path.Combine(bin, "X3DAudio1_7.dll"));
            exe = Sha256(Path.Combine(bin, "SpitfireGame.exe"));
        }
        _cached = System.Text.Json.JsonSerializer.Serialize(new
        {
            protocol = NetworkProtocols.ProtocolVersion.cProtocolVersion,
            gamePort = cfg.GamePort,
            hook,
            gameExe = exe,
        });
        _cachedAt = DateTime.UtcNow;
        return _cached;
    }

    private static string Sha256(string path)
    {
        try
        {
            if (!File.Exists(path)) return string.Empty;
            using var f = File.OpenRead(path);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(f)).ToLowerInvariant();
        }
        catch { return string.Empty; }
    }
}
