using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmduSetup.Core;

// "Mod mode" switch (desktop shortcut "OMDU Mod"): progress-mod.json next to OmduServer.exe, read by the server at start.
// "Enabled": true = better progression on a separate copy of the accounts (accounts-mod\); anything else, or no
// readable file = original mode. The other fields are the server's tuning values and are kept as they are.
public static class ProgressMod
{
    public const string FileName = "progress-mod.json";
    public const string DamagedFileName = FileName + ".damaged";
    public const string AccountsDirName = "accounts-mod";

    public static string PathIn(string installDir) => Path.Combine(installDir, FileName);

    public static bool IsEnabled(string installDir)
    {
        try
        {
            string p = PathIn(installDir);
            return File.Exists(p) && Parse(File.ReadAllText(p)) is { } obj &&
                   obj.Any(kv => IsKey(kv.Key) && kv.Value?.GetValueKind() == JsonValueKind.True);
        }
        catch { return false; }
    }

    // Damaged JSON is kept as progress-mod.json.damaged and replaced. A file that cannot be read or written at all
    // (locked, no rights) throws: the server would start in the wrong mode.
    public static void SetEnabled(string installDir, bool enabled)
    {
        string p = PathIn(installDir);
        JsonObject? obj = null;
        if (File.Exists(p))
        {
            obj = Parse(File.ReadAllText(p));
            if (obj == null) File.Copy(p, Path.Combine(installDir, DamagedFileName), overwrite: true);
        }
        else if (!enabled) return;   // no file = original mode already
        obj ??= new JsonObject();

        var keys = obj.Select(kv => kv.Key).Where(IsKey).ToList();
        if (keys.Count == 1 && keys[0] == "Enabled" && obj["Enabled"]?.GetValueKind() == (enabled ? JsonValueKind.True : JsonValueKind.False)) return;
        foreach (string k in keys.Where(k => k != "Enabled")) obj.Remove(k);   // differently-cased duplicates
        obj["Enabled"] = enabled;
        AtomicFile.WriteAllBytes(p, System.Text.Encoding.UTF8.GetBytes(obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
    }

    private static bool IsKey(string key) => key.Equals("Enabled", StringComparison.OrdinalIgnoreCase);

    // null = damaged (not JSON, not an object, or the same field twice).
    private static JsonObject? Parse(string text)
    {
        try
        {
            var obj = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            _ = obj?.Count;   // JsonObject reports duplicate fields only when it is first used
            return obj;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return null; }
    }
}
