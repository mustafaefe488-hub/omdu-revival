// Wave count (GRI.GameEndingWave) on the listen-server host.
//
// Live OMDU only ever ran dedicated servers: every player was a network client and got GameEndingWave by
// replication, whose repnotify fires ReplicatedEvent('GameEndingWave') -> the HUD's OnGRIUpdated handlers
// (score bar "wave 1/6": native RGFxData_Score handler, rva 0xe11bb0; Tab info screen RGFxMenu_PlayerInfoScreen).
// Offline the game imitates that itself, but only for NM_Standalone: the native
//   URGameReplicationInfo::SetGameEndingWave (rva 0xe996c0, GRI vtable +0x928):
//     mov rax,[rcx+140h] (WorldInfo); mov [rcx+8BCh],edx (GameEndingWave); mov rdi,rcx
//     cmp byte [rax+638h],0 (NetMode == NM_Standalone?); jne skip; ... call [vtable+2A0h] (RunReplicatedEvent)
// Our host runs as NM_ListenServer (2), so the event never fires on the host. RGameState.PreMatch.BeginState sets the
// real value (SetOnslaughtInfo -> PrimaryOnslaught.GetGameEndingWave(), e.g. The Baths level 1 = 6) on the first
// tick, after the HUD was built from the class default (30): the host's HUD keeps showing 30 waves although the
// game itself ends after wave 6 (friends' games, clients, show 6). Project Rechained lists the same symptom as a known
// issue ("Host player wave count at top of screen is wrong").
// SetKeystoneMode (rva 0xe99640) has the identical Standalone-only check. Script setters of the same kind are handled
// by ScriptPatchNetModeChecks (hooks.cpp).
//
// Fix: in those two natives the check becomes "NetMode != NM_DedicatedServer" (cmp imm 0 -> 1, jne -> je), so the host
// gets the same local event a standalone game gets. A dedicated server (no local player) keeps the original code.
// Check: after PreMatch.BeginState the wave setup is logged next to the server's expected final wave; if the game
// left GameEndingWave at its class default, the server's value is applied through the same native setter.
//
// "Wave N+1" callout after the last wave (host only, intermittent).
// When the last wave is cleared, ROnslaught.ShouldStartNextWave lets the next wave assemble at once and
// RGameReplicationInfo.LaunchAssembledWave (script) runs, in this order, in ONE server tick:
//   WaveCount++ (e.g. 6 -> 7); RunReplicatedEvent('WaveCount'); ... WaveCount > GameEndingWave -> ForceWinGame
//   -> GameOverManGameOver -> GameEnded -> RGameState GotoState('ShuttingDown') -> GRI.SetGameState(3) (CurGameState)
// The local 'WaveCount' event goes to the native URGameReplicationInfo::ReplicatedEvent (rva 0xebfa21): WaveCount !=
// LastReplicatedWaveCount and SurvivalMode -> vtable +0xA48 = URGameReplicationInfo::GiveSurvivalWaveNotification
// (rva 0xe9d3b0), which runs RPlayerController.GiveSurvivalWaveNotification for each local player. That script plays
// the top-centre "Wave <WaveCount>" callout (type 19) unless CurGameState > SGS_InGame (inPostgame) or sudden death.
// Live, every player was a network client: WaveCount=7 and CurGameState=3 arrive in the same bunch, the properties
// are applied before the repnotify runs, so inPostgame is already true and no callout plays. On our listen host the
// local event runs synchronously BEFORE ForceWinGame, CurGameState is still InGame, and "Wave 7" pops up while the
// victory sequence starts (whether it is noticed depends on the callout queue / victory camera: "sometimes").
// (The score bar itself cannot show 7/6: spitfire_score.swf Scoreboard.GetWaveCountText shows min(current, final).)
// Fix: detour GiveSurvivalWaveNotification on the listen host; when WaveCount > GameEndingWave > 0 (no tutorial, no
// sudden death: exactly LaunchAssembledWave's game-over condition) and CurGameState is still InGame, skip it, which is
// what a live client saw. Every other wave callout is passed through unchanged.
#include "common.h"
#include "MinHook.h"
#include <cstring>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }

struct NativePatch
{
    const char* name;
    const char* sig;      // function start
    int cmp;              // offset of "80 B8 <NetMode offset:4> 00" in sig, followed by "75 <rel8>"
    const char* prop;     // GRI property the function writes (offset cross-checked at runtime)
    int propOffset;
    uint8_t* fn = nullptr;
    bool applied = false;
};

NativePatch s_patches[] = {
    // push rdi; sub rsp,20h; mov rax,[rcx+140h]; mov [rcx+8BCh],edx; mov rdi,rcx; cmp byte [rax+NetMode],0; jne
    {"URGameReplicationInfo::SetGameEndingWave",
     "40 57 48 83 EC 20 48 8B 81 40 01 00 00 89 91 BC 08 00 00 48 8B F9 80 B8 ?? ?? ?? ?? 00 75", 22, "GameEndingWave", 0x8BC},
    // push rdi; sub rsp,20h; and [rcx+720h],FFFF7FFFh; mov rax,[rcx+140h]; and edx,1; shl edx,0Fh; mov rdi,rcx;
    // or [rcx+720h],edx; cmp byte [rax+NetMode],0; jne
    {"URGameReplicationInfo::SetKeystoneMode",
     "40 57 48 83 EC 20 81 A1 20 07 00 00 FF 7F FF FF 48 8B 81 40 01 00 00 83 E2 01 C1 E2 0F 48 8B F9 09 91 20 07 00 00 80 B8 ?? ?? ?? ?? 00 75", 38,
     "KeystoneMode", 0x720},
};
NativePatch& SetGameEndingWavePatch() { return s_patches[0]; }

void* s_fnPreMatchBegin = nullptr;
void* s_fnInGameBegin = nullptr;
void* s_fnGameOver = nullptr;

void* GriClass()
{
    return FindObjectByPath("Class", "RGameReplicationInfo");
}

int PropOffset(void* cls, const char* name)
{
    void* p = cls ? FindProperty(cls, name) : nullptr;
    return p ? Rd<int32_t>(p, UE::PropOffset) : -1;
}

bool WriteCode(uint8_t* at, const uint8_t* bytes, size_t n)
{
    DWORD old = 0;
    if (!VirtualProtect(at, n, PAGE_EXECUTE_READWRITE, &old)) { Log("waves: VirtualProtect failed (%lu)", GetLastError()); return false; }
    memcpy(at, bytes, n);
    DWORD tmp = 0;
    VirtualProtect(at, n, old, &tmp);
    FlushInstructionCache(GetCurrentProcess(), at, n);
    return true;
}

void ApplyPatch(NativePatch& p, void* griClass)
{
    p.fn = FindUniquePattern(p.name, p.sig);
    if (!p.fn) { Log("waves: %s: signature not found; host HUD keeps the Standalone-only behaviour", p.name); return; }
    uint8_t* c = p.fn + p.cmp;
    int32_t disp = Rd<int32_t>(c, 2);
    uint8_t rel = c[8];
    if (c[0] != 0x80 || c[1] != 0xB8 || c[6] != 0x00 || c[7] != 0x75)
    {
        Log("waves: %s at rva %#x: unexpected bytes at the NetMode check; not patched", p.name, Rva(p.fn));
        return;
    }
    if (disp != A.netModeOffset)
    {
        Log("waves: %s: compares offset %#x, WorldInfo.NetMode is %#x; not patched", p.name, disp, A.netModeOffset);
        return;
    }
    // The skipped block must be the RunReplicatedEvent call: call qword ptr [rbx+2A0h] (FF 93 A0 02 00 00).
    bool sawEvent = false;
    for (int i = 0; i + 6 <= rel; i++)
        if (!memcmp(c + 9 + i, "\xFF\x93\xA0\x02\x00\x00", 6)) sawEvent = true;
    if (!sawEvent) { Log("waves: %s: skipped block has no RunReplicatedEvent call; not patched", p.name); return; }
    int off = PropOffset(griClass, p.prop);
    if (off != p.propOffset)
    {
        Log("waves: %s: RGameReplicationInfo.%s is at %#x, the code writes %#x; not patched", p.name, p.prop, off, p.propOffset);
        return;
    }
    // cmp byte [rax+NetMode],0 ; jne skip   ->   cmp byte [rax+NetMode],1 ; je skip   (fire unless dedicated)
    const uint8_t now[2] = {0x01, 0x74};
    if (!WriteCode(c + 6, now, 2)) return;
    p.applied = true;
    Log("waves: %s at rva %#x: local ReplicatedEvent now fires on a listen server too (NetMode==Standalone -> NetMode!=Dedicated)",
        p.name, Rva(p.fn));
}

void* WorldInfoNow()
{
    if (!A.gWorld || !A.getWorldInfo) return nullptr;
    void* world = *(void**)A.gWorld;
    if (!world) return nullptr;
    using FnGetWorldInfo = void*(__fastcall*)(void* world, int checkStreaming);
    Unguard game;
    return ((FnGetWorldInfo)A.getWorldInfo)(world, 0);
}

void* ObjectProp(void* obj, const char* name)
{
    if (!obj) return nullptr;
    int off = PropOffset(Rd<void*>(obj, UE::ObjClass), name);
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

std::string StrProp(void* obj, const char* name)
{
    if (!obj) return {};
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "StrProperty") return {};
    int off = Rd<int32_t>(p, UE::PropOffset);
    return off > 0 && off < 0x10000 ? FStringToUtf8((const FString*)((uint8_t*)obj + off)) : std::string();
}

// Byte offset of fn in obj's vtable (searched, not assumed), or -1.
int VtableSlotOf(void* obj, void* fn)
{
    void** vt = SafeRd<void**>(obj, 0, nullptr);
    if (!vt || !fn) return -1;
    for (int i = 0; i < 0x600; i++)
    {
        void* e = SafeRd<void*>(vt, i * 8, nullptr);
        if (!e) return -1;
        if (e == fn) return i * 8;
    }
    return -1;
}

void OnPreMatchDone(void* gameState)
{
    (void)gameState;
    void* wi = WorldInfoNow();
    void* gri = ObjectProp(wi, "GRI");
    if (!gri || !IsA(gri, "RGameReplicationInfo")) { Log("waves: PreMatch done but no RGameReplicationInfo (WorldInfo %p, GRI %p)", wi, gri); return; }
    ModesApply(wi, gri);   // par time / Endless stars / Chaos Trial modifiers of the live ServerManager (modes.cpp)
    std::string cls = ClassNameOf(gri);
    void* cdo = FindObjectByPath(cls.c_str(), ("Default__" + cls).c_str());
    int def = cdo ? IntProp(cdo, "GameEndingWave", 30) : 30;
    int wave = IntProp(gri, "GameEndingWave", -999);
    int level = IntProp(gri, "SuggestedLevel", -1);
    int diff = IntProp(gri, "MapDifficulty", -1);
    std::string wc = StrProp(gri, "WeeklyChallenge");
    void* ons = ObjectProp(gri, "PrimaryOnslaught");
    EnterCriticalSection(&gMatchLock);
    int expected = gMatch.loaded ? gMatch.gameEndingWave : -1;
    LeaveCriticalSection(&gMatchLock);
    uint8_t netMode = wi && A.netModeOffset > 0 ? SafeRd<uint8_t>(wi, A.netModeOffset, 0xFF) : 0xFF;
    Log("waves: after PreMatch: GameEndingWave %d (class default %d, server expects %d), SuggestedLevel %d, MapDifficulty %d%s, "
        "WeeklyChallenge '%s', PrimaryOnslaught %s, NetMode %u, host HUD notify patch %s",
        wave, def, expected, level, diff, diff == 5 ? " (endless)" : "", wc.c_str(), ons ? ClassNameOf(ons).c_str() : "none", netMode,
        SetGameEndingWavePatch().applied ? "applied" : "NOT applied");
    if (wave == -999) return;

    if (wave != def)
    {
        if (expected > 0 && wave != expected)
            Log("waves: MISMATCH: the game computed %d waves, the server's map table says %d; keeping the game's value", wave, expected);
        else Log("waves: final wave %d set by the game itself%s", wave, wave == 0 ? " (no final wave: endless)" : "");
        return;
    }
    // Still the class default: SetOnslaughtInfo ran without a primary onslaught (or nothing set it).
    if (expected <= 0 || expected == def)
    {
        Log("waves: GameEndingWave is still the class default %d and the server has no other value; left as is", def);
        return;
    }
    NativePatch& p = SetGameEndingWavePatch();
    int slot = VtableSlotOf(gri, p.fn);
    if (slot != 0x928)
    {
        Log("waves: GameEndingWave is still the default %d; fallback impossible (SetGameEndingWave %p at vtable slot %#x, want 0x928)",
            def, (void*)p.fn, slot);
        return;
    }
    Log("waves: GameEndingWave is still the default %d; setting the server's %d through SetGameEndingWave (vtable +%#x)", def, expected, slot);
    {
        Unguard game;
        ((void(__fastcall*)(void*, int))p.fn)(gri, expected);
    }
    Log("waves: GameEndingWave now %d%s", IntProp(gri, "GameEndingWave", -999),
        p.applied || netMode != 2 ? "" : " (host HUD not notified: patch not applied)");
}

// ---------------------------------------------------------------- end-of-game wave callout (see header)
using FnGriVoid = void(__fastcall*)(void* gri);
FnGriVoid oGiveSurvivalWaveNotification = nullptr;
uint8_t* s_giveFn = nullptr;
int s_boolMask = -1;   // offset of UBoolProperty::BitMask (learned from two GRI bools with known bits)
int s_lastCalloutWave = -1;

// SurvivalMode = bit 0x4000 and KeystoneMode = bit 0x8000 of the GRI dword at +0x720 (the natives test them directly:
// rva 0xebfa7e, SetKeystoneMode above), so the property whose dword holds 0x4000 / 0x8000 is UBoolProperty::BitMask.
bool LearnBoolMask(void* griClass)
{
    if (s_boolMask > 0) return true;
    void* sp = FindProperty(griClass, "SurvivalMode");
    void* kp = FindProperty(griClass, "KeystoneMode");
    if (!sp || !kp || Rd<int32_t>(sp, UE::PropOffset) != 0x720 || Rd<int32_t>(kp, UE::PropOffset) != 0x720) return false;
    for (int o = 0x90; o < 0x100; o += 4)
        if (SafeRd<uint32_t>(sp, o, 0) == 0x4000 && SafeRd<uint32_t>(kp, o, 0) == 0x8000) { s_boolMask = o; break; }
    return s_boolMask > 0;
}

int BoolProp(void* obj, const char* name)   // 1/0, -1 unknown
{
    if (!obj || s_boolMask <= 0) return -1;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "BoolProperty") return -1;
    uint32_t mask = SafeRd<uint32_t>(p, s_boolMask, 0);
    int off = Rd<int32_t>(p, UE::PropOffset);
    if (!mask || (mask & (mask - 1)) || off <= 0 || off > 0x10000) return -1;
    return (SafeRd<uint32_t>(obj, off, 0) & mask) ? 1 : 0;
}

int ByteProp(void* obj, const char* name, int def)
{
    if (!obj) return def;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "ByteProperty") return def;
    int off = Rd<int32_t>(p, UE::PropOffset);
    return off > 0 && off < 0x10000 ? SafeRd<uint8_t>(obj, off, (uint8_t)def) : def;
}

// True when this callout is the one LaunchAssembledWave triggers right before it ends the game.
bool IsGameOverCallout(void* gri)
{
    int wave = IntProp(gri, "WaveCount", -1);
    int last = IntProp(gri, "GameEndingWave", -1);
    int state = ByteProp(gri, "CurGameState", -1);
    int sudden = BoolProp(gri, "mSuddenDeath");
    int tutorial = BoolProp(gri, "TutorialMode");
    bool suppress = last > 0 && wave > last && state == 2 /*SGS_InGame*/ && sudden == 0 && tutorial == 0;
    if (suppress)
        Log("waves: 'Wave %d' callout NOT shown: WaveCount %d > GameEndingWave %d, the game ends in this tick "
            "(CurGameState %d -> ShuttingDown); live clients got both together and showed no callout", wave, wave, last, state);
    else if (wave != s_lastCalloutWave)
        Log("waves: wave callout for WaveCount %d (GameEndingWave %d, CurGameState %d, sudden death %d, tutorial %d) passed through",
            wave, last, state, sudden, tutorial);
    s_lastCalloutWave = wave;
    return suppress;
}

void __fastcall HkGiveSurvivalWaveNotification(void* gri)
{
    Unguard top;   // entered from game code
    bool skip = false;
    Guard("waves: wave callout check", [&] { skip = IsGameOverCallout(gri); });
    if (skip) return;
    oGiveSurvivalWaveNotification(gri);
}

// push/sub rsp,28h; test dword [rcx+720h],4000h (SurvivalMode); je; mov rax,[GEngine]; ... movsxd r12,[rax+6F0h] (GamePlayers.Num)
const char* kGiveSurvivalWaveNotificationSig =
    "48 83 EC 28 F7 81 20 07 00 00 00 40 00 00 0F 84 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 89 6C 24 38 48 89 7C 24 48 33 ED "
    "4C 89 64 24 20 4C 63 A0 F0 06 00 00";

void InstallCalloutHook(void* griClass)
{
    const char* name = "URGameReplicationInfo::GiveSurvivalWaveNotification";
    if (!LearnBoolMask(griClass)) { Log("waves: %s: UBoolProperty::BitMask not learned; end-of-game callout left as shipped", name); return; }
    s_giveFn = FindUniquePattern(name, kGiveSurvivalWaveNotificationSig);
    if (!s_giveFn) { Log("waves: %s: signature not found; end-of-game 'Wave N+1' callout left as shipped", name); return; }
    // The virtual the 'WaveCount' event calls must be this function: GRI default object's vtable +0xA48.
    void* cdo = FindObjectByPath("RGameReplicationInfo", "Default__RGameReplicationInfo");
    int slot = cdo ? VtableSlotOf(cdo, s_giveFn) : -1;
    if (slot != 0xA48)
    {
        Log("waves: %s at rva %#x is at GRI vtable slot %#x (want 0xa48); not hooked", name, Rva(s_giveFn), slot);
        return;
    }
    MH_STATUS st = MH_CreateHook(s_giveFn, (void*)HkGiveSurvivalWaveNotification, (void**)&oGiveSurvivalWaveNotification);
    if (st == MH_OK) st = MH_EnableHook(s_giveFn);
    Log("waves: hook %s at rva %#x (vtable +0xa48): %s; the callout of the wave after the last one is skipped on this host",
        name, Rva(s_giveFn), MH_StatusToString(st));
}

// ---------------------------------------------------------------- breakable props: diagnostics only
// Walking into pots/crates broke them live. Path found in the exe (no NetMode test on it):
//   URPhysicsObjectsManager tick (rva 0xeb5570, reached through RFXManager::Tick 0xfeaaa0 once RFXManager.CurrentState
//   (+0x274) is 2) -> rva 0xeb1480: sphere check (r=256, flags 4) at the LOCAL player's RPawnPlayer location
//   -> hit processing rva 0xeb0c60: RKActor -> 0xec5e40 (NumHitsToDestroy--, Soft: destroy), FracturedStaticMeshActor
//   -> break. RKActors are destroyed at PostBeginPlay only on NM_DedicatedServer (rva 0xec8c94) and kept only when
//   the system setting RobotPhysicsQuality > 1 (rva 0xec5da6). This snapshot shows which of these holds on the host.
struct ClassSet { void* rk = nullptr; void* fsma = nullptr; };

bool ClassIsA(void* cls, void* target)
{
    for (int i = 0; cls && i < 32; i++, cls = SafeRd<void*>(cls, UE::StructSuper, nullptr))
        if (cls == target) return true;
    return false;
}

int* RobotPhysicsQualityPtr()
{
    static int* s_ptr = (int*)-1;
    if (s_ptr != (int*)-1) return s_ptr;
    s_ptr = nullptr;
    // FSystemSettings table in .data: { const wchar_t* name; int* value; ... }
    uint8_t* str = FindWideString(L"RobotPhysicsQuality");
    if (!str || !gExe.data) return nullptr;
    for (uint8_t* p = gExe.data; p + 16 <= gExe.data + gExe.dataSize; p += 8)
        if (Rd<uint8_t*>(p, 0) == str)
        {
            uint8_t* v = Rd<uint8_t*>(p, 8);
            if (v >= gExe.data && v + 4 <= gExe.data + gExe.dataSize) s_ptr = (int*)v;
            break;
        }
    return s_ptr;
}

int ArrayNum(void* obj, const char* name)
{
    if (!obj) return -1;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || ClassNameOf(p) != "ArrayProperty") return -1;
    int off = Rd<int32_t>(p, UE::PropOffset);
    return off > 0 && off < 0x10000 ? SafeRd<int32_t>(obj, off + 8, -1) : -1;
}

void BreakablesSnapshot(const char* when)
{
    int* q = RobotPhysicsQualityPtr();
    int quality = q ? SafeRd<int32_t>(q, 0, -999) : -999;
    void* wi = WorldInfoNow();
    void* fx = ObjectProp(wi, "FXManager");
    int fxState = ByteProp(fx, "CurrentState", -1);   // RFXManager.CurrentState: 2 = managers ticking (RFXManager::Tick 0xfeaaa0)
    void* phys = nullptr;
    if (fx)
    {
        void* p = FindProperty(Rd<void*>(fx, UE::ObjClass), "FXManagersList");
        int off = p ? Rd<int32_t>(p, UE::PropOffset) : -1;
        if (off > 0 && off < 0x10000)
        {
            void** data = SafeRd<void**>(fx, off, nullptr);
            int n = SafeRd<int32_t>(fx, off + 8, 0);
            for (int i = 0; data && i < n && i < 32; i++)
            {
                void* m = SafeRd<void*>(data, i * 8, nullptr);
                if (IsLiveObject(m) && ClassNameOf(m) == "RPhysicsObjectsManager") { phys = m; break; }
            }
        }
    }
    ClassSet c;
    c.rk = FindObjectByPath("Class", "RKActor");
    c.fsma = FindObjectByPath("Class", "FracturedStaticMeshActor");
    int rk = 0, rkHidden = 0, rkSoft = 0, fs = 0, fsHidden = 0;
    int n = GObjectCount();
    for (int i = 0; i < n; i++)
    {
        void* o = GObjectAt(i);
        if (!o) continue;
        void* cls = SafeRd<void*>(o, UE::ObjClass, nullptr);
        bool isRk = c.rk && ClassIsA(cls, c.rk), isFs = c.fsma && ClassIsA(cls, c.fsma);
        if (!isRk && !isFs) continue;
        if (NameOf(o).rfind("Default__", 0) == 0) continue;
        bool gone = BoolProp(o, "bDeleteMe") == 1 || BoolProp(o, "bHidden") == 1;
        if (isRk) { rk++; rkHidden += gone; rkSoft += ByteProp(o, "MyRKActorType", -1) == 0; }
        else { fs++; fsHidden += gone; }
    }
    Log("breakables: %s: RobotPhysicsQuality %d%s, WorldInfo.FXManager %s (load state %d%s), RPhysicsObjectsManager %s "
        "(pushable %d, cloth %d, delayed traces %d); RKActor %d (soft %d, broken/hidden %d), FracturedStaticMeshActor %d (hidden %d)",
        when, quality, quality == -999 ? " (not found)" : quality <= 1 ? " (<=1: RKActors are removed, no prop physics)" : "",
        fx ? ClassNameOf(fx).c_str() : "none", fxState,
        fxState == 2 ? " FX_Ticking" : fxState == 0 ? " FX_WaitingForLevelsToLoad: managers NOT ticking" : fxState == 1 ? " FX_Initializing" : "",
        phys ? "found" : "none", ArrayNum(phys, "PushableActorList"), ArrayNum(phys, "ClothActorList"), ArrayNum(phys, "DelayedTraces"),
        rk, rkSoft, rkHidden, fs, fsHidden);
}
} // namespace

void WavesPatchNatives(uint8_t netMode)
{
    if (netMode != 2) { Log("waves: NetMode %u: no local player, native setters left as shipped", netMode); return; }
    void* cls = GriClass();
    if (!cls) { Log("waves: class RGameReplicationInfo not found; natives not patched"); return; }
    for (auto& p : s_patches)
        Guard(p.name, [&] { ApplyPatch(p, cls); });
    Guard("waves: end-of-game callout hook", [&] { InstallCalloutHook(cls); });
}

void WavesInstall()
{
    Guard("waves: find PreMatch.BeginState", [] { s_fnPreMatchBegin = FindObjectByPath("Function", "RGameState.PreMatch.BeginState"); });
    Guard("waves: find InGame.BeginState / GameOverManGameOver", [] {
        s_fnInGameBegin = FindObjectByPath("Function", "RGameState.InGame.BeginState");
        s_fnGameOver = FindObjectByPath("Function", "RGameReplicationInfo.GameOverManGameOver");
    });
    Log("waves: watching RGameState.PreMatch.BeginState (%p); breakables snapshot at InGame.BeginState (%p) and GameOverManGameOver (%p)",
        s_fnPreMatchBegin, s_fnInGameBegin, s_fnGameOver);
}

bool WavesWatches(void* fn) { return fn && (fn == s_fnPreMatchBegin || fn == s_fnInGameBegin || fn == s_fnGameOver); }

void WavesOnScriptCall(void* obj, void* fn)
{
    if (fn == s_fnPreMatchBegin)
    {
        Stage st("waves: PreMatch check");
        Guard("waves: PreMatch check", [&] { OnPreMatchDone(obj); });
    }
    else if (fn == s_fnInGameBegin || fn == s_fnGameOver)
    {
        Stage st("breakables: snapshot");
        Guard("breakables: snapshot", [&] { BreakablesSnapshot(fn == s_fnInGameBegin ? "match start" : "game over"); });
    }
}
