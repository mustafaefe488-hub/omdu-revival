using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace OmduSetup.Core;

// "Join a friend" (client-only) install: the menu talks to a friend's OMDU server instead of one on this PC.
// The friend's server hands out its key's public modulus at http://<host>:8080/omdu/key; it is patched into
// Assembly-CSharp.dll exactly like our own key. Stored as friend.json in the install folder.
public sealed class FriendLink
{
    public const string FileName = "friend.json";

    public string Host { get; set; } = "";      // "host:port" as written into DashboardConfig.xml
    public string Modulus { get; set; } = "";   // base64 RSA modulus of the friend's server key

    public static string PathIn(string installDir) => Path.Combine(installDir, FileName);

    public static FriendLink? Load(string installDir)
    {
        try
        {
            string p = PathIn(installDir);
            if (!File.Exists(p)) return null;
            var f = JsonSerializer.Deserialize<FriendLink>(File.ReadAllText(p));
            return f == null || string.IsNullOrWhiteSpace(f.Host) || string.IsNullOrWhiteSpace(f.Modulus) ? null : f;
        }
        catch { return null; }
    }

    public void Save(string installDir) =>
        AtomicFile.WriteAllBytes(PathIn(installDir), JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true }));

    public static void Delete(string installDir)
    {
        try { File.Delete(PathIn(installDir)); } catch { }
    }

    // "26.10.20.30", "26.10.20.30:8080", "http://myhost:8080/" -> "26.10.20.30:8080". Throws SetupException.
    public static string NormalizeHost(string? input)
    {
        string s = (input ?? "").Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        int slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        if (s.Length == 0) throw new SetupException("IP adresi boş / The IP address is empty.");
        string host = s;
        int port = GameLayout.MenuHttpPort;
        int colon = s.LastIndexOf(':');
        if (colon > 0 && s.IndexOf(':') == colon)
        {
            host = s[..colon];
            if (!int.TryParse(s[(colon + 1)..], out port) || port <= 0 || port > 65535)
                throw new SetupException("Geçersiz port / Invalid port: " + s);
        }
        if (host.Length == 0 || host.Any(c => !(char.IsLetterOrDigit(c) || c == '.' || c == '-')) || Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new SetupException("Geçersiz IP adresi / Invalid IP address: " + s);
        if (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip))
            throw new SetupException("127.0.0.1 bu bilgisayardır; arkadaşınızın IP adresini girin / 127.0.0.1 is this PC; enter your friend's IP address.");
        return $"{host}:{port}";
    }

    // Asks the friend's server for its key. Throws SetupException with a readable message.
    public static string FetchModulus(string hostPort, TimeSpan? timeout = null)
    {
        string url = $"http://{hostPort}/omdu/key";
        string body;
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = timeout ?? TimeSpan.FromSeconds(6) };
            var resp = http.GetAsync(url).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                throw new SetupException($"Arkadaşınızın sunucusu anahtar vermedi ({(int)resp.StatusCode}); onun OMDU kurulumu güncel mi? / " +
                                         $"Your friend's server did not hand out its key ({(int)resp.StatusCode}); is their OMDU setup up to date?");
            body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult().Trim();
        }
        catch (SetupException) { throw; }
        catch (Exception ex)
        {
            throw new SetupException(
                $"Arkadaşınızın sunucusuna ulaşılamadı ({url}). Arkadaşınızın oyunu/OMDU'su açık mı, kurulumda 'Arkadaşlarım bağlanabilsin' işaretli mi, " +
                $"aynı VPN ağında mısınız? / Could not reach your friend's server ({url}). Is their OMDU running with 'friends may connect' on, " +
                $"and are you on the same VPN? ({ex.GetBaseException().Message})");
        }
        try { AssemblyPatcher.ValidateModulus(body); }
        catch (Exception ex) { throw new SetupException("Arkadaşınızın sunucusundan gelen anahtar geçersiz / The key from your friend's server is invalid: " + ex.Message); }
        return body;
    }
}

// What the host's server reports at /omdu/info (OmduServer InstallInfo): menu protocol and the SHA-256 of the host's
// hook DLL and SpitfireGame.exe ("" = unknown). Compared with this PC's install before "join a friend" is set up.
public sealed class HostInfo
{
    public string Protocol { get; set; } = "";
    public int GamePort { get; set; }
    public string Hook { get; set; } = "";
    public string GameExe { get; set; } = "";

    public const string HookFileName = "X3DAudio1_7.dll";

    // null when the host's server is too old to answer (not an error: the join still works).
    public static HostInfo? Fetch(string hostPort, TimeSpan? timeout = null)
    {
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = timeout ?? TimeSpan.FromSeconds(6) };
            var resp = http.GetAsync($"http://{hostPort}/omdu/info").GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode) return null;
            return Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }
        catch { return null; }
    }

    // Can this PC open a TCP connection to the host's port? (The menu's game server is TCP; a firewall on the host or a
    // VPN that is not connected shows up here before the friend ever starts the game.)
    public static bool TcpReachable(string host, int port, TimeSpan? timeout = null)
    {
        try
        {
            using var c = new System.Net.Sockets.TcpClient();
            return c.ConnectAsync(host, port).Wait(timeout ?? TimeSpan.FromSeconds(5)) && c.Connected;
        }
        catch { return false; }
    }

    // Host part of "host" or "host:port".
    public static string HostOnly(string hostPort)
    {
        int i = hostPort.LastIndexOf(':');
        return i > 0 && !hostPort.Contains(']') && hostPort.IndexOf(':') == i ? hostPort[..i] : hostPort;
    }

    public static HostInfo? Parse(string json)
    {
        try { return JsonSerializer.Deserialize<HostInfo>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch { return null; }
    }

    // Turkish/English warnings for every difference that would stop the two games from playing together.
    // myHook: SHA-256 of the hook DLL this setup installs (null = none); myGameExe: SHA-256 of this PC's SpitfireGame.exe.
    public List<string> Differences(string? myHook, string? myGameExe)
    {
        var w = new List<string>();
        if (!string.IsNullOrEmpty(Protocol) && Protocol != KnownBuild.ProtocolVersion)
            w.Add($"Arkadaşınızın menü sürümü farklı ({Protocol}, sizinki {KnownBuild.ProtocolVersion}). / Your friend's menu version differs.");
        if (!string.IsNullOrEmpty(GameExe) && !string.IsNullOrEmpty(myGameExe) && !GameExe.Equals(myGameExe, StringComparison.OrdinalIgnoreCase))
            w.Add("SpitfireGame.exe iki bilgisayarda farklı: oyun bağlanamaz. İkiniz de Steam'de 'Oyun dosyalarının bütünlüğünü doğrula' yapın. / " +
                  "SpitfireGame.exe differs between the two PCs, the games cannot connect. Both verify the game files in Steam.");
        if (!string.IsNullOrEmpty(Hook) && !string.IsNullOrEmpty(myHook) && !Hook.Equals(myHook, StringComparison.OrdinalIgnoreCase))
            w.Add("Oyun eklentisi (hook) sürümleri farklı. İkiniz de AYNI OMDU-Kurulum.zip dosyasını kullanın. / " +
                  "The hook DLL versions differ. Both of you should use the SAME OMDU-Kurulum.zip.");
        if (string.IsNullOrEmpty(Hook) && !string.IsNullOrEmpty(myHook))
            w.Add("Arkadaşınızın oyununda eklenti (hook) yok; maçı o barındıramaz. Arkadaşınız OMDU-Kurulum'u bu sürümle tekrar kursun. / " +
                  "Your friend's game has no hook DLL, so it cannot host. They should re-run this OMDU setup.");
        return w;
    }
}

public static class NetInfo
{
    // IPv4 addresses of this PC's active network adapters, for telling a friend where to connect. VPN adapters
    // (Radmin VPN uses 26.x.x.x, ZeroTier names its adapters "ZeroTier ...") are listed first.
    public static List<(string adapter, string ip, bool vpn)> LocalIPv4()
    {
        var list = new List<(string, string, bool)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;
                    string name = ni.Name + (string.IsNullOrEmpty(ni.Description) || ni.Description == ni.Name ? "" : " (" + ni.Description + ")");
                    bool vpn = ip.StartsWith("26.") || name.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                               name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) || name.Contains("Hamachi", StringComparison.OrdinalIgnoreCase);
                    list.Add((name, ip, vpn));
                }
            }
        }
        catch { }
        return list.OrderByDescending(x => x.Item3).ToList();
    }
}
