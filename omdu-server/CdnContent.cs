using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace OmduServer;

// Files behind DashboardConfigs.BaseCDNContentURL (http://<host>:<http port>/cdn/). The menu builds these URLs:
//   UIWebTexture.Init(rel)                  -> {cdn}{rel}            content box PrimaryAsset / URLImages, store offer
//                                                                    ImageName (featured carousel, offer panels)
//   UICommunityEvent{Display,Summary}       -> {cdn}{SplashImageCDNPath}
//   UIContentBox.ExecuteTextBlock           -> {cdn}{TargetAsset}    text shown in the template's text popup
//   UIContentBox / UIVideoPlayer            -> {cdn}{PrimaryAsset}, {cdn}Videos/{name}.ogv
//   UIVideoPlayerCardDetails (GStreamer)    -> {cdn}Videos/{lang}/{name}.mp4 and .srt (hero power / skin previews,
//                                                                    "sabotage" how-to video)
// The client joins with Path.Combine, so an empty asset name requests the folder itself ({cdn}) and a relative name
// with backslashes can occur; both are normalised here.
//
// Lookup order: a "cdn" folder next to the server (operators can drop recovered art/videos there, same relative
// paths), then files compiled into the server (repo folder cdn/, embedded as "cdn/<path>"). Nothing is shipped for
// images or videos: the live CDN content was never archived anywhere we can reach, see cdn/SOURCES.md.
public static class CdnContent
{
    private static string _diskRoot;
    private static readonly Dictionary<string, string> Embedded = LoadEmbeddedIndex();
    private static readonly ConcurrentDictionary<string, bool> MissLogged = new();

    public static void Init(string baseDir) => _diskRoot = Path.Combine(baseDir, "cdn");

    private static Dictionary<string, string> LoadEmbeddedIndex()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in typeof(CdnContent).Assembly.GetManifestResourceNames())
        {
            string n = name.Replace('\\', '/');
            if (n.StartsWith("cdn/", StringComparison.OrdinalIgnoreCase)) d[n[4..]] = name;
        }
        return d;
    }

    public static IEnumerable<string> EmbeddedPaths => Embedded.Keys;

    // Relative path inside the CDN root, or null if the request tries to leave it.
    public static string Normalize(string rel)
    {
        rel = Uri.UnescapeDataString(rel ?? string.Empty).Replace('\\', '/');
        int q = rel.IndexOfAny(new[] { '?', '#' });
        if (q >= 0) rel = rel[..q];
        var parts = new List<string>();
        foreach (string p in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".") continue;
            if (p == ".." || p.Contains(':')) return null;
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    public sealed class Entry
    {
        public string Path;          // normalised relative path
        public string ContentType;
        public long Length;
        public Func<Stream> Open;
    }

    public static Entry Find(string rel)
    {
        rel = Normalize(rel);
        if (string.IsNullOrEmpty(rel)) return null;
        if (_diskRoot != null)
        {
            string full = System.IO.Path.GetFullPath(System.IO.Path.Combine(_diskRoot, rel));
            string root = System.IO.Path.GetFullPath(_diskRoot) + System.IO.Path.DirectorySeparatorChar;
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                return new Entry { Path = rel, ContentType = ContentTypeOf(rel), Length = new FileInfo(full).Length, Open = () => File.OpenRead(full) };
        }
        if (Embedded.TryGetValue(rel, out string res))
        {
            var asm = typeof(CdnContent).Assembly;
            using var s = asm.GetManifestResourceStream(res);
            if (s != null)
                return new Entry { Path = rel, ContentType = ContentTypeOf(rel), Length = s.Length, Open = () => asm.GetManifestResourceStream(res) };
        }
        return null;
    }

    // Missing files are expected (no image/video was recoverable): logged once per path, not as a warning. The client
    // treats a failed download as "keep what the widget already shows" (UIWebTexture.LateUpdate) or shows its own
    // "video currently unavailable" message (UIVideoPlayerCardDetails.OnVideoStreamError).
    public static void NoteMiss(string rel)
    {
        string key = Normalize(rel) ?? rel;
        if (MissLogged.TryAdd(key, true))
            Log.Info(key.Length == 0
                ? "HTTP cdn: empty asset name requested (an offer/content box without art); answering 404"
                : $"HTTP cdn: no file for '{key}' (drop it into the server's cdn folder to serve it); answering 404");
    }

    public static string ContentTypeOf(string path)
    {
        switch (System.IO.Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png": return "image/png";
            case ".jpg": case ".jpeg": return "image/jpeg";
            case ".gif": return "image/gif";
            case ".bmp": return "image/bmp";
            case ".ogv": return "video/ogg";
            case ".ogg": return "audio/ogg";
            case ".mp4": return "video/mp4";
            case ".webm": return "video/webm";
            case ".srt": return "application/x-subrip; charset=utf-8";
            case ".txt": return "text/plain; charset=utf-8";
            case ".json": return "application/json; charset=utf-8";
            case ".xml": return "text/xml; charset=utf-8";
            case ".html": case ".htm": return "text/html; charset=utf-8";
            case ".unity3d": case ".bundle": return "application/octet-stream";
            default: return "application/octet-stream";
        }
    }
}
