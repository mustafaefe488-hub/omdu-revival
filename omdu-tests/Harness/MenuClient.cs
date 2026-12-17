using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Xml.Serialization;
using NetworkProtocols;

// Drives the real (copied) client services the way the Unity menu does: Update() on one "main" thread,
// UI delegates on every service set (to recorders, like RSceneMgr does for every page).
public static class MenuClient
{
    public sealed class Ev { public int Seq; public string Name; public object[] Args; }

    private static readonly object EvLock = new();
    private static int _evSeq;
    public static readonly List<Ev> Events = new();
    public static RDBDataConnectionMgr DB;
    public static string HttpBase = Environment.GetEnvironmentVariable("OMDU_HTTP") ?? "http://127.0.0.1:8080";

    public static void Record(string name, object[] args)
    {
        lock (EvLock) Events.Add(new Ev { Seq = ++_evSeq, Name = name, Args = args });
        if (RDebugLog.Verbose) Console.WriteLine($"    [ui] {name}({string.Join(", ", args.Select(a => a?.ToString() ?? "null"))})");
    }

    public static int EvMark() { lock (EvLock) return _evSeq; }

    public static Ev FindEvent(string name, int since)
    {
        lock (EvLock) return Events.LastOrDefault(e => e.Seq > since && e.Name == name);
    }

    public static List<Ev> EventsSince(string name, int since)
    {
        lock (EvLock) return Events.Where(e => e.Seq > since && e.Name == name).ToList();
    }

    // ---- boot: what RGameMgr / RDBDataConnectionMgr.OneTimeSetup do at startup -------------------------------

    public static void Boot()
    {
        var gm = RGameMgr.GetInstance();
        // RGameMgr loads DashboardConfig.xml (RDBGameConfig.Load; its Debug.isDebugBuild branch clears the
        // fixed server address when ServerConfigURL is set, which is the release behaviour reproduced here).
        using (var fs = File.OpenRead(TestEnv.ClientFile("Resources/DashboardConfig.xml")))
            gm.GameConfig = (RDBGameConfig)new XmlSerializer(typeof(RDBGameConfig)).Deserialize(fs);
        if (!string.IsNullOrEmpty(gm.GameConfig.ServerConfigURL))
        {
            gm.GameConfig.ServerIPAddr = string.Empty;
            gm.GameConfig.ServerPort = 0;
            gm.GameConfig.ServerStatusURL = string.Empty;
        }
        var modes = RDBModeConfig.Load(TestEnv.ClientFile("Resources/GameModeConfig.xml"));
        gm.GameMode = modes.ModeList.FirstOrDefault(m => string.Equals(m.Name, gm.GameConfig.GameMode, StringComparison.OrdinalIgnoreCase))
                      ?? modes.ModeList.First();
        gm.PlayerConfig = new RDBPlayerConfig();

        DB = RDBDataConnectionMgr.GetInstance();
        if (DB.DataMap == null || DB.AccountService == null) throw new Exception("client data load failed (OneTimeSetup)");
        HookAllDelegates();
    }

    // Every scene derives from RSceneMgr, which subscribes to (nearly) every service delegate. Recording them all
    // keeps the service code paths identical to the menu (several handlers do nothing unless a delegate is set).
    private static void HookAllDelegates()
    {
        var services = typeof(RDBDataConnectionMgr).GetFields(BindingFlags.Public | BindingFlags.Instance)
            .Where(f => f.Name.EndsWith("Service")).Select(f => (f.Name, Obj: f.GetValue(DB))).Where(x => x.Obj != null);
        var rec = typeof(MenuClient).GetMethod(nameof(Record));
        foreach (var (svcName, svc) in services)
        {
            foreach (var f in svc.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!typeof(Delegate).IsAssignableFrom(f.FieldType)) continue;
                var invoke = f.FieldType.GetMethod("Invoke");
                var ps = invoke.GetParameters().Select(p => Expression.Parameter(p.ParameterType, p.Name)).ToArray();
                Expression body = Expression.Call(rec, Expression.Constant(svcName + "." + f.Name),
                    Expression.NewArrayInit(typeof(object), ps.Select(p => (Expression)Expression.Convert(p, typeof(object)))));
                if (invoke.ReturnType != typeof(void)) body = Expression.Block(body, Expression.Default(invoke.ReturnType));
                var del = Expression.Lambda(f.FieldType, body, ps).Compile();
                f.SetValue(svc, Delegate.Combine((Delegate)f.GetValue(svc), del));
            }
        }
        // Connection-level delegates.
        DB.OnConnectionChanged = s => Record("DB.OnConnectionChanged", new object[] { s });
        DB.OnVersionMismatch = (o, r) => Record("DB.OnVersionMismatch", new object[] { o, r });
    }

    // ---- HTTP front end: RLoginPageMgr.QueryServerConnectionConfigs + QueryServerStatus ----------------------

    public static bool QueryRouterAndStatus()
    {
        var gm = RGameMgr.GetInstance();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        string configUrl = gm.GameConfig.ServerConfigURL;
        // The patched client points ServerConfigURL at our server; keep the client's "{0}" = build version format.
        string url = string.Format(HttpBase.TrimEnd('/') + "/router/pc/{0}", ProtocolVersionHelper.GetBuildVersion());
        Checks.Expect(configUrl != null && configUrl.Contains("{0}"), "http", "DashboardConfig ServerConfigURL has no {0} placeholder");
        string text = http.GetStringAsync(url).Result;
        var info = RDBGameConfig.ServerConnectionInfo.Load(text);
        gm.GameConfig.ConnectionInfo = info;
        if (!Checks.Expect(!string.IsNullOrEmpty(info.ServerIPAddr) && info.ServerPort > 0, "http", $"router XML gave no server address: {text}")) return false;
        if (!Checks.Expect(!string.IsNullOrEmpty(info.ServerStatusURL), "http", "router XML has no ServerStatusURL (client goes Offline)")) return false;
        string status = http.GetStringAsync(info.ServerStatusURL).Result;
        return Checks.Expect(string.Equals("ONLINE", status, StringComparison.InvariantCultureIgnoreCase), "http", $"status URL returned '{status}', client needs exactly ONLINE");
    }

    // ---- main-thread pump -----------------------------------------------------------------------------------

    public static void Pump()
    {
        UnityEngine.Time.Tick();
        DB.Update();
    }

    public static bool WaitUntil(Func<bool> cond, double seconds, string what, bool fail = true)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            Pump();
            if (cond()) return true;
            Thread.Sleep(5);
        }
        Pump();
        if (cond()) return true;
        if (fail) Checks.Fail("timeout", $"waited {seconds}s for: {what}");
        return false;
    }

    public static void PumpFor(double seconds)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) { Pump(); Thread.Sleep(5); }
    }

    public static Ev WaitEvent(string name, int since, double seconds = 10)
    {
        Ev e = null;
        WaitUntil(() => (e = FindEvent(name, since)) != null, seconds, "client event " + name);
        return e;
    }

    public static T WaitMsg<T>(int mark, double seconds = 10, Func<T, bool> pred = null) where T : BotNetMessage
    {
        T found = null;
        WaitUntil(() => (found = TestHooks.ReceivedSince<T>(mark).FirstOrDefault(m => pred == null || pred(m))) != null, seconds, "server message " + typeof(T).Name);
        return found;
    }
}
