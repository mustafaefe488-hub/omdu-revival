using System.Text;

namespace OmduSetup.Core;

public sealed class PatchException : Exception
{
    public PatchException(string message) : base(message) { }
}

// Same-length swap of the server RSA modulus inside Assembly-CSharp.dll. The modulus is a UTF-16LE string literal
// (both the #US heap entry used by ldstr and the constant blob of RDBSocket.mPublicKey). Base64 of a 3072-bit
// modulus is always 512 characters, so no metadata offsets move and no recompile is needed. Base64 characters never
// change the #US "special character" trailing flag, so the heap stays valid.
public static class AssemblyPatcher
{
    public const int ModulusChars = 512;
    public const int ModulusBytes = 384;

    public static void ValidateModulus(string modulusB64)
    {
        if (modulusB64 == null || modulusB64.Length != ModulusChars)
            throw new PatchException($"Modulus must be {ModulusChars} base64 characters (got {modulusB64?.Length ?? 0}).");
        byte[] raw;
        try { raw = Convert.FromBase64String(modulusB64); }
        catch (FormatException) { throw new PatchException("Modulus is not valid base64."); }
        if (raw.Length != ModulusBytes || (raw[0] & 0x80) == 0)
            throw new PatchException("Modulus is not a full 3072-bit value.");
    }

    public static List<int> FindAll(byte[] haystack, byte[] needle)
    {
        var hits = new List<int>();
        if (needle.Length == 0) return hits;
        int start = 0;
        while (start <= haystack.Length - needle.Length)
        {
            int rel = haystack.AsSpan(start).IndexOf(needle);
            if (rel < 0) break;
            hits.Add(start + rel);
            start += rel + needle.Length;
        }
        return hits;
    }

    public static int CountModulus(byte[] dll, string modulusB64) => FindAll(dll, Encoding.Unicode.GetBytes(modulusB64)).Count;

    // Returns a patched copy. Throws PatchException unless the original modulus occurs exactly twice.
    public static byte[] Patch(byte[] original, string newModulusB64, string oldModulusB64 = KnownBuild.OriginalModulus)
    {
        ValidateModulus(newModulusB64);
        if (newModulusB64 == oldModulusB64) throw new PatchException("New modulus equals the original one.");
        byte[] oldBytes = Encoding.Unicode.GetBytes(oldModulusB64);
        byte[] newBytes = Encoding.Unicode.GetBytes(newModulusB64);
        var hits = FindAll(original, oldBytes);
        if (hits.Count != KnownBuild.ModulusOccurrences)
            throw new PatchException($"Expected the server key {KnownBuild.ModulusOccurrences} times in Assembly-CSharp.dll, found {hits.Count}.");
        byte[] patched = (byte[])original.Clone();
        foreach (int off in hits) Buffer.BlockCopy(newBytes, 0, patched, off, newBytes.Length);

        // Verify: same size, new key exactly twice, old key gone, nothing else changed.
        if (patched.Length != original.Length) throw new PatchException("Size changed while patching.");
        if (CountModulus(patched, newModulusB64) != KnownBuild.ModulusOccurrences || CountModulus(patched, oldModulusB64) != 0)
            throw new PatchException("Verification of the patched key failed.");
        int diff = 0;
        for (int i = 0; i < patched.Length; i++)
        {
            if (patched[i] == original[i]) continue;
            bool inside = hits.Any(h => i >= h && i < h + oldBytes.Length);
            if (!inside) throw new PatchException("Unexpected byte change outside the key.");
            diff++;
        }
        if (diff == 0) throw new PatchException("Nothing was changed.");
        return patched;
    }
}
