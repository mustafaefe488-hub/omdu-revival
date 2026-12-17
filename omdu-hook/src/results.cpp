// End-of-match results -> POST <serverBase>/result (OmduServer MatchResults: MatchReport / MatchReportPlayer).
//
// Every way a match ends funnels into RGameReplicationInfo.GameOverManGameOver(byte winningTeamNum,
// bool shouldSurrender, bool Aborted) (CheckEndGame, ForceWinGame for "survived the last wave", AbortGame,
// GracefulAbortGame, sabotage/H2H paths). It calls SpitfireGameInfo.GameEnded -> RGameState leaves InGame,
// whose EndState runs UpdatePVEScore(true), so when GameOverManGameOver returns the GRI holds the final
// WinningTeam, GameAborted, WaveCount and TotalDynamicScore. Teams are 1-based; PvE humans are team 1.
// Stars: GetSurvivalStarRating(false) (side-effect free with writeStats=false): rift-point stars + par-time star,
// or wave stars for endless. Per player: RPlayerReplicationInfo.playerGUID is the join key from the URL.
#include "common.h"
#include "json.h"
#include <cstring>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }

void* s_fnGameOver = nullptr;
void* s_fnInGameBegin = nullptr;
void* s_fnWaveAssembly = nullptr;
bool s_reported = false;
DWORD s_startTick = 0;
// When the first wave launched: BeginWaveAssembly(team, startOfGame=true) + its timeFromNow (Survival: 3 s after the
// build break ends). GetSurvivalStarRating's par-time star uses GetTimeInGameFromFirstWave (native, not called here);
// this is the same clock, so the server can show and rate "completion time" the way the game rates the par star.
DWORD s_firstWaveTick = 0;

using FnProcessEvent = void(__fastcall*)(void* self, void* fn, void* parms, void* result);

// Reads a numeric/string property of an object (or a frame's Locals when base != obj).
bool ReadProp(void* cls, const uint8_t* base, const char* name, double* num, std::string* str)
{
    void* p = FindProperty(cls, name);
    if (!p) return false;
    int off = Rd<int32_t>(p, UE::PropOffset);
    if (off < 0 || off > 0x10000) return false;
    std::string type = ClassNameOf(p);
    const uint8_t* at = base + off;
    if (type == "IntProperty") { if (num) *num = Rd<int32_t>(at, 0); return true; }
    if (type == "FloatProperty") { if (num) *num = Rd<float>(at, 0); return true; }
    if (type == "ByteProperty") { if (num) *num = at[0]; return true; }
    if (type == "BoolProperty") { if (num) *num = (Rd<uint32_t>(at, 0) & 1) ? 1 : 0; return true; }   // params only: mask 1
    if (type == "StrProperty") { if (str) *str = FStringToUtf8((const FString*)at); return true; }
    return false;
}

double Num(void* obj, const char* name, double def = 0)
{
    double v = def;
    if (obj && !ReadProp(Rd<void*>(obj, UE::ObjClass), (const uint8_t*)obj, name, &v, nullptr)) v = def;
    return v;
}

std::string Str(void* obj, const char* name)
{
    std::string s;
    if (obj) ReadProp(Rd<void*>(obj, UE::ObjClass), (const uint8_t*)obj, name, nullptr, &s);
    return s;
}

// Calls a (non-native) script function whose parameters may all be zero/false; returns ReturnValue as a number.
bool CallNumber(void* obj, const char* funcPath, double* out, const char* boolParam = nullptr)
{
    if (!A.processEvent) return false;
    void* fn = FindObjectByPath("Function", funcPath);
    if (!fn || (Rd<uint32_t>(fn, UE::FuncFlags) & 0x400 /*FUNC_Native*/)) return false;
    int size = Rd<uint16_t>(fn, UE::FuncParmsSize);
    if (size <= 0 || size > 512) return false;
    alignas(16) uint8_t parms[512] = {};
    (void)boolParam;   // all bool params stay false
    Log("results: calling %s (parms %d bytes)", funcPath, size);
    {
        Unguard game;   // game code: its faults are its own, and a guard must not jump across its frames
        ((FnProcessEvent)A.processEvent)(obj, fn, parms, nullptr);
    }
    double v = 0;
    if (!ReadProp(fn, parms, "ReturnValue", &v, nullptr)) return false;
    *out = v;
    return true;
}

struct PlayerStats
{
    int joinKey = 0;
    std::string name;
    long kills = 0, deaths = 0, score = 0, trapKills = 0, coin = 0, damage = 0, bestCombo = 0;
    // Extra post-game stats rows (RPlayerReplicationInfo property name -> MatchReportPlayer field), sent as-is.
    std::vector<std::pair<const char*, long>> extra;
};

// RPlayerReplicationInfo (and engine PlayerReplicationInfo.Kills) -> MatchReportPlayer JSON field.
const std::pair<const char*, const char*> kExtraPlayerProps[] = {
    {"Kills", "playerKills"}, {"Assists", "assists"}, {"TrapDamageDealt", "trapDamage"}, {"CombosEarned", "combos"},
    {"ComboCoinEarned", "comboCoinEarned"}, {"TrapsBuilt", "trapsBuilt"}, {"TrapsSold", "trapsSold"},
    {"PeakTrapCount", "peakTraps"}, {"ShotsFired", "shotsFired"}, {"ShotsHit", "shotsHit"}, {"MeleeSwings", "meleeSwings"},
    {"MeleeHits", "meleeHits"}, {"HealingDone", "healingDone"}, {"DamageTaken", "damageTaken"},
    {"DamageTakenActual", "damageTakenActual"}, {"DamageMitigated", "damageMitigated"},
    {"PrimaryAbilityUseCount", "primaryAbilityUses"}, {"SecondaryAbilityUseCount", "secondaryAbilityUses"},
};

struct Report
{
    bool victory = false, cancelled = false;
    long wave = 0, score = 0, stars = 0, duration = 0, firstWave = 0;
    // MapSummaryData (menu post-game "map summary" panel): rift points left of the start, par time.
    long riftPoints = 0, startingRiftPoints = 0, parTime = 0, endingWave = 0;
    std::vector<PlayerStats> players;
};

std::string ToJson(const Report& r)
{
    char b[256];
    std::string j = "{";
    j += "\"matchId\":" + JEscape(Narrow(g.matchId)) + ",";
    j += "\"joinKey\":" + std::to_string(atoi(Narrow(g.playerGuid).c_str())) + ",";
    if (g.side == 1 || g.side == 2) j += "\"sabotageSide\":" + std::to_string(g.side) + ",";
    snprintf(b, sizeof b, "\"victory\":%s,\"cancelled\":%s,\"wave\":%ld,\"score\":%ld,\"stars\":%ld,\"durationSeconds\":%ld,",
             r.victory ? "true" : "false", r.cancelled ? "true" : "false", r.wave, r.score, r.stars, r.duration);
    j += b;
    snprintf(b, sizeof b, "\"riftPoints\":%ld,\"startingRiftPoints\":%ld,\"parTimeSeconds\":%ld,\"gameEndingWave\":%ld,\"firstWaveSeconds\":%ld,",
             r.riftPoints, r.startingRiftPoints, r.parTime, r.endingWave, r.firstWave);
    j += b;
    j += "\"players\":[";
    for (size_t i = 0; i < r.players.size(); i++)
    {
        auto& p = r.players[i];
        if (i) j += ",";
        snprintf(b, sizeof b, "{\"joinKey\":%d,\"kills\":%ld,\"deaths\":%ld,\"score\":%ld,\"trapKills\":%ld,\"coinEarned\":%ld,\"damageDealt\":%ld,\"bestCombo\":%ld,\"name\":",
                 p.joinKey, p.kills, p.deaths, p.score, p.trapKills, p.coin, p.damage, p.bestCombo);
        j += b + JEscape(p.name);
        for (auto& e : p.extra)
        {
            snprintf(b, sizeof b, ",\"%s\":%ld", e.first, e.second);
            j += b;
        }
        j += "}";
    }
    j += "],\"source\":\"hook\"}";
    return j;
}

DWORD WINAPI PostThread(void* arg)
{
    auto* body = (std::string*)arg;
    std::wstring url = g.serverBase;
    while (!url.empty() && url.back() == L'/') url.pop_back();
    url += L"/result";
    for (int i = 0; i < 5; i++)
    {
        std::string resp;
        int st = HttpRequest(url, "POST", *body, &resp, 5000);
        Log("results: POST %s -> %d %s", Narrow(url).c_str(), st, resp.substr(0, 200).c_str());
        if (st == 200 || st == 404) break;
        Sleep(2000);
    }
    delete body;
    return 0;
}

int HostTeam()
{
    if (g.humanTeamIndex >= 0) return g.humanTeamIndex;
    // Sabotage: each world's own players are team 1; TriggerHeadToHeadEndGame passes 1 (won) or 2 (lost).
    if (SabotageActive()) return 1;
    int key = atoi(Narrow(g.playerGuid).c_str());
    EnterCriticalSection(&gMatchLock);
    int team = 1;
    for (auto& p : gMatch.players)
        if (p.joinKey == key && p.team > 0) team = p.team;
    LeaveCriticalSection(&gMatchLock);
    return team;
}

void OnGameOver(void* gri, void* frame)
{
    Log("results: GameOverManGameOver returned (GRI %p, frame %p)", gri, frame);
    double winning = 0, aborted = 0, surrender = 0;
    Guard("results: GameOverManGameOver parameters", [&] {
        const uint8_t* locals = Rd<const uint8_t*>(frame, UE::FrameLocals);
        Log("results: frame locals %p", locals);
        if (!locals) return;
        if (!ReadProp(s_fnGameOver, locals, "winningTeamNum", &winning, nullptr)) Log("results: winningTeamNum not readable");
        if (!ReadProp(s_fnGameOver, locals, "Aborted", &aborted, nullptr)) Log("results: Aborted not readable");
        ReadProp(s_fnGameOver, locals, "shouldSurrender", &surrender, nullptr);
    });

    Report r;
    int hostTeam = HostTeam();
    r.cancelled = aborted != 0;
    r.victory = !r.cancelled && (int)winning == hostTeam;
    DWORD now = GetTickCount();
    r.duration = (long)((now - s_startTick) / 1000);   // from InGame.BeginState (else listen start)
    if (s_firstWaveTick && (LONG)(now - s_firstWaveTick) > 0) r.firstWave = (long)((now - s_firstWaveTick) / 1000);
    Guard("results: GRI score", [&] {
        // WaveCount is the wave in progress (last wave + 1 after a win); the game's own stats use WaveCount-1.
        r.wave = (long)Num(gri, "WaveCount") - 1;
        if (r.wave < 0) r.wave = 0;
        r.score = (long)Num(gri, "TotalDynamicScore");
    });
    Guard("results: GRI rift points", [&] {
        r.riftPoints = (long)Num(gri, "RiftPoints");          // int RiftPoints[2]: element 0 = team 1 (PvE humans)
        r.startingRiftPoints = (long)Num(gri, "StartingRiftPoints");
        r.parTime = (long)Num(gri, "ParTimeForStar");
        r.endingWave = (long)Num(gri, "GameEndingWave");
        if (r.riftPoints < 0) r.riftPoints = 0;
    });
    Guard("results: star rating", [&] {
        double v = 0;
        if (CallNumber(gri, "RGameReplicationInfo.GetSurvivalStarRating", &v)) r.stars = (long)v;
        else Log("results: GetSurvivalStarRating not called");
    });
    // (GetTimeInGameFromFirstWave is native; natives are not called through ProcessEvent here.)
    if (!r.victory) r.stars = 0;

    // Per-player stats from every live RPlayerReplicationInfo that carries one of our join keys.
    Guard("results: players", [&] {
        int n = GObjectCount();
        for (int i = 0; i < n; i++)
        {
            void* o = GObjectAt(i);
            if (!o || NameOf(o).rfind("Default__", 0) == 0 || !IsA(o, "RPlayerReplicationInfo")) continue;
            PlayerStats p;
            bool ok = Guard("results: player", [&] {
                std::string guid = Str(o, "playerGUID");
                p.joinKey = atoi(guid.c_str());
                if (p.joinKey <= 0) return;
                p.name = Str(o, "PlayerName");
                // The server stores this as DataPlayerStats.MinionKills.
                p.kills = (long)Num(o, "MinionKills");
                if (p.kills == 0) p.kills = (long)(Num(o, "NumSmallMinionKills") + Num(o, "NumLargeMinionKills") + Num(o, "NumBossKills"));
                p.deaths = (long)Num(o, "Deaths");
                p.score = (long)Num(o, "ContributionScore", Num(o, "Score"));
                p.trapKills = (long)Num(o, "TrapKills");
                p.coin = (long)Num(o, "TotalCoin");
                p.damage = (long)(Num(o, "MobDamageDealt") + Num(o, "PlayerDamageDealt") + Num(o, "MiscDamageDealt"));
                p.bestCombo = (long)Num(o, "BestCombo");
                for (auto& e : kExtraPlayerProps)
                {
                    double v = Num(o, e.first, -1);
                    if (v > 0) p.extra.emplace_back(e.second, (long)v);
                }
            });
            if (!ok || p.joinKey <= 0) continue;
            Log("results: player key %d '%s' kills %ld deaths %ld score %ld", p.joinKey, p.name.c_str(), p.kills, p.deaths, p.score);
            bool dup = false;
            for (auto& q : r.players)
                if (q.joinKey == p.joinKey) { dup = true; if (p.kills > q.kills) q = p; }   // stale PRIs awaiting GC
            if (!dup) r.players.push_back(p);
        }
    });
    Log("results: game over winningTeam=%d (host team %d) surrender=%d aborted=%d wave=%ld/%ld score=%ld stars=%ld rift=%ld/%ld time=%lds (from first wave %lds, par %ld) players=%zu",
        (int)winning, hostTeam, (int)surrender, (int)aborted, r.wave, r.endingWave, r.score, r.stars, r.riftPoints, r.startingRiftPoints,
        r.duration, r.firstWave, r.parTime, r.players.size());

    if (s_reported) { Log("results: already reported for this process; ignoring"); return; }
    s_reported = true;
    if (!g.reportResults || g.serverBase.empty()) { Log("results: reporting off or no server URL; not posting"); return; }
    auto* body = new std::string(ToJson(r));
    Log("results: %s", body->c_str());
    HANDLE t = CreateThread(nullptr, 0, PostThread, body, 0, nullptr);
    if (t) CloseHandle(t); else { Log("results: CreateThread failed (%lu)", GetLastError()); delete body; }
}
} // namespace

// Heartbeat: GET <server>/alive?match=<id> every 2 s for as long as this (host/dedicated) game process lives. When the
// process ends without a result (quit mid-match, crash, Alt-F4, killed), the calls stop and the server finishes the
// match itself (MatchResults.Watch, HostHeartbeatTimeoutSeconds), so the menu never waits on a game that is gone.
// The thread dies with the process; nothing to clean up.
namespace
{
DWORD WINAPI HeartbeatThread(void*)
{
    std::wstring url = g.serverBase;
    while (!url.empty() && url.back() == L'/') url.pop_back();
    url += L"/alive?match=" + g.matchId + L"&key=" + g.playerGuid + SideQuery();
    int last = -1, ok = 0, misses = 0;
    for (;;)
    {
        int st = HttpRequest(url, "GET", std::string(), nullptr, 1500);
        if (st != last) Log("heartbeat: %s -> %d", Narrow(url).c_str(), st);
        last = st;
        if (st == 200) ok++;
        else if (st == 404 && (ok > 0 || ++misses >= 30)) { Log("heartbeat: match finished or not known by the server; stopping"); break; }
        Sleep(2000);
    }
    return 0;
}
} // namespace

void HeartbeatStart()
{
    if (g.serverBase.empty() || g.matchId.empty()) return;
    HANDLE t = CreateThread(nullptr, 0, HeartbeatThread, nullptr, 0, nullptr);
    if (t) CloseHandle(t); else Log("heartbeat: CreateThread failed (%lu)", GetLastError());
}

void ResultsInstall()
{
    s_startTick = GetTickCount();
    Guard("results: find watched functions", [] {
        s_fnGameOver = FindObjectByPath("Function", "RGameReplicationInfo.GameOverManGameOver");
        s_fnInGameBegin = FindObjectByPath("Function", "RGameState.InGame.BeginState");
        s_fnWaveAssembly = FindObjectByPath("Function", "RGameReplicationInfo.BeginWaveAssembly");
    });
    Log("results: watching GameOverManGameOver (%p), InGame.BeginState (%p), BeginWaveAssembly (%p)", s_fnGameOver, s_fnInGameBegin, s_fnWaveAssembly);
}

bool ResultsWatches(void* fn) { return fn && (fn == s_fnGameOver || fn == s_fnInGameBegin || fn == s_fnWaveAssembly); }

void ResultsOnScriptCall(void* obj, void* fn, void* frame, void* result)
{
    (void)result;
    if (fn == s_fnGameOver) { Stage st("results: game over"); Guard("results: game over", [&] { OnGameOver(obj, frame); }); }
    else if (fn == s_fnInGameBegin)
    {
        s_startTick = GetTickCount();
        s_firstWaveTick = 0;
        Log("results: match started (InGame)");
    }
    else if (fn == s_fnWaveAssembly && !s_firstWaveTick)
    {
        // Called per team on every wave; only the first startOfGame=true call (EndGoBreak with WaveCount < 1) counts.
        Guard("results: first wave", [&] {
            const uint8_t* locals = Rd<const uint8_t*>(frame, UE::FrameLocals);
            double start = 0, fromNow = 0;
            if (!locals || !ReadProp(s_fnWaveAssembly, locals, "startOfGame", &start, nullptr) || start == 0) return;
            ReadProp(s_fnWaveAssembly, locals, "timeFromNow", &fromNow, nullptr);
            if (!(fromNow > 0 && fromNow < 600)) fromNow = 0;   // tutorial: -1 (no wave clock); NaN/garbage: ignore
            DWORD tick = GetTickCount() + (DWORD)(fromNow * 1000);
            s_firstWaveTick = tick ? tick : 1;
            Log("results: first wave launches in %.1f s", fromNow);
        });
    }
}
