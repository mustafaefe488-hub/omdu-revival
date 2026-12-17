// Mode parameters of the live dedicated server, re-applied on our listen-server host after RGameState.PreMatch.BeginState.
//
// Live, RGameState.PreMatch.BeginState took the RServerManager branch (re/uc RGameState.uc):
//   gameRep.SetStarRatingInfo(serverMgr.StarSystemDisabled, serverMgr.NormalParTime, serverMgr.EndlessWaveRatingThresholds)
//   singleMan.KeystoneManager.SetKeystoneModifiers(serverMgr.KeystoneModifiers)
//   singleMan.KeystoneManager.SetGRIKeystoneList(gameRep)
//   gameRep.SetKeystoneInformation(KeystoneTier, KeystoneBucketNameLocKey, KeystoneAttemptsRemaining, KeystoneAttemptsAllowed) ...
// Our host has no ServerManager, so the offline branch runs instead:
//   gameRep.SetStarRatingInfo(false, 300, [0,0,0,0,0])   -> every map's par-time star is 300 s and Endless always rates
//                                                          5 stars (GetSurvivalStarRating counts thresholds <= waves cleared)
//   (no keystone modifiers)                              -> KeystoneManager stays empty: URKeystoneManager::SetKeystoneModifiers
//                                                          (rva 0xe0bcf0) is what calls GRI.SetKeystoneMode(true) (vtable
//                                                          +0x918) once a modifier resolved, so without it a Chaos Trial has
//                                                          no keystone mode at all: no modifiers, no tier scaling of minions
//                                                          (game.IsKeystoneMode / game.KeystoneTier in the stat expressions),
//                                                          no keystone HUD.
//   gameRep.SetKeystoneInformation(DefaultOffline*)       -> handled by the ini (match.cpp WriteLoadoutIni)
// Here the hook makes the two missing calls with the server's values (/match/config "modes", server MatchModes.cs):
//   - SetStarRatingInfo through ProcessEvent (script function);
//   - the native URKeystoneManager::SetKeystoneModifiers(TArray<FString>&) through the KeystoneManager's vtable slot that the
//     script thunk execSetKeystoneModifiers itself calls (read from the thunk's code at runtime, 0x290 in the known build),
//     then SetGRIKeystoneList(GRI) through ProcessEvent, exactly like the serverMgr branch.
// The native only reads the array (FName per entry -> RGameTypeManager template lookup), so the array may be ours.
#include "common.h"
#include <cstring>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }
using FnProcessEvent = void(__fastcall*)(void* self, void* fn, void* parms, void* result);

bool s_keystoneDone = false;

void* PropOf(void* obj, const char* name, const char* type, int* off)
{
    if (!obj) return nullptr;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || (type && ClassNameOf(p) != type)) return nullptr;
    int o = Rd<int32_t>(p, UE::PropOffset);
    if (o <= 0 || o > 0x10000) return nullptr;
    *off = o;
    return p;
}

int IntProp(void* obj, const char* name, int def)
{
    int off = 0;
    return PropOf(obj, name, "IntProperty", &off) ? SafeRd<int32_t>(obj, off, def) : def;
}

void* ObjectProp(void* obj, const char* name)
{
    int off = 0;
    if (!PropOf(obj, name, nullptr, &off)) return nullptr;
    void* v = SafeRd<void*>(obj, off, nullptr);
    return IsLiveObject(v) ? v : nullptr;
}

// Offset of a parameter of a script function (in its parms block), checked against its type; -1 if missing.
int ParmOffset(void* fn, const char* name, const char* type, int minDim = 1)
{
    void* p = FindProperty(fn, name);
    if (!p || ClassNameOf(p) != type) return -1;
    if (!(Rd<uint64_t>(p, UE::PropFlags) & UE::CPF_Parm)) return -1;
    if (Rd<int32_t>(p, UE::PropArrayDim) < minDim) return -1;
    int off = Rd<int32_t>(p, UE::PropOffset);
    int size = Rd<uint16_t>(fn, UE::FuncParmsSize);
    return off >= 0 && off < size ? off : -1;
}

// Script (non-native) function of obj's class by path, with a parms block that fits 'cap' bytes.
void* ScriptFunction(const char* path, int cap)
{
    void* fn = FindObjectByPath("Function", path);
    if (!fn) { Log("modes: %s not found", path); return nullptr; }
    if (Rd<uint32_t>(fn, UE::FuncFlags) & 0x400 /*FUNC_Native*/) { Log("modes: %s is native; not called", path); return nullptr; }
    int size = Rd<uint16_t>(fn, UE::FuncParmsSize);
    if (size <= 0 || size > cap) { Log("modes: %s has a %d-byte parms block; not called", path, size); return nullptr; }
    return fn;
}

void CallEvent(void* obj, void* fn, void* parms)
{
    Unguard game;   // game code: its faults are its own
    ((FnProcessEvent)A.processEvent)(obj, fn, parms, nullptr);
}

bool InText(const void* p) { return p >= gExe.text && p < gExe.text + gExe.textSize; }

// ---------------------------------------------------------------- stars

void ApplyStarRating(void* gri, const ModeInfo& m)
{
    bool anyThreshold = false;
    for (int t : m.endlessThresholds) anyThreshold |= t > 0;
    int curPar = IntProp(gri, "ParTimeForStar", -1);
    if (m.parTime <= 0 && !anyThreshold && !m.starSystemDisabled)
    {
        Log("modes: star rating: the server has no par time or Endless thresholds for this map; game values kept (par %d s)", curPar);
        return;
    }
    if (!A.processEvent) { Log("modes: star rating: no ProcessEvent; not applied"); return; }
    void* fn = ScriptFunction("RGameReplicationInfo.SetStarRatingInfo", 256);
    if (!fn) return;
    int oDis = ParmOffset(fn, "disableStarRating", "BoolProperty");
    int oPar = ParmOffset(fn, "normalTime", "IntProperty");
    int oTh = ParmOffset(fn, "waveRatingThresholds", "IntProperty", 5);
    if (oDis < 0 || oPar < 0 || oTh < 0)
    {
        Log("modes: SetStarRatingInfo parameters not as expected (%d/%d/%d); not called", oDis, oPar, oTh);
        return;
    }
    alignas(16) uint8_t parms[256] = {};
    uint32_t dis = m.starSystemDisabled ? 1 : 0;   // a bool parameter is a 32-bit field with bit mask 1
    int par = m.parTime > 0 ? m.parTime : (curPar > 0 ? curPar : 300);
    memcpy(parms + oDis, &dis, 4);
    memcpy(parms + oPar, &par, 4);
    memcpy(parms + oTh, m.endlessThresholds, sizeof m.endlessThresholds);
    CallEvent(gri, fn, parms);

    float th[5] = {};
    int offTh = 0;
    if (PropOf(gri, "EndlessWaveRatingThresholds", "FloatProperty", &offTh))
        for (int i = 0; i < 5; i++) th[i] = SafeRd<float>(gri, offTh + 4 * i, -1.f);
    Log("modes: SetStarRatingInfo(%s, %d, [%d,%d,%d,%d,%d]) -> GRI.ParTimeForStar %d (was %d), EndlessWaveRatingThresholds %g/%g/%g/%g/%g",
        dis ? "true" : "false", par, m.endlessThresholds[0], m.endlessThresholds[1], m.endlessThresholds[2], m.endlessThresholds[3],
        m.endlessThresholds[4], IntProp(gri, "ParTimeForStar", -1), curPar, th[0], th[1], th[2], th[3], th[4]);
}

// ---------------------------------------------------------------- keystones

std::string PackagePath(void* obj)
{
    std::string s = NameOf(obj);
    int guard = 0;
    for (void* o = Rd<void*>(obj, UE::ObjOuter); o && guard < 16; o = Rd<void*>(o, UE::ObjOuter), guard++) s = NameOf(o) + "." + s;
    return s;
}

bool IsKindOf(void* obj, void* cls)
{
    int guard = 0;
    for (void* c = Rd<void*>(obj, UE::ObjClass); c && guard < 64; c = Rd<void*>(c, UE::StructSuper), guard++)
        if (c == cls) return true;
    return false;
}

// The template names to pass: the server's, or the path of a loaded RKeystoneModifier with the same Group.Name if the
// package part differs. Loaded modifiers are logged (diagnostics for the template naming).
std::vector<std::string> ResolveModifierNames(const std::vector<std::string>& want)
{
    std::vector<std::string> loaded;
    if (void* cls = FindObjectByPath("Class", "RKeystoneModifier"))
    {
        int n = GObjectCount();
        for (int i = 0; i < n; i++)
        {
            void* o = GObjectAt(i);
            if (!o || o == cls || !IsKindOf(o, cls)) continue;
            std::string p = PackagePath(o);
            if (p.find("Default__") != std::string::npos) continue;
            loaded.push_back(p);
        }
    }
    else Log("modes: class RKeystoneModifier not found");
    std::string sample;
    for (size_t i = 0; i < loaded.size() && i < 4; i++) sample += (i ? ", " : "") + loaded[i];
    Log("modes: %zu RKeystoneModifier object(s) loaded%s%s", loaded.size(), loaded.empty() ? "" : ", e.g. ", sample.c_str());

    std::vector<std::string> out;
    for (auto& w : want)
    {
        std::string use = w;
        bool exact = false;
        for (auto& l : loaded) exact |= _stricmp(l.c_str(), w.c_str()) == 0;
        if (!exact && !loaded.empty())
        {
            size_t dot = w.find('.');
            std::string tail = dot == std::string::npos ? w : w.substr(dot);   // ".Group.Name"
            for (auto& l : loaded)
                if (l.size() > tail.size() && _stricmp(l.c_str() + l.size() - tail.size(), tail.c_str()) == 0) { use = l; break; }
        }
        Log("modes:   modifier %s%s%s", w.c_str(), exact ? " (loaded)" : use != w ? " -> " : loaded.empty() ? "" : " (not loaded; the game looks it up itself)",
            use != w ? use.c_str() : "");
        out.push_back(use);
    }
    return out;
}

// Vtable slot of URKeystoneManager::SetKeystoneModifiers, read from the script thunk execSetKeystoneModifiers:
//   mov rax,[rsi]; mov rdx,rdi; mov rcx,rsi; call qword ptr [rax+slot]   (48 8B 06 48 8B D7 48 8B CE FF 90 <slot:4>)
int SetModifiersSlot(void* ufn)
{
    uint8_t* thunk = Rd<uint8_t*>(ufn, UE::FuncPtr);
    if (!InText(thunk)) { Log("modes: execSetKeystoneModifiers %p is outside SpitfireGame.exe code", (void*)thunk); return -1; }
    static const uint8_t pat[] = {0x48, 0x8B, 0x06, 0x48, 0x8B, 0xD7, 0x48, 0x8B, 0xCE, 0xFF, 0x90};
    uint8_t code[0x100];
    if (!SafeCopy(code, thunk, sizeof code)) return -1;
    for (size_t i = 0; i + sizeof pat + 4 <= sizeof code; i++)
        if (!memcmp(code + i, pat, sizeof pat))
        {
            int slot = Rd<int32_t>(code, (int)(i + sizeof pat));
            Log("modes: execSetKeystoneModifiers at rva %#x calls vtable +%#x", Rva(thunk), slot);
            return slot > 0 && slot < 0x2000 && slot % 8 == 0 ? slot : -1;
        }
    Log("modes: execSetKeystoneModifiers at rva %#x: virtual call not found", Rva(thunk));
    return -1;
}

void ApplyKeystone(void* wi, void* gri, const ModeInfo& m)
{
    if (!m.keystone) return;
    if (s_keystoneDone) { Log("modes: keystone modifiers already applied in this process"); return; }
    if (m.keystoneModifiers.empty()) { Log("modes: Chaos Trial without modifiers: nothing to apply"); return; }
    void* sm = ObjectProp(wi, "GameSingletonManager");
    void* km = sm ? ObjectProp(sm, "KeystoneManager") : nullptr;
    if (!km || !IsA(km, "RKeystoneManager")) { Log("modes: no KeystoneManager (singleton manager %p, manager %p); modifiers not applied", sm, km); return; }
    int offProto = 0;
    bool haveProto = PropOf(km, "ProtoModifiers", "ArrayProperty", &offProto) != nullptr;
    int before = haveProto ? SafeRd<int32_t>(km, offProto + 8, -1) : -1;
    if (before > 0) { Log("modes: KeystoneManager already has %d modifier(s); left as is", before); s_keystoneDone = true; return; }

    void* ufn = FindObjectByPath("Function", "RKeystoneManager.SetKeystoneModifiers");
    if (!ufn || !(Rd<uint32_t>(ufn, UE::FuncFlags) & 0x400)) { Log("modes: native RKeystoneManager.SetKeystoneModifiers not found"); return; }
    int slot = SetModifiersSlot(ufn);
    void** vt = SafeRd<void**>(km, 0, nullptr);
    void* target = slot > 0 && vt ? SafeRd<void*>(vt, slot, nullptr) : nullptr;
    if (!InText(target)) { Log("modes: SetKeystoneModifiers vtable entry %p (slot %#x) not in game code; not called", target, slot); return; }

    std::vector<std::string> names = ResolveModifierNames(m.keystoneModifiers);
    std::vector<std::wstring> wide;
    for (auto& n : names) wide.push_back(Widen(n));
    std::vector<FString> items(wide.size());
    for (size_t i = 0; i < wide.size(); i++)
    {
        items[i].data = &wide[i][0];   // NUL-terminated (std::wstring keeps one past size)
        items[i].num = items[i].max = (int32_t)wide[i].size() + 1;
    }
    TArray<FString> list{items.data(), (int32_t)items.size(), (int32_t)items.size()};
    Log("modes: URKeystoneManager::SetKeystoneModifiers (rva %#x) with %d modifier(s)", Rva(target), list.num);
    s_keystoneDone = true;
    {
        Unguard game;
        ((void(__fastcall*)(void*, TArray<FString>*))target)(km, &list);
    }
    int after = haveProto ? SafeRd<int32_t>(km, offProto + 8, -1) : -1;
    // KeystoneMode: bit 0x8000 of the dword at +0x720 (URGameReplicationInfo::SetKeystoneMode, waves.cpp)
    int offMode = 0;
    bool keystoneMode = PropOf(gri, "KeystoneMode", "BoolProperty", &offMode) && offMode == 0x720 && (SafeRd<uint32_t>(gri, 0x720, 0) & 0x8000);
    Log("modes: KeystoneManager now has %d modifier(s) (of %d sent); GRI.KeystoneMode %s", after, list.num, keystoneMode ? "on" : "off");

    if (!A.processEvent) return;
    void* fn = ScriptFunction("RKeystoneManager.SetGRIKeystoneList", 64);
    int oGri = fn ? ParmOffset(fn, "rgri", "ObjectProperty") : -1;
    if (oGri < 0) { Log("modes: SetGRIKeystoneList not callable; GRI modifier list (HUD) not filled"); return; }
    alignas(16) uint8_t parms[64] = {};
    memcpy(parms + oGri, &gri, sizeof gri);
    CallEvent(km, fn, parms);
    Log("modes: SetGRIKeystoneList done");
}
} // namespace

void ModesApply(void* wi, void* gri)
{
    ModeInfo m;
    EnterCriticalSection(&gMatchLock);
    bool loaded = gMatch.loaded;
    m = gMatch.modes;
    LeaveCriticalSection(&gMatchLock);
    if (!loaded || !m.loaded) { Log("modes: the server sent no mode parameters; the game keeps its offline values"); return; }
    Stage st("modes: after PreMatch");
    Guard("modes: star rating", [&] { ApplyStarRating(gri, m); });
    Guard("modes: keystone", [&] { ApplyKeystone(wi, gri, m); });
    if (m.keystone)
    {
        int offTier = 0;
        float tier = PropOf(gri, "KeystoneTier", "FloatProperty", &offTier) ? SafeRd<float>(gri, offTier, -1.f) : -1.f;
        Log("modes: GRI keystone information (ini -> SetKeystoneInformation): tier %g (server %d), lives %d/%d (server %d/%d), SuggestedLevel %d",
            tier, m.keystoneTier, IntProp(gri, "KeystoneAttemptsRemaining", -1), IntProp(gri, "KeystoneAttemptsAllowed", -1),
            m.attemptsRemaining, m.attemptsAllowed, IntProp(gri, "SuggestedLevel", -1));
    }
}
