using System.Text.Json;
using System.Text.Json.Serialization;

namespace OmduSetup.Core;

public enum BackupKind
{
    Patched,   // we write a patched version (Assembly-CSharp.dll, DashboardConfig.xml)
    Runtime,   // the server rewrites it while running (ini files); restored unconditionally
    Added,     // we add it (hook DLL); existedBefore says whether there was a file to restore
}

public sealed class BackupEntry
{
    public string RelPath { get; set; } = "";
    public BackupKind Kind { get; set; }
    public bool ExistedBefore { get; set; }
    public string? OriginalSha256 { get; set; }
    public long OriginalSize { get; set; }
    public string? BackupFile { get; set; }     // relative to the backup folder
    public List<string> WrittenSha256 { get; set; } = new();
    public DateTime BackedUpUtc { get; set; }
}

public sealed class BackupManifest
{
    public const string FileName = "manifest.json";
    public int FormatVersion { get; set; } = 1;
    public string GameRoot { get; set; } = "";
    public string? Build { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public List<BackupEntry> Files { get; set; } = new();

    public BackupEntry? Find(string rel) => Files.FirstOrDefault(f => string.Equals(f.RelPath, rel, StringComparison.OrdinalIgnoreCase));

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static BackupManifest? Load(string backupDir)
    {
        string p = Path.Combine(backupDir, FileName);
        return File.Exists(p) ? JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(p), Json) : null;
    }

    public void Save(string backupDir) =>
        AtomicFile.WriteAllBytes(Path.Combine(backupDir, FileName), JsonSerializer.SerializeToUtf8Bytes(this, Json));
}
