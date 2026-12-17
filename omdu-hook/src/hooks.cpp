// Detours: UWorld::Listen (listen/dedicated server), ASpitfireGameInfo::IsPlayerGuidValid (join keys),
// UObject::ProcessInternal (script calls, for results and -omdutrace), plus in-memory script patches.
//
// The UWorld::Listen re-implementation follows trumank/omdu-hook (MIT, Copyright (c) trumank):
// the shipped build stubs UWorld::Listen out (rva 0x7f6540: "call <log>; return TRUE"), so we
// construct the net driver, InitListen, register it, spawn server actors and set WorldInfo.NetMode.
#include "common.h"
#include "MinHook.h"
#include <cstring>
#include <unordered_set>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }
template <class T> void Wr(void* p, int off, T v) { memcpy((uint8_t*)p + off, &v, sizeof v); }

// Engine/driver layout used by the Listen path (same build; from omdu-hook, sanity-checked at runtime).
constexpr int EngineClient = 0x6E0;                 // UEngine::Client (also read by UGameEngine::LoadMap: cmp [r15+6E0h],0)
constexpr int EngineVtSpawnServerActors = 0x310;
constexpr int EngineVtConstructNetDriver = 0x318;
constexpr int WorldNetworkNotify = 0x60;            // FNetworkNotify sub-object of UWorld
constexpr int WorldNetDriver = 0x120;
constexpr int DriverVtInitListen = 0x298;
constexpr int DriverNetObjectNotify = 0x68;         // FNetObjectNotify sub-object of UNetDriver
constexpr int DriverMasterMap = 0x90;
constexpr int PackageMapVtAddNetPackages = 0x290;
constexpr int UrlPort = 0x20, UrlMap = 0x24;        // FURL is 4-byte packed: { FString Protocol @0, Host @0x10; INT Port @0x20; FString Map @0x24 } (crash 2026-12-15 proved 0x28 wrong)

using FnListen = int(__fastcall*)(void* world, void* url, FString* error);
using FnGetWorldInfo = void*(__fastcall*)(void* world, int checkStreaming);
using FnAddItem = int(__fastcall*)(void* arr, void* const* item);
using FnVoidThis = void(__fastcall*)(void* self);
using FnConstruct = void*(__fastcall*)(void* self);
using FnInitListen = int(__fastcall*)(void* driver, void* notify, void* url, FString* error);
using FnGuidValid = int(__fastcall*)(void* self, const FString* guid);
using FnProcessInternal = void(__fastcall*)(void* self, void* frame, void* result);

FnListen oListen;
FnGuidValid oGuidValid;
FnProcessInternal oProcessInternal;

bool InText(const void* p) { return p >= gExe.text && p < gExe.text + gExe.textSize; }

// Virtual function at byte offset off of obj's vtable; nullptr (with a log line) unless it points into .text.
void* VFunc(void* obj, int off, const char* what)
{
    if (!Readable(obj, 8)) { Log("listen: %s: object %p not readable", what, obj); return nullptr; }
    void** vt = Rd<void**>(obj, 0);
    if (!Readable(vt, off + 8)) { Log("listen: %s: vtable %p not readable", what, (void*)vt); return nullptr; }
    void* f = Rd<void*>(vt, off);
    if (!InText(f)) { Log("listen: %s: vtable %p slot %#x -> %p is not in .text", what, (void*)vt, off, f); return nullptr; }
    return f;
}

// Logs the URL handed to Listen and applies the menu's port. Not on trumank/omdu-hook's path, so guarded.
void ListenUrlDiagnostics(void* url)
{
    if (!url) { Log("listen: url is null"); return; }
    bool ok = Guard("listen: read URL", [&] {
        int port = SafeRd<int32_t>(url, UrlPort, -1);
        std::string proto = FStringToUtf8((FString*)((uint8_t*)url + 0x00));
        std::string host = FStringToUtf8((FString*)((uint8_t*)url + 0x10));
        std::string map = FStringToUtf8((FString*)((uint8_t*)url + UrlMap));
        Log("listen: url protocol '%s' host '%s' port %d map '%s'", proto.c_str(), host.c_str(), port, map.c_str());
        if (g.urlPort > 0 && g.urlPort < 65536 && g.urlPort != port && port > 0 && port < 65536)
        {
            Wr<int32_t>(url, UrlPort, g.urlPort);
            Log("listen: port %d -> %d (from the menu URL)", port, g.urlPort);
        }
    });
    if (!ok) Log("listen: URL diagnostics skipped; the default port is used");
}

// UWorld::Listen re-implementation. The steps from ConstructNetDriver to NetMode are the ones
// trumank/omdu-hook runs on this build (offsets above match its asserted struct layouts); only the
// URL logging/port change and the post-listen extras are ours, and those run under Guard().
int __fastcall HkListen(void* world, void* url, FString* error)
{
    Unguard top;
    Stage stage("UWorld::Listen");
    Log("UWorld::Listen called (world %p, url %p, error %p)", world, url, error);
    void* engine = A.gEngine ? *(void**)A.gEngine : nullptr;
    Log("listen: GEngine %p", engine);
    auto construct = engine ? (FnConstruct)VFunc(engine, EngineVtConstructNetDriver, "UEngine::ConstructNetDriver") : nullptr;
    auto spawnServerActors = engine ? (FnVoidThis)VFunc(engine, EngineVtSpawnServerActors, "UEngine::SpawnServerActors") : nullptr;
    Log("listen: ConstructNetDriver %#x, SpawnServerActors %#x", Rva((void*)construct), Rva((void*)spawnServerActors));
    if (!engine || !construct || !spawnServerActors || !Readable(world, WorldNetDriver + 8))
    {
        Log("listen: engine %p / world %p / vtable entries not usable; staying standalone", engine, world);
        return oListen(world, url, error);
    }
    void* existing = Rd<void*>(world, WorldNetDriver);
    Log("listen: world net driver before: %p", existing);
    if (existing)
    {
        Log("listen: world already has a net driver; leaving it alone");
        return oListen(world, url, error);
    }

    ListenUrlDiagnostics(url);

    SetStage("listen: ConstructNetDriver");
    void* driver = construct(engine);
    Log("listen: ConstructNetDriver -> %p", driver);
    if (!driver)
        return oListen(world, url, error);
    auto initListen = (FnInitListen)VFunc(driver, DriverVtInitListen, "UNetDriver::InitListen");
    if (!initListen)
    {
        Log("listen: InitListen not found in driver vtable");
        return oListen(world, url, error);
    }
    Log("listen: InitListen at rva %#x", Rva((void*)initListen));
    Wr<void*>(world, WorldNetDriver, driver);
    FString err = {};
    SetStage("listen: InitListen");
    int ok = initListen(driver, (uint8_t*)world + WorldNetworkNotify, url, &err);
    Log("listen: InitListen -> %d '%s'", ok, FStringToUtf8(&err).c_str());
    if (!ok)
    {
        Wr<void*>(world, WorldNetDriver, nullptr);   // leave the game playable as standalone
        Log("listen: failed; the match runs without network");
        oListen(world, url, error);                  // only destroys the by-value URL copy
        return 0;
    }
    int seekFree = A.gUseSeekFreePackageMap ? *(int32_t*)A.gUseSeekFreePackageMap : 1;
    Log("listen: GUseSeekFreePackageMap = %d", seekFree);
    if (!seekFree)
    {
        SetStage("listen: AddNetPackages");
        void* masterMap = Rd<void*>(driver, DriverMasterMap);
        Log("listen: master map %p", masterMap);
        if (auto add = masterMap ? (FnConstruct)VFunc(masterMap, PackageMapVtAddNetPackages, "UPackageMap::AddNetPackages") : nullptr)
            add(masterMap);
    }
    SetStage("listen: NetObjectNotifies.AddItem");
    void* notify = (uint8_t*)driver + DriverNetObjectNotify;
    int idx = ((FnAddItem)A.addItem)(A.netObjectNotifies, &notify);
    Log("listen: driver registered in UPackage::NetObjectNotifies (index %d, notify %p)", idx, notify);
    SetStage("listen: SpawnServerActors");
    spawnServerActors(engine);
    Log("listen: SpawnServerActors done");

    SetStage("listen: GetWorldInfo / NetMode");
    void* worldInfo = ((FnGetWorldInfo)A.getWorldInfo)(world, 0);
    void* client = Rd<void*>(engine, EngineClient);
    uint8_t mode = client ? 2 /*NM_ListenServer*/ : 1 /*NM_DedicatedServer*/;
    Log("listen: WorldInfo %p, GEngine->Client %p", worldInfo, client);
    if (worldInfo && A.netModeOffset > 0 && A.netModeOffset < 0x2000)
    {
        Log("listen: WorldInfo.NetMode %u -> %u", Rd<uint8_t>(worldInfo, A.netModeOffset), mode);
        Wr<uint8_t>(worldInfo, A.netModeOffset, mode);
    }
    else Log("listen: NetMode NOT set (WorldInfo %p, offset %#x)", worldInfo, A.netModeOffset);
    SetStage("listen: original stub");
    oListen(world, url, error);   // the stub only logs and destroys the by-value URL copy
    Log("listen: server up; post-listen steps");
    NotifyListening();   // friends' games may connect now

    SetStage("listen: post-listen (results hook)");
    Guard("post-listen: results hook", [&] { OnListenServerUp(world); });
    if (g.scriptPatches)
    {
        SetStage("listen: post-listen (script patches)");
        Guard("post-listen: script patches", [&] { ScriptPatchNetModeChecks(mode); });
    }
    if (g.nativePatches)
    {
        SetStage("listen: post-listen (native patches)");
        Guard("post-listen: native patches", [&] { WavesPatchNatives(mode); });
    }
    SetStage(nullptr);
    Log("listen: done, returning TRUE");
    return 1;
}

int __fastcall HkGuidValid(void* self, const FString* guid)
{
    Unguard top;
    std::string s = FStringToUtf8(guid);   // fault-safe
    int orig = oGuidValid(self, guid);
    if (!g.validateGuids) { Log("IsPlayerGuidValid('%s') original=%d -> 1 (validation off)", s.c_str(), orig); return 1; }
    char* end = nullptr;
    long key = strtol(s.c_str(), &end, 10);
    bool numeric = !s.empty() && end && *end == 0;
    bool known = numeric && IsKnownJoinKey((int)key, true);
    int verdict;
    EnterCriticalSection(&gMatchLock);
    bool haveMatch = gMatch.loaded;
    LeaveCriticalSection(&gMatchLock);
    if (!haveMatch) verdict = 1;                         // server unreachable: do not lock friends out
    else verdict = known || g.allowUnknownGuids ? 1 : 0;
    Log("IsPlayerGuidValid('%s') original=%d match=%s known=%d -> %d", s.c_str(), orig, haveMatch ? "yes" : "no", known, verdict);
    return verdict;
}

std::unordered_set<void*> s_traced;
CRITICAL_SECTION s_traceLock;

volatile LONG s_piFaults = 0;

void __fastcall HkProcessInternal(void* self, void* frame, void* result)
{
    Unguard top;   // never let an outer guard span this game -> hook re-entry
    oProcessInternal(self, frame, result);
    // Hot path (every script call): frame is the caller's live FFrame, Node at +0x14 (verified in ProcessEvent).
    void* fn = Rd<void*>(frame, UE::FrameNode);
    if (!fn) return;
    if (g.trace && s_piFaults < 20)
    {
        EnterCriticalSection(&s_traceLock);
        bool first = s_traced.insert(fn).second;
        LeaveCriticalSection(&s_traceLock);
        if (first && !Guard("trace", [&] { Log("trace: %s (on %s)", FullPath(fn).c_str(), ClassNameOf(self).c_str()); }))
            InterlockedIncrement(&s_piFaults);
    }
    if (ResultsWatches(fn)) ResultsOnScriptCall(self, fn, frame, result);   // each guards its own steps
    if (WavesWatches(fn)) WavesOnScriptCall(self, fn);
    if (ScalingWatches(fn)) ScalingOnScriptCall(self, fn);
    if (SabotageWatches(fn)) SabotageOnScriptCall(self, fn);
}

bool Hook(const char* name, void* target, void* detour, void** orig)
{
    if (!target) { Log("hook %s: no target", name); return false; }
    MH_STATUS s = MH_CreateHook(target, detour, orig);
    if (s == MH_OK) s = MH_EnableHook(target);
    Log("hook %s at rva %#x: %s", name, Rva(target), MH_StatusToString(s));
    return s == MH_OK;
}
} // namespace

bool InstallHooks()
{
    InitializeCriticalSection(&s_traceLock);
    if (MH_Initialize() != MH_OK) { Log("MinHook init failed"); return false; }
    bool ok = true;
    if (A.worldListen && A.getWorldInfo && A.gEngine && A.addItem && A.netObjectNotifies)
        ok &= Hook("UWorld::Listen", A.worldListen, (void*)HkListen, (void**)&oListen);
    else
        ok = false, Log("listen server support unavailable (signatures missing)");
    if (g.host || g.dedicated)
        ok &= Hook("IsPlayerGuidValid", A.isPlayerGuidValid, (void*)HkGuidValid, (void**)&oGuidValid);
    return ok;
}

// Called once the server is listening: script-call hook for results (and tracing).
void OnListenServerUp(void* world)
{
    (void)world;
    static bool done = false;
    if (done) return;
    done = true;
    Log("post-listen: resolving runtime addresses (GObjObjects)");
    if (!ResolveRuntime()) { Log("results: runtime addresses missing; no result reporting from the hook"); return; }
    Log("post-listen: %d objects", GObjectCount());
    if (g.reportResults || g.trace || g.waveCheck || g.scalingCheck || g.serverStarRating || SabotageActive())
    {
        ResultsInstall();   // find the watched functions first: the detour only compares pointers
        if (g.waveCheck) WavesInstall();
        if (g.scalingCheck || g.serverStarRating) ScalingInstall();
        SabotageInstall();  // Sabotage worlds only (-omduh2h)
        if (!Hook("UObject::ProcessInternal", A.processInternal, (void*)HkProcessInternal, (void**)&oProcessInternal))
            Log("results: ProcessInternal hook failed; no result reporting from the hook");
    }
    else Log("post-listen: result reporting, wave/scaling checks and trace are off");
}

// Some server-side script was written for offline play only: "if (WorldInfo.NetMode == NM_Standalone)".
// On our listen/dedicated host those branches must run, so the constant in the listed functions is
// changed to the host's NetMode in memory (the .upk on disk is never touched). In-memory UE3 x64 script
// stores object references as 8-byte pointers:
//   9A 38 3A 19 <00|01> <ptr> <skip:2> <NetMode ptr> <size:1> <00|01> <NetMode ptr> 38 3A 24 00 16
void ScriptPatchNetModeChecks(uint8_t newNetMode)
{
    std::vector<std::string> all = g.netModePatchFunctions;
    if (newNetMode == 2) all.insert(all.end(), g.netModePatchListenFunctions.begin(), g.netModePatchListenFunctions.end());
    for (const std::string& path : all)
      Guard(path.c_str(), [&] {
        void* fn = FindObjectByPath("Function", path.c_str());
        if (!fn) { Log("script patch: %s not found", path.c_str()); return; }
        auto* code = Rd<uint8_t*>(fn, UE::StructScript);
        int32_t n = Rd<int32_t>(fn, UE::StructScript + 8);
        if (!code || n <= 0 || n > (1 << 20) || !Readable(code, n)) { Log("script patch: %s has no readable script (%p, %d)", path.c_str(), code, n); return; }
        int patched = 0;
        for (int32_t i = 0; i + 38 <= n; i++)
        {
            uint8_t* c = code + i;
            if (c[0] != 0x9A || c[1] != 0x38 || c[2] != 0x3A || c[3] != 0x19 || c[4] > 1) continue;
            if (c[24] > 1 || c[33] != 0x38 || c[34] != 0x3A || c[35] != 0x24 || c[36] != 0x00 || c[37] != 0x16) continue;
            void* field = Rd<void*>(c, 15);
            void* member = Rd<void*>(c, 25);
            if (field != member || !IsLiveObject(field) || NameOf(field) != "NetMode") continue;
            c[36] = newNetMode;
            patched++;
        }
        Log("script patch: %s: %d NetMode==NM_Standalone check(s) -> %u", path.c_str(), patched, newNetMode);
      });
}
