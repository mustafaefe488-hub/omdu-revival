using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Config area: the server-only game configuration the client waits for before it lets the player log in
// (RServiceConfigs.HaveAllConfigsArrived), plus a few read-only content requests. All tables live in ConfigData*.cs.
//
// Serialization rules learned from the client's ArrayManager (they matter for every area):
//  * BaseAwardItem / BaseAwardEntry are written with a type id looked up by exact runtime type; the BASE classes
//    have no id and arrive as null. Always use a concrete subclass (LevelUnlockAward, DailyLoginAward, SkullsCredit...).
//  * Every other nested object (PacketChallenge, GameMap, ...) is written without a null check: null throws here.
//  * Strings may be null (written as ""); lists must not be null.
public sealed partial class ClientSession
{
    static partial void RegisterConfig()
    {
        WireConfigIntoOtherAreas();

        // Home page waits for the map list (RHomePageMgr.MapDataReady). The client replaces its whole list with the
        // answer, so the filter is ignored and the full catalog is always sent.
        On<RequestMapList>((s, m) => s.Send(ConfigData.BuildGameMapList(), m));

        // Home and store pages wait for this (RSceneMgr.DynamicContentReady) before they finish starting up.
        // Content and its CDN files: SceneContent.cs, CdnContent.cs.
        On<RequestSceneContent>((s, m) => s.Send(SceneContent.Build(m.SceneID, s.HttpBaseUrl), m));

        // Streamer mode is disabled by GameModeConfig.xml (AllowStreamerMode=false); just acknowledge.
        On<RequestStreamerAPIStateChange>((s, m) =>
            s.Send(new ResponseStreamerAPIStateChange { Status = eStreamerAPIResponseStatus.Success }, m));

        // Leaderboards (map, challenge, keystone, sabotage) are computed from stored results in LeaderboardSystem.cs.
    }

    // Hands the same tables to the account and match areas so that what the client is told and what the server
    // grants agree. Both areas expose settable hooks for exactly this (AccountRules.*, MatchAccountBridge.*).
    private static void WireConfigIntoOtherAreas()
    {
        AccountRules.LevelCurve = ConfigData.BuildLevelCurve();
        AccountRules.LevelUnlocks = ConfigData.BuildLevelUnlocks();
        AccountRules.DailyLoginRewards = ConfigData.BuildDailyLoginRewards();
        AccountRules.Campaigns = ConfigData.Campaigns;
        AccountRules.Buckets = ConfigData.BuildBattlegroundBuckets();
        AccountRules.TrapTiers = ConfigData.BuildTrapTiers();
        AccountRules.Achievements = ConfigData.BuildAchievements();
        AccountRules.ActiveChallenge = ConfigData.BuildActiveChallenge(DateTime.UtcNow);

        MatchAccountBridge.CampaignMissionLookup = ConfigData.FindCampaignMission;
        MatchAccountBridge.ActiveChallenge = () => ConfigData.BuildActiveChallenge(DateTime.UtcNow);
    }

    partial void SendServerProtoData(BotNetMessage request)
    {
        var challenge = ConfigData.BuildActiveChallenge(DateTime.UtcNow);
        AccountRules.ActiveChallenge = challenge;   // the week may have rolled over since startup

        // Exactly the eleven flags of RServiceConfigs.HaveAllConfigsArrived, in the client's order.
        SendCached(ConfigPackets.LevelUnlocks, request);   // ~330 KB, never changes: serialized once (PacketCache.cs)
        Send(new ResponseLevelCurve { LevelCurve = ConfigData.BuildLevelCurve() }, request);
        Send(DashboardConfigsForThisClient(), request);
        Send(ConfigData.BuildGuildCreationRequirements(), request);
        Send(new ResponseCampaignDefinitions { Campaigns = ConfigData.Campaigns }, request);
        // Battleground before Sabotage: both merge into the same bucket objects by BucketID; the battleground handler
        // also inserts the client-side Prologue bucket 0.
        Send(new ResponseBattlegroundBuckets { Buckets = ConfigData.BuildBattlegroundBuckets() }, request);
        Send(new PushActiveChallenge { Challenge = challenge }, request);
        Send(new ResponseEventChestContents { EventChests = ConfigData.BuildEventChestContents() }, request);
        Send(new PushAnimaticDefinitions(), request);   // empty: GameModeConfig.xml has AllowAnimatics=false
        Send(new ResponseSabotageBuckets { Buckets = ConfigData.BuildSabotageBuckets() }, request);
        Send(new PushSabotageRankingDefinition { SabotageTierRankingDefinitions = ConfigData.BuildSabotageRankings() }, request);

        // Not part of HaveAllConfigsArrived, but read without null checks later:
        //  * SabotageBaseSet (UICardItemConsumable) stays null until this push arrives.
        // ResponseDailyLoginRewards is NOT sent here: it goes out with PushDailyLoginReward in the post-login packets
        // (ClientSession.GrantDailyLoginIfDue), see there.
        Send(new PushBaseSabotageItems { ItemGUIDs = ConfigData.BaseSabotageItems.ToList() }, request);
        // Achievement protos: RServiceAchievement only knows achievements from this response; without it every
        // PushPlayerAchievements entry is dropped ("Could not find RDBAchievement"). Sent once per connection so
        // re-pushes do not re-trigger completion alerts.
        Send(new ResponseAchievementsProto { Achievements = AccountRules.Achievements.ToList() }, request);
        // Community events: none. Both pushes are needed for ConfigService.CommunityEventDataArrived, which the
        // community event widget waits on.
        Send(CommunityEvents.BuildList(), request);   // empty unless community_events.json defines events
        Send(CommunityEventProgress.BuildUpdate(), request);   // goal totals (CommunityEventProgress.cs)
    }

    // Address of our HTTP server as this client reaches it (a friend's PC uses the host it typed, not 127.0.0.1).
    internal string HttpBaseUrl => HttpFrontend.BaseUrlFor(MatchRemoteAddress);

    // ConfigData builds the URLs against http://127.0.0.1:8080/; point them at the address and port this client
    // actually uses. BaseCDNContentURL must end with '/': the client appends with Path.Combine and string.Format.
    private ResponseDashboardConfigs DashboardConfigsForThisClient()
    {
        var r = ConfigData.BuildDashboardConfigs();
        string local = ConfigData.LocalBaseUrl, mine = HttpBaseUrl;
        string Fix(string u) => !string.IsNullOrEmpty(u) && u.StartsWith(local, StringComparison.OrdinalIgnoreCase) ? mine + u[local.Length..] : u;
        r.BaseCDNContentURL = Fix(r.BaseCDNContentURL);
        if (!string.IsNullOrEmpty(r.BaseCDNContentURL) && !r.BaseCDNContentURL.EndsWith("/")) r.BaseCDNContentURL += "/";
        r.TermsOfServiceUrl = Fix(r.TermsOfServiceUrl);
        r.ResetPasswordUrl = Fix(r.ResetPasswordUrl);
        r.ForumsUrl = Fix(r.ForumsUrl);
        r.LoginUrl = Fix(r.LoginUrl);
        r.RegisterUrl = Fix(r.RegisterUrl);
        r.EULAUrl = Fix(r.EULAUrl);
        r.LeaderboardUrl = Fix(r.LeaderboardUrl);
        r.CustomerServiceUrl = Fix(r.CustomerServiceUrl);
        r.PlayerReportingUrl = Fix(r.PlayerReportingUrl);
        r.ChestContentsURL = Fix(r.ChestContentsURL);
        r.GFAccountRecoveryURL = Fix(r.GFAccountRecoveryURL);
        r.ReferAFriendURL = Fix(r.ReferAFriendURL);
        return r;
    }
}
