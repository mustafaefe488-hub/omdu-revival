// Sabotage (HeadToHead): links this game world to the other team's world through the game's own
// RCrossServerDataManager (CSDM), the way live servers did.
//
// Live: every Sabotage match ran two dedicated game servers on one machine, one per team. The game's ServerManager
// (RServerManager, dedicated builds only) handed both the same name (HeadToHeadDataName, or GameSessionName for
// LobbyType "MatchmadeSabotage"), and RSingletonManager.PreBeginPlay called InitHeadToHead(name):
//     mCrossServerDataManager = new RCrossServerDataManager; mCrossServerDataManager.Init(name);
// The native Init (vtable +0x260, rva 0xdcdc70; IPC open rva 0xdb3a70) opens a semaphore "Global\<name>_Sema" and a
// page-file mapping named <name>; the first world to create the mapping is side 0, the second (ERROR_ALREADY_EXISTS)
// side 1. From then on the CSDM tick (rva 0xdbb450, run by RSingletonManager's tick in every net mode) exchanges
// both teams' players (3 per side), consumables sent at the other team, rift state, go-break and the end of the game
// (RGameReplicationInfo.TriggerHeadToHeadEndGame: 1 = this world's team won, 2 = it lost).
// With a CSDM: SpitfireGameInfo.SetSurvivalMode sets HeadToHeadMode, ROnslaught.GetHeadToHeadLevel returns
// GRI.SabotageLevel (the onslaught's Sabotage wave blocks instead of the survival ones), and RGameState.PreMatch
// waits until the remote world's players are connected (CheckRemoteReady).
//
// The shipped client build has no ServerManager ("ServerManagerClass is NOT used in this target"), so nothing calls
// InitHeadToHead. This file makes the call itself, right after RSingletonManager.PreBeginPlay returns (it runs from
// SpitfireGameInfo.InitGame, before SetSurvivalMode and PreMatch), with the name from -omduh2h=<name>. GRI.SabotageLevel
// comes from DefaultOfflineHeadToHeadLevel (written by WriteLoadoutIni).
// Nothing here runs without -omduh2h, so every other mode is untouched.
#include "common.h"
#include <cstring>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }
using FnProcessEvent = void(__fastcall*)(void* self, void* fn, void* parms, void* result);

void* s_fnPreBeginPlay = nullptr;   // RSingletonManager.PreBeginPlay
void* s_fnInit = nullptr;           // RSingletonManager.InitHeadToHead(string headToHeadName)
void* s_fnPreMatch = nullptr;       // RGameState.PreMatch.BeginState (diagnostics, late fallback)
bool s_called = false;
bool s_checked = false;
wchar_t s_name[80];                 // InitHeadToHead's FString argument; ProcessEvent does not free parameters

void* ObjProp(void* obj, const char* name)
{
    if (!obj) return nullptr;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "ObjectProperty") return nullptr;
    int off = Rd<int32_t>(p, UE::PropOffset);
    if (off <= 0 || off > 0x10000) return nullptr;
    void* v = SafeRd<void*>(obj, off, nullptr);
    return IsLiveObject(v) ? v : nullptr;
}

int IntProp(void* obj, const char* name, int def)
{
    if (!obj) return def;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "IntProperty") return def;
    int off = Rd<int32_t>(p, UE::PropOffset);
    return off > 0 && off < 0x10000 ? SafeRd<int32_t>(obj, off, def) : def;
}

bool ValidName(const std::wstring& n)
{
    if (n.empty() || n.size() >= sizeof s_name / sizeof s_name[0]) return false;
    for (wchar_t c : n)
        if (!((c >= L'0' && c <= L'9') || (c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z') || c == L'_')) return false;
    return true;
}

void* Csdm(void* singleton) { return ObjProp(singleton, "mCrossServerDataManager"); }

void CallInit(void* singleton, const char* when)
{
    if (s_called) return;
    s_called = true;
    if (!A.processEvent || !s_fnInit) { Log("sabotage: cannot call InitHeadToHead (ProcessEvent %p, function %p)", A.processEvent, s_fnInit); return; }
    if (!singleton || !IsA(singleton, "RSingletonManager")) { Log("sabotage: no RSingletonManager (%p)", singleton); return; }
    if (void* existing = Csdm(singleton)) { Log("sabotage: the world already has a cross-server data manager (%p)", existing); return; }
    int size = Rd<uint16_t>(s_fnInit, UE::FuncParmsSize);
    if (size != (int)sizeof(FString)) { Log("sabotage: InitHeadToHead takes %d parameter bytes, expected %zu; not called", size, sizeof(FString)); return; }
    wcsncpy(s_name, g.h2hName.c_str(), sizeof s_name / sizeof s_name[0] - 1);
    FString arg{s_name, (int32_t)wcslen(s_name) + 1, (int32_t)wcslen(s_name) + 1};
    alignas(16) uint8_t parms[32] = {};
    memcpy(parms, &arg, sizeof arg);
    Log("sabotage: %s: RSingletonManager.InitHeadToHead(\"%s\") (side %d)", when, Narrow(g.h2hName).c_str(), g.side);
    {
        Unguard game;   // game code: the native Init opens the shared memory
        ((FnProcessEvent)A.processEvent)(singleton, s_fnInit, parms, nullptr);
    }
    void* csdm = Csdm(singleton);
    Log("sabotage: cross-server data manager %p%s", csdm, csdm ? "" : " (NOT created: this world plays alone, as survival)");
}

void* FindSingleton()
{
    int n = GObjectCount();
    for (int i = 0; i < n; i++)
    {
        void* o = GObjectAt(i);
        if (!o || NameOf(o).rfind("Default__", 0) == 0 || !IsA(o, "RSingletonManager")) continue;
        return o;
    }
    return nullptr;
}

void OnPreMatch(void* gameState)
{
    if (s_checked) return;
    s_checked = true;
    void* singleton = FindSingleton();
    if (!s_called || !Csdm(singleton))
    {
        // PreBeginPlay was not seen (hook installed too late?): link now. The wave blocks were already chosen without
        // the Sabotage level, but the worlds still exchange players, consumables and the end of the game.
        Log("sabotage: WARNING: no cross-server data manager at PreMatch; linking late");
        s_called = false;
        CallInit(singleton, "PreMatch (late)");
    }
    // GRI: SabotageLevel is what ROnslaught.GetHeadToHeadLevel hands the onslaught when a CSDM exists.
    void* gri = nullptr;
    Guard("sabotage: GRI", [&] {
        for (int i = 0, n = GObjectCount(); i < n && !gri; i++)
        {
            void* o = GObjectAt(i);
            if (o && NameOf(o).rfind("Default__", 0) != 0 && IsA(o, "RGameReplicationInfo")) gri = o;
        }
    });
    int expected = 0;
    EnterCriticalSection(&gMatchLock);
    expected = gMatch.headToHeadLevel;
    LeaveCriticalSection(&gMatchLock);
    Log("sabotage: after PreMatch: CSDM %p, GRI.SabotageLevel %d (server %d), GameEndingWave %d, game state %s", Csdm(singleton),
        IntProp(gri, "SabotageLevel", -1), expected, IntProp(gri, "GameEndingWave", -1), gameState ? ClassNameOf(gameState).c_str() : "?");
}
} // namespace

bool SabotageActive() { return !g.h2hName.empty(); }

void SabotageInstall()
{
    if (!SabotageActive()) return;
    if (!ValidName(g.h2hName)) { Log("sabotage: invalid -omduh2h name '%s'; not linking", Narrow(g.h2hName).c_str()); g.h2hName.clear(); return; }
    Guard("sabotage: find functions", [] {
        s_fnPreBeginPlay = FindObjectByPath("Function", "RSingletonManager.PreBeginPlay");
        s_fnInit = FindObjectByPath("Function", "RSingletonManager.InitHeadToHead");
        s_fnPreMatch = FindObjectByPath("Function", "RGameState.PreMatch.BeginState");
    });
    Log("sabotage: world '%s' side %d: watching RSingletonManager.PreBeginPlay (%p), InitHeadToHead %p, PreMatch.BeginState %p",
        Narrow(g.h2hName).c_str(), g.side, s_fnPreBeginPlay, s_fnInit, s_fnPreMatch);
}

bool SabotageWatches(void* fn) { return fn && SabotageActive() && (fn == s_fnPreBeginPlay || fn == s_fnPreMatch); }

void SabotageOnScriptCall(void* obj, void* fn)
{
    if (fn == s_fnPreBeginPlay)
    {
        Stage st("sabotage: InitHeadToHead");
        Guard("sabotage: InitHeadToHead", [&] { CallInit(obj, "after RSingletonManager.PreBeginPlay"); });
    }
    else if (fn == s_fnPreMatch)
    {
        Stage st("sabotage: PreMatch check");
        Guard("sabotage: PreMatch check", [&] { OnPreMatch(obj); });
    }
}
