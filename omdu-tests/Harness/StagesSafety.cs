using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using NetworkProtocols;

// Save safety: the player's account is weeks of progress. These scenarios put account files in the states a crash,
// power cut or kill -9 leaves behind and check that the server picks the right copy (never a fresh account over a
// recoverable one), that two menus of one player never overwrite each other's progress, and that bad packets or
// half-open HTTP connections do not take the server down.
public static partial class Program
{
    static string ServerDir => Environment.GetEnvironmentVariable("OMDU_SERVER_DIR");
    static string AccountsDir => Path.Combine(ServerDir, ModRun ? "accounts-mod" : "accounts");

    static void SaveSafety()
    {
        if (string.IsNullOrEmpty(ServerDir) || !Directory.Exists(AccountsDir)) { Checks.Note("OMDU_SERVER_DIR not set: save-safety stage skipped"); return; }
        string template = Path.Combine(AccountsDir, SteamId + ".json");
        if (!Checks.Expect(File.Exists(template), "save", "the test account was never saved to " + template)) return;

        DamagedMainFileUsesBak(template);
        EmptyMainFileWithoutCopiesIsKeptAside();
        MissingFileRestoredFromRollingBackup(template);
        CrashLeftoversAreIgnored(template);
        LockedMainFileIsNotReplacedByOlderCopy(template);
        TwoMenusSameAccount();
        BadPacketsAndIdleHttp();
    }

    // A copy of the main test account under another Steam id / name.
    static string AccountJson(string template, ulong steamId, string name, uint level)
    {
        var node = JsonNode.Parse(File.ReadAllText(template))!.AsObject();
        node["SteamId"] = steamId;
        node["AccountId"] = steamId & 0xFFFFFFFFul | 0x1_0000_0000ul;
        node["Name"] = name;
        node["NameChosen"] = true;
        node["Level"] = level;
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    static ulong NewSteamId() => 76561190000000000UL + (ulong)Random.Shared.Next(1_000_000, 9_000_000);

    static SteamLoginResponse RawLogin(SecondClient c, ulong steamId)
    {
        var end = DateTime.Now.AddSeconds(10);
        while (!c.Sock.IsHandshakeComplete && DateTime.Now < end) Thread.Sleep(10);
        int mark = c.Mark();
        string ticket = "14000000" + Convert.ToHexString(RandomNumberGenerator.GetBytes(64)).ToLowerInvariant();
        c.Send(new SteamLoginRequest { AuthToken = ticket, SteamID = steamId });
        return c.Wait<SteamLoginResponse>(mark);
    }

    // Waits until the server stops pushing login packets to c, so disposing it does not cut a packet in half (the
    // client socket would then report a garbled packet).
    internal static void Settle(SecondClient c)
    {
        int last = -1;
        var end = DateTime.Now.AddSeconds(3);
        while (DateTime.Now < end)
        {
            int now = c.Mark();
            if (now == last) return;
            last = now;
            MenuClient.PumpFor(0.3);
        }
    }

    static bool ParsesAs(string path, string name)
    {
        try { return JsonNode.Parse(File.ReadAllText(path))?["Name"]?.GetValue<string>() == name; }
        catch { return false; }
    }

    // Main file torn by a crash mid-write (the old server wrote it in place): the .bak (previous save) is used.
    static void DamagedMainFileUsesBak(string template)
    {
        ulong id = NewSteamId();
        string path = Path.Combine(AccountsDir, id + ".json");
        string good = AccountJson(template, id, "Rescued" + id % 1000, 17);
        File.WriteAllText(path, good[..(good.Length / 2)]);   // truncated JSON
        File.WriteAllText(path + ".bak", good);
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_Success && r.Username == "Rescued" + id % 1000, "save",
                $"damaged account file + good .bak: login gave {r.Status} '{r.Username}' instead of the rescued account");
            Settle(c);
        }
        MenuClient.PumpFor(0.5);
        Checks.Expect(ParsesAs(path, "Rescued" + id % 1000), "save", "account file was not rewritten from the .bak");
        Checks.Expect(Directory.GetFiles(AccountsDir, id + ".json.damaged-*").Length > 0, "save", "damaged account file was not kept aside");
    }

    // Nothing readable anywhere (zero-length file, the usual power-cut leftover, no .bak, no backup): a new account,
    // and the damaged file is kept for rescue instead of being overwritten.
    static void EmptyMainFileWithoutCopiesIsKeptAside()
    {
        ulong id = NewSteamId();
        string path = Path.Combine(AccountsDir, id + ".json");
        File.WriteAllText(path, "");
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_NeedUsername, "save", $"empty account file: login gave {r.Status}");
            Settle(c);
        }
        Checks.Expect(Directory.GetFiles(AccountsDir, id + ".json.damaged-*").Length > 0, "save", "empty account file was not kept aside");
        try { JsonDocument.Parse(File.ReadAllText(path)).Dispose(); }
        catch (Exception ex) { Checks.Fail("save", "new account file is not valid JSON: " + ex.Message); }
    }

    // File and .bak gone (deleted by hand, a cleaner, a bad disk): the newest copy in account-backups\ is used.
    static void MissingFileRestoredFromRollingBackup(string template)
    {
        ulong id = NewSteamId();
        string older = Path.Combine(ServerDir, "account-backups", "2020-01-01_000000", Path.GetFileName(AccountsDir));
        string newer = Path.Combine(ServerDir, "account-backups", "2020-01-02_000000", Path.GetFileName(AccountsDir));
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(newer);
        File.WriteAllText(Path.Combine(older, id + ".json"), AccountJson(template, id, "Older" + id % 1000, 5));
        File.WriteAllText(Path.Combine(newer, id + ".json"), AccountJson(template, id, "Newer" + id % 1000, 6));
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_Success && r.Username == "Newer" + id % 1000, "save",
                $"account only in account-backups: login gave {r.Status} '{r.Username}' (expected the newest backup)");
            Settle(c);
        }
        Checks.Expect(ParsesAs(Path.Combine(AccountsDir, id + ".json"), "Newer" + id % 1000), "save", "account was not restored into accounts/");
    }

    // A crash between "write temp" and "replace" leaves a half-written .tmp next to a good file: the good file wins.
    static void CrashLeftoversAreIgnored(string template)
    {
        ulong id = NewSteamId();
        string path = Path.Combine(AccountsDir, id + ".json");
        File.WriteAllText(path, AccountJson(template, id, "Main" + id % 1000, 9));
        File.WriteAllText(path + ".tmp", "{ \"Name\": \"Torn");
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Username == "Main" + id % 1000, "save", $"leftover .tmp changed the login: '{r.Username}'");
            int mark = c.Mark();
            c.Send(new RequestPlayerAddDeck { DeckName = "AfterCrash", DeckIcon = "", DeckProtoGUID = 0 });
            c.Wait<ResponsePlayerAddDeck>(mark);
            Settle(c);
        }
        MenuClient.PumpFor(0.5);
        Checks.Expect(File.ReadAllText(path).Contains("AfterCrash"), "save", "save after a crash leftover did not reach the account file");
        Checks.Expect(File.Exists(path + ".bak"), "save", "no .bak (previous version) kept next to the account file");
    }

    // The main file exists but cannot be read for a while (antivirus / backup tool holding it; FileShare.None is enforced
    // between .NET processes on Linux too): the login is refused. Before, the older .bak was loaded and later saved over
    // the newer main file, losing the progress of the last save.
    static void LockedMainFileIsNotReplacedByOlderCopy(string template)
    {
        ulong id = NewSteamId();
        string path = Path.Combine(AccountsDir, id + ".json");
        File.WriteAllText(path, AccountJson(template, id, "Newest" + id % 1000, 12));
        File.WriteAllText(path + ".bak", AccountJson(template, id, "Older" + id % 1000, 11));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Status != eAuthLoginUserStatus.AuthLoginUserStatus_Success, "save",
                $"locked account file: login gave {r.Status} '{r.Username}' (the older .bak) instead of refusing");
            Settle(c);
        }
        MenuClient.PumpFor(0.5);
        Checks.Expect(ParsesAs(path, "Newest" + id % 1000), "save", "locked account file was overwritten with an older copy");
        using (var c = new SecondClient(GameHost, GamePort))
        {
            var r = RawLogin(c, id);
            if (r == null) return;
            Checks.Expect(r.Status == eAuthLoginUserStatus.AuthLoginUserStatus_Success && r.Username == "Newest" + id % 1000, "save",
                $"account file readable again: login gave {r.Status} '{r.Username}' instead of the newest copy");
            Settle(c);
        }
    }

    // The menu reconnects while its old connection is still open, or two menus run at once: both sessions must work on
    // one account object, so neither disconnect writes a stale copy over the other's progress.
    static void TwoMenusSameAccount()
    {
        ulong id = NewSteamId();
        using var a = new SecondClient(GameHost, GamePort);
        if (!a.Login(id, "Twin" + id % 100000)) return;
        using var b = new SecondClient(GameHost, GamePort);
        Settle(a);
        var rb = RawLogin(b, id);
        if (rb == null || !Checks.Expect(rb.Status == eAuthLoginUserStatus.AuthLoginUserStatus_Success, "save", $"second menu login: {rb?.Status}")) return;

        // Concurrent saves from both sessions (each runs on its own server thread): fire all requests, then collect.
        int ma = a.Mark(), mb = b.Mark();
        for (int i = 0; i < 4; i++)
        {
            a.Send(new RequestPlayerAddDeck { DeckName = "FromA" + i, DeckIcon = "" });
            b.Send(new RequestPlayerAddDeck { DeckName = "FromB" + i, DeckIcon = "" });
        }
        MenuClient.WaitUntil(() => { lock (a.Got) lock (b.Got) return a.Got.Skip(ma).Count(p => p is ResponsePlayerAddDeck) >= 4 && b.Got.Skip(mb).Count(p => p is ResponsePlayerAddDeck) >= 4; },
            10, "all deck-add answers on both menus");
        Settle(a); Settle(b);
        b.Dispose();   // b's session saves on disconnect,
        Thread.Sleep(500);
        Settle(a);
        a.Dispose();   // then a's: before, a's own (older) copy overwrote b's decks here
        Thread.Sleep(800);
        string text = File.ReadAllText(Path.Combine(AccountsDir, id + ".json"));
        var missing = Enumerable.Range(0, 4).SelectMany(i => new[] { "FromA" + i, "FromB" + i }).Where(n => !text.Contains("\"" + n + "\"")).ToList();
        Checks.Expect(missing.Count == 0, "save", "two menus on one account lost progress: decks missing from the saved file: " + string.Join(", ", missing));
        try { JsonDocument.Parse(text).Dispose(); }
        catch (Exception ex) { Checks.Fail("save", "account file is not valid JSON after concurrent saves: " + ex.Message); }
    }

    // Garbage on the game port, an oversized length, an HTTP client that never sends: the server keeps serving.
    static void BadPacketsAndIdleHttp()
    {
        try
        {
            using (var raw = new TcpClient(GameHost, GamePort))
            {
                var s = raw.GetStream();
                var junk = RandomNumberGenerator.GetBytes(40);
                s.Write(BitConverter.GetBytes(40u)); s.Write(junk);                  // undecodable packet
                s.Write(BitConverter.GetBytes(0x00FFFFFFu));                          // absurd length: session ends
                s.Flush();
                Thread.Sleep(300);
            }
            var idle = new TcpClient("127.0.0.1", new Uri(MenuClient.HttpBase).Port);   // says nothing at all
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
            {
                Checks.Expect(http.GetStringAsync(MenuClient.HttpBase.TrimEnd('/') + "/status").Result.Trim() == "ONLINE", "robust", "/status after junk");
                var stop = http.GetAsync(MenuClient.HttpBase.TrimEnd('/') + "/omdu/shutdown").Result;
                Checks.Expect((int)stop.StatusCode == 403, "robust", $"GET /omdu/shutdown without the launcher's header must be refused, got {(int)stop.StatusCode}");
            }
            idle.Dispose();
            using var c = new SecondClient(GameHost, GamePort);
            ulong id = NewSteamId();
            c.Login(id, "After" + id % 100000);
            Settle(c);
        }
        catch (Exception ex) { Checks.Fail("robust", "server stopped answering after bad input: " + ex.Message); }
    }
}
