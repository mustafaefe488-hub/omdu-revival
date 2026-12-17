using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Threading;
using NetworkProtocols;

namespace OmduServer;

// Speed only: nothing here changes what the client receives, only how fast it gets it.
//
//  * CachedPacket: a config message whose content never changes while the server runs is serialized once; every login
//    gets a copy with its own session token / request id patched into the header (same bytes Send would produce).
//    ResponseLevelUnlocks is ~330 KB (every level carries its cumulative craft-recipe list): rebuilding and serializing
//    it for each connection was the single biggest cost of the login handshake. The other config messages are a few
//    KB and cost well under a millisecond each, so they are still built per connection.
//  * Deflate: the menu understands the "compressed" bit (0x01000000 in the length prefix) on every server packet
//    (RDBSocket.DecompressByteArray, SharpCompress raw deflate). Big packets to a player on another PC (LAN/VPN) are
//    compressed; on this PC (loopback) compressing would only cost CPU on both ends. While the last packet it got was
//    compressed, the menu compresses what it sends too (RDBSocket.CompressionEnabled); ClientSession inflates that.
//  * WarmUp: right after the server started, a background thread builds the cache and serializes the big config
//    messages once, so the first login after a server start does not pay for it (and, in builds without ReadyToRun,
//    for JIT-compiling the serializers).
public sealed class CachedPacket
{
    private readonly Lazy<(byte[] bytes, string name)> _packet;

    public CachedPacket(Func<BotNetMessage> build)
    {
        _packet = new Lazy<(byte[], string)>(() =>
        {
            var msg = build();
            return (msg.SerializeMessage(), msg.GetType().Name);
        }, LazyThreadSafetyMode.PublicationOnly);   // a failed build is retried by the next caller, never cached
    }

    // Fresh copy of the serialized message with this session's token and the request id in the header.
    // Header layout (every BotNetMessage.SerializeMessage): PacketType u32 @0, SessionToken u64 @4,
    // SecurityToken u64 @12, RequestID u32 @20.
    public byte[] For(ulong sessionToken, uint? requestId, out string name)
    {
        var (bytes, n) = _packet.Value;
        byte[] b = (byte[])bytes.Clone();
        BitConverter.TryWriteBytes(b.AsSpan(4, 8), sessionToken);
        if (requestId is uint id) BitConverter.TryWriteBytes(b.AsSpan(20, 4), id);
        name = n;
        return b;
    }

    public void Build() => _ = _packet.Value;
}

public static class ConfigPackets
{
    public static readonly CachedPacket LevelUnlocks =
        new(() => new ResponseLevelUnlocks { Unlocks = ConfigData.BuildLevelUnlocks() });

    // Background warm-up, started by MatchResults.StartServices (after Program.Main loaded every setting and data file,
    // before the listeners accept anyone): the same work a first login would do, done before the first login.
    public static void StartWarmUp()
    {
        var t = new Thread(WarmUp) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "omdu-warmup" };
        t.Start();
    }

    private static void WarmUp()
    {
        try
        {
            LevelUnlocks.Build();
            // Built and thrown away: the static tables behind them (maps, chest pools, campaign) and the serializers are
            // ready before the first client.
            var now = DateTime.UtcNow;
            BotNetMessage[] msgs =
            {
                new ResponseLevelCurve { LevelCurve = ConfigData.BuildLevelCurve() },
                new ResponseCampaignDefinitions { Campaigns = ConfigData.Campaigns },
                new ResponseBattlegroundBuckets { Buckets = ConfigData.BuildBattlegroundBuckets() },
                new PushActiveChallenge { Challenge = ConfigData.BuildActiveChallenge(now) },
                new ResponseEventChestContents { EventChests = ConfigData.BuildEventChestContents() },
                ConfigData.BuildGameMapList(),
            };
            foreach (var m in msgs) m.SerializeMessage();
            ClientSession.WarmUpWire();
        }
        catch
        {
            // Only a head start: anything that fails here is built (and reported) on the first real login.
        }
    }
}

public sealed partial class ClientSession
{
    // Big packets only; a few hundred bytes would not shrink enough to pay for the work on both ends.
    private const int CompressMinBytes = 8 * 1024;

    private bool? _remotePeer;

    private bool ShouldCompress(int length)
    {
        if (length < CompressMinBytes) return false;
        _remotePeer ??= MatchRemoteAddress is IPAddress a && !IPAddress.IsLoopback(a);
        return _remotePeer.Value;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var ms = new MemoryStream(data.Length / 4 + 64);
        using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true)) ds.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    // Sends a CachedPacket (see above) exactly as Send(msg, inReplyTo) would send the message it caches.
    internal void SendCached(CachedPacket p, BotNetMessage inReplyTo = null)
    {
        byte[] body = p.For(SessionId, inReplyTo?.RequestID, out string name);
        WriteBody(body, name);
    }

    internal static void WarmUpWire()
    {
        var data = new byte[64 * 1024];
        Inflate(Deflate(data));
        using var aes = System.Security.Cryptography.Aes.Create();
        aes.EncryptCbc(data, new byte[16], System.Security.Cryptography.PaddingMode.PKCS7);
    }
}
