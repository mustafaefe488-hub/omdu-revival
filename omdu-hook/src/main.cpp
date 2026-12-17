// omdu-hook entry point: proxy X3DAudio1_7.dll, command line handling, startup sequence.
//
// Load path: SpitfireGame.exe statically imports X3DAudio1_7.dll (X3DAudioInitialize, X3DAudioCalculate).
// Windows looks in the exe's folder first, so Binaries\Win64\X3DAudio1_7.dll (this DLL) is loaded before
// WinMain runs; the two exports forward to the real System32 copy (or X3DAudio1_7_orig.dll next to the exe).
#include "common.h"
#include <cwctype>
#include <cstring>

Settings g;

// ---------------------------------------------------------------- X3DAudio forwarding

static HMODULE s_realX3D;
static INIT_ONCE s_x3dOnce = INIT_ONCE_STATIC_INIT;

static BOOL CALLBACK LoadRealX3D(PINIT_ONCE, PVOID, PVOID*)
{
    wchar_t sys[MAX_PATH];
    UINT n = GetSystemDirectoryW(sys, MAX_PATH);
    std::wstring path = std::wstring(sys, n) + L"\\X3DAudio1_7.dll";
    s_realX3D = LoadLibraryW(path.c_str());
    if (!s_realX3D) s_realX3D = LoadLibraryW((g.exeDir + L"X3DAudio1_7_orig.dll").c_str());
    Log("x3daudio: real DLL %s", s_realX3D ? "loaded" : "NOT FOUND (3D audio disabled)");
    return TRUE;
}

static FARPROC RealX3D(const char* name)
{
    InitOnceExecuteOnce(&s_x3dOnce, LoadRealX3D, nullptr, nullptr);
    return s_realX3D ? GetProcAddress(s_realX3D, name) : nullptr;
}

// X3DAudio 1.7 (DirectX June 2010): both functions return void.
extern "C" __declspec(dllexport) void X3DAudioInitialize(UINT32 speakerChannelMask, float speedOfSound, void* instance)
{
    using Fn = void(WINAPI*)(UINT32, float, void*);
    if (auto f = (Fn)(void*)RealX3D("X3DAudioInitialize")) f(speakerChannelMask, speedOfSound, instance);
}

extern "C" __declspec(dllexport) void X3DAudioCalculate(const void* instance, const void* listener, const void* emitter, UINT32 flags, void* dsp)
{
    using Fn = void(WINAPI*)(const void*, const void*, const void*, UINT32, void*);
    if (auto f = (Fn)(void*)RealX3D("X3DAudioCalculate")) f(instance, listener, emitter, flags, dsp);
}

// ---------------------------------------------------------------- command line

struct Token { size_t begin, end; std::wstring text; };

static std::vector<Token> Tokenize(const std::wstring& s)
{
    std::vector<Token> out;
    size_t i = 0;
    while (i < s.size())
    {
        while (i < s.size() && iswspace(s[i])) i++;
        if (i >= s.size()) break;
        Token t{i, i, L""};
        bool q = false;
        while (i < s.size() && (q || !iswspace(s[i])))
        {
            if (s[i] == L'"') q = !q;
            else t.text += s[i];
            i++;
        }
        t.end = i;
        out.push_back(t);
    }
    return out;
}

static bool StartsWithI(const std::wstring& s, const wchar_t* p)
{
    size_t n = wcslen(p);
    return s.size() >= n && _wcsnicmp(s.c_str(), p, n) == 0;
}

static std::wstring After(const std::wstring& s, const wchar_t* p) { return s.substr(wcslen(p)); }

static std::wstring s_newCmdLine;

static LPWSTR WINAPI HkGetCommandLineW() { return &s_newCmdLine[0]; }

static void ParseCommandLine()
{
    g.originalCmdLine = GetCommandLineW();
    auto toks = Tokenize(g.originalCmdLine);
    size_t urlTok = 0;
    for (size_t i = 1; i < toks.size(); i++)
    {
        const std::wstring& t = toks[i].text;
        if (StartsWithI(t, L"-omduhost") && t.size() == 9) g.host = true;
        else if (StartsWithI(t, L"-omduhookoff")) g.off = true;
        else if (StartsWithI(t, L"-omdutrace")) g.trace = true;
        else if (StartsWithI(t, L"-omdumatch=")) g.matchId = After(t, L"-omdumatch=");
        else if (StartsWithI(t, L"-omdumap=")) g.map = After(t, L"-omdumap=");
        else if (StartsWithI(t, L"-omdumode=")) g.mode = _wtoi(After(t, L"-omdumode=").c_str());
        else if (StartsWithI(t, L"-omduplayers=")) g.players = _wtoi(After(t, L"-omduplayers=").c_str());
        else if (StartsWithI(t, L"-omduresults=")) g.serverBase = After(t, L"-omduresults=");
        else if (StartsWithI(t, L"-omduh2h=")) g.h2hName = After(t, L"-omduh2h=");
        else if (StartsWithI(t, L"-omduside=")) g.side = _wtoi(After(t, L"-omduside=").c_str());
        else if (StartsWithI(t, L"--net_mode=")) g.netMode = After(t, L"--net_mode=");
        else if (i == 1 && _wcsicmp(t.c_str(), L"server") == 0) g.dedicated = true;
        else if (!urlTok && !t.empty() && t[0] != L'-') urlTok = i;
    }
    if (_wcsicmp(g.netMode.c_str(), L"DedicatedServer") == 0) g.dedicated = true;
    if (g.players < 1) g.players = 1;
    if (urlTok)
    {
        g.url = toks[urlTok].text;
        std::wstring hostPart = g.url.substr(0, g.url.find(L'?'));
        size_t colon = hostPart.rfind(L':');
        if (colon != std::wstring::npos && colon > 1)   // not a drive letter
        {
            g.urlHost = hostPart.substr(0, colon);
            g.urlPort = _wtoi(hostPart.substr(colon + 1).c_str());
        }
        size_t k = 0;
        std::wstring lower = g.url;
        for (auto& c : lower) c = towlower(c);
        if ((k = lower.find(L"?port=")) != std::wstring::npos && g.urlPort == 0)
            g.urlPort = _wtoi(g.url.c_str() + k + 6);   // dedicated: "<map>?...?Port=P"
        if ((k = lower.find(L"?playerguid=")) != std::wstring::npos)
        {
            size_t b = k + 12, e = g.url.find(L'?', b);
            g.playerGuid = g.url.substr(b, e == std::wstring::npos ? std::wstring::npos : e - b);
        }
    }

    // Host: "127.0.0.1:P?PlayerGUID=N" -> "<map>?listen?PlayerReadyCount=<humans>?PlayerGUID=N".
    // The -omdu switches are dropped from the rewritten line (only the hook reads them).
    if (g.host && g.rewriteUrl && urlTok && !g.map.empty() && g.urlPort > 0)
    {
        std::wstring url = g.map + L"?listen?PlayerReadyCount=" + std::to_wstring(g.players);
        if (!g.playerGuid.empty()) url += L"?PlayerGUID=" + g.playerGuid;
        std::wstring out = g.originalCmdLine.substr(0, toks[0].end);
        for (size_t i = 1; i < toks.size(); i++)
        {
            if (StartsWithI(toks[i].text, L"-omdu")) continue;
            out += L" ";
            out += i == urlTok ? url : g.originalCmdLine.substr(toks[i].begin, toks[i].end - toks[i].begin);
        }
        s_newCmdLine = out;
    }
}

// Replace the exe's KERNEL32!GetCommandLineW import (UE3's WinMain at rva 0xd11460 reads the command line
// through it) and, when it fits, rewrite the process command line buffer in place as well.
static void ApplyCommandLine()
{
    if (s_newCmdLine.empty()) return;
    s_newCmdLine.reserve(s_newCmdLine.size() + 1);
    Log("cmdline: %s", Narrow(g.originalCmdLine).c_str());
    Log("cmdline: -> %s", Narrow(s_newCmdLine).c_str());

    auto* base = (uint8_t*)GetModuleHandleW(nullptr);
    auto* nt = (IMAGE_NT_HEADERS64*)(base + ((IMAGE_DOS_HEADER*)base)->e_lfanew);
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    int patched = 0;
    for (auto* d = (IMAGE_IMPORT_DESCRIPTOR*)(base + dir.VirtualAddress); dir.VirtualAddress && d->Name; d++)
    {
        if (_stricmp((char*)(base + d->Name), "KERNEL32.dll") != 0 || !d->OriginalFirstThunk) continue;
        auto* names = (IMAGE_THUNK_DATA64*)(base + d->OriginalFirstThunk);
        auto* iat = (IMAGE_THUNK_DATA64*)(base + d->FirstThunk);
        for (; names->u1.AddressOfData; names++, iat++)
        {
            if (IMAGE_SNAP_BY_ORDINAL64(names->u1.Ordinal)) continue;
            auto* ibn = (IMAGE_IMPORT_BY_NAME*)(base + names->u1.AddressOfData);
            if (strcmp((char*)ibn->Name, "GetCommandLineW") != 0) continue;
            DWORD old;
            if (!VirtualProtect(&iat->u1.Function, 8, PAGE_READWRITE, &old))
            {
                Log("cmdline: VirtualProtect on the import table failed (%lu)", GetLastError());
                continue;   // writing a read-only page would crash the game here
            }
            iat->u1.Function = (ULONGLONG)&HkGetCommandLineW;
            VirtualProtect(&iat->u1.Function, 8, old, &old);
            patched++;
        }
    }
    Log("cmdline: GetCommandLineW import patched (%d)", patched);

    // In-place: the buffer GetCommandLineW returns for every other module.
    LPWSTR live = GetCommandLineW();
    size_t cap = wcslen(live);
    if (s_newCmdLine.size() <= cap)
    {
        memcpy(live, s_newCmdLine.c_str(), (s_newCmdLine.size() + 1) * sizeof(wchar_t));
        Log("cmdline: process command line rewritten in place");
    }
}

// ---------------------------------------------------------------- settings file

static void LoadSettingsFile()
{
    std::wstring f = g.exeDir + L"omdu_hook.ini";
    if (GetFileAttributesW(f.c_str()) == INVALID_FILE_ATTRIBUTES) return;
    auto b = [&](const wchar_t* key, bool& v) { v = GetPrivateProfileIntW(L"Hook", key, v ? 1 : 0, f.c_str()) != 0; };
    b(L"RewriteUrl", g.rewriteUrl);
    b(L"WriteIni", g.writeIni);
    b(L"ValidateGuids", g.validateGuids);
    b(L"AllowUnknownGuids", g.allowUnknownGuids);
    b(L"ScriptPatches", g.scriptPatches);
    b(L"ReportResults", g.reportResults);
    b(L"NativePatches", g.nativePatches);
    b(L"WaveCheck", g.waveCheck);
    b(L"ScalingCheck", g.scalingCheck);
    b(L"ServerStarRating", g.serverStarRating);
    b(L"Trace", g.trace);
    g.humanTeamIndex = GetPrivateProfileIntW(L"Hook", L"HumanTeam", g.humanTeamIndex, f.c_str());
    wchar_t buf[4096];
    if (GetPrivateProfileStringW(L"Hook", L"ServerUrl", L"", buf, 4096, f.c_str()) && buf[0]) g.serverBase = buf;
    auto list = [&](const wchar_t* key, std::vector<std::string>& out) {
        if (!GetPrivateProfileStringW(L"Hook", key, L"\x01", buf, 4096, f.c_str()) || buf[0] == 1) return;
        out.clear();
        std::string s = Narrow(buf);
        size_t p = 0;
        while (p <= s.size())
        {
            size_t c = s.find(',', p);
            std::string item = s.substr(p, c == std::string::npos ? std::string::npos : c - p);
            while (!item.empty() && item.front() == ' ') item.erase(0, 1);
            while (!item.empty() && item.back() == ' ') item.pop_back();
            if (!item.empty()) out.push_back(item);
            if (c == std::string::npos) break;
            p = c + 1;
        }
    };
    list(L"NetModePatchFunctions", g.netModePatchFunctions);
    list(L"NetModePatchListenFunctions", g.netModePatchListenFunctions);
    Log("settings: read %s", Narrow(f).c_str());
}

// ---------------------------------------------------------------- startup

// Runs on the main thread after the loader finished (APC delivered before the exe's entry point),
// so no loader lock: HTTP and file writes are fine here and still happen before the engine reads its ini files.
static void CALLBACK InitApc(ULONG_PTR)
{
    // Scanning only reads the exe image; on an unexpected build a bad read must cost the hook, not the game:
    // a fault here leaves every address unset, so nothing below hooks anything.
    bool addrOk = false;
    if (!Guard("startup: address scan", [&] {
            ScanInit();
            Log("exe: base %p, PE timestamp %#x%s", gExe.base, gExe.timeDateStamp, gExe.timeDateStamp == 0x5AAB0049 ? " (known build)" : " (UNKNOWN build: relying on signatures)");
            addrOk = ResolveAddresses();
        }))
    {
        A = Addresses{};
        addrOk = false;
    }
    if (!addrOk) Log("warning: some required addresses were not found; listen server support is disabled");

    bool serverSide = g.host || g.dedicated;
    if (serverSide && !g.matchId.empty() && !g.serverBase.empty())
    {
        if (FetchMatch(3) && g.writeIni) WriteLoadoutIni();
        if (g.reportResults) HeartbeatStart();
    }
    InstallHooks();
    Log("init done (%s)", g.host ? "host" : g.dedicated ? "dedicated server" : "client/standalone");
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID)
{
    if (reason != DLL_PROCESS_ATTACH) return TRUE;
    DisableThreadLibraryCalls(inst);

    wchar_t path[MAX_PATH * 2];
    DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH * 2);
    std::wstring exe(path, n);
    g.exeDir = exe.substr(0, exe.find_last_of(L"\\/") + 1);
    // Only the game itself is hooked. Any other program that happens to load this DLL from Binaries\Win64 only gets
    // the X3DAudio forwarding (signatures and offsets are for SpitfireGame.exe).
    if (_wcsnicmp(exe.c_str() + g.exeDir.size(), L"SpitfireGame", 12) != 0) return TRUE;
    // ...\Binaries\Win64\ -> ...\ (game root)
    std::wstring root = g.exeDir.substr(0, g.exeDir.size() - 1);
    for (int i = 0; i < 2; i++) root = root.substr(0, root.find_last_of(L"\\/"));
    g.gameRoot = root + L"\\";
    g.netModePatchFunctions = {
        "RPlayerReplicationInfo.PurchaseWeaverUpgrade",   // weaver upgrade menu closes after buying
        "RGameState.PreMatch.BeginState",                 // map game overrides: trap cap, starting coin, aggro
        "RGameReplicationInfo.SetStarRatingInfo",         // par time
        "RGameReplicationInfo.SetStartingRiftPoints",     // rift points
        "RGameReplicationInfo.UpdateScoreValues",         // score
    };
    // Listen host only: "if (NetMode == NM_Standalone) RunReplicatedEvent(X)". Offline the game plays the property's
    // repnotify for its local player itself; live every player was a client and got it by replication. The listen host
    // is a local player that receives no replication, so it needs the same local event. A dedicated server has no local
    // player and keeps the shipped code. (re/uc; each function has exactly one such check, verified in the .upk.)
    g.netModePatchListenFunctions = {
        "RGameReplicationInfo.SetOnGoBreak",              // mOnGoBreak: build-phase / go-break HUD state
        "RGameReplicationInfo.TeamContributionScoreEvent",// TeamContributionScores
        "RGameReplicationInfo.TriggerSuddenDeath",        // mSuddenDeath, RiftPoints (Sabotage)
        "RGameReplicationInfo.LaunchAssembledWave",       // mWaitingForEnd (cross-server H2H end)
        "RPlayerReplicationInfo.SetInitialSpazThreshold", // SpazJuiceThreshold (spaz meter)
        "RPawn.SetShieldPercentage",                      // mShieldPercentage (shield bar)
        "RPawn.SetStealthType",                           // CurStealthType (stealth visuals)
        "RRift.UpdateWaveMaskIndices",                    // SpawningWaveMaskIndex / Next...: rift next-wave preview
        "RRift.SetLockOnSlot",                            // PendingWaveIsLocked
        "RObjectiveTurnIn.SetTurnInHolder",               // TurnInHolder
        "RObjectiveTurnIn.DetermineAndSetTurnInLocation", // TurnInLocation
        "RResourcePickup.PostBeginPlay",                  // SpawnTime (pickup lifetime FX)
        "RLightningCloud.DoLightning",                    // LastLightningHitLocations (lightning FX)
        "RTrapEnvironment.EnviroSpawnActor",              // RobotLightingChannels of the spawned grenade
        "RTrapShootableFirePot.PostBeginPlay",            // InStandalone: the pot plays its own particle events
    };

    LogInit(inst);
    GuardInit(inst);
    Log("omdu-hook %s %s loaded into %s", __DATE__, __TIME__, Narrow(exe).c_str());
    LoadSettingsFile();
    ParseCommandLine();
    LoadSettingsFile();   // ServerUrl in the file wins over -omduresults
    Log("args: host=%d dedicated=%d net_mode=%s match=%s map=%s mode=%d players=%d guid=%s url=%s server=%s h2h=%s side=%d",
        g.host, g.dedicated, Narrow(g.netMode).c_str(), Narrow(g.matchId).c_str(), Narrow(g.map).c_str(), g.mode, g.players,
        Narrow(g.playerGuid).c_str(), Narrow(g.url).c_str(), Narrow(g.serverBase).c_str(), Narrow(g.h2hName).c_str(), g.side);
    if (g.off) { Log("-omduhookoff: doing nothing"); return TRUE; }
    InitializeCriticalSection(&gMatchLock);
    ApplyCommandLine();
    if (!QueueUserAPC(InitApc, GetCurrentThread(), 0)) Log("QueueUserAPC failed (%lu)", GetLastError());
    return TRUE;
}
