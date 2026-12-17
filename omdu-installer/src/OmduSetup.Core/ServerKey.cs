using System.Security.Cryptography;

namespace OmduSetup.Core;

// server_key.xml in the server folder. Same format as OmduServer's KeyStore (RSA.ToXmlString(true)), so whichever
// side runs first creates it and the other reuses it.
public static class ServerKey
{
    public const string FileName = "server_key.xml";

    public static string LoadOrCreate(string path, Action<string>? log = null)
    {
        if (File.Exists(path))
        {
            string? mod = TryReadModulus(path, out string? why);
            if (mod != null) { log?.Invoke("Mevcut sunucu anahtarı kullanılıyor / Reusing existing server key"); return mod; }
            // Unusable key: keep it for inspection and make a new one.
            string bad = path + ".invalid-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Move(path, bad);
            log?.Invoke($"Sunucu anahtarı geçersiz ({why}), yenisi oluşturuluyor / Server key invalid, creating a new one");
        }
        using var rsa = RSA.Create(3072);
        string xml = rsa.ToXmlString(true);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(xml));
        log?.Invoke("Yeni 3072-bit sunucu anahtarı oluşturuldu / New 3072-bit server key created");
        return TryReadModulus(path, out _) ?? throw new PatchException("Could not read back the new server key.");
    }

    public static string? TryReadModulus(string path, out string? why)
    {
        why = null;
        try
        {
            using var rsa = RSA.Create();
            rsa.FromXmlString(File.ReadAllText(path));
            var p = rsa.ExportParameters(true); // must contain the private key: the server decrypts with it
            string mod = Convert.ToBase64String(p.Modulus!);
            if (Convert.ToBase64String(p.Exponent!) != KnownBuild.Exponent) { why = "exponent"; return null; }
            AssemblyPatcher.ValidateModulus(mod);
            return mod;
        }
        catch (Exception ex) { why = ex.Message; return null; }
    }
}

public static class AtomicFile
{
    // Write to a temp file in the same folder, flush, then move over the target.
    public static void WriteAllBytes(string path, byte[] data)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, "." + Path.GetFileName(path) + ".omdu-tmp");
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data, 0, data.Length);
            fs.Flush(true);
        }
        if (File.Exists(path))
        {
            var attr = File.GetAttributes(path);
            if ((attr & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
