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
#include "common.h"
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
} // namespace

void WavesPatchNatives(uint8_t netMode)
{
    if (netMode != 2) { Log("waves: NetMode %u: no local player, native setters left as shipped", netMode); return; }
    void* cls = GriClass();
    if (!cls) { Log("waves: class RGameReplicationInfo not found; natives not patched"); return; }
    for (auto& p : s_patches)
        Guard(p.name, [&] { ApplyPatch(p, cls); });
}

void WavesInstall()
{
    Guard("waves: find PreMatch.BeginState", [] { s_fnPreMatchBegin = FindObjectByPath("Function", "RGameState.PreMatch.BeginState"); });
    Log("waves: watching RGameState.PreMatch.BeginState (%p)", s_fnPreMatchBegin);
}

bool WavesWatches(void* fn) { return fn && fn == s_fnPreMatchBegin; }

void WavesOnScriptCall(void* obj, void* fn)
{
    if (fn != s_fnPreMatchBegin) return;
    Stage st("waves: PreMatch check");
    Guard("waves: PreMatch check", [&] { OnPreMatchDone(obj); });
}
