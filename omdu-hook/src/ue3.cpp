// Address resolution (signatures / string anchors) and a small UE3 object model reader.
// All RVAs in comments were verified against the staged SpitfireGame.exe (PE timestamp 0x5AAB0049,
// Steam manifest 4932913164832566208); tools/verify_sigs.py re-checks them against any exe.
#include "common.h"
#include <cstring>
#include <unordered_map>

Addresses A;

template <class T> static T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }

// ---------------------------------------------------------------- static addresses

static void LogAddr(const char* what, const void* p, uint32_t expectRva)
{
    if (!p) Log("addr: %-26s NOT FOUND (known build: rva %#x)", what, expectRva);
    else Log("addr: %-26s rva %#x%s", what, Rva(p), Rva(p) == expectRva ? "" : "  (differs from known build)");
}

// Every match of a NUL-terminated wide string in .rdata.
static std::vector<uint8_t*> AllWide(const wchar_t* s)
{
    std::vector<uint8_t*> out;
    size_t n = (wcslen(s) + 1) * 2;
    for (uint8_t* p = gExe.rdata; p + n <= gExe.rdata + gExe.rdataSize; p += 2)
        if (!memcmp(p, s, n) && (p == gExe.rdata || (p[-1] == 0 && p[-2] == 0))) out.push_back(p);
    return out;
}

bool ResolveAddresses()
{
    // UGameEngine::LoadMap (rva 0x4e9ed0) holds most of what the listen-server path needs:
    //   xor edx,edx; mov rcx,rax; call UWorld::GetWorldInfo; mov byte [rax+NetMode],3
    if (auto p = FindUniquePattern("GetWorldInfo", "33 D2 48 8B C8 E8 ?? ?? ?? ?? C6 80 ?? ?? 00 00 03"))
    {
        A.getWorldInfo = CallTarget(p + 5);
        A.netModeOffset = Rd<int32_t>(p, 12);
    }
    //   lea r8,[rsp+40h]; mov rdx,rax; mov rcx,[GWorld]; call UWorld::Listen; test eax,eax; jnz; xor r9d,r9d; lea r8,L"Engine"
    if (auto p = FindUniquePattern("UWorld::Listen", "4C 8D 44 24 ?? 48 8B D0 48 8B 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 85 C0 0F 85 ?? ?? ?? ?? 45 33 C9 4C 8D 05"))
    {
        A.gWorld = RipTarget(p + 8, 3, 7);
        A.worldListen = CallTarget(p + 15);
    }
    //   lea rdx,[rsp+50h]; lea rcx,[UPackage::NetObjectNotifies]; call TArray::AddItem; mov rcx,[r12+..]; mov rax,[GWorld]
    if (auto p = FindUniquePattern("NetObjectNotifies", "48 8D 54 24 ?? 48 8D 0D ?? ?? ?? ?? E8 ?? ?? ?? ?? 49 8B 8C 24 ?? ?? 00 00 48 8B 05"))
    {
        A.netObjectNotifies = RipTarget(p + 5, 3, 7);
        A.addItem = CallTarget(p + 12);
    }
    // GEngine: appInit stores the new engine, then parses L"USEALLAVAILABLECORES":
    //   mov [GEngine],rax; call ..; mov rcx,rax; xor r8d,r8d; lea rdx,L"USEALLAVAILABLECORES"
    for (auto s : AllWide(L"USEALLAVAILABLECORES"))
        for (auto d : FindRipRefs(s))
        {
            uint8_t* lea = d - 3;
            uint8_t* m = lea - 18;
            if (m[0] == 0x48 && m[1] == 0x89 && m[2] == 0x05) A.gEngine = RipTarget(m, 3, 7);
        }
    // GUseSeekFreePackageMap: cmp dword [X],0; jnz; xor r8d,r8d; lea rdx,L"SEEKFREEPACKAGEMAP"
    for (auto s : AllWide(L"SEEKFREEPACKAGEMAP"))
        for (auto d : FindRipRefs(s))
        {
            uint8_t* lea = d - 3;
            uint8_t* m = lea - 12;
            if (m[0] == 0x83 && m[1] == 0x3D && m[6] == 0x00) A.gUseSeekFreePackageMap = RipTarget(m, 2, 7);
        }
    // GNames: FName::StaticInit's duplicate-name warning, followed by mov r9,[GNames].
    for (auto s : AllWide(L"Hardcoded name '%s' at index %i was duplicated. Existing entry is '%s'."))
        for (auto d : FindRipRefs(s))
            for (uint8_t* i = d; i < d + 0x100; i++)
                if (i[0] == 0x4C && i[1] == 0x8B && i[2] == 0x0D) { A.gNames = RipTarget(i, 3, 7); goto namesDone; }
namesDone:
    // ASpitfireGameInfo::IsPlayerGuidValid(const FString&): through the native function table
    // { "ASpitfireGameInfoexecIsPlayerGuidValid", &execIsPlayerGuidValid } -> first "mov rcx,rsi; call".
    if (auto s = FindAnsiString("ASpitfireGameInfoexecIsPlayerGuidValid"))
    {
        uint64_t want = (uint64_t)s;
        for (uint8_t* p = gExe.data; p + 16 <= gExe.data + gExe.dataSize; p += 8)
            if (Rd<uint64_t>(p, 0) == want)
            {
                auto* exec = (uint8_t*)Rd<uint64_t>(p, 8);
                if (exec < gExe.text || exec >= gExe.text + gExe.textSize) break;
                for (uint8_t* i = exec; i < exec + 0x100; i++)
                    if (i[0] == 0x48 && i[1] == 0x8B && i[2] == 0xCE && i[3] == 0xE8) { A.isPlayerGuidValid = CallTarget(i + 3); break; }
                break;
            }
    }
    // UObject::ProcessEvent: mov r13,r8; mov rdi,rdx; mov r12,rcx; test [rdx+FunctionFlags],FUNC_Native|FUNC_Event
    if (auto p = FindUniquePattern("ProcessEvent", "4D 8B E8 48 8B FA 4C 8B E1 F7 82 ?? ?? 00 00 02 04 00 00"))
        A.processEvent = FunctionStart(p);

    // UObject::ProcessInternal(FFrame&, RESULT_DECL): mov rdx,[rdx+Node]; mov esi,[rdx+FunctionFlags]; and esi,FUNC_Simulated
    if (auto p = FindUniquePattern("ProcessInternal", "48 8B 52 14 8B B2 ?? ?? 00 00 83 E6 20 48 8B 01"))
        A.processInternal = FunctionStart(p);

    LogAddr("GetWorldInfo", A.getWorldInfo, 0x7f8cf0);
    Log("addr: %-26s %#x (known build: 0x638)", "WorldInfo.NetMode offset", A.netModeOffset);
    LogAddr("UWorld::Listen", A.worldListen, 0x7f6540);
    LogAddr("GWorld", A.gWorld, 0x267d058);
    LogAddr("GEngine", A.gEngine, 0x26761e0);
    LogAddr("GUseSeekFreePackageMap", A.gUseSeekFreePackageMap, 0x2539738);
    LogAddr("UPackage::NetObjectNotifies", A.netObjectNotifies, 0x2559850);
    LogAddr("TArray::AddItem", A.addItem, 0x677860);
    LogAddr("GNames", A.gNames, 0x2664c88);
    LogAddr("IsPlayerGuidValid", A.isPlayerGuidValid, 0xf216c0);
    LogAddr("UObject::ProcessEvent", A.processEvent, 0x9afc0);
    LogAddr("UObject::ProcessInternal", A.processInternal, 0x91300);
    return A.getWorldInfo && A.worldListen && A.gEngine && A.netObjectNotifies && A.addItem && A.gUseSeekFreePackageMap;
}

// ---------------------------------------------------------------- names / objects

static TArray<uint8_t*>* Names() { return (TArray<uint8_t*>*)A.gNames; }
static TArray<uint8_t*>* Objects() { return (TArray<uint8_t*>*)A.gObjects; }

// GObjObjects has no handy anchor; find the TArray<UObject*> in .data whose entries carry their own index.
// (Known build: rva 0x2664cd0, right after GNames.) Needs the engine to be initialised.
static bool FindGObjects()
{
    if (A.gObjects) return true;
    auto looks = [](uint8_t* p) -> bool {
        auto* arr = (TArray<uint8_t*>*)p;
        if (arr->num < 1000 || arr->max < arr->num || arr->max > (8 << 20) || !Readable(arr->data, 8 * 64)) return false;
        int good = 0;
        for (int i = 0; i < 64; i++)
        {
            uint8_t* o = arr->data[i];
            if (!o) continue;
            if (!Readable(o, 0x60) || Rd<int32_t>(o, UE::ObjIndex) != i) return false;
            good++;
        }
        return good >= 32;
    };
    static int tries = 0;
    if (tries++ > 8) return false;   // the .data scan is not cheap; give up after a few attempts
    Guard("find GObjObjects", [&] {
        uint8_t* known = gExe.base + 0x2664cd0;
        if (known + 16 <= gExe.data + gExe.dataSize && looks(known)) A.gObjects = known;
        for (uint8_t* p = gExe.data; !A.gObjects && p + 16 <= gExe.data + gExe.dataSize; p += 8)
        {
            auto* arr = (TArray<uint8_t*>*)p;
            if (arr->num >= 1000 && arr->max >= arr->num && looks(p)) A.gObjects = p;
        }
    });
    if (!A.gObjects) Log("addr: GObjObjects not found (attempt %d)", tries);
    if (A.gObjects) Log("addr: %-26s rva %#x (%d objects)", "GObjObjects", Rva(A.gObjects), Objects()->num);
    return A.gObjects != nullptr;
}

int GObjectCount() { return (FindGObjects() && Objects()) ? Objects()->num : 0; }
void* GObjectAt(int i) { return (i >= 0 && i < GObjectCount()) ? Objects()->data[i] : nullptr; }

static std::string NameFromIndex(int32_t idx, int32_t number)
{
    auto* n = Names();
    if (!n || idx < 0 || idx >= n->num || !n->data) return "?";
    uint8_t* e = n->data[idx];
    if (!e) return "?";   // callers run under Guard()
    std::string s;
    if (Rd<int32_t>(e, UE::NameEntryIndex) & 1)
    {
        auto* w = (const wchar_t*)(e + UE::NameEntryText);
        for (int i = 0; i < 1024 && w[i]; i++) s += (char)(w[i] < 128 ? w[i] : '?');
    }
    else
    {
        auto* a = (const char*)(e + UE::NameEntryText);
        for (int i = 0; i < 1024 && a[i]; i++) s += a[i];
    }
    if (number > 0) s += "_" + std::to_string(number - 1);
    return s;
}

std::string NameOf(void* obj)
{
    if (!obj) return "None";
    return NameFromIndex(Rd<int32_t>(obj, UE::ObjName), Rd<int32_t>(obj, UE::ObjName + 4));
}

std::string ClassNameOf(void* obj)
{
    void* c = obj ? Rd<void*>(obj, UE::ObjClass) : nullptr;
    return c ? NameOf(c) : "None";
}

std::string FullPath(void* obj)
{
    std::string s = NameOf(obj);
    int guard = 0;
    for (void* o = Rd<void*>(obj, UE::ObjOuter); o && guard < 16; o = Rd<void*>(o, UE::ObjOuter), guard++)
    {
        if (!Rd<void*>(o, UE::ObjOuter)) break;   // drop the package
        s = NameOf(o) + "." + s;
    }
    return s;
}

bool IsLiveObject(void* obj)
{
    if (!obj || !FindGObjects()) return false;
    int32_t i = Rd<int32_t>(obj, UE::ObjIndex);
    return i >= 0 && i < Objects()->num && Objects()->data[i] == obj;
}

void* FindObjectByPath(const char* className, const char* path)
{
    int n = GObjectCount();
    std::string want = path;
    std::string last = want.substr(want.find_last_of('.') + 1);
    for (int i = 0; i < n; i++)
    {
        void* o = Objects()->data[i];
        if (!o || NameOf(o) != last) continue;
        if (className && ClassNameOf(o) != className) continue;
        if (FullPath(o) == want) return o;
    }
    return nullptr;
}

void* FindProperty(void* structObj, const char* name)
{
    int guard = 0;
    for (void* s = structObj; s && guard < 32; s = Rd<void*>(s, UE::StructSuper), guard++)
        for (void* f = Rd<void*>(s, UE::StructChildren); f; f = Rd<void*>(f, UE::FieldNext))
            if (NameOf(f) == name)
            {
                std::string c = ClassNameOf(f);
                if (c.size() > 8 && c.compare(c.size() - 8, 8, "Property") == 0) return f;
            }
    return nullptr;
}

bool IsA(void* obj, const char* className)
{
    int guard = 0;
    for (void* c = obj ? Rd<void*>(obj, UE::ObjClass) : nullptr; c && guard < 64; c = Rd<void*>(c, UE::StructSuper), guard++)
        if (NameOf(c) == className) return true;
    return false;
}

std::string FStringToUtf8(const FString* s)
{
    // Never trusts the FString: header and characters are copied with fault-safe reads.
    FString h;
    if (!s || !SafeCopy(&h, s, sizeof h)) return "<unreadable FString>";
    if (!h.data || h.num <= 0) return {};
    if (h.num > (1 << 16) || h.max < h.num) return "<bad FString num=" + std::to_string(h.num) + " max=" + std::to_string(h.max) + ">";
    std::wstring w((size_t)h.num, L'\0');
    if (!SafeCopy(&w[0], h.data, (size_t)h.num * sizeof(wchar_t))) return "<unreadable FString data>";
    size_t n = w.find(L'\0');
    if (n != std::wstring::npos) w.resize(n);
    return Narrow(w);
}

// ---------------------------------------------------------------- runtime-only addresses

bool ResolveRuntime()
{
    if (!FindGObjects()) return false;
    if (A.processInternal) return true;
    // Script (non-native) UFunctions all point Func at UObject::ProcessInternal.
    const char* probes[] = {"RGameReplicationInfo.CheckEndGame", "RGameReplicationInfo.SetGameState", "SpitfireGameInfo.StartMatch"};
    std::unordered_map<uint8_t*, int> votes;
    for (auto p : probes)
        if (void* f = FindObjectByPath("Function", p))
        {
            uint32_t flags = Rd<uint32_t>(f, UE::FuncFlags);
            if (flags & 0x400 /*FUNC_Native*/) continue;
            votes[Rd<uint8_t*>(f, UE::FuncPtr)]++;
        }
    for (auto& v : votes)
        if (v.second >= 2 && v.first >= gExe.text && v.first < gExe.text + gExe.textSize) A.processInternal = v.first;
    LogAddr("UObject::ProcessInternal (by vote)", A.processInternal, 0x91300);
    return A.processInternal != nullptr;
}
