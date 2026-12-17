using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace OmduSetup.Core;

// Rewrites only the inner text of the URL elements of DashboardConfig.xml. Everything else (BOM, CRLF, comments,
// indentation) stays byte-identical so the file diff is minimal and the result is easy to inspect.
public static class ConfigPatcher
{
    public static readonly IReadOnlyDictionary<string, string> Targets = TargetsFor(GameLayout.LocalServerHost);

    // hostPort: "127.0.0.1:8080" (this PC) or a friend's "<ip>:8080".
    public static IReadOnlyDictionary<string, string> TargetsFor(string? hostPort)
    {
        string h = string.IsNullOrWhiteSpace(hostPort) ? GameLayout.LocalServerHost : hostPort;
        return new Dictionary<string, string>
        {
            ["ServerConfigURL"] = GameLayout.ServerConfigUrlFor(h),
            ["ServerConfigURLSteamEU"] = GameLayout.ServerConfigUrlFor(h),
            ["ServerStatusURL"] = GameLayout.ServerStatusUrlFor(h),
            ["ServerStatusURLSteamEU"] = GameLayout.ServerStatusUrlFor(h),
        };
    }

    private static readonly Regex Comment = new("<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);

    public static byte[] Patch(byte[] original, string? hostPort = null)
    {
        var targets = TargetsFor(hostPort);
        var (text, bom) = Decode(original);
        // Ranges covered by comments are left alone (the file has commented-out ServerIPAddr entries).
        var comments = Comment.Matches(text).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        bool InComment(int i) => comments.Any(c => i >= c.Index && i < c.End);

        var sb = new StringBuilder(text);
        var found = new Dictionary<string, int>();
        // Replace from the end so earlier indices stay valid.
        var edits = new List<(int start, int len, string value, string name)>();
        foreach (var (name, value) in targets)
        {
            var rx = new Regex($"<{name}>([^<]*)</{name}>");
            foreach (Match m in rx.Matches(text))
            {
                if (InComment(m.Index)) continue;
                found[name] = found.GetValueOrDefault(name) + 1;
                edits.Add((m.Groups[1].Index, m.Groups[1].Length, value, name));
            }
        }
        if (found.GetValueOrDefault("ServerConfigURL") != 1)
            throw new PatchException("DashboardConfig.xml: expected exactly one <ServerConfigURL> element.");
        if (found.Values.Any(v => v != 1))
            throw new PatchException("DashboardConfig.xml: a URL element appears more than once.");
        foreach (var e in edits.OrderByDescending(e => e.start))
        {
            sb.Remove(e.start, e.len);
            sb.Insert(e.start, SecurityElementEscape(e.value));
        }
        string patchedText = sb.ToString();
        Verify(patchedText, hostPort);
        return Encode(patchedText, bom);
    }

    // Parses the XML and checks that the menu will read our URLs.
    public static void Verify(string text, string? hostPort = null)
    {
        var doc = new XmlDocument();
        doc.LoadXml(text);
        foreach (var (name, value) in TargetsFor(hostPort))
        {
            var node = doc.DocumentElement?.SelectSingleNode(name);
            if (node == null) continue;
            if (node.InnerText != value) throw new PatchException($"DashboardConfig.xml verification failed for {name}.");
        }
        if (doc.DocumentElement?.SelectSingleNode("ServerConfigURL") == null)
            throw new PatchException("DashboardConfig.xml has no ServerConfigURL after patching.");
    }

    public static bool IsPatched(byte[] data, string? hostPort = null)
    {
        try { Verify(Decode(data).text, hostPort); return true; } catch { return false; }
    }

    private static string SecurityElementEscape(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static (string text, bool bom) Decode(byte[] data)
    {
        bool bom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
        var enc = new UTF8Encoding(false, throwOnInvalidBytes: true);
        return (enc.GetString(data, bom ? 3 : 0, data.Length - (bom ? 3 : 0)), bom);
    }

    private static byte[] Encode(string text, bool bom)
    {
        byte[] body = new UTF8Encoding(false).GetBytes(text);
        if (!bom) return body;
        byte[] r = new byte[body.Length + 3];
        r[0] = 0xEF; r[1] = 0xBB; r[2] = 0xBF;
        Buffer.BlockCopy(body, 0, r, 3, body.Length);
        return r;
    }
}
