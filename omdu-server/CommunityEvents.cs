using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using NetworkProtocols;

namespace OmduServer;

// Community events (RServiceConfigs / RCommunityEventMgr / UIPlayerProfileCommunityEventTabCntr).
// The live events were authored on an admin web site and their data is lost, so by default there are none.
// An operator can define events in community_events.json next to the server: a JSON array of
// PlayerCommunityEventsForNetwork objects (EventID, EventName, EventDescription, PreStartOn, StartOn, EndOn,
// PostEndOn, IsPrimary, EventGoals...). They are pushed at login (stage picked from the dates) and served to
// CommunityEventDataRequest, which the client sends after AdminWebCommunityEventsUpdatedPush.
// SplashImageCDNPath is relative to BaseCDNContentURL (UICommunityEventDisplay/Summary: Path.Combine(cdn, path)): put the
// image in the server's cdn folder (CdnContent.cs). Leaving it empty makes the client log a warning per event.
// Progress, completion and rewards: CommunityEventProgress.cs. Reward entries: see AwardEntryConverter below.
// Live reward pattern, for operators writing events (SOURCE: Steam news "Orc Invasion Weekend Event!" Aug 3 2017,
// "Unchained Invasion!" Aug 17 2017, "Wu Xing Invasion Event Live" Nov 3 2017): four daily community challenges, "each
// successfully completed challenge will award a chest to participants, with escalating rewards as the event
// progresses"; "If all 4 challenges are successfully completed, all participants will also receive a bonus Rift Lord
// chest" (EventChestGUID 4); the Wu Xing event gave every participant a skin (Imperial Tundra). Community XP boosts
// (EventBoosts) are shown by the post-game panel as CommunityEventXPBoostAward steps (x2 animates as "double").
// Release 2.3 notes describe goal rewards as "Bonus XP, bonus skulls, that sort of thing". Exact amounts: not published.
public static class CommunityEvents
{
    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        Converters = { new AwardEntryConverter(), new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    private static string _path;
    private static DateTime _stamp;
    private static List<PlayerCommunityEventsForNetwork> _events = new();

    public static void Init(string baseDir) => _path = Path.Combine(baseDir, "community_events.json");

    public static List<PlayerCommunityEventsForNetwork> Events
    {
        get
        {
            try
            {
                if (_path == null || !File.Exists(_path)) return _events = new List<PlayerCommunityEventsForNetwork>();
                var stamp = File.GetLastWriteTimeUtc(_path);
                if (stamp != _stamp)
                {
                    _events = JsonSerializer.Deserialize<List<PlayerCommunityEventsForNetwork>>(File.ReadAllText(_path), Opts) ?? new();
                    foreach (var e in _events)
                    {
                        e.EventName ??= string.Empty;
                        e.EventDescription ??= string.Empty;
                        e.SplashImageCDNPath ??= string.Empty;
                        e.FullEventRewards ??= new BaseAwardItem();
                        e.PartialEventRewards ??= new BaseAwardItem();
                        e.EventGoals ??= new List<PlayerCommunityEventGoalsForNetwork>();
                        e.EventBoosts ??= new List<PlayerCommunityEventBoostForNetwork>();
                        TypeRewards(e);
                    }
                    _stamp = stamp;
                    Log.Info($"community events: {_events.Count} loaded from {_path}");
                }
            }
            catch (Exception ex)
            {
                Log.Warn("community_events.json unreadable: " + ex.Message);
            }
            return _events;
        }
    }

    // The client builds its reward views from the award item's concrete class (RDBPlayerReward.MakeFromBaseAwardItem), so
    // the plain BaseAwardItem objects read from JSON become the community-event award classes.
    private static void TypeRewards(PlayerCommunityEventsForNetwork e)
    {
        static T Copy<T>(BaseAwardItem from, T to) where T : BaseAwardItem { to.Awards.AddRange(from?.Awards ?? new List<BaseAwardEntry>()); return to; }
        e.FullEventRewards = Copy(e.FullEventRewards, new CommunityEventFullAwardItem { EventID = e.EventID });
        e.PartialEventRewards = Copy(e.PartialEventRewards, new CommunityEventPartialAwardItem { EventID = e.EventID });
        foreach (var g in e.EventGoals)
        {
            g.GoalName ??= string.Empty; g.GoalDescription ??= string.Empty; g.GoalIconName ??= string.Empty;
            g.GoalContributionTextSingular ??= string.Empty; g.GoalContributionTextPlural ??= string.Empty;
            g.GoalEventRewards = Copy(g.GoalEventRewards, new CommunityEventGoalAwardItem { EventID = e.EventID, GoalID = g.GoalID });
            g.IndividualContributions ??= new List<PlayerCommunityEventsIndividualContributionsForNetwork>();
            foreach (var ic in g.IndividualContributions)
                ic.IndividualContributionRewards = Copy(ic.IndividualContributionRewards,
                    new CommunityEventIndividualContributionAwardItem { EventID = e.EventID, GoalID = g.GoalID, IndividualContributionID = ic.ContributionID });
        }
        foreach (var b in e.EventBoosts) { b.Title ??= string.Empty; b.Description ??= string.Empty; }
    }

    // Reward entries in community_events.json: {"Type": "Gold"|"Skulls"|"Gibs"|"XP"|"Item"|"Chest", "Quantity": n, "Guid": id}
    // (Guid = item GUID for Item, EventChests.xml chest GUID for Chest).
    public sealed class AwardEntryConverter : System.Text.Json.Serialization.JsonConverter<BaseAwardEntry>
    {
        public override BaseAwardEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var o = doc.RootElement;
            string Str(string n) => o.EnumerateObject().FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Value is var v && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            ulong Num(string n) => o.EnumerateObject().FirstOrDefault(p => p.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Value is var v && v.ValueKind == JsonValueKind.Number ? v.GetUInt64() : 0;
            uint q = (uint)Math.Max(1, Num("Quantity"));
            ulong guid = Num("Guid");
            return (Str("Type") ?? string.Empty).ToLowerInvariant() switch
            {
                "gold" => new GoldCredit { Quantity = q, HardAwardType = HardAwardTypes.Gold },
                "gibs" => new GibsCredit { Quantity = q, HardAwardType = HardAwardTypes.Gibs },
                "xp" => new BaseXP { Quantity = q, HardAwardType = HardAwardTypes.XP },
                "item" => new ItemAward { AwardInventoryGUID = guid, Quantity = q, HardAwardType = HardAwardTypes.ItemCredit },
                "chest" => new ChestAward { EventChestGUID = guid, Quantity = q, HardAwardType = HardAwardTypes.EventChest },
                _ => new SkullsCredit { Quantity = q, HardAwardType = HardAwardTypes.Skulls },
            };
        }

        public override void Write(Utf8JsonWriter writer, BaseAwardEntry value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("Type", value switch { GoldCredit => "Gold", GibsCredit => "Gibs", BaseXP => "XP", ItemAward => "Item", ChestAward => "Chest", _ => "Skulls" });
            writer.WriteNumber("Quantity", value.Quantity);
            if (value is ItemAward ia) writer.WriteNumber("Guid", ia.AwardInventoryGUID);
            if (value is ChestAward ca) writer.WriteNumber("Guid", ca.EventChestGUID);
            writer.WriteEndObject();
        }
    }

    // The login push (Handlers.Config sends it with the server proto data).
    // viewer: the logged-in player, for the personal mod-mode page (ProgressModPage); null before the login.
    public static PushPlayerCommunityEventsListForNetwork BuildList(PlayerAccount viewer = null)
    {
        var now = DateTime.UtcNow;
        var list = new PushPlayerCommunityEventsListForNetwork();
        foreach (var e in Events)
        {
            if (now < e.StartOn) list.EventsInPreStartStage.Add(e);
            else if (now < e.EndOn) list.EventsInRunningStage.Add(e);
            else if (now < e.PostEndOn) list.EventsInPostEndStage.Add(e);
        }
        ProgressModPage.AddEvents(list, viewer);
        return list;
    }

    public static void Register()
    {
        ClientSession.OnSocial<CommunityEventDataRequest>((s, m) =>
        {
            var e = Events.FirstOrDefault(x => x.EventID == m.CommunityEventID);
            if (e == null)
            {
                Log.Info($"[{s.SessionId}] community event {m.CommunityEventID} requested but not defined");
                return;
            }
            s.SafeSend(new CommunityEventDataResponse { CommunityEventData = e }, m);
        });
    }
}
