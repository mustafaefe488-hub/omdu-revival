using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// The match area's view of a map. The catalog itself (IDs, umaps, buckets) is owned by the config area
// (ConfigData.Maps, sent to the client by Handlers.Config as GameMapList); this is just an adapter so lobby and
// launch code have one small type to work with.
public sealed class MatchMapInfo
{
    public ulong Id { get; init; }
    public string UMap { get; init; }               // e.g. "PvE_Sewers.umap"
    public string DisplayName { get; init; }
    public eMapGameType Type { get; init; }
    public int SuggestedLevel { get; init; } = 1;   // enemy level -> DefaultOfflineSuggestedLevel
    public ulong HeroGuid { get; init; }             // forced hero (tutorials)
    public int[] EndlessThresholds { get; init; } = System.Array.Empty<int>();   // waves cleared for 1..5 stars (Endless)
    public uint NumWaves { get; init; }              // GameMap.NumWaves (post-game "wave X/Y")
    public ulong ParTimeSeconds { get; init; }       // GameMap.NormalParTime (post-game par-time star row)
    public string ChallengeCode { get; init; } = "";  // DefaultOfflineWeeklyChallenge: selects the onslaught's "WC..." wave block and final wave

    // The wave the game should end on, as the live game computed it: ROnslaught.GetGameEndingWave (native, rva 0xfa4b80)
    // picks the onslaught's GameEndingWaves entry for the WeeklyChallenge code, else the first LevelMax >= SuggestedLevel;
    // SurvivalStats / ChallengeTable carry exactly those values (checked against re/uc for all 55 battlegrounds). The
    // hook only logs it next to the game's own value and uses it if the game left GRI.GameEndingWave at its class
    // default (30). 0 = no fixed end or not known offline: Endless (MapDifficulty 5 -> GetGameEndingWave returns 0, the
    // map's RGameOverride.FinalEndlessWave may set one), tutorials, and Sabotage (its HeadToHeadLevelMax entries need the
    // live cross-server manager; offline the game uses the LevelMax entries).
    public uint ExpectedGameEndingWave => Type is eMapGameType.MapGameType_Survival or eMapGameType.MapGameType_Challenge ? NumWaves : 0;

    // DefaultGame.ini [SpitfireGame.RGameReplicationInfo] DefaultOfflineDifficulty: 1 = survival, 5 = endless
    // (values from Project Rechained's GameMode table).
    public int OfflineGameModeId => Type == eMapGameType.MapGameType_Rift ? 5 : 1;

    public static MatchMapInfo From(ConfigData.MapDef m) => m == null ? null : new MatchMapInfo
    {
        Id = m.Id,
        UMap = m.UMap,
        DisplayName = m.DisplayName,
        Type = m.Type,
        SuggestedLevel = m.EnemyLevel <= 0 ? 1 : m.EnemyLevel,
        HeroGuid = m.HeroGuid,
        EndlessThresholds = m.EndlessThresholds?.ToArray() ?? System.Array.Empty<int>(),
        NumWaves = m.NumWaves,
        ParTimeSeconds = m.ParTimeSeconds,
        ChallengeCode = m.ChallengeCode ?? "",
    };
}

public static class MatchMaps
{
    public static MatchMapInfo Find(ulong id) => MatchMapInfo.From(ConfigData.FindMap(id));

    public static eMapGameType MapTypeFor(eGameType type) => type switch
    {
        eGameType.PVERift => eMapGameType.MapGameType_Rift,
        eGameType.MatchmadeSabotage or eGameType.DirectSabotage => eMapGameType.MapGameType_Sabotage,
        eGameType.Challenge or eGameType.MatchmadeChallenge => eMapGameType.MapGameType_Challenge,
        eGameType.Tutorial => eMapGameType.MapGameType_Tutorial,
        _ => eMapGameType.MapGameType_Survival,
    };

    // A sane default when the client did not name a map (matchmaking, keystones).
    public static MatchMapInfo DefaultFor(eGameType type)
    {
        var want = MapTypeFor(type);
        if (want == eMapGameType.MapGameType_Challenge && ConfigData.FindMap(ConfigData.BuildActiveChallenge(System.DateTime.UtcNow).GameMapID) is { } ch)
            return MatchMapInfo.From(ch);
        return MatchMapInfo.From(ConfigData.Maps.FirstOrDefault(m => m.Type == want) ?? ConfigData.Maps.First(m => m.Type == eMapGameType.MapGameType_Survival));
    }
}
