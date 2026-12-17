// omdu-hook: game-side hook for the OMDU private server emulator.
// Shared declarations. MIT licence (see LICENSE).
#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdint>
#include <string>
#include <vector>
#include <map>
#include <type_traits>
#include <tuple>

// ---------------------------------------------------------------- log.cpp
void LogInit(HMODULE self);
void Log(const char* fmt, ...) __attribute__((format(gnu_printf, 1, 2)));
std::string Narrow(const std::wstring& w);
std::wstring Widen(const std::string& s);

// ---------------------------------------------------------------- guard.cpp (fault containment)
void GuardInit(HMODULE self);
// Runs fn(arg); a fault inside it (outside SpitfireGame.exe code) is logged and makes this return false.
bool Guarded(const char* what, void (*fn)(void*), void* arg);
template <class F> bool Guard(const char* what, F&& f)
{
    using FT = typename std::remove_reference<F>::type;
    return Guarded(what, [](void* p) { (*(FT*)p)(); }, (void*)&f);
}
// Suspends the thread's guard for its lifetime: wrap every call into game code made from guarded code,
// and start every detour with one, so a recovery never jumps across game frames.
struct Unguard { void* saved; Unguard(); ~Unguard(); Unguard(const Unguard&) = delete; Unguard& operator=(const Unguard&) = delete; };
bool SafeCopy(void* dst, const void* src, size_t n);    // false if src is not readable
bool Readable(const void* p, size_t n);                  // VirtualQuery: committed, accessible
const char* SetStage(const char* stage);                 // breadcrumb logged with unhandled faults; returns previous
struct Stage { const char* old; explicit Stage(const char* s) : old(SetStage(s)) {} ~Stage() { SetStage(old); } };
// Reads a T at p+off without faulting; returns def if unreadable.
template <class T> T SafeRd(const void* p, int off, T def = T()) { T v; return SafeCopy(&v, (const uint8_t*)p + off, sizeof v) ? v : def; }

// ---------------------------------------------------------------- settings (main.cpp)
// Everything the hook learned from the command line and omdu_hook.ini.
struct Settings
{
    std::wstring exeDir;           // ...\Binaries\Win64
    std::wstring gameRoot;         // ...\ (contains SpitfireGame\Config)
    std::wstring originalCmdLine;
    std::wstring url;              // first non-switch token, e.g. 127.0.0.1:7777?PlayerGUID=123
    std::wstring urlHost;          // 127.0.0.1
    int urlPort = 0;               // 7777
    std::wstring playerGuid;       // PlayerGUID=<n> from the URL
    bool host = false;             // -omduhost
    bool dedicated = false;        // --net_mode=DedicatedServer or "server" commandlet
    std::wstring netMode;          // --net_mode=
    std::wstring matchId;          // -omdumatch=
    std::wstring map;              // -omdumap=
    int mode = 0;                  // -omdumode=
    int players = 1;               // -omduplayers=
    std::wstring serverBase;       // -omduresults= (e.g. http://127.0.0.1:8081/match)
    bool off = false;              // -omduhookoff
    bool trace = false;            // -omdutrace: log every script function name once
    std::wstring h2hName;          // -omduh2h=: Sabotage shared-memory name (sabotage.cpp); empty = not linked
    int side = 0;                  // -omduside=: Sabotage team this world plays (1 or 2); 0 = not Sabotage
    // omdu_hook.ini overrides
    bool rewriteUrl = true;
    bool writeIni = true;
    bool validateGuids = true;
    bool allowUnknownGuids = false;
    bool scriptPatches = true;
    bool reportResults = true;
    bool nativePatches = true;     // host: GRI native setters also notify the host's own HUD (waves.cpp)
    bool waveCheck = true;         // after PreMatch: log the wave setup, fall back to the server's wave count if unset
    bool scalingCheck = true;      // after PreMatch / at InGame: log player-count and level scaling (scaling.cpp)
    bool serverStarRating = true;  // after PreMatch: par time / Endless star thresholds from the server (ServerManager parity)
    int humanTeamIndex = -1;       // -1: take it from the host player's PRI; else fixed (Results)
    std::vector<std::string> netModePatchFunctions;
    std::vector<std::string> netModePatchListenFunctions;   // patched on a listen server only (local repnotify events)
};
extern Settings g;

// ---------------------------------------------------------------- http.cpp (WinINet)
// Returns HTTP status (0 on transport failure); body in *out.
int HttpRequest(const std::wstring& url, const char* method, const std::string& body, std::string* out, DWORD timeoutMs);

// ---------------------------------------------------------------- json.h
struct JValue;

// ---------------------------------------------------------------- scan.cpp
struct Module
{
    uint8_t* base = nullptr;
    uint32_t size = 0;
    uint8_t* text = nullptr;  uint32_t textSize = 0;
    uint8_t* rdata = nullptr; uint32_t rdataSize = 0;
    uint8_t* data = nullptr;  uint32_t dataSize = 0;
    uint32_t timeDateStamp = 0;
};
extern Module gExe;
void ScanInit();
// Pattern "48 8B ?? 05" ('??' = wildcard). Returns all matches in .text (up to max).
std::vector<uint8_t*> FindPattern(const char* pattern, size_t max = 16);
uint8_t* FindUniquePattern(const char* name, const char* pattern);
uint8_t* FindWideString(const wchar_t* s);   // in .rdata, exact (NUL terminated)
uint8_t* FindAnsiString(const char* s);
uint8_t* RipTarget(uint8_t* insn, int dispOffset, int insnLen);  // rip-relative operand
uint8_t* CallTarget(uint8_t* e8);                                // E8/E9 rel32
// First "lea reg,[rip+X]" in .text whose X == target (48/4C 8D modrm=05|0D|15|...|3D).
std::vector<uint8_t*> FindRipRefs(uint8_t* target, size_t max = 8);
uint8_t* FunctionStart(uint8_t* p);   // via the exception directory (.pdata)
uint32_t Rva(const void* p);

// ---------------------------------------------------------------- ue3.cpp
// Offsets verified against SpitfireGame.exe (PE timestamp 0x5AAB0049, manifest 4932913164832566208).
namespace UE
{
    constexpr int ObjIndex = 0x38, ObjOuter = 0x40, ObjName = 0x48, ObjClass = 0x50;
    constexpr int FieldNext = 0x60;
    constexpr int StructSuper = 0x78, StructChildren = 0x80, StructPropsSize = 0x88, StructScript = 0x8C;
    constexpr int FuncFlags = 0xD0, FuncNative = 0xD4, FuncParmsSize = 0xE2, FuncRetOffset = 0xE4, FuncPtr = 0xF0;
    constexpr int PropArrayDim = 0x68, PropElementSize = 0x6C, PropFlags = 0x70, PropOffset = 0x8C;
    constexpr int NameEntryIndex = 0x08, NameEntryText = 0x14;
    constexpr int FrameNode = 0x14, FrameObject = 0x1C, FrameCode = 0x24, FrameLocals = 0x2C;
    constexpr uint64_t CPF_Parm = 0x80, CPF_OutParm = 0x100, CPF_ReturnParm = 0x400;
    constexpr int ProcessEventSlot = 0x218;
}

template <class T> struct TArray { T* data; int32_t num; int32_t max; };
using FString = TArray<wchar_t>;
// FURL (Core\Inc\UnURL.h), 4-byte packed in this build: Protocol @0, Host @0x10, INT Port @0x20, Map @0x24,
// TArray<FString> Op @0x34, Portal @0x44, Valid @0x54 (size 0x58). Evidence: FURL::~FURL (rva 0x1a3900)
// frees +0x44/+0x34/+0x24/+0x10/+0; UTcpNetDriver::InitListen (rva 0xb6e7c0) writes Host at +0x10, Port at +0x20.
// UWorld::Listen takes FURL by value: the caller passes a pointer to a copy that the callee destroys.
struct FURL;

struct Addresses
{
    uint8_t* gNames = nullptr;          // TArray<FNameEntry*>
    uint8_t* gObjects = nullptr;        // TArray<UObject*>
    uint8_t* gEngine = nullptr;         // UEngine**
    uint8_t* gWorld = nullptr;          // UWorld**
    uint8_t* gUseSeekFreePackageMap = nullptr;   // UBOOL*
    uint8_t* netObjectNotifies = nullptr;        // TArray<FNetObjectNotify*>  (UPackage::NetObjectNotifies)
    uint8_t* addItem = nullptr;                  // TArray<void*>::AddItem
    uint8_t* worldListen = nullptr;              // UWorld::Listen (stubbed in the shipped build)
    uint8_t* getWorldInfo = nullptr;             // UWorld::GetWorldInfo(UBOOL)
    int netModeOffset = 0;                       // AWorldInfo::NetMode
    uint8_t* isPlayerGuidValid = nullptr;        // ASpitfireGameInfo::IsPlayerGuidValid(const FString&)
    uint8_t* processEvent = nullptr;             // UObject::ProcessEvent
    uint8_t* processInternal = nullptr;          // UObject::ProcessInternal (resolved at runtime)
};
extern Addresses A;
bool ResolveAddresses();          // static (pre-engine) addresses; logs every RVA
bool ResolveRuntime();            // things that need GObjects (ProcessInternal); safe to call repeatedly

std::string NameOf(void* obj);                 // object name
std::string FullPath(void* obj);               // Outer.Outer.Name (no package if outermost)
std::string ClassNameOf(void* obj);
void* FindObjectByPath(const char* className, const char* path);   // e.g. ("Function","RGameReplicationInfo.EndGame")
void* FindProperty(void* structObj, const char* name);             // walks Children then SuperStruct (properties only)
bool IsA(void* obj, const char* className);
bool IsLiveObject(void* obj);
int  GObjectCount();
void* GObjectAt(int i);
std::string FStringToUtf8(const FString* s);

// ---------------------------------------------------------------- ini.cpp
struct IniEdit
{
    // Replace or add whole sections; remove sections matching a predicate; set single keys / list keys.
    std::vector<std::pair<std::wstring, std::vector<std::wstring>>> replaceSections;   // name -> "k=v" lines
    bool removeNineDigitCharacterSections = false;
    std::vector<std::tuple<std::wstring, std::wstring, std::wstring>> setKeys;        // section, key, value
    std::vector<std::tuple<std::wstring, std::wstring, std::vector<std::wstring>>> setLists;
};
bool ApplyIniEdit(const std::wstring& path, const IniEdit& e);

// ---------------------------------------------------------------- match.cpp
struct MatchPlayer
{
    int joinKey = 0;
    std::string name;
    int team = 0;
    bool isBot = false;
    std::vector<std::pair<std::string, std::string>> characterData;
};
// The live RServerManager's per-mode values (server: MatchModes.Describe, the "modes" block of /match/config).
struct ModeInfo
{
    bool loaded = false;               // the server sent a "modes" block
    bool starSystemDisabled = false;
    int parTime = 0;                   // GameMap.NormalParTime (s); 0 = keep the game's value
    int endlessThresholds[5] = {};     // Endless: waves cleared for 1..5 stars
    bool keystone = false;             // Chaos Trial
    int keystoneTier = 1, attemptsRemaining = 3, attemptsAllowed = 3;
    std::string bucketNameLocKey;
    std::vector<std::string> keystoneModifiers;   // RKeystoneModifier template names
};
struct MatchInfo
{
    bool loaded = false;
    std::string matchId, umap, gameType;
    int gameModeId = 1, suggestedLevel = 1, playerLevel = 0;
    std::string weeklyChallenge;   // DefaultOfflineWeeklyChallenge ("" = none)
    int gameEndingWave = -1;       // wave the game should end on per the server's map table; 0 = none/unknown offline, -1 = not sent
    int parTimeSeconds = 0;        // ServerManager.NormalParTime (0 = not sent: the offline 300 s stays)
    std::vector<int> endlessThresholds;   // ServerManager.EndlessWaveRatingThresholds (waves for 1..5 stars; Endless only)
    std::vector<MatchPlayer> players;
    ModeInfo modes;
    // This world's share of the lobby (Sabotage: one team per world; otherwise everyone). hasWorld = the server sent them.
    bool hasWorld = false;
    std::vector<int> worldBots;
    int worldHumans = 0;
    int headToHeadLevel = 0;       // GRI.SabotageLevel (DefaultOfflineHeadToHeadLevel); 0 = not Sabotage
    std::string h2hName;           // as the server knows it (logged against -omduh2h)
};
extern MatchInfo gMatch;
extern CRITICAL_SECTION gMatchLock;
bool FetchMatch(int tries);           // GET <serverBase>/config?match=..&key=..
bool WriteLoadoutIni();               // DefaultCharacterData.ini / DefaultGame.ini on this machine
bool IsKnownJoinKey(int key, bool refetch);
void NotifyListening();               // GET <serverBase>/listening (background thread): the server may now start the friends' games

// ---------------------------------------------------------------- hooks.cpp / results.cpp
bool InstallHooks();
void OnListenServerUp(void* world);   // after our UWorld::Listen: script patches, results hooks
void ResultsInstall();
void HeartbeatStart();   // host/dedicated: GET <server>/alive every 2 s while the process lives
void ResultsOnScriptCall(void* obj, void* fn, void* frame, void* result);   // post-call (ProcessInternal)
bool ResultsWatches(void* fn);
void ScriptPatchNetModeChecks(uint8_t newNetMode);

// ---------------------------------------------------------------- waves.cpp
void WavesPatchNatives(uint8_t netMode);   // post-listen, host only
void WavesInstall();                        // post-listen: find RGameState.PreMatch.BeginState
bool WavesWatches(void* fn);
void WavesOnScriptCall(void* obj, void* fn);   // post-call (ProcessInternal)

// ---------------------------------------------------------------- scaling.cpp
void ScalingInstall();                      // post-listen: find PreMatch/InGame BeginState
bool ScalingWatches(void* fn);
void ScalingOnScriptCall(void* obj, void* fn);   // post-call (ProcessInternal)
// ---------------------------------------------------------------- modes.cpp
// After RGameState.PreMatch.BeginState (offline branch): the live serverMgr-branch calls the offline branch leaves out
// (star rating info, Chaos Trial keystone modifiers). gri = the RGameReplicationInfo, wi = WorldInfo.
void ModesApply(void* wi, void* gri);
// ---------------------------------------------------------------- sabotage.cpp
bool SabotageActive();                          // -omduh2h given (and valid)
void SabotageInstall();                         // post-listen: find RSingletonManager.PreBeginPlay / InitHeadToHead
bool SabotageWatches(void* fn);
void SabotageOnScriptCall(void* obj, void* fn); // post-call (ProcessInternal)
std::wstring SideQuery();                       // "&side=N" for Sabotage worlds, else ""
