using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

// Replacement for the client's RDebugLog.dll (which logs through UnityEngine.Debug).
public static class RDebugLog
{
    public static readonly List<string> Errors = new();
    public static readonly List<string> Warnings = new();
    public static bool Verbose = Environment.GetEnvironmentVariable("OMDU_TEST_VERBOSE") == "1";
    public static readonly object Lock = new();

    public static void Log(object msg) => Log(msg, 0);
    public static void Log(object msg, int filter) { if (Verbose) Console.WriteLine("    [client] " + msg); }
    public static void LogWithFormat(string fmt, params object[] args) => Log(SafeFormat(fmt, args));
    public static void LogWithFormatFiltered(string fmt, int filter, params object[] args) => Log(SafeFormat(fmt, args));
    public static void Warning(object msg) => Warning(msg, 0);
    public static void Warning(object msg, int filter) { lock (Lock) Warnings.Add(msg?.ToString()); if (Verbose) Console.WriteLine("    [client WARN] " + msg); }
    public static void Error(object msg) => Error(msg, 0);
    public static void Error(object msg, int filter) { lock (Lock) Errors.Add(msg?.ToString()); Console.WriteLine("    [client ERROR] " + msg); }
    public static void Exception(object ex) => Error(ex?.ToString());
    public static void Exception(object ex, int filter) => Error(ex?.ToString());
    public static void Assert(bool cond, object msg) { if (!cond) Error("ASSERT " + msg); }
    private static string SafeFormat(string fmt, object[] args) { try { return string.Format(fmt, args); } catch { return fmt; } }
}

public static class StreamExtensions
{
    public static void CopyTo(Stream input, Stream output) => input.CopyTo(output);
}

namespace SharpCompress.Common
{
    internal static class ArchiveEncoding { public static Encoding Default = Encoding.UTF8; }
}
namespace SharpCompress.Common.Tar.Headers
{
    internal class TarHeader { internal static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc); }
}
