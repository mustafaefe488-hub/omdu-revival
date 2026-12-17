using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using OmduSetup.Core;
using Xunit;

namespace OmduSetup.Tests;

// Works on copies of the staged original game files; the originals are never opened for writing.
public sealed class Staged
{
    public static readonly string Root = Environment.GetEnvironmentVariable("OMDU_STAGED")
        ?? "/mnt/user-data/uploads/SteamLibrary--steamapps--common--OrcsMustDieUnchained";

    private static byte[]? _dll, _cfg;
    public static byte[] Dll => _dll ??= File.ReadAllBytes(GameLayout.ToLocal(Root, GameLayout.AssemblyRel));
    public static byte[] Cfg => _cfg ??= File.ReadAllBytes(GameLayout.ToLocal(Root, GameLayout.ConfigRel));

    private static string? _key;
    // One generated key shared by the tests (3072-bit generation is slow-ish).
    public static string KeyXml => _key ??= RSA.Create(3072).ToXmlString(true);
    public static string Modulus(string xml) { using var r = RSA.Create(); r.FromXmlString(xml); return Convert.ToBase64String(r.ExportParameters(false).Modulus!); }

    // Minimal fake game tree: the files the installer touches, copied from the staged originals.
    public static string MakeGameCopy(string dir)
    {
        foreach (string rel in new[] { GameLayout.AssemblyRel, GameLayout.ConfigRel, GameLayout.VersionRel }.Concat(GameLayout.RuntimeIniRels))
        {
            string dst = GameLayout.ToLocal(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(GameLayout.ToLocal(Root, rel), dst);
            File.SetAttributes(dst, FileAttributes.Normal);
        }
        string exe = GameLayout.ToLocal(dir, GameLayout.GameExeRel);
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "fake game exe");
        return dir;
    }

    public static Dictionary<string, string> Snapshot(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f), Hashing.Sha256File);
}

public class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "omdu-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string Sub(string name) { string p = System.IO.Path.Combine(Path, name); Directory.CreateDirectory(p); return p; }
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class AssemblyPatchTests
{
    [Fact]
    public void StagedOriginalIsBuild11118()
    {
        Assert.Equal(KnownBuild.OriginalAssemblySha256, Hashing.Sha256(Staged.Dll));
        Assert.Equal(KnownBuild.OriginalAssemblySize, Staged.Dll.Length);
        Assert.Equal(KnownBuild.Build, GameLayout.ReadBuild(Staged.Root));
        Assert.Equal(2, AssemblyPatcher.CountModulus(Staged.Dll, KnownBuild.OriginalModulus));
        Assert.Equal(512, KnownBuild.OriginalModulus.Length);
    }

    [Fact]
    public void NewKeyHasSameBase64Length()
    {
        string mod = Staged.Modulus(Staged.KeyXml);
        Assert.Equal(KnownBuild.OriginalModulus.Length, mod.Length);
        AssemblyPatcher.ValidateModulus(mod);
    }

    [Fact]
    public void PatchReplacesBothOccurrencesAndMetadataStaysValid()
    {
        string mod = Staged.Modulus(Staged.KeyXml);
        byte[] patched = AssemblyPatcher.Patch(Staged.Dll, mod);
        Assert.Equal(Staged.Dll.Length, patched.Length);
        Assert.Equal(2, AssemblyPatcher.CountModulus(patched, mod));
        Assert.Equal(0, AssemblyPatcher.CountModulus(patched, KnownBuild.OriginalModulus));
        int diffs = 0;
        for (int i = 0; i < patched.Length; i++) if (patched[i] != Staged.Dll[i]) diffs++;
        Assert.InRange(diffs, 1, 2 * 1024);

        // Read the patched assembly the way the runtime does and check both places the client reads the key from.
        using var pe = new PEReader(new MemoryStream(patched));
        var md = pe.GetMetadataReader();
        var field = md.FieldDefinitions.Select(md.GetFieldDefinition)
            .Single(f => md.GetString(f.Name) == "mPublicKey" && md.GetString(md.GetTypeDefinition(f.GetDeclaringType()).Name) == "RDBSocket");
        var c = md.GetConstant(field.GetDefaultValue());
        var blob = md.GetBlobReader(c.Value);
        string constant = blob.ReadUTF16(blob.Length);
        Assert.Contains("<Modulus>" + mod + "</Modulus><Exponent>AQAB</Exponent>", constant);

        var userStrings = new List<string>();
        var h = MetadataTokens.UserStringHandle(1);
        while (!h.IsNil) { userStrings.Add(md.GetUserString(h)); h = md.GetNextHandle(h); }
        var keyStrings = userStrings.Where(s => s.Contains("<RSAKeyValue>")).ToList();
        Assert.Single(keyStrings);
        Assert.Equal(constant, keyStrings[0]);

        // The client encrypts with the patched string; the server key must decrypt it (PKCS#1 v1.5 like RDBSocket).
        using var client = RSA.Create(); client.FromXmlString(constant);
        using var server = RSA.Create(); server.FromXmlString(Staged.KeyXml);
        byte[] secret = RandomNumberGenerator.GetBytes(48); // AES-256 key + IV
        byte[] enc = client.Encrypt(secret, RSAEncryptionPadding.Pkcs1);
        Assert.Equal(secret, server.Decrypt(enc, RSAEncryptionPadding.Pkcs1));
    }

    [Fact]
    public void PatchRefusesWrongOccurrenceCount()
    {
        string mod = Staged.Modulus(Staged.KeyXml);
        byte[] once = AssemblyPatcher.Patch(Staged.Dll, mod);
        // A file that contains our key (already patched) has the original 0 times.
        Assert.Throws<PatchException>(() => AssemblyPatcher.Patch(once, Staged.Modulus(RSA.Create(3072).ToXmlString(false))));
        // Unrelated bytes.
        Assert.Throws<PatchException>(() => AssemblyPatcher.Patch(new byte[4096], mod));
    }

    [Fact]
    public void PatchRefusesBadModulus()
    {
        Assert.Throws<PatchException>(() => AssemblyPatcher.Patch(Staged.Dll, "abc"));
        using var small = RSA.Create(2048);
        Assert.Throws<PatchException>(() => AssemblyPatcher.Patch(Staged.Dll, Convert.ToBase64String(small.ExportParameters(false).Modulus!)));
        Assert.Throws<PatchException>(() => AssemblyPatcher.Patch(Staged.Dll, KnownBuild.OriginalModulus));
    }
}

public class ConfigPatchTests
{
    private static string Text(byte[] b) => Encoding.UTF8.GetString(b);

    [Fact]
    public void PatchesUrlsOnlyAndKeepsFormatting()
    {
        byte[] patched = ConfigPatcher.Patch(Staged.Cfg);
        Assert.True(patched[0] == 0xEF && patched[1] == 0xBB && patched[2] == 0xBF, "BOM kept");
        string a = Text(Staged.Cfg), b = Text(patched);
        Assert.Contains("<ServerConfigURL>http://127.0.0.1:8080/router/pc/{0}</ServerConfigURL>", b);
        Assert.Contains("<ServerStatusURL>http://127.0.0.1:8080/status</ServerStatusURL>", b);
        Assert.Contains("<ServerStatusURLSteamEU>http://127.0.0.1:8080/status</ServerStatusURLSteamEU>", b);
        Assert.Contains("<RunWithoutServer>false</RunWithoutServer>", b);
        Assert.DoesNotContain("maintenancestatus", b);
        Assert.DoesNotContain("origin-patchcdn", b);
        // Commented-out block is untouched.
        Assert.Contains("<!-- <ServerIPAddr>fe.orcsmustdieunchained.com</ServerIPAddr>", b);
        var la = a.Split("\r\n"); var lb = b.Split("\r\n");
        Assert.Equal(la.Length, lb.Length);
        Assert.Equal(3, la.Zip(lb).Count(p => p.First != p.Second));
        Assert.True(ConfigPatcher.IsPatched(patched));
        Assert.False(ConfigPatcher.IsPatched(Staged.Cfg));
        Assert.Equal(patched, ConfigPatcher.Patch(patched)); // idempotent
    }

    [Fact]
    public void HandlesSteamEuConfigUrlAndRejectsMissingElement()
    {
        string xml = "<?xml version=\"1.0\"?><GameConfig><ServerConfigURL>x</ServerConfigURL><ServerConfigURLSteamEU>y</ServerConfigURLSteamEU><ServerStatusURL>z</ServerStatusURL></GameConfig>";
        string r = Text(ConfigPatcher.Patch(Encoding.UTF8.GetBytes(xml)));
        Assert.Contains("<ServerConfigURLSteamEU>http://127.0.0.1:8080/router/pc/{0}</ServerConfigURLSteamEU>", r);
        Assert.Throws<PatchException>(() => ConfigPatcher.Patch(Encoding.UTF8.GetBytes("<GameConfig><ServerStatusURL>z</ServerStatusURL></GameConfig>")));
        Assert.Throws<PatchException>(() => ConfigPatcher.Patch(Encoding.UTF8.GetBytes("<GameConfig><!-- <ServerConfigURL>a</ServerConfigURL> --></GameConfig>")));
    }
}

public class KeyTests
{
    [Fact]
    public void CreatesThenReusesKeyInServerFormat()
    {
        using var t = new TempDir();
        string p = System.IO.Path.Combine(t.Path, ServerKey.FileName);
        string m1 = ServerKey.LoadOrCreate(p);
        string m2 = ServerKey.LoadOrCreate(p);
        Assert.Equal(m1, m2);
        // OmduServer.KeyStore does exactly this.
        using var rsa = RSA.Create(); rsa.FromXmlString(File.ReadAllText(p));
        Assert.Equal(3072, rsa.KeySize);
        Assert.Equal(m1, Convert.ToBase64String(rsa.ExportParameters(false).Modulus!));
    }

    [Fact]
    public void ReplacesInvalidKey()
    {
        using var t = new TempDir();
        string p = System.IO.Path.Combine(t.Path, ServerKey.FileName);
        File.WriteAllText(p, RSA.Create(2048).ToXmlString(true));
        string m = ServerKey.LoadOrCreate(p);
        AssemblyPatcher.ValidateModulus(m);
        Assert.Single(Directory.GetFiles(t.Path, "server_key.xml.invalid-*"));
    }
}
