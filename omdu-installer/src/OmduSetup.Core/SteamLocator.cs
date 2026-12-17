namespace OmduSetup.Core;

public sealed record GameCandidate(string Path, bool HasAppManifest, bool ListedInLibrary, string Source)
{
    public int Rank => (HasAppManifest ? 2 : 0) + (ListedInLibrary ? 1 : 0);
}

// Finds the active Steam install of app 427270. Registry reads are injected so this runs on Linux in tests.
public static class SteamLocator
{
    // Minimal Valve KeyValues (VDF) text parser: quoted keys/values and nested braces.
    public static Dictionary<string, object> ParseVdf(string text)
    {
        int i = 0;
        var root = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        ParseBlock(text, ref i, root, topLevel: true);
        return root;
    }

    private static void ParseBlock(string s, ref int i, Dictionary<string, object> into, bool topLevel)
    {
        while (true)
        {
            string? key = NextToken(s, ref i);
            if (key == null) return;
            if (key == "}") { if (topLevel) continue; return; }
            string? val = NextToken(s, ref i);
            if (val == null) return;
            if (val == "{")
            {
                var child = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                ParseBlock(s, ref i, child, topLevel: false);
                into[key] = child;
            }
            else into[key] = val;
        }
    }

    private static string? NextToken(string s, ref int i)
    {
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/' && i + 1 < s.Length && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (c == '{' || c == '}') { i++; return c.ToString(); }
            if (c == '"')
            {
                i++;
                var sb = new System.Text.StringBuilder();
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) { i++; sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', _ => s[i] }); }
                    else sb.Append(s[i]);
                    i++;
                }
                i++;
                return sb.ToString();
            }
            int st = i;
            while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != '{' && s[i] != '}' && s[i] != '"') i++;
            return s.Substring(st, i - st);
        }
        return null;
    }

    // Library folders from <steam>/steamapps/libraryfolders.vdf, with whether each lists app 427270.
    public static List<(string path, bool listsApp)> ReadLibraries(string steamRoot)
    {
        var libs = new List<(string, bool)> { (steamRoot, false) };
        foreach (var vdfPath in new[]
                 {
                     System.IO.Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf"),
                     System.IO.Path.Combine(steamRoot, "config", "libraryfolders.vdf"),
                 })
        {
            if (!File.Exists(vdfPath)) continue;
            Dictionary<string, object> kv;
            try { kv = ParseVdf(File.ReadAllText(vdfPath)); } catch { continue; }
            var top = kv.Values.OfType<Dictionary<string, object>>().FirstOrDefault();
            if (top == null) continue;
            foreach (var (k, v) in top)
            {
                string? path = null;
                bool lists = false;
                if (v is string sv && int.TryParse(k, out _)) path = sv;   // old format: "1" "D:\\SteamLibrary"
                else if (v is Dictionary<string, object> d)
                {
                    path = d.TryGetValue("path", out var p) ? p as string : null;
                    lists = d.TryGetValue("apps", out var apps) && apps is Dictionary<string, object> ad && ad.ContainsKey(GameLayout.SteamAppId.ToString());
                }
                if (string.IsNullOrWhiteSpace(path)) continue;
                int idx = libs.FindIndex(l => SamePath(l.Item1, path));
                if (idx >= 0) libs[idx] = (libs[idx].Item1, libs[idx].Item2 || lists);
                else libs.Add((path, lists));
            }
        }
        return libs;
    }

    public static List<GameCandidate> FindCandidates(IEnumerable<string> steamRoots, IEnumerable<string>? extraDirs = null)
    {
        var result = new List<GameCandidate>();
        void Add(GameCandidate c)
        {
            if (!GameLayout.LooksLikeGameRoot(c.Path)) return;
            int idx = result.FindIndex(r => SamePath(r.Path, c.Path));
            if (idx < 0) result.Add(c);
            else if (c.Rank > result[idx].Rank) result[idx] = c;
        }
        foreach (string steam in steamRoots.Where(Directory.Exists))
        {
            foreach (var (lib, lists) in ReadLibraries(steam))
            {
                string steamapps = System.IO.Path.Combine(lib, "steamapps");
                string acf = System.IO.Path.Combine(steamapps, $"appmanifest_{GameLayout.SteamAppId}.acf");
                string installdir = "OrcsMustDieUnchained";
                bool hasAcf = File.Exists(acf);
                if (hasAcf)
                {
                    try
                    {
                        var kv = ParseVdf(File.ReadAllText(acf));
                        if (kv.Values.OfType<Dictionary<string, object>>().FirstOrDefault() is { } st &&
                            st.TryGetValue("installdir", out var d) && d is string ds && ds.Length > 0) installdir = ds;
                    }
                    catch { }
                }
                Add(new GameCandidate(System.IO.Path.Combine(steamapps, "common", installdir), hasAcf, lists, "steam:" + lib));
            }
        }
        foreach (string d in extraDirs ?? Array.Empty<string>()) Add(new GameCandidate(d, false, false, "scan"));
        return result.OrderByDescending(c => c.Rank).ToList();
    }

    public static bool SamePath(string a, string b)
    {
        string n(string p) => p.Replace('\\', '/').TrimEnd('/');
        return string.Equals(n(a), n(b), StringComparison.OrdinalIgnoreCase);
    }
}
