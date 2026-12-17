using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NetworkProtocols;

public static partial class Program
{
    public static ulong SteamId;
    public static string Nick;

    public static int Main(string[] args)
    {
        Console.WriteLine("OMDU menu-client simulation (real client RDBSocket + services)");
        SteamId = args.Length > 0 ? ulong.Parse(args[0]) : 76561190000000000UL + (ulong)Random.Shared.Next(1, 1_000_000);
        Nick = "Tester" + (SteamId % 100000);
        Checks.Install();
        try
        {
            Step("boot (load client Resources like OneTimeSetup)", () => { try { MenuClient.Boot(); } catch (Exception ex) { Checks.Fail("boot", ex.Message); throw new StopException(); } });
            Step("wire: crypto/compression compatibility", WireSelfTests);
            Step("http router + status", () => { if (!MenuClient.QueryRouterAndStatus()) throw new StopException(); });
            Step("connect + handshake + server proto data", Connect);
            Step("steam login (new account, nickname flow)", () => Login(firstTime: true));
            Step("login packets + home page readiness", HomePage);
            Step("post-login packets", PostLogin);
            Step("client->server compression", ClientCompression);
            RunScenarios();
            Step("logout", Logout);
            Step("reconnect + login (persistence)", () => { Connect(); Login(firstTime: false); HomePage(); PostLogin(); });
            Step("responsiveness: menu waits + serializer speed", PerfChecks);
            Step("persistence checks", PersistenceChecks);
            Step("save safety: damaged/missing account files, two menus on one account, bad packets", SaveSafety);
            Step("logout (final)", Logout);
        }
        catch (StopException) { Console.WriteLine("  stopping: earlier failure makes the rest meaningless"); }

        // Any RDebugLog.Error from the real client code is a failure (handlers caught an exception, data invalid...).
        lock (RDebugLog.Lock)
            foreach (var e in RDebugLog.Errors.Distinct()) Checks.Fail("client-error", e.Length > 600 ? e.Substring(0, 600) + "..." : e);
        // A server packet the menu has no handler for is dropped with this warning. ResponseClientHandshake is the one
        // the live server also caused (RDBDataConnectionMgr consumes it before the handler lookup).
        foreach (var w in RDebugLog.Warnings.Where(w => w != null && w.StartsWith("There was no handler registered")).Distinct())
        {
            if (w.Contains("[ResponseClientHandshake]")) Checks.Note("client: " + w);
            else Checks.Fail("client-no-handler", w);
        }

        Console.WriteLine();
        Console.WriteLine($"==== {Checks.Failures.Count} failure(s), {Checks.Notes.Count} note(s), {TestHooks.All.Count} packets received ====");
        foreach (var g in Checks.Failures.GroupBy(f => f.Step))
        {
            Console.WriteLine($"  [{g.Key}]");
            foreach (var f in g) Console.WriteLine($"    - ({f.Area}) {f.Message}");
        }
        if (Checks.Notes.Count > 0)
        {
            Console.WriteLine("  notes:");
            foreach (var n in Checks.Notes) Console.WriteLine("    * " + n);
        }
        Console.WriteLine("  step times (ms):");
        foreach (var (step, ms) in StepTimes.OrderByDescending(t => t.Ms).Take(12)) Console.WriteLine($"    {ms,7:0}  {step}");
        try { MenuClient.DB?.KillSocketThread(); } catch { }
        return Checks.Failures.Count == 0 ? 0 : 1;
    }

    public sealed class StopException : Exception { }

    // Wall time of every step (menu responsiveness): printed after each step and summarised at the end.
    public static readonly List<(string Step, double Ms)> StepTimes = new();

    public static void Step(string name, Action a)
    {
        Checks.CurrentStep = name;
        int before = Checks.Failures.Count;
        Console.WriteLine($"-- {name}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try { a(); }
        catch (StopException) { throw; }
        catch (Exception ex) { Checks.Fail("exception", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); }
        StepTimes.Add((name, sw.Elapsed.TotalMilliseconds));
        Console.WriteLine((Checks.Failures.Count == before ? "   ok" : $"   {Checks.Failures.Count - before} failure(s)") + $" ({sw.Elapsed.TotalMilliseconds:0} ms)");
    }

    static RDBDataConnectionMgr DB => MenuClient.DB;
    static RDBPlayerAcct Acct => DB.GetMyPlayerAcct();
}
