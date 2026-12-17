using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using NetworkProtocols;

// Responsiveness: wall times of the menu's waits (connect, login, home page) and the serializer's cost for big packets.
// Limits are generous (several times what a healthy server needs on a loaded machine): they catch a server that makes the
// menu wait (a sleep, a timeout, a quadratic serializer), not normal jitter.
public static partial class Program
{
    static readonly List<(string What, double Ms)> Timings = new();

    static void RecordTiming(string what, Stopwatch sw)
    {
        double ms = sw.Elapsed.TotalMilliseconds;
        lock (Timings) Timings.Add((what, ms));
        Console.WriteLine($"    timing: {what}: {ms:0} ms");
    }

    static void PerfChecks()
    {
        // 1. The menu's own waits, as measured by the stages above (first login after a fresh server start, then the
        //    reconnect): each must be far below the client's own patience (and below a second for a healthy server).
        foreach (var (what, ms) in Timings)
            Checks.Expect(ms < 3000, "perf", $"{what} took {ms:0} ms (the menu waits on this)");

        // 2. Serializer: ResponseLevelUnlocks (~330 KB, sent on every connect) and other big packets must serialize in
        //    linear time. The client's original ArrayManager grew its buffer by 128 bytes per write (quadratic: ~130 ms
        //    for this packet); the server copy grows geometrically.
        var msg = new ResponseLevelUnlocks();
        for (uint lv = 1; lv <= 101; lv++)
        {
            var u = new PacketLevelUnlock { PlayerLevel = (ushort)lv, Title = "Level " + lv, Description = string.Empty, Portrait = string.Empty,
                                            PlayerAward = new LevelUnlockAward { Level = lv } };
            for (int r = 0; r < 324; r++) u.UnlockedCraftRecipes.Add(new PacketUnlockedCraftRecipe { CraftRecipeGUID = (ulong)(1000 + r) });
            msg.Unlocks.Add(u);
        }
        double best = double.MaxValue;
        int size = 0;
        for (int i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            size = msg.SerializeMessage().Length;
            best = Math.Min(best, sw.Elapsed.TotalMilliseconds);
        }
        Console.WriteLine($"    timing: serialize {size / 1024} KB ResponseLevelUnlocks: {best:0.0} ms");
        Checks.Expect(best < 60, "perf", $"serializing a {size / 1024} KB packet took {best:0} ms: buffer growth is not linear (ArrayManager.EnsureArrayIsLargeEnough)");
    }
}
