// Match configuration from the server (GET <base>/config) and the loadout ini files it turns into.
//
// Server answer (OmduServer MatchResults.Describe):
//   { matchId, lobbyId, gameType, mapId, umap, gameModeId, suggestedLevel, [playerLevel],
//     players: [ { joinKey, name, team, isBot, hero, playerLevel, characterData: [[key, value], ...] } ] }
// (the match-level playerLevel is the average human level; the per-seat one is informational)
// characterData is exactly what MatchGameFiles.BuildCharacter writes into
// [RCharacterData_<joinKey> RCharacterData] (PawnTemplateName, PlayerSkinName, EquippableInventory=(...), ...),
// so the server stays the single owner of the GUID -> template mapping.
#include "common.h"
#include "json.h"
#include <set>

MatchInfo gMatch;
CRITICAL_SECTION gMatchLock;

static std::wstring ConfigUrl()
{
    std::wstring u = g.serverBase;
    while (!u.empty() && u.back() == L'/') u.pop_back();
    u += L"/config?";
    if (!g.matchId.empty()) u += L"match=" + g.matchId + L"&";
    u += L"key=" + (g.playerGuid.empty() ? std::wstring(L"0") : g.playerGuid);
    return u + SideQuery();
}

// Sabotage: each team's world asks for (and reports) its own side of the match.
std::wstring SideQuery() { return g.side == 1 || g.side == 2 ? L"&side=" + std::to_wstring(g.side) : std::wstring(); }

static bool ParseMatch(const std::string& body, MatchInfo& m)
{
    JValue root;
    if (!JParser(body).Parse(root) || root.type != JValue::Object) return false;
    m.matchId = root["matchId"].Str();
    m.umap = root["umap"].Str();
    m.gameType = root["gameType"].Str();
    m.gameModeId = (int)root["gameModeId"].Int(1);
    m.suggestedLevel = (int)root["suggestedLevel"].Int(1);
    m.playerLevel = (int)root["playerLevel"].Int(0);
    m.weeklyChallenge = root["weeklyChallenge"].Str();
    m.gameEndingWave = (int)root["gameEndingWave"].Int(-1);
    m.parTimeSeconds = (int)root["parTimeSeconds"].Int(0);
    for (auto& t : root["endlessWaveRatingThresholds"].a)
        if (m.endlessThresholds.size() < 5) m.endlessThresholds.push_back((int)t.Int(0));
    const JValue& md = root["modes"];
    if (md.type == JValue::Object)
    {
        ModeInfo& x = m.modes;
        x.loaded = true;
        x.starSystemDisabled = md["starSystemDisabled"].Truthy();
        x.parTime = (int)md["parTime"].Int(0);
        for (size_t i = 0; i < 5; i++) x.endlessThresholds[i] = (int)md["endlessThresholds"][i].Int(0);
        const JValue& k = md["keystone"];
        if (k.type == JValue::Object)
        {
            x.keystone = true;
            x.keystoneTier = (int)k["tier"].Int(1);
            x.bucketNameLocKey = k["bucketNameLocKey"].Str();
            x.attemptsRemaining = (int)k["attemptsRemaining"].Int(3);
            x.attemptsAllowed = (int)k["attemptsAllowed"].Int(3);
            for (auto& n : k["modifiers"].a)
                if (n.type == JValue::String && !n.s.empty()) x.keystoneModifiers.push_back(n.s);
        }
    }
    for (auto& p : root["players"].a)
    {
        MatchPlayer mp;
        mp.joinKey = (int)p["joinKey"].Int();
        mp.name = p["name"].Str();
        mp.team = (int)p["team"].Int();
        mp.isBot = p["isBot"].Truthy();
        for (auto& kv : p["characterData"].a)
            if (kv.type == JValue::Array && kv.a.size() >= 2) mp.characterData.emplace_back(kv[(size_t)0].Str(), kv[(size_t)1].Str());
        m.players.push_back(std::move(mp));
    }
    // This world's bots and human count (Sabotage: one team; otherwise the whole lobby). Older servers omit them.
    if (root["worldBots"].type == JValue::Array)
    {
        m.hasWorld = true;
        for (auto& b : root["worldBots"].a) m.worldBots.push_back((int)b.Int());
        m.worldHumans = (int)root["worldHumans"].Int(0);
    }
    m.headToHeadLevel = (int)root["sabotage"]["headToHeadLevel"].Int(0);
    m.h2hName = root["sabotage"]["name"].Str();
    m.loaded = true;
    return true;
}

bool FetchMatch(int tries)
{
    if (g.serverBase.empty()) { Log("match: no -omduresults=<url>; not asking the server"); return false; }
    std::wstring url = ConfigUrl();
    for (int i = 0; i < tries; i++)
    {
        std::string body;
        int st = HttpRequest(url, "GET", "", &body, 3000);
        Log("match: GET %s -> %d (%zu bytes)", Narrow(url).c_str(), st, body.size());
        if (st == 200)
        {
            MatchInfo m;
            if (ParseMatch(body, m))
            {
                EnterCriticalSection(&gMatchLock);
                gMatch = m;
                LeaveCriticalSection(&gMatchLock);
                Log("match: %s %s mode %d level %d, %zu seat(s), weekly challenge '%s', final wave %d, par time %d s, endless thresholds %zu, "
                    "player level %d", m.matchId.c_str(), m.umap.c_str(), m.gameModeId, m.suggestedLevel, m.players.size(),
                    m.weeklyChallenge.c_str(), m.gameEndingWave, m.parTimeSeconds, m.endlessThresholds.size(), m.playerLevel);
                Log("match: %s %s mode %d level %d, %zu seat(s), weekly challenge '%s', final wave %d", m.matchId.c_str(), m.umap.c_str(),
                    m.gameModeId, m.suggestedLevel, m.players.size(), m.weeklyChallenge.c_str(), m.gameEndingWave);
                if (m.modes.loaded)
                    Log("match: modes: par time %d s, endless star waves %d/%d/%d/%d/%d%s%s", m.modes.parTime, m.modes.endlessThresholds[0],
                        m.modes.endlessThresholds[1], m.modes.endlessThresholds[2], m.modes.endlessThresholds[3], m.modes.endlessThresholds[4],
                        m.modes.starSystemDisabled ? ", star system disabled" : "",
                        m.modes.keystone ? ", Chaos Trial" : "");
                if (m.modes.keystone)
                    Log("match: Chaos Trial: tier %d, bucket '%s', lives %d/%d, %zu modifier(s)", m.modes.keystoneTier, m.modes.bucketNameLocKey.c_str(),
                        m.modes.attemptsRemaining, m.modes.attemptsAllowed, m.modes.keystoneModifiers.size());
                for (auto& p : m.players)
                    Log("match:   key %d '%s' team %d%s, %zu loadout line(s)", p.joinKey, p.name.c_str(), p.team, p.isBot ? " bot" : "", p.characterData.size());
                if (m.hasWorld)
                    Log("match: this world: %d human(s), %zu bot(s); Sabotage level %d, link '%s' (command line '%s', side %d)", m.worldHumans,
                        m.worldBots.size(), m.headToHeadLevel, m.h2hName.c_str(), Narrow(g.h2hName).c_str(), g.side);
                return true;
            }
            Log("match: unparseable answer");
            return false;
        }
        if (st == 404) return false;    // the server does not know this match
        if (i + 1 < tries) Sleep(1000);  // not after the last try: IsKnownJoinKey runs this on the game thread
    }
    return false;
}

bool IsKnownJoinKey(int key, bool refetch)
{
    auto known = [key]() {
        EnterCriticalSection(&gMatchLock);
        bool k = false;
        for (auto& p : gMatch.players) k |= p.joinKey == key;
        LeaveCriticalSection(&gMatchLock);
        return k;
    };
    if (known()) return true;
    if (refetch && FetchMatch(1)) return known();
    return false;
}

bool WriteLoadoutIni()
{
    MatchInfo m;
    EnterCriticalSection(&gMatchLock);
    m = gMatch;
    LeaveCriticalSection(&gMatchLock);
    if (!m.loaded || m.players.empty()) return false;

    std::wstring cfg = g.gameRoot + L"SpitfireGame\\Config\\";
    IniEdit chars;
    chars.removeNineDigitCharacterSections = true;   // seats of earlier matches (join keys are 9 digits)
    for (auto& p : m.players)
    {
        if (p.characterData.empty()) continue;
        std::vector<std::wstring> lines;
        for (auto& kv : p.characterData) lines.push_back(Widen(kv.first) + L"=" + Widen(kv.second));
        chars.replaceSections.emplace_back(L"RCharacterData_" + std::to_wstring(p.joinKey) + L" RCharacterData", lines);
    }
    bool ok = ApplyIniEdit(cfg + L"DefaultCharacterData.ini", chars);

    int humans = 0;
    std::vector<std::wstring> bots;
    if (m.hasWorld)
    {
        humans = m.worldHumans;
        for (int k : m.worldBots) bots.push_back(std::to_wstring(k));
    }
    else
        for (auto& p : m.players)
            if (p.isBot) bots.push_back(std::to_wstring(p.joinKey));
            else humans++;
    IniEdit game;
    const wchar_t* gri = L"SpitfireGame.RGameReplicationInfo";
    game.setKeys.emplace_back(gri, L"DefaultOfflineDifficulty", std::to_wstring(m.gameModeId));
    game.setKeys.emplace_back(gri, L"DefaultOfflineSuggestedLevel", std::to_wstring(m.suggestedLevel < 1 ? 1 : m.suggestedLevel));
    // RGameState.PreMatch passes it to SetOnslaughtInfo: selects the onslaught's "WC..." wave block and final wave.
    // Always written: "" clears the code of an earlier challenge match.
    game.setKeys.emplace_back(gri, L"DefaultOfflineWeeklyChallenge", Widen(m.weeklyChallenge));
    if (m.playerLevel > 0) game.setKeys.emplace_back(gri, L"DefaultOfflinePlayerLevel", std::to_wstring(m.playerLevel));
    game.setKeys.emplace_back(gri, L"PlayerCountOverride", std::to_wstring(humans < 1 ? 1 : humans));
    // RGameState.PreMatch: SetOnslaughtInfo(..., DefaultOfflineHeadToHeadLevel) -> GRI.SabotageLevel, the level the
    // onslaught's Sabotage wave blocks are picked by (only read once the world is linked, see sabotage.cpp).
    // Always written: 0 clears the level of an earlier Sabotage match.
    game.setKeys.emplace_back(gri, L"DefaultOfflineHeadToHeadLevel", std::to_wstring(m.headToHeadLevel > 0 ? m.headToHeadLevel : 0));
    game.setKeys.emplace_back(gri, L"DefaultOfflinePauseTimerDurationInSeconds", L"999999");
    // Chaos Trial: RGameState.PreMatch (offline branch) hands these to GRI.SetKeystoneInformation as they are.
    if (m.modes.keystone)
    {
        game.setKeys.emplace_back(gri, L"DefaultOfflineKeystoneTier", std::to_wstring(m.modes.keystoneTier < 1 ? 1 : m.modes.keystoneTier));
        game.setKeys.emplace_back(gri, L"DefaultOfflineKeystoneBucketNameLocKey", Widen(m.modes.bucketNameLocKey));
        game.setKeys.emplace_back(gri, L"DefaultOfflineKeystoneAttemptsRemaining", std::to_wstring(m.modes.attemptsRemaining));
        game.setKeys.emplace_back(gri, L"DefaultOfflineKeystoneAttemptsAllowed", std::to_wstring(m.modes.attemptsAllowed));
    }
    game.setLists.emplace_back(L"SpitfireGame.RGameState", L".DebugBotPlayerIDs", bots);
    ok &= ApplyIniEdit(cfg + L"DefaultGame.ini", game);
    Log("loadout: wrote %zu character section(s) and game settings to %s: %s", chars.replaceSections.size(), Narrow(cfg).c_str(), ok ? "ok" : "FAILED");
    return ok;
}

// The host's listen server is up: tell the server, which then sends the other players their DataStartGame (it holds
// them back until this call, or a fallback timeout, so a slow-loading host is not joined before it listens).
static DWORD WINAPI NotifyListeningThread(LPVOID)
{
    std::wstring u = g.serverBase;
    while (!u.empty() && u.back() == L'/') u.pop_back();
    u += L"/listening?";
    if (!g.matchId.empty()) u += L"match=" + g.matchId + L"&";
    u += L"key=" + (g.playerGuid.empty() ? std::wstring(L"0") : g.playerGuid);
    u += SideQuery();
    for (int i = 0; i < 3; i++)
    {
        int st = HttpRequest(u, "GET", "", nullptr, 3000);
        Log("match: GET %s -> %d", Narrow(u).c_str(), st);
        if (st == 200 || st == 404) break;
        Sleep(1000);
    }
    return 0;
}

void NotifyListening()
{
    static LONG once = 0;
    if (g.serverBase.empty() || InterlockedExchange(&once, 1)) return;
    HANDLE t = CreateThread(nullptr, 0, NotifyListeningThread, nullptr, 0, nullptr);
    if (t) CloseHandle(t);
    else Log("match: could not start the /listening notifier (%lu)", GetLastError());
}
