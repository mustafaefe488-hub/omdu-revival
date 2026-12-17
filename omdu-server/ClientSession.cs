using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using NetworkProtocols;

namespace OmduServer;

// One connected menu (SpitfireDashboard.exe).
// Wire format, from RDBSocket / BotNetBasePacket in the client:
//   uint32 LE length (bit 0x01000000 = payload is deflate-compressed), then payload.
//   The first client packet (RequestSecurityHandshake) is plain; it carries an AES-256 key and IV,
//   each RSA-PKCS1 encrypted with the public key baked into the client. Every packet after that,
//   in both directions, is AES-CBC/PKCS7 with that key and IV.
public sealed partial class ClientSession
{
    private static long _nextSession = 0x10000;
    private static readonly JsonSerializerOptions LogJson = new() { IncludeFields = false, WriteIndented = false, MaxDepth = 8 };

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly RSA _rsa;
    private readonly AccountStore _db;
    private readonly object _sendLock = new();

    private byte[] _aesKey;
    private byte[] _aesIv;
    private bool _encrypted;

    public ulong SessionId { get; } = (ulong)Interlocked.Increment(ref _nextSession);
    public PlayerAccount Account { get; private set; }

    public ClientSession(TcpClient client, RSA rsa, AccountStore db)
    {
        _client = client;
        _client.NoDelay = true;
        _stream = client.GetStream();
        _rsa = rsa;
        _db = db;
    }

    public void Run()
    {
        Log.Info($"[{SessionId}] connected from {_client.Client.RemoteEndPoint}");
        try
        {
            var header = new byte[4];
            int badPackets = 0;
            while (true)
            {
                ReadExact(header, 4);
                uint raw = BitConverter.ToUInt32(header, 0);
                bool compressed = (raw & 0x01000000u) != 0;
                int length = (int)(raw & 0xFEFFFFFFu);
                if (length <= 0 || length > 5 * 1024 * 1024)
                    throw new InvalidDataException("bad packet length " + length);

                var payload = new byte[length];
                ReadExact(payload, length);
                BotNetMessage msg;
                try
                {
                    // Framing is by length, so one undecodable packet can be skipped without losing the stream.
                    if (_encrypted) payload = Decrypt(payload);
                    if (compressed) payload = Inflate(payload);
                    msg = MessageUtil.Deserialize(payload);
                    badPackets = 0;
                }
                catch (Exception ex)
                {
                    Log.Warn($"[{SessionId}] undecodable packet ({length} bytes) skipped: {ex.GetType().Name}: {ex.Message}");
                    if (++badPackets >= 20) throw new InvalidDataException("too many undecodable packets");
                    continue;
                }
                if (msg == null)
                {
                    Log.Warn($"[{SessionId}] unknown packet type {(payload.Length >= 4 ? BitConverter.ToUInt32(payload, 0) : 0)}");
                    continue;
                }
                Dispatch(msg);
            }
        }
        catch (EndOfStreamException)
        {
            Log.Info($"[{SessionId}] disconnected");
        }
        catch (Exception ex)
        {
            Log.Warn($"[{SessionId}] session error: {ex}");
        }
        finally
        {
            try { _client.Close(); } catch { }
            if (Account != null) _db.Save(Account);   // never throws
        }
    }

    public void Send(BotNetMessage msg, BotNetMessage inReplyTo = null)
    {
        msg.SessionToken = SessionId;
        if (inReplyTo != null) msg.RequestID = inReplyTo.RequestID;
        WriteBody(msg.SerializeMessage(), msg is ClientPingResponse ? null : msg.GetType().Name);
    }

    // Frames one serialized message: deflate (big packets to another PC only, see PacketCache.cs), AES, length prefix.
    private void WriteBody(byte[] body, string logName)
    {
        bool compressed = ShouldCompress(body.Length);
        if (compressed) body = Deflate(body);
        if (_encrypted) body = Encrypt(body);
        var packet = new byte[body.Length + 4];
        BitConverter.GetBytes((uint)body.Length | (compressed ? 0x01000000u : 0u)).CopyTo(packet, 0);
        body.CopyTo(packet, 4);
        lock (_sendLock)
        {
            _stream.Write(packet, 0, packet.Length);
        }
        if (logName != null)
            Log.Info($"[{SessionId}] -> {logName}");
    }

    private void Dispatch(BotNetMessage msg)
    {
        if (msg is not ClientPingRequest)
            Log.Info($"[{SessionId}] <- {msg.GetType().Name} {Describe(msg)}");

        if (msg is RequestSecurityHandshake sec)
        {
            if (sec.SharedKey == null || sec.SharedIV == null) throw new InvalidDataException("handshake without key");
            _aesKey = _rsa.Decrypt(Convert.FromBase64String(sec.SharedKey), RSAEncryptionPadding.Pkcs1);
            _aesIv = _rsa.Decrypt(Convert.FromBase64String(sec.SharedIV), RSAEncryptionPadding.Pkcs1);
            _encrypted = true;
            Send(new ResponseSecurityHandshake(), msg);
            return;
        }

        if (!Handlers.TryGetValue(msg.GetType(), out var handler))
        {
            Log.Warn($"[{SessionId}] NO HANDLER for {msg.GetType().Name}");
            return;
        }
        try
        {
            handler(this, msg);
        }
        catch (Exception ex)
        {
            Log.Warn($"[{SessionId}] handler {msg.GetType().Name} failed: {ex}");
        }
    }

    // Long string values (Steam auth tickets, RSA-wrapped keys: 0.5-2.5 KB each) are cut in the log line: they made
    // most of server.log's size and console time and are of no use when reading it.
    private static readonly System.Text.RegularExpressions.Regex LongJsonString =
        new("\"((?:[^\"\\\\]|\\\\.){120})(?:[^\"\\\\]|\\\\.){80,}\"", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string Describe(BotNetMessage msg)
    {
        try { return LongJsonString.Replace(JsonSerializer.Serialize((object)msg, LogJson), m => $"\"{m.Groups[1].Value}...({m.Length - 2} chars)\""); }
        catch { return string.Empty; }
    }

    private void ReadExact(byte[] buf, int count)
    {
        int off = 0;
        while (off < count)
        {
            int n = _stream.Read(buf, off, count - off);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private byte[] Encrypt(byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = _aesKey;
        aes.IV = _aesIv;
        return aes.EncryptCbc(data, _aesIv, PaddingMode.PKCS7);
    }

    private byte[] Decrypt(byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = _aesKey;
        aes.IV = _aesIv;
        return aes.DecryptCbc(data, _aesIv, PaddingMode.PKCS7);
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = input.Read(buf, 0, buf.Length)) > 0)
        {
            output.Write(buf, 0, n);
            if (output.Length > 64 * 1024 * 1024) throw new InvalidDataException("packet inflates beyond 64 MB");
        }
        return output.ToArray();
    }
}
