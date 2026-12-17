// Minimal stand-ins for client MonoBehaviours / Unity singletons that the ported services touch.
using NetworkProtocols;
// Behaviour that matters for the server contract (lookups, null handling) stays in the real client code.
using System;
using System.Collections.Generic;
using System.IO;

public static class TestEnv
{
    public static string ClientDataPath = Environment.GetEnvironmentVariable("OMDU_CLIENT_DATA")
        ?? "/mnt/user-data/uploads/SteamLibrary--steamapps--common--OrcsMustDieUnchained/Dashboard/Bin/SpitfireDashboard_Data";
    public static string ClientFile(string rel) => Path.Combine(ClientDataPath, rel.Replace('\\', '/'));

    // server_key.xml written by the server on first start (run-tests.sh points here).
    public static string ServerKeyPath = Environment.GetEnvironmentVariable("OMDU_SERVER_KEY") ?? "server_key.xml";

    // What the installer does to Assembly-CSharp.dll: swap the 512-char base64 modulus, same length, nothing else.
    public static string PatchPublicKey(string original)
    {
        var xml = System.Xml.Linq.XDocument.Parse(File.ReadAllText(ServerKeyPath));
        string modulus = xml.Root.Element("Modulus").Value.Trim();
        int a = original.IndexOf("<Modulus>") + 9, b = original.IndexOf("</Modulus>");
        string oldMod = original.Substring(a, b - a);
        if (modulus.Length != oldMod.Length) throw new Exception($"server modulus is {modulus.Length} chars, client literal needs {oldMod.Length}: the installer patch would fail");
        if (xml.Root.Element("Exponent").Value.Trim() != "AQAB") throw new Exception("server exponent is not AQAB; the installer only patches the modulus");
        return original.Substring(0, a) + modulus + original.Substring(b);
    }
}

public class RGameMgr
{
    public static RGameMgr Instance;
    public RDBGameConfig GameConfig;
    public RDBGameMode GameMode;
    public RDBPlayerConfig PlayerConfig;
    public string CurrentUserName;
    private readonly Dictionary<Type, object> _components = new();
    public static RGameMgr GetInstance() => Instance ??= new RGameMgr();
    public T GetComponent<T>() where T : class, new()
    {
        lock (_components)
        {
            if (!_components.TryGetValue(typeof(T), out var c)) _components[typeof(T)] = c = new T();
            return (T)c;
        }
    }
    public void Reset() { }
    public System.ComponentModel.ISynchronizeInvoke SynchronizingObject => null;
    public string GetUnrealGameLanguage() => "INT";
    public string GetUnrealGameRegion() => "US";
    public void ShowFriendsPanel() { }
}

public class RAlertMgr
{
    public static readonly List<RAlertRequest> Requested = new();
    private static readonly RAlertMgr _inst = new();
    public static RAlertMgr GetInstance() => _inst;
    public void RequestAlert(RAlertRequest r) { lock (Requested) Requested.Add(r); }
}

public class UICBTemplate { public string name = string.Empty; }

public class Localization
{
    public static Localization instance = new();
    public string Get(string key) => key;
    public static string Localize(string key) => key;
    public bool Exists(string key) => true;
}

namespace Steamworks
{
    public static class SteamApps { public static string GetCurrentGameLanguage() => "english"; }
    public static class SteamUtils { public static string GetSteamUILanguage() => "english"; }
    public static class SteamFriends { public static void ActivateGameOverlayToWebPage(string url) { } }
}

public class RCampaignPageState
{
    public RCampaignType CurrentCampaignTab;
    public bool SabotageUnlockedNotification;
    public void SetNewBucketUnlocked(ulong bucket) { }
    public void PostNotification(RCampaignType type, RCampaignPageNotification.CampaignNotificationType n, ulong id) { }
}
public class RPlayerProfilePageState { public RPlayerProfilePageMgr.ePlayerPageTabs CurrentTab; public object CurrentAchievementFilter; public ulong AchievementToShow; }
public class RPlayerProfilePageMgr { public enum ePlayerPageTabs { None, Overview, Guild, Feats, CommunityEvents } }
public class RNavPanel2 { public static RNavPanel2 GetInstance() => null; public eSceneID CurrentScene; public void NavigateTo(eSceneID s, bool delayFade = false, bool allowSuspend = true) { } public void ShowFriendsPanel() { } }
public static class SteamManager { public static bool Initialized => false; public static string ConvertSteamLangToRobotLangCode(string s) => "en"; }
public static class TrayIcon { public static void FocusWindow() { } public static bool IsWindowMinimized() => false; public static UnityEngine.Resolution GetCurrentMonitorResolution() => default; }
public static class NGUIText { public static string StripTextStyleTags(string s) => s; }
public class UIPartyItem { public static int ActivatingPartyIndex; }
public class UIButton { public static Action onAnyClick; }
public static class EventDelegate { public static void Add(object list, Action cb, bool oneShot = false) { } }

public class RDBPlayerConfig
{
    public string Language = "en";
    public bool ShowOnlineFriendAlerts = true;
    public bool ProfanityFilterEnabled = true;
    public bool KeepAcctName;
    public string SavedAcctName = string.Empty;
    public int LastSeenPatchNotes = 1;
    public string LocalizeUrl(string url) => url;
}

public static class GameClient
{
    public static Action<System.Diagnostics.Process, RGameMgr> OnGameStarting;
    public static Action OnGameClosed;
    public static Action<string> OnGameStatus;
    public static IPCPipeHandler GamePipe;
}
