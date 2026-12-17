// Player-count / level scaling report and the ServerManager values the offline path lacks (listen host and dedicated).
//
// How the shipped game scales a PvE match (decompiled script + natives of this build):
//  * Hero damage: RPawnPlayer stat LevelScalingDamageBonus (RPawnPlayer defaults, StatEntries[124]) =
//      (1.014^(min(AccountLevel,100)-1) + 0.00066*max(AccountLevel-100,0))
//      * min(game.PlayerCountPVEDamageBonus, PVEDamageBonusCap)
//      * (Sabotage or Keystone ? 1 : max(1 - max((game.MapLevel-2) - AccountLevel, 0)*0.02, 0.6))
//    used by every player damage stat (RStatEntryExpressionPlayerDamage: Value*if(game.IsSurvivalMode,
//    src.LevelScalingDamageBonus, 1.0)). Expression stats are evaluated on every read (URStatEntryExpression GetValue,
//    vtable +0x260 = rva 0xf7a6b0, runs the op codes each call), so the values below are what the next hit uses.
//  * game.* variables (URGameReplicationInfo resolver, rva 0xe98d80): MapLevel = GRI.SuggestedLevel (+0x94c) if
//    SurvivalMode else 0; PlayerCountPVEDamageBonus = event GetPlayerCountPVEDamageBonus() if SurvivalMode else 1.0;
//    IsSurvivalMode/IsKeystoneMode = GRI bits 0x4000/0x8000 at +0x720; AvgPlayerLevel = average PRI.Level.
//  * GetPlayerCountPVEDamageBonus (script) = PlayerCountPVEDamageBonuses[n-1] = 4.0 / 2.125 / 1.5 / 1.1875 / 1.0 for
//    n = GetTeamPlayerCount(1, false) (native rva 0xea0cd0: PlayerPRIs on team 1 that are not mbDisconnected; bots count).
//  * Minions: SpitfireGameInfo.MinionUpgradeByPlayerCountClasses[n-1] (rva 0xf14220, n = GetTeamPlayerCount(team, true)):
//    RUpgradePVEMinionsByPlayerCount1..5 (1 player: HealthMax x0.72; 4 players: x1.1 and damage x1.75).
//  * AccountLevel = PRI.Level on possess (rva 0x102d620), PRI.Level = RCharacterData.Level (rva 0xda8525), which the
//    server writes from the account level ("Level=" in the character section).
// None of this reads WorldInfo.NetMode or the ServerManager: a listen host computes what Robot's dedicated server did,
// given the same inputs. This file logs the inputs and results (after PreMatch and when InGame starts) so a real match
// log shows them, and it applies the one ServerManager value with a gameplay effect the offline path replaces:
// SetStarRatingInfo(StarSystemDisabled, NormalParTime, EndlessWaveRatingThresholds). Offline PreMatch passes
// (false, 300, {0,0,0,0,0}): a 300 s par time for every map and Endless thresholds of 0 (every wave count = 5 stars).
#include "common.h"
#include <cmath>
#include <cstring>

namespace
{
template <class T> T Rd(const void* p, int off) { T v; memcpy(&v, (const uint8_t*)p + off, sizeof v); return v; }
template <class T> void Wr(void* p, int off, T v) { memcpy((uint8_t*)p + off, &v, sizeof v); }

using FnProcessEvent = void(__fastcall*)(void* self, void* fn, void* parms, void* result);

void* s_fnPreMatchBegin = nullptr;
void* s_fnInGameBegin = nullptr;
bool s_starsApplied = false;
int s_boolMaskOffset = -1;   // offset of UBoolProperty::BitMask, learned from two known GRI bits

void* Prop(void* obj, const char* name, const char* type)
{
    if (!obj) return nullptr;
    void* p = FindProperty(Rd<void*>(obj, UE::ObjClass), name);
    if (!p || (type && ClassNameOf(p) != type)) return nullptr;
    int off = Rd<int32_t>(p, UE::PropOffset);
    return off > 0 && off < 0x10000 ? p : nullptr;
}
int Off(void* p) { return Rd<int32_t>(p, UE::PropOffset); }

int Int(void* obj, const char* name, int def = -1)
{
    void* p = Prop(obj, name, "IntProperty");
    return p ? SafeRd<int32_t>(obj, Off(p), def) : def;
}
float Float(void* obj, const char* name, int index = 0, float def = -1)
{
    void* p = Prop(obj, name, "FloatProperty");
    if (!p || index < 0 || index >= Rd<int32_t>(p, UE::PropArrayDim)) return def;
    return SafeRd<float>(obj, Off(p) + 4 * index, def);
}
void* Obj(void* obj, const char* name)
{
    void* p = Prop(obj, name, "ObjectProperty");
    void* v = p ? SafeRd<void*>(obj, Off(p), nullptr) : nullptr;
    return IsLiveObject(v) ? v : nullptr;
}
std::string Str(void* obj, const char* name)
{
    void* p = Prop(obj, name, "StrProperty");
    return p ? FStringToUtf8((const FString*)((uint8_t*)obj + Off(p))) : std::string();
}

// UBoolProperty::BitMask is not at a fixed, verified offset in common.h. Learn it from two GRI bools whose bits the
// natives test directly: SurvivalMode = bit 0x4000 and KeystoneMode = bit 0x8000 of the dword at +0x720
// (rva 0xe98ef1 / 0xe98fbb, and URGameReplicationInfo::SetKeystoneMode in waves.cpp).
bool LearnBoolMask(void* gri)
{
    if (s_boolMaskOffset > 0) return true;
    void* s = Prop(gri, "SurvivalMode", "BoolProperty");
    void* k = Prop(gri, "KeystoneMode", "BoolProperty");
    if (!s || !k || Off(s) != 0x720 || Off(k) != 0x720) return false;
    for (int o = 0x90; o < 0x100; o += 4)
        if (SafeRd<uint32_t>(s, o, 0) == 0x4000 && SafeRd<uint32_t>(k, o, 0) == 0x8000) { s_boolMaskOffset = o; break; }
    Log("scaling: UBoolProperty::BitMask offset %#x", s_boolMaskOffset);
    return s_boolMaskOffset > 0;
}
int Bool(void* obj, const char* name)   // 1/0, or -1 if unknown
{
    void* p = Prop(obj, name, "BoolProperty");
    if (!p || s_boolMaskOffset <= 0) return -1;
    uint32_t mask = SafeRd<uint32_t>(p, s_boolMaskOffset, 0);
    if (!mask || (mask & (mask - 1))) return -1;
    return (SafeRd<uint32_t>(obj, Off(p), 0) & mask) ? 1 : 0;
}

// Calls a script (non-native) function or event without parameters; returns ReturnValue.
bool CallNoArgs(void* obj, const char* funcPath, double* out)
{
    if (!A.processEvent || !obj) return false;
    void* fn = FindObjectByPath("Function", funcPath);
    if (!fn || (Rd<uint32_t>(fn, UE::FuncFlags) & 0x400 /*FUNC_Native*/)) return false;
    int size = Rd<uint16_t>(fn, UE::FuncParmsSize);
    if (size <= 0 || size > 256) return false;
    void* ret = FindProperty(fn, "ReturnValue");
    if (!ret) return false;
    alignas(16) uint8_t parms[256] = {};
    {
        Unguard game;
        ((FnProcessEvent)A.processEvent)(obj, fn, parms, nullptr);
    }
    std::string t = ClassNameOf(ret);
    int o = Off(ret);
    if (o < 0 || o + 4 > size) return false;
    if (t == "FloatProperty") *out = Rd<float>(parms, o);
    else if (t == "IntProperty") *out = Rd<int32_t>(parms, o);
    else return false;
    return true;
}

struct PlayerRow
{
    std::string name, key;
    int team = -1, level = -1, accountLevel = -1, bot = -1, disconnected = -1;
    float cap = -1;
};

int TeamOf(void* pri)
{
    void* team = Obj(pri, "Team");
    return team ? Int(team, "TeamIndex", -1) : -1;
}

double HeroLevelFactor(int level)
{
    int l = level < 1 ? 1 : level;
    return std::pow(1.014, (l < 100 ? l : 100) - 1) + 0.00066 * (l > 100 ? l - 100 : 0);
}

void Report(const char* phase)
{
    void* wi = nullptr;
    if (A.gWorld && A.getWorldInfo && *(void**)A.gWorld)
    {
        using FnGetWorldInfo = void*(__fastcall*)(void*, int);
        Unguard game;
        wi = ((FnGetWorldInfo)A.getWorldInfo)(*(void**)A.gWorld, 0);
    }
    void* gri = Obj(wi, "GRI");
    void* game = Obj(wi, "Game");
    if (!gri || !IsA(gri, "RGameReplicationInfo")) { Log("scaling: %s: no RGameReplicationInfo", phase); return; }
    LearnBoolMask(gri);
    void* serverMgr = Obj(wi, "ServerManager");
    int survival = Bool(gri, "SurvivalMode"), keystone = Bool(gri, "KeystoneMode"), h2h = Bool(gri, "mbIsHeadToHead");
    int suggested = Int(gri, "SuggestedLevel"), difficulty = Int(gri, "MapDifficulty"), override_ = Int(gri, "PlayerCountOverride");
    void* gs = Obj(game, "mGameState");
    int readyCount = Int(gs, "PlayerReadyCount");
    double possible = -1, bonus = -1;
    if (game) CallNoArgs(game, "SpitfireGameInfo.GetNumPossiblePlayers", &possible);
    CallNoArgs(gri, "RGameReplicationInfo.GetPlayerCountPVEDamageBonus", &bonus);
    float table[5];
    for (int i = 0; i < 5; i++) table[i] = Float(gri, "PlayerCountPVEDamageBonuses", i);

    // PlayerPRIs (what GetTeamPlayerCount counts).
    std::vector<PlayerRow> rows;
    int team1Connected = 0, team1All = 0;
    if (void* ap = Prop(gri, "PlayerPRIs", "ArrayProperty"))
    {
        TArray<void*> arr = SafeRd<TArray<void*>>(gri, Off(ap), TArray<void*>{});
        for (int i = 0; arr.data && i < arr.num && i < 64; i++)
        {
            void* pri = SafeRd<void*>(arr.data, i * 8, nullptr);
            if (!IsLiveObject(pri)) continue;
            PlayerRow r;
            r.name = Str(pri, "PlayerName");
            r.key = Str(pri, "playerGUID");
            r.team = TeamOf(pri);
            r.level = Int(pri, "Level");
            r.bot = Bool(pri, "IsBot");
            r.disconnected = Bool(pri, "mbDisconnected");
            if (void* pawn = Obj(pri, "ControlledPawn"))
            {
                r.accountLevel = Int(pawn, "AccountLevel");
                r.cap = Float(pawn, "PVEDamageBonusCap");
            }
            if (r.team == 1) { team1All++; if (r.disconnected != 1) team1Connected++; }
            rows.push_back(r);
        }
    }
    double expectBonus = team1Connected >= 1 && team1Connected <= 5 && table[team1Connected - 1] > 0 ? table[team1Connected - 1] : 1.0;
    if (h2h == 1) expectBonus = -1;   // Sabotage uses GetNumPossiblePlayers instead
    // RUpgradePVEMinionsByPlayerCount1..5: HealthMax x / damage-to-"Damageable" x
    static const char* minionUpgrade[5] = {"HealthMax x0.72", "HealthMax x0.86, vs Damageable x1.25", "HealthMax x1.0, vs Damageable x1.5",
                                           "HealthMax x1.1, vs Damageable x1.75", "HealthMax x1.2, vs Damageable x2.0"};
    Log("scaling: %s: ServerManager %s, SurvivalMode %d KeystoneMode %d HeadToHead %d, SuggestedLevel (game.MapLevel) %d, "
        "MapDifficulty %d, PlayerReadyCount %d, PlayerCountOverride %d, GetNumPossiblePlayers() %.0f",
        phase, serverMgr ? ClassNameOf(serverMgr).c_str() : Prop(wi, "ServerManager", "ObjectProperty") ? "none (offline values)" : "unknown (no WorldInfo.ServerManager)", survival, keystone, h2h, suggested, difficulty,
        readyCount, override_, possible);
    Log("scaling: %s: team 1 players %d (connected %d) -> GetPlayerCountPVEDamageBonus() %.4f (expected %.4f; table %.4g/%.4g/%.4g/%.4g/%.4g)%s; "
        "minions spawned now get RUpgradePVEMinionsByPlayerCount%d (%s)",
        phase, team1All, team1Connected, bonus, expectBonus, table[0], table[1], table[2], table[3], table[4],
        expectBonus > 0 && bonus > 0 && std::fabs(bonus - expectBonus) > 1e-3 ? " MISMATCH" : "", team1All,
        team1All >= 1 && team1All <= 5 ? minionUpgrade[team1All - 1] : "none");
    for (auto& r : rows)
    {
        int lvl = r.accountLevel > 0 ? r.accountLevel : r.level;
        double levelF = HeroLevelFactor(lvl);
        double countF = survival != 0 ? (bonus > 0 ? bonus : expectBonus) : 1.0;   // unknown (-1): assume survival
        if (r.cap >= 0 && countF > r.cap) countF = r.cap;
        int mapLevel = survival != 0 ? suggested : 0;
        double gapF = (keystone == 1 || h2h == 1) ? 1.0 : std::fmax(1.0 - std::fmax((mapLevel - 2) - lvl, 0) * 0.02, 0.6);
        Log("scaling: %s:   '%s' key %s team %d%s%s: PRI.Level %d, pawn AccountLevel %d, PVEDamageBonusCap %.6g -> hero damage x%.3f "
            "(level %.3f * players %.3f * level gap %.2f)%s",
            phase, r.name.c_str(), r.key.c_str(), r.team, r.bot == 1 ? " bot" : "", r.disconnected == 1 ? " disconnected" : "", r.level,
            r.accountLevel, r.cap, levelF * countF * gapF, levelF, countF, gapF,
            r.accountLevel >= 0 && r.level >= 0 && r.accountLevel != r.level ? " (AccountLevel != PRI.Level)" : "");
    }
}

// Live: PreMatch.BeginState called SetStarRatingInfo(serverMgr.StarSystemDisabled, serverMgr.NormalParTime,
// serverMgr.EndlessWaveRatingThresholds). Offline it passes (false, 300, zeros); give it the server's map values.
void ApplyStarRating()
{
    if (s_starsApplied) return;
    s_starsApplied = true;
    MatchInfo m;
    EnterCriticalSection(&gMatchLock);
    m = gMatch;
    LeaveCriticalSection(&gMatchLock);
    if (m.modes.loaded)
    {
        Log("scaling: star rating: left to modes.cpp (server sent a modes block)");
        return;
    }
    if (!m.loaded || (m.parTimeSeconds <= 0 && m.endlessThresholds.empty()))
    {
        Log("scaling: star rating: no par time / Endless thresholds from the server; the offline values stay");
        return;
    }
    void* wi = nullptr;
    if (A.gWorld && A.getWorldInfo && *(void**)A.gWorld)
    {
        using FnGetWorldInfo = void*(__fastcall*)(void*, int);
        Unguard game;
        wi = ((FnGetWorldInfo)A.getWorldInfo)(*(void**)A.gWorld, 0);
    }
    void* gri = Obj(wi, "GRI");
    if (!gri || !IsA(gri, "RGameReplicationInfo")) { Log("scaling: star rating: no GRI"); return; }
    if (Obj(wi, "ServerManager")) { Log("scaling: star rating: a ServerManager exists; left to it"); return; }
    void* fn = FindObjectByPath("Function", "RGameReplicationInfo.SetStarRatingInfo");
    if (!fn || !A.processEvent || (Rd<uint32_t>(fn, UE::FuncFlags) & 0x400)) { Log("scaling: star rating: SetStarRatingInfo not callable"); return; }
    int size = Rd<uint16_t>(fn, UE::FuncParmsSize);
    void* pDisable = FindProperty(fn, "disableStarRating");
    void* pTime = FindProperty(fn, "normalTime");
    void* pTh = FindProperty(fn, "waveRatingThresholds");
    if (size <= 0 || size > 128 || !pDisable || !pTime || !pTh || Rd<int32_t>(pTh, UE::PropArrayDim) != 5 ||
        Off(pTime) + 4 > size || Off(pTh) + 20 > size || Off(pDisable) + 4 > size)
    {
        Log("scaling: star rating: unexpected SetStarRatingInfo parameters (size %d); not called", size);
        return;
    }
    int oldPar = Int(gri, "ParTimeForStar");
    int par = m.parTimeSeconds > 0 ? m.parTimeSeconds : (oldPar > 0 ? oldPar : 300);
    alignas(16) uint8_t parms[128] = {};
    Wr<uint32_t>(parms, Off(pDisable), 0);
    Wr<int32_t>(parms, Off(pTime), par);
    for (int i = 0; i < 5; i++) Wr<int32_t>(parms, Off(pTh) + 4 * i, i < (int)m.endlessThresholds.size() ? m.endlessThresholds[i] : 0);
    {
        Unguard game;
        ((FnProcessEvent)A.processEvent)(gri, fn, parms, nullptr);
    }
    Log("scaling: star rating: SetStarRatingInfo(false, %d, {%d,%d,%d,%d,%d}) as the ServerManager did (was par %d); GRI ParTimeForStar now %d, "
        "EndlessWaveRatingThresholds[0] %.0f",
        par, Rd<int32_t>(parms, Off(pTh)), Rd<int32_t>(parms, Off(pTh) + 4), Rd<int32_t>(parms, Off(pTh) + 8), Rd<int32_t>(parms, Off(pTh) + 12),
        Rd<int32_t>(parms, Off(pTh) + 16), oldPar, Int(gri, "ParTimeForStar"), Float(gri, "EndlessWaveRatingThresholds", 0));
}
} // namespace

void ScalingInstall()
{
    Guard("scaling: find functions", [] {
        s_fnPreMatchBegin = FindObjectByPath("Function", "RGameState.PreMatch.BeginState");
        s_fnInGameBegin = FindObjectByPath("Function", "RGameState.InGame.BeginState");
    });
    Log("scaling: watching PreMatch.BeginState (%p) and InGame.BeginState (%p)", s_fnPreMatchBegin, s_fnInGameBegin);
}

bool ScalingWatches(void* fn) { return fn && (fn == s_fnPreMatchBegin || fn == s_fnInGameBegin); }

void ScalingOnScriptCall(void* obj, void* fn)
{
    (void)obj;
    if (fn == s_fnPreMatchBegin)
    {
        Stage st("scaling: PreMatch");
        if (g.serverStarRating) Guard("scaling: star rating", [] { ApplyStarRating(); });
        if (g.scalingCheck) Guard("scaling: PreMatch report", [] { Report("PreMatch"); });
    }
    else if (fn == s_fnInGameBegin && g.scalingCheck)
    {
        Stage st("scaling: InGame");
        Guard("scaling: InGame report", [] { Report("InGame"); });
    }
}
