using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

// Observes every packet the (real, copied) RDBSocket decodes and every packet RDBDataConnectionMgr sends,
// and runs the generic wire-level checks on them.
public static class TestHooks
{
    public sealed class Received
    {
        public int Seq;
        public BotNetMessage Msg;
        public byte[] Plain;
        public bool Compressed;
        public DateTime At;
    }

    internal static readonly object Lock = new();
    private static int _seq;
    public static readonly List<Received> All = new();
    public static readonly List<BotNetMessage> Sent = new();
    // Outstanding RequestIDs per request type, for the echo check.
    private static readonly Dictionary<string, List<uint>> Outstanding = new();

    // Additional per-message validators (registered by Checks).
    public static Action<BotNetMessage> Validate;

    public static void OnPacketSent(BotNetMessage msg)
    {
        lock (Lock)
        {
            Sent.Add(msg);
            string name = msg.GetType().Name;
            if (!Outstanding.TryGetValue(name, out var l)) Outstanding[name] = l = new List<uint>();
            l.Add(msg.RequestID);
        }
    }

    public static readonly HashSet<RDBSocket> Secondary = new HashSet<RDBSocket>();
    // Compressed packets received by second clients (the co-op guest connects over a non-loopback address).
    public static int SecondaryCompressed;

    public static void OnPacketReceived(RDBSocket sock, byte[] plain, BotNetMessage msg, bool compressed, uint wireLength)
    {
        bool secondary; lock (Lock) secondary = Secondary.Contains(sock);
        if (secondary)
        {
            if (compressed) System.Threading.Interlocked.Increment(ref SecondaryCompressed);
            if (msg == null) { Checks.Fail("wire", $"[2nd client] undeserializable packet type id {BitConverter.ToUInt32(plain, 0)}"); return; }
            try { if (!msg.SerializeMessage().SequenceEqual(plain)) Checks.Fail("roundtrip", $"[2nd client] {msg.GetType().Name}: re-serialization differs"); }
            catch (Exception ex) { Checks.Fail("roundtrip", $"[2nd client] {msg.GetType().Name}: {ex.Message}"); }
            return;
        }
        if (msg == null)
        {
            Checks.Fail("wire", $"server sent a packet the client cannot deserialize (type id {BitConverter.ToUInt32(plain, 0)}); the real client NREs and DISCONNECTS here");
            return;
        }
        var r = new Received { Msg = msg, Plain = plain, Compressed = compressed, At = DateTime.Now };
        lock (Lock) { r.Seq = ++_seq; All.Add(r); }

        string name = msg.GetType().Name;
        if (wireLength > 5120000) Checks.Fail("wire", $"{name}: packet of {wireLength} bytes exceeds the client's 5,120,000 byte limit (client throws and disconnects)");

        // Serialize(Deserialize(bytes)) must give back the same bytes: proves the client reads every field the
        // server wrote, in the same order, with nothing left over or missing.
        try
        {
            byte[] again = msg.SerializeMessage();
            if (!again.SequenceEqual(plain))
                Checks.Fail("roundtrip", $"{name}: client re-serialization differs from wire bytes ({plain.Length} vs {again.Length} bytes)");
            var copy = MessageUtil.Deserialize(again);
            if (copy == null || copy.GetType() != msg.GetType()) Checks.Fail("roundtrip", $"{name}: second deserialize gave {copy?.GetType().Name ?? "null"}");
        }
        catch (Exception ex)
        {
            Checks.Fail("roundtrip", $"{name}: re-serialize threw {ex.GetType().Name}: {ex.Message}");
        }

        // RequestID echo: a ResponseX must carry the RequestID of an outstanding RequestX.
        if (name.StartsWith("Response"))
        {
            string req = "Request" + name.Substring("Response".Length);
            lock (Lock)
            {
                if (Outstanding.TryGetValue(req, out var ids) && ids.Count > 0)
                {
                    int i = ids.IndexOf(msg.RequestID);
                    if (i < 0) Checks.Fail("requestid", $"{name}: RequestID {msg.RequestID} does not echo any outstanding {req} ({string.Join(",", ids)})");
                    else ids.RemoveAt(i);
                }
            }
        }

        try { Validate?.Invoke(msg); }
        catch (Exception ex) { Checks.Fail("validator", $"{name}: validator threw {ex}"); }
    }

    public static int Mark() { lock (Lock) return _seq; }

    public static List<Received> Since(int mark)
    {
        lock (Lock) return All.Where(r => r.Seq > mark).ToList();
    }

    public static List<T> ReceivedSince<T>(int mark) where T : BotNetMessage
    {
        lock (Lock) return All.Where(r => r.Seq > mark).Select(r => r.Msg).OfType<T>().ToList();
    }

    public static void Clear()
    {
        lock (Lock) { All.Clear(); Sent.Clear(); Outstanding.Clear(); }
    }
}
