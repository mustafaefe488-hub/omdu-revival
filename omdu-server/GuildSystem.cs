using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NetworkProtocols;

namespace OmduServer;

// Guilds (RServiceGuild, RGuildPanelHome / RGuildPanelCreateOrJoin / RGuildPanelLeaderboards, UIGuildCreationPanel).
// Stored in SocialStore. Rank rules follow the client's own RGuildPanelHome.Can* checks:
//   Leader: everything; cannot leave (must assign a leader or disband).
//   Officer: MOTD, invites, applications, promote Member->Officer, kick Members.
//   Member: leave.
// Every change is pushed to all online members (PushGuildMemberEntry*, PushGuildDetailUpdate, PushGuildMOTD,
// PushGuildTransactionLogEntryAdded); the affected player gets PushGuildApplicationAccepted / PushLeftGuild /
// PushGuildDisbanded plus a fresh PushPlayerAccount (GuildID/GuildName/GuildTag).
public static class GuildSystem
{
    // GUESS: guild points per finished game (live values unknown). The client colours guild crests at 2.5k/5k/10k/15k.
    public const uint PointsPerGame = 50;
    public const uint PointsPerWin = 50;
    public static readonly TimeSpan AbsenteeLeaderAfter = TimeSpan.FromDays(30);   // GUESS

    private static SocialData D => SocialStore.Data;

    public static GuildCreationRequirements Requirements =>
        ConfigData.BuildGuildCreationRequirements().CreationRequirements ?? new GuildCreationRequirements { MinLevelToCreateGuild = 10, CostSkullsToCreateGuild = 5000, MaximumRosterSize = 50 };

    // ------------------------------------------------------------------ network builders

    public static GuildMemberEntry ToMemberEntry(GuildRecord g, GuildMemberRecord m)
    {
        var a = AccountDirectory.Get(m.AccountId);
        return new GuildMemberEntry
        {
            AccountSUID = m.AccountId,
            GuildID = g.Id,
            Name = a?.Name ?? "Player",
            GuildTag = g.Tag,
            GuildName = g.Name,
            Presence = SocialFriends.PresenceOf(m.AccountId),
            AccountLevel = Math.Max(1u, a?.Level ?? 1),
            Rank = m.Rank,
            LastLogin = a?.LastLoginUtc ?? m.Joined,
            DateJoined = m.Joined,
            ActiveGuildPoints = m.ActivePoints,
            LifetimeGuildPoints = m.LifetimePoints,
            AccumulatedTrickleGuildPoints = 0,
            SelectedBadge = a?.Nameplate?.Badge ?? 0,
            SelectedAvatar = a?.Nameplate?.Avatar ?? 0,
            SelectedBackground = a?.Nameplate?.Background ?? 0,
            SelectedTitle = a?.Nameplate?.Title ?? 0,
            IsRobotEmployee = false,
            PlayerBoosts = (a?.Boosts ?? new List<PlayerBoostRecord>()).Where(b => b.ExpiresUtc > DateTime.UtcNow)
                .Select(b => new PlayerBoostStatus { BoostType = b.Type, IsActive = true, Expiration = b.ExpiresUtc }).ToList(),
        };
    }

    public static List<GuildMemberEntry> Roster(GuildRecord g) =>
        g.Members.Values.OrderByDescending(m => m.Rank).ThenBy(m => m.Joined).Select(m => ToMemberEntry(g, m)).ToList();

    // The list is polymorphic on the wire: the base class serializes as "null", so each event needs its subclass.
    private static GuildLogEntryForNetwork NewLogEntry(eGuildTransactionLogEvent ev) => ev switch
    {
        eGuildTransactionLogEvent.CreateGuild => new CreateGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.DisbandGuild => new DisbandGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.AcceptApplication => new OfficerAcceptApplicationLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberLeft => new MemberLeaveGuildLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberPromoted => new PromoteMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberDemoted => new DemoteMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.LeaderAssigned => new AssignLeaderLogEntryForNetwork(),
        eGuildTransactionLogEvent.MemberKicked => new OfficerKickMemberLogEntryForNetwork(),
        eGuildTransactionLogEvent.AcceptInvite => new PlayerAcceptInviteLogEntryForNetwork(),
        eGuildTransactionLogEvent.SeasonalReward => new GuildSeasonalRewardLogEntryForNetwork(),
        eGuildTransactionLogEvent.AbsenteeLeaderReplaced => new AbsenteeLeaderReplacedLogEntryForNetwork(),
        eGuildTransactionLogEvent.ChangeMOTD => new ChangeMOTDLogEntryForNetwork(),
        _ => new ChangeDescriptionLogEntryForNetwork(),
    };

    public static GuildLogEntryForNetwork ToLog(GuildRecord g, GuildLogRecord l)
    {
        var e = NewLogEntry(l.Event);
        e.GuildID = g.Id;
        e.CreatedOn = l.CreatedOn;
        e.ActorAccountSUID = l.Actor;
        e.TargetAccountSUID = l.Target;
        e.EventType = l.Event;
        e.ActorPlayerName = l.Actor == 0 ? string.Empty : AccountDirectory.NameOf(l.Actor);
        e.TargetPlayerName = l.Target == 0 ? string.Empty : AccountDirectory.NameOf(l.Target);
        return e;
    }

    public static List<MMREntry> GuildMmr(GuildRecord g)
    {
        var list = new List<MMREntry>();
        foreach (var t in new[] { eGameType.MatchmadeSabotage })
        {
            var vals = g.Members.Keys.Select(AccountDirectory.Get).Where(a => a?.Mmr != null && a.Mmr.ContainsKey(t)).Select(a => a.Mmr[t]).ToList();
            if (vals.Count == 0) continue;
            list.Add(new MMREntry { GameType = t, MMR = vals.Average(v => v.Mmr), IsRanked = vals.Any(v => v.Ranked) });
        }
        return list;
    }

    public static GuildDetail ToDetail(GuildRecord g, bool withLog = true)
    {
        RollSeason(g);
        return new GuildDetail
        {
            ID = g.Id,
            Name = g.Name,
            Tag = g.Tag,
            ActivePoints = g.ActivePoints,
            LifetimePoints = g.LifetimePoints,
            AcceptingApplications = g.AcceptingApplications,
            GuildMMR = GuildMmr(g),
            MOTD = g.Motd ?? string.Empty,
            Description = g.Description ?? string.Empty,
            TransactionLog = withLog ? g.Log.Select(l => ToLog(g, l)).ToList() : new List<GuildLogEntryForNetwork>(),
            FoundedOn = g.FoundedOn,
        };
    }

    public static GuildApplication ToNet(GuildApplicationRecord r)
    {
        D.Guilds.TryGetValue(r.GuildId, out var g);
        return new GuildApplication
        {
            ApplicationID = r.Id, PlayerAccountID = r.AccountId, PlayerName = AccountDirectory.NameOf(r.AccountId),
            GuildID = r.GuildId, GuildName = g?.Name ?? string.Empty, GuildTag = g?.Tag ?? string.Empty,
            Message = r.Message ?? string.Empty, Status = r.Status, RequestDate = r.Created,
        };
    }

    public static GuildInvite ToNet(GuildInviteRecord r)
    {
        D.Guilds.TryGetValue(r.GuildId, out var g);
        return new GuildInvite
        {
            InviteID = r.Id, PlayerAccountID = r.AccountId, GuildID = r.GuildId, PlayerName = AccountDirectory.NameOf(r.AccountId),
            GuildName = g?.Name ?? string.Empty, GuildTag = g?.Tag ?? string.Empty, RequestDate = r.Created,
        };
    }

    // Weekly seasons (GUESS: the live season length is unknown). ActivePoints are the current season's points.
    public static ulong CurrentSeason()
    {
        var now = DateTime.UtcNow;
        return (ulong)(ISOWeek.GetYear(now) * 100 + ISOWeek.GetWeekOfYear(now));
    }

    private static void RollSeason(GuildRecord g)
    {
        ulong season = CurrentSeason();
        if (g.SeasonId == season) return;
        if (g.SeasonId != 0)
        {
            uint pts = (uint)Math.Min(uint.MaxValue, g.ActivePoints);
            if (pts > g.BestSeasonPoints) { g.BestSeasonPoints = pts; g.BestSeasonId = g.SeasonId; }
            if (pts > 0) g.Log.Add(new GuildLogRecord { CreatedOn = DateTime.UtcNow, Event = eGuildTransactionLogEvent.SeasonalReward });
        }
        foreach (var m in g.Members.Values) m.ActivePoints = 0;
        g.SeasonId = season;
    }

    // ------------------------------------------------------------------ pushes

    private static IEnumerable<ClientSession> Online(GuildRecord g, ulong except = 0) =>
        g.Members.Keys.Where(id => id != except).Select(MatchRegistry.Get).Where(s => s != null).ToList();

    private static void ToAll(GuildRecord g, Func<BotNetMessage> make, ulong except = 0)
    {
        foreach (var s in Online(g, except)) s.SafeSend(make());
    }

    private static void AddLog(GuildRecord g, eGuildTransactionLogEvent ev, ulong actor, ulong target = 0)
    {
        var l = new GuildLogRecord { CreatedOn = DateTime.UtcNow, Event = ev, Actor = actor, Target = target };
        g.Log.Add(l);
        if (g.Log.Count > 200) g.Log.RemoveRange(0, g.Log.Count - 200);
        ToAll(g, () => new PushGuildTransactionLogEntryAdded { NewLogEntry = ToLog(g, l) });
    }

    private static void MemberUpdated(GuildRecord g, GuildMemberRecord m) =>
        ToAll(g, () => new PushGuildMemberEntryUpdated { MemberEntry = ToMemberEntry(g, m) });

    private static void DetailUpdated(GuildRecord g) =>
        ToAll(g, () => new PushGuildDetailUpdate { Status = eGuildOperationStatus.Success, GuildDetail = ToDetail(g, withLog: false) });

    // The player's account push carries GuildID/Name/Tag (AccountPackets reads them from SocialStore).
    private static void RefreshAccount(ulong accountId)
    {
        var s = MatchRegistry.Get(accountId);
        if (s?.Account == null) return;
        try { s.PushAccount(); } catch (Exception ex) { Log.Warn("[guild] account push failed: " + ex.Message); }
        SocialFriends.PushUpdateToFriends(accountId);
    }

    // To officers and the leader (they see applications and outgoing invites).
    private static void ToManagers(GuildRecord g, Func<BotNetMessage> make, ulong except = 0)
    {
        foreach (var m in g.Members.Values.Where(x => x.Rank >= eGuildMemberRank.Officer && x.AccountId != except))
            MatchRegistry.Get(m.AccountId)?.SafeSend(make());
    }

    // ------------------------------------------------------------------ chat

    public static void JoinGuildChat(GuildRecord g, ulong accountId)
    {
        if (MatchRegistry.Get(accountId) == null) return;
        if (g.ChatId == 0 || !MatchChat.Exists(g.ChatId))
            g.ChatId = MatchChat.CreateRoom(eChatRoomType.Guild, g.Name, Array.Empty<ulong>()).Id;
        MatchChat.Join(g.ChatId, accountId, resend: true);
    }

    private static void LeaveGuildChat(GuildRecord g, ulong accountId)
    {
        if (g.ChatId != 0 && MatchChat.Exists(g.ChatId)) MatchChat.Leave(g.ChatId, accountId);
    }

    public static void OnMemberOffline(GuildRecord g, ulong accountId)
    {
        if (g.ChatId != 0 && !MatchChat.Exists(g.ChatId)) g.ChatId = 0;
    }

    // ------------------------------------------------------------------ membership changes

    private static void AddMember(GuildRecord g, ulong accountId, eGuildMemberRank rank, eGuildTransactionLogEvent ev, ulong actor)
    {
        // A player is in at most one guild; drop their other applications and invites.
        D.GuildApplications.RemoveAll(a => a.AccountId == accountId);
        foreach (var inv in D.GuildInvites.Where(i => i.AccountId == accountId).ToList())
        {
            D.GuildInvites.Remove(inv);
            if (D.Guilds.TryGetValue(inv.GuildId, out var og)) ToManagers(og, () => new PushGuildInviteRemoved { InviteID = inv.Id });
        }
        var m = new GuildMemberRecord { AccountId = accountId, Rank = rank, Joined = DateTime.UtcNow };
        g.Members[accountId] = m;
        ToAll(g, () => new PushGuildMemberEntryAdded { MemberEntry = ToMemberEntry(g, m) }, except: accountId);
        AddLog(g, ev, actor, accountId);
        JoinGuildChat(g, accountId);
    }

    private static void RemoveMember(GuildRecord g, ulong accountId, eGuildTransactionLogEvent ev, ulong actor)
    {
        if (!g.Members.Remove(accountId)) return;
        LeaveGuildChat(g, accountId);
        ToAll(g, () => new PushGuildMemberEntryRemoved { RemovedPlayerAccountSUID = accountId });
        AddLog(g, ev, actor, accountId);
        MatchRegistry.Get(accountId)?.SafeSend(new PushLeftGuild());
        RefreshAccount(accountId);
    }

    private static void Disband(GuildRecord g, ulong actor)
    {
        var members = g.Members.Keys.ToList();
        foreach (var s in Online(g)) s.SafeSend(new PushGuildDisbanded());
        if (g.ChatId != 0 && MatchChat.Exists(g.ChatId)) MatchChat.Close(g.ChatId);
        D.Guilds.Remove(g.Id);
        D.GuildApplications.RemoveAll(a => a.GuildId == g.Id);
        D.GuildInvites.RemoveAll(i => i.GuildId == g.Id);
        foreach (ulong id in members) RefreshAccount(id);
        Log.Info($"[guild] {g.Name} [{g.Tag}] disbanded by {AccountDirectory.NameOf(actor)}");
    }

    // ------------------------------------------------------------------ validation

    private static eGuildOperationStatus CheckField(eGuildCreationField field, string value)
    {
        value ??= string.Empty;
        var regexes = ConfigData.BuildGuildCreationRequirements().GuildCreationRegexes?.FirstOrDefault(r => r.Field == field)?.Patterns;
        foreach (var p in regexes ?? new List<GuildRegexPattern>())
        {
            try { if (!Regex.IsMatch(value, p.Pattern)) return p.FailureStatus; }
            catch (ArgumentException) { }
        }
        bool taken = field == eGuildCreationField.Name
            ? D.Guilds.Values.Any(g => string.Equals(g.Name, value.Trim(), StringComparison.OrdinalIgnoreCase))
            : D.Guilds.Values.Any(g => string.Equals(g.Tag, value.Trim(), StringComparison.OrdinalIgnoreCase));
        if (taken) return field == eGuildCreationField.Name ? eGuildOperationStatus.GuildName_Taken : eGuildOperationStatus.GuildTag_Taken;
        return eGuildOperationStatus.Success;
    }

    private static GuildRecord FindByName(string name) =>
        D.Guilds.Values.FirstOrDefault(g => string.Equals(g.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static GuildRecord FindByTag(string tag) =>
        D.Guilds.Values.FirstOrDefault(g => string.Equals(g.Tag, tag?.Trim().Trim('[', ']'), StringComparison.OrdinalIgnoreCase));

    // Guild and the caller's member record, or a failure status.
    private static (GuildRecord g, GuildMemberRecord me, eGuildOperationStatus st) Mine(ClientSession s, eGuildMemberRank minRank = eGuildMemberRank.Member)
    {
        var g = SocialStore.GuildOf(s.Account.AccountId);
        if (g == null) return (null, null, eGuildOperationStatus.RequestingPlayerNotInGuild);
        var me = g.Members[s.Account.AccountId];
        if (me.Rank < minRank) return (g, me, eGuildOperationStatus.InsufficientRank);
        return (g, me, eGuildOperationStatus.Success);
    }

    private static int MaxRoster() => (int)Math.Max(1u, Requirements.MaximumRosterSize);

    // ------------------------------------------------------------------ guild points (match results)

    public static void CreditGame(ulong accountId, bool victory, PlayerAwardNotification award)
    {
        var g = SocialStore.GuildOf(accountId);
        if (g == null) return;
        RollSeason(g);
        var m = g.Members[accountId];
        uint pts = PointsPerGame + (victory ? PointsPerWin : 0);
        m.ActivePoints += pts;
        m.LifetimePoints += pts;
        g.LifetimePoints += pts;
        if (award != null)
        {
            award.Items ??= new List<BaseAwardItem>();
            var item = new GuildAward();
            item.Awards.Add(new GuildPointsCredit { GuildID = g.Id, Quantity = pts, HardAwardType = HardAwardTypes.GuildPoints });
            award.Items.Add(item);
        }
        MemberUpdated(g, m);
        DetailUpdated(g);
    }

    // ------------------------------------------------------------------ handlers

    public static void Register()
    {
        ClientSession.OnSocial<RequestCheckGuildName>((s, m) => s.SafeSend(new ResponseCheckGuildName { Status = CheckField(eGuildCreationField.Name, m.Name) }, m));
        ClientSession.OnSocial<RequestCheckGuildTag>((s, m) => s.SafeSend(new ResponseCheckGuildTag { Status = CheckField(eGuildCreationField.Tag, m.Tag) }, m));

        ClientSession.OnSocial<RequestCreateGuild>((s, m) =>
        {
            var a = s.Account;
            var req = Requirements;
            var st = eGuildOperationStatus.Success;
            if (SocialStore.GuildOf(a.AccountId) != null) st = eGuildOperationStatus.AlreadyInGuild;
            else if (a.Level < req.MinLevelToCreateGuild) st = eGuildOperationStatus.NotHighEnoughLevel;
            else if (a.Skulls < req.CostSkullsToCreateGuild) st = eGuildOperationStatus.CreateGuild_NotEnoughSkulls;
            if (st == eGuildOperationStatus.Success) st = CheckField(eGuildCreationField.Name, m.GuildName);
            if (st == eGuildOperationStatus.Success) st = CheckField(eGuildCreationField.Tag, m.GuildTag);
            if (st != eGuildOperationStatus.Success)
            {
                s.SafeSend(new ResponseCreateGuild { Status = st, GuildDetail = new GuildDetail() }, m);
                return;
            }
            a.Skulls -= req.CostSkullsToCreateGuild;
            s.SaveAccount();
            var g = new GuildRecord
            {
                Id = D.NextGuildId++, Name = m.GuildName.Trim(), Tag = m.GuildTag.Trim().Trim('[', ']'),
                FoundedOn = DateTime.UtcNow, AcceptingApplications = true, SeasonId = CurrentSeason(),
            };
            D.Guilds[g.Id] = g;
            AddMember(g, a.AccountId, eGuildMemberRank.Leader, eGuildTransactionLogEvent.CreateGuild, a.AccountId);
            SocialStore.Save();
            Log.Info($"[guild] {a.Name} created {g.Name} [{g.Tag}]");
            s.SafeSend(new ResponseCreateGuild { Status = eGuildOperationStatus.Success, GuildDetail = ToDetail(g), Roster = Roster(g) }, m);
            RefreshAccount(a.AccountId);
        });

        // ---- details

        ClientSession.OnSocial<RequestGetGuildDetail>((s, m) =>
        {
            ulong id = m.GuildID != 0 ? m.GuildID : SocialStore.GuildOf(s.Account.AccountId)?.Id ?? 0;
            if (!D.Guilds.TryGetValue(id, out var g)) { s.SafeSend(new ResponseGetGuildDetail { Status = eGuildOperationStatus.UnknownGuild, GuildDetail = new GuildDetail() }, m); return; }
            s.SafeSend(new ResponseGetGuildDetail { Status = eGuildOperationStatus.Success, GuildDetail = ToDetail(g), Roster = Roster(g) }, m);
        });

        ClientSession.OnSocial<RequestGetGuildDetailByTag>((s, m) =>
        {
            var g = FindByTag(m.GuildTag);
            if (g == null) { s.SafeSend(new ResponseGetGuildDetail { Status = eGuildOperationStatus.UnknownGuild, GuildDetail = new GuildDetail() }, m); return; }
            s.SafeSend(new ResponseGetGuildDetail { Status = eGuildOperationStatus.Success, GuildDetail = ToDetail(g), Roster = Roster(g) }, m);
        });

        ClientSession.OnSocial<RequestPushGuildMOTD>((s, m) =>
        {
            ulong who = m.AccountSUID != 0 ? m.AccountSUID : s.Account.AccountId;
            var g = SocialStore.GuildOf(who);
            if (g != null) (MatchRegistry.Get(who) ?? s).SafeSend(new PushGuildMOTD { MOTD = g.Motd ?? string.Empty });
        });

        ClientSession.OnSocial<RequestSetGuildMOTD>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Officer);
            if (st == eGuildOperationStatus.Success)
            {
                g.Motd = (m.MOTD ?? string.Empty).Trim();
                if (g.Motd.Length > 256) g.Motd = g.Motd[..256];
                AddLog(g, eGuildTransactionLogEvent.ChangeMOTD, me.AccountId);
                SocialStore.Save();
                ToAll(g, () => new PushGuildMOTD { MOTD = g.Motd });
            }
            s.SafeSend(new ResponseSetGuildMOTD { Status = st }, m);
        });

        ClientSession.OnSocial<RequestSetGuildDescription>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Leader);
            if (st == eGuildOperationStatus.Success)
            {
                g.Description = (m.Description ?? string.Empty).Trim();
                if (g.Description.Length > 512) g.Description = g.Description[..512];
                AddLog(g, eGuildTransactionLogEvent.ChangeDescription, me.AccountId);
                SocialStore.Save();
                DetailUpdated(g);
            }
            s.SafeSend(new ResponseSetGuildDescription { Status = st }, m);
        });

        ClientSession.OnSocial<RequestToggleGuildAcceptingApplications>((s, m) =>
        {
            var (g, _, st) = Mine(s, eGuildMemberRank.Leader);
            if (st == eGuildOperationStatus.Success)
            {
                g.AcceptingApplications = m.IsAcceptingApplications;
                SocialStore.Save();
                DetailUpdated(g);
            }
            s.SafeSend(new ResponseToggleGuildAcceptingApplications { Status = st, IsAcceptingApplications = g?.AcceptingApplications ?? false }, m);
        });

        // ---- applications (player -> guild)

        ClientSession.OnSocial<RequestApplyToGuild>((s, m) =>
        {
            ulong me = s.Account.AccountId;
            var g = FindByName(m.GuildName) ?? FindByTag(m.GuildName);
            eGuildOperationStatus st = eGuildOperationStatus.Success;
            if (SocialStore.GuildOf(me) != null) st = eGuildOperationStatus.AlreadyInGuild;
            else if (g == null) st = eGuildOperationStatus.UnknownGuild;
            else if (!g.AcceptingApplications) st = eGuildOperationStatus.ApplyToGuild_GuildNotAcceptingApplications;
            else if (g.Members.Count >= MaxRoster()) st = eGuildOperationStatus.GuildRosterFull;
            else if (D.GuildApplications.Any(a => a.GuildId == g.Id && a.AccountId == me && a.Status == eApplicationStatus.Pending)) st = eGuildOperationStatus.ApplyToGuild_ExistingApplication;
            else if (D.GuildInvites.Any(i => i.GuildId == g.Id && i.AccountId == me)) st = eGuildOperationStatus.ApplyToGuild_ExistingInvite;
            if (st != eGuildOperationStatus.Success)
            {
                s.SafeSend(new ResponseApplyToGuild { Status = st, Application = new GuildApplication() }, m);
                return;
            }
            D.GuildApplications.RemoveAll(a => a.GuildId == g.Id && a.AccountId == me);
            var app = new GuildApplicationRecord
            {
                Id = D.NextApplicationId++, GuildId = g.Id, AccountId = me, Created = DateTime.UtcNow,
                Message = (m.Message ?? string.Empty).Length > 256 ? m.Message[..256] : m.Message ?? string.Empty,
            };
            D.GuildApplications.Add(app);
            SocialStore.Save();
            s.SafeSend(new ResponseApplyToGuild { Status = eGuildOperationStatus.Success, Application = ToNet(app) }, m);
            ToManagers(g, () => new PushGuildApplicationAdded { AddedApplication = ToNet(app) });
        });

        ClientSession.OnSocial<RequestGetOutgoingGuildApplications>((s, m) => s.SafeSend(new ResponseGetOutgoingGuildApplications
        {
            Status = eGuildOperationStatus.Success,
            Applications = D.GuildApplications.Where(a => a.AccountId == s.Account.AccountId).Select(ToNet).ToList(),
        }, m));

        ClientSession.OnSocial<RequestCancelGuildApplication>((s, m) =>
        {
            var app = D.GuildApplications.FirstOrDefault(a => a.Id == m.ApplicationID && a.AccountId == s.Account.AccountId);
            if (app != null)
            {
                D.GuildApplications.Remove(app);
                SocialStore.Save();
                if (D.Guilds.TryGetValue(app.GuildId, out var g)) ToManagers(g, () => new PushGuildApplicationCancelled { ApplicationID = app.Id });
            }
            s.SafeSend(new ResponseCancelGuildApplication { ApplicationID = m.ApplicationID, Status = app != null ? eGuildOperationStatus.Success : eGuildOperationStatus.NoApplicationsFound }, m);
        });

        ClientSession.OnSocial<RequestGetApplicationsForGuild>((s, m) =>
        {
            var (g, _, st) = Mine(s, eGuildMemberRank.Officer);
            s.SafeSend(new ResponseGetApplicationsForGuild
            {
                Status = st,
                IncomingApplications = g == null || st != eGuildOperationStatus.Success ? new List<GuildApplication>()
                    : D.GuildApplications.Where(a => a.GuildId == g.Id && a.Status == eApplicationStatus.Pending).Select(ToNet).ToList(),
            }, m);
        });

        ClientSession.OnSocial<RequestAcceptGuildApplication>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Officer);
            var app = g == null ? null : D.GuildApplications.FirstOrDefault(a => a.Id == m.ApplicationID && a.GuildId == g.Id);
            if (st == eGuildOperationStatus.Success && app == null) st = eGuildOperationStatus.NoApplicationsFound;
            else if (st == eGuildOperationStatus.Success && SocialStore.GuildOf(app.AccountId) != null) { D.GuildApplications.Remove(app); st = eGuildOperationStatus.AlreadyInGuild; }
            else if (st == eGuildOperationStatus.Success && g.Members.Count >= MaxRoster()) st = eGuildOperationStatus.GuildRosterFull;
            if (st == eGuildOperationStatus.Success)
            {
                D.GuildApplications.Remove(app);
                ToManagers(g, () => new PushGuildApplicationCancelled { ApplicationID = app.Id });
                AddMember(g, app.AccountId, eGuildMemberRank.Member, eGuildTransactionLogEvent.AcceptApplication, me.AccountId);
                SocialStore.Save();
                var joiner = MatchRegistry.Get(app.AccountId);
                joiner?.SafeSend(new PushGuildApplicationAccepted { GuildDetail = ToDetail(g), Roster = Roster(g) });
                RefreshAccount(app.AccountId);
            }
            s.SafeSend(new ResponseAcceptGuildApplication { Status = st }, m);
        });

        ClientSession.OnSocial<RequestRejectGuildApplication>((s, m) =>
        {
            var (g, _, st) = Mine(s, eGuildMemberRank.Officer);
            var app = g == null ? null : D.GuildApplications.FirstOrDefault(a => a.Id == m.ApplicationID && a.GuildId == g.Id);
            if (st == eGuildOperationStatus.Success && app == null) st = eGuildOperationStatus.NoApplicationsFound;
            if (st == eGuildOperationStatus.Success)
            {
                // The applicant keeps a "rejected" entry they can dismiss (RServiceGuild.DismissRejectedApplication).
                app.Status = eApplicationStatus.Rejected;
                SocialStore.Save();
                MatchRegistry.Get(app.AccountId)?.SafeSend(new PushGuildApplicationRejected { ApplicationID = app.Id, Status = eApplicationStatus.Rejected });
                ToManagers(g, () => new PushGuildApplicationRejected { ApplicationID = app.Id, Status = eApplicationStatus.Rejected }, except: s.Account.AccountId);
            }
            s.SafeSend(new ResponseRejectGuildApplication { ApplicationID = m.ApplicationID, Status = st }, m);
        });

        // ---- invites (guild -> player)

        ClientSession.OnSocial<RequestSendGuildInvite>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Officer);
            var target = st == eGuildOperationStatus.Success ? AccountDirectory.FindByName(m.TargetPlayerName) : null;
            if (st == eGuildOperationStatus.Success)
            {
                if (target == null) st = eGuildOperationStatus.PlayerNotFound;
                else if (SocialStore.GuildOf(target.AccountId) != null) st = eGuildOperationStatus.AlreadyInGuild;
                else if (g.Members.Count >= MaxRoster()) st = eGuildOperationStatus.GuildRosterFull;
                else if (D.GuildInvites.Any(i => i.GuildId == g.Id && i.AccountId == target.AccountId)) st = eGuildOperationStatus.ApplyToGuild_ExistingInvite;
            }
            if (st == eGuildOperationStatus.Success)
            {
                // A pending application from the same player turns into an immediate join.
                var app = D.GuildApplications.FirstOrDefault(a => a.GuildId == g.Id && a.AccountId == target.AccountId && a.Status == eApplicationStatus.Pending);
                if (app != null)
                {
                    D.GuildApplications.Remove(app);
                    ToManagers(g, () => new PushGuildApplicationCancelled { ApplicationID = app.Id });
                    AddMember(g, target.AccountId, eGuildMemberRank.Member, eGuildTransactionLogEvent.AcceptApplication, me.AccountId);
                    SocialStore.Save();
                    MatchRegistry.Get(target.AccountId)?.SafeSend(new PushGuildApplicationAccepted { GuildDetail = ToDetail(g), Roster = Roster(g) });
                    RefreshAccount(target.AccountId);
                }
                else
                {
                    var inv = new GuildInviteRecord { Id = D.NextInviteId++, GuildId = g.Id, AccountId = target.AccountId, InvitedBy = me.AccountId, Created = DateTime.UtcNow };
                    D.GuildInvites.Add(inv);
                    SocialStore.Save();
                    ToManagers(g, () => new PushGuildInviteAdded { AddedInvite = ToNet(inv) });
                    MatchRegistry.Get(target.AccountId)?.SafeSend(new PushGuildInviteAdded { AddedInvite = ToNet(inv) });
                }
            }
            s.SafeSend(new ResponseSendGuildInvite { Status = st }, m);
        });

        ClientSession.OnSocial<RequestGetGuildInvitesForGuild>((s, m) =>
        {
            var (g, _, st) = Mine(s, eGuildMemberRank.Officer);
            s.SafeSend(new ResponseGetGuildInvitesForGuild
            {
                Status = st,
                GuildInvites = g == null || st != eGuildOperationStatus.Success ? new List<GuildInvite>() : D.GuildInvites.Where(i => i.GuildId == g.Id).Select(ToNet).ToList(),
            }, m);
        });

        ClientSession.OnSocial<RequestGetIncomingGuildInvites>((s, m) => s.SafeSend(new ResponseGetIncomingGuildInvites
        {
            Status = eGuildOperationStatus.Success,
            Invites = D.GuildInvites.Where(i => i.AccountId == s.Account.AccountId && D.Guilds.ContainsKey(i.GuildId)).Select(ToNet).ToList(),
        }, m));

        ClientSession.OnSocial<RequestCancelGuildInvite>((s, m) =>
        {
            var (g, _, st) = Mine(s, eGuildMemberRank.Officer);
            var inv = g == null ? null : D.GuildInvites.FirstOrDefault(i => i.Id == m.InviteID && i.GuildId == g.Id);
            if (st == eGuildOperationStatus.Success && inv == null) st = eGuildOperationStatus.NoOutgoingInvites;
            if (st == eGuildOperationStatus.Success)
            {
                D.GuildInvites.Remove(inv);
                SocialStore.Save();
                ToManagers(g, () => new PushGuildInviteRemoved { InviteID = inv.Id });
                MatchRegistry.Get(inv.AccountId)?.SafeSend(new PushGuildInviteRemoved { InviteID = inv.Id });
            }
            s.SafeSend(new ResponseCancelGuildInvite { InviteID = m.InviteID, Status = st }, m);
        });

        ClientSession.OnSocial<RequestRejectGuildInvite>((s, m) =>
        {
            var inv = D.GuildInvites.FirstOrDefault(i => i.Id == m.InviteID && i.AccountId == s.Account.AccountId);
            if (inv != null)
            {
                D.GuildInvites.Remove(inv);
                SocialStore.Save();
                if (D.Guilds.TryGetValue(inv.GuildId, out var g)) ToManagers(g, () => new PushGuildInviteRemoved { InviteID = inv.Id });
            }
            s.SafeSend(new ResponseRejectGuildInvite { InviteID = m.InviteID, Status = inv != null ? eGuildOperationStatus.Success : eGuildOperationStatus.Failed }, m);
        });

        ClientSession.OnSocial<RequestAcceptGuildInvite>((s, m) =>
        {
            ulong me = s.Account.AccountId;
            var inv = D.GuildInvites.FirstOrDefault(i => i.Id == m.InviteID && i.AccountId == me);
            GuildRecord g = null;
            var st = eGuildOperationStatus.Success;
            if (inv == null || !D.Guilds.TryGetValue(inv.GuildId, out g)) st = eGuildOperationStatus.UnknownGuild;
            else if (SocialStore.GuildOf(me) != null) st = eGuildOperationStatus.AlreadyInGuild;
            else if (g.Members.Count >= MaxRoster()) st = eGuildOperationStatus.GuildRosterFull;
            if (st != eGuildOperationStatus.Success)
            {
                if (inv != null && st == eGuildOperationStatus.UnknownGuild) D.GuildInvites.Remove(inv);
                s.SafeSend(new ResponseAcceptGuildInvite { Status = st, GuildDetail = new GuildDetail() }, m);
                return;
            }
            D.GuildInvites.Remove(inv);
            ToManagers(g, () => new PushGuildInviteRemoved { InviteID = inv.Id });
            AddMember(g, me, eGuildMemberRank.Member, eGuildTransactionLogEvent.AcceptInvite, inv.InvitedBy);
            SocialStore.Save();
            s.SafeSend(new ResponseAcceptGuildInvite { Status = eGuildOperationStatus.Success, GuildDetail = ToDetail(g), Roster = Roster(g) }, m);
            RefreshAccount(me);
        });

        // ---- roster management

        ClientSession.OnSocial<RequestPromoteGuildMember>((s, m) => s.SafeSend(new ResponsePromoteGuildMember { Status = ChangeRank(s, m.TargetAccountSUID, promote: true) }, m));
        ClientSession.OnSocial<RequestDemoteGuildMember>((s, m) => s.SafeSend(new ResponseDemoteGuildMember { Status = ChangeRank(s, m.TargetAccountSUID, promote: false) }, m));

        ClientSession.OnSocial<RequestAssignGuildLeader>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Leader);
            GuildMemberRecord target = null;
            if (st == eGuildOperationStatus.Success && (m.TargetAccountSUID == me.AccountId || !g.Members.TryGetValue(m.TargetAccountSUID, out target)))
                st = eGuildOperationStatus.ModifyMember_MemberNotInGuild;
            if (st == eGuildOperationStatus.Success)
            {
                me.Rank = eGuildMemberRank.Officer;
                target.Rank = eGuildMemberRank.Leader;
                AddLog(g, eGuildTransactionLogEvent.LeaderAssigned, me.AccountId, target.AccountId);
                SocialStore.Save();
                MemberUpdated(g, me);
                MemberUpdated(g, target);
            }
            s.SafeSend(new ResponseAssignGuildLeader { Status = st }, m);
        });

        ClientSession.OnSocial<RequestRemoveGuildMember>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Officer);
            GuildMemberRecord target = null;
            if (st == eGuildOperationStatus.Success && !g.Members.TryGetValue(m.TargetAccountSUID, out target)) st = eGuildOperationStatus.ModifyMember_MemberNotInGuild;
            else if (st == eGuildOperationStatus.Success && target.Rank == eGuildMemberRank.Leader) st = eGuildOperationStatus.ModifyMember_CannotKickLeader;
            else if (st == eGuildOperationStatus.Success && target.AccountId == me.AccountId) st = eGuildOperationStatus.Failed;
            else if (st == eGuildOperationStatus.Success && me.Rank == eGuildMemberRank.Officer && target.Rank != eGuildMemberRank.Member) st = eGuildOperationStatus.InsufficientRank;
            if (st == eGuildOperationStatus.Success)
            {
                RemoveMember(g, target.AccountId, eGuildTransactionLogEvent.MemberKicked, me.AccountId);
                SocialStore.Save();
            }
            s.SafeSend(new ResponseRemoveGuildMember { Status = st }, m);
        });

        ClientSession.OnSocial<RequestLeaveGuild>((s, m) =>
        {
            var (g, me, st) = Mine(s);
            if (st == eGuildOperationStatus.Success && me.Rank == eGuildMemberRank.Leader)
            {
                if (g.Members.Count == 1)
                {
                    // Last member leaving: same as disbanding.
                    s.SafeSend(new ResponseLeaveGuild { Status = eGuildOperationStatus.Success }, m);
                    Disband(g, me.AccountId);
                    SocialStore.Save();
                    return;
                }
                st = eGuildOperationStatus.LeaderCannotLeaveGuild;
            }
            s.SafeSend(new ResponseLeaveGuild { Status = st }, m);
            if (st == eGuildOperationStatus.Success)
            {
                RemoveMember(g, me.AccountId, eGuildTransactionLogEvent.MemberLeft, me.AccountId);
                SocialStore.Save();
            }
        });

        ClientSession.OnSocial<RequestDisbandGuild>((s, m) =>
        {
            var (g, me, st) = Mine(s, eGuildMemberRank.Leader);
            s.SafeSend(new ResponseDisbandGuild { Status = st == eGuildOperationStatus.InsufficientRank ? eGuildOperationStatus.PlayerIsNotGuildLeader : st }, m);
            if (st == eGuildOperationStatus.Success)
            {
                Disband(g, me.AccountId);
                SocialStore.Save();
            }
        });

        // Leader gone for a long time: the highest-ranked, most active member takes over.
        ClientSession.OnSocial<RequestCheckForAbsenteeLeader>((s, m) =>
        {
            var g = m.GuildID != 0 && D.Guilds.TryGetValue(m.GuildID, out var byId) ? byId : SocialStore.GuildOf(s.Account.AccountId);
            if (g != null) CheckAbsenteeLeader(g);
        });

        // Guild chat room id housekeeping (server-internal in the live game).
        ClientSession.OnSocial<ClearChatIDForGuild>((s, m) =>
        {
            foreach (var g in D.Guilds.Values.Where(x => x.ChatId == m.ChatID)) g.ChatId = 0;
        });

        // ---- guild list / leaderboard

        ClientSession.OnSocial<RequestGuildListFindByName>((s, m) => s.SafeSend(GuildList(m.LeaderboardFilter, m.OnlyGuildsAcceptingApplications, m.GuildName, byTag: false, exact: true), m));
        ClientSession.OnSocial<RequestGuildListFindByTag>((s, m) => s.SafeSend(GuildList(m.LeaderboardFilter, m.OnlyGuildsAcceptingApplications, m.GuildTag, byTag: true, exact: true), m));
        ClientSession.OnSocial<RequestGuildListSearchByName>((s, m) => s.SafeSend(GuildList(m.LeaderboardFilter, m.OnlyGuildsAcceptingApplications, m.GuildName, byTag: false, exact: false), m));
        ClientSession.OnSocial<RequestGuildListSearchByTag>((s, m) => s.SafeSend(GuildList(m.LeaderboardFilter, m.OnlyGuildsAcceptingApplications, m.GuildTag, byTag: true, exact: false), m));
    }

    private static eGuildOperationStatus ChangeRank(ClientSession s, ulong targetId, bool promote)
    {
        var (g, me, st) = Mine(s, eGuildMemberRank.Officer);
        if (st != eGuildOperationStatus.Success) return st;
        if (!g.Members.TryGetValue(targetId, out var target)) return eGuildOperationStatus.ModifyMember_MemberNotInGuild;
        if (target.AccountId == me.AccountId) return eGuildOperationStatus.Failed;
        if (promote)
        {
            if (target.Rank >= eGuildMemberRank.Officer) return eGuildOperationStatus.ModifyMember_MemberAtMaximumRank;
            target.Rank = eGuildMemberRank.Officer;
        }
        else
        {
            if (me.Rank != eGuildMemberRank.Leader) return eGuildOperationStatus.InsufficientRank;
            if (target.Rank == eGuildMemberRank.Leader) return eGuildOperationStatus.ModifyMember_CannotDemoteLeader;
            if (target.Rank <= eGuildMemberRank.Member) return eGuildOperationStatus.ModifyMember_MemberAtMinimumRank;
            target.Rank = eGuildMemberRank.Member;
        }
        AddLog(g, promote ? eGuildTransactionLogEvent.MemberPromoted : eGuildTransactionLogEvent.MemberDemoted, me.AccountId, target.AccountId);
        SocialStore.Save();
        MemberUpdated(g, target);
        return eGuildOperationStatus.Success;
    }

    public static void CheckAbsenteeLeader(GuildRecord g)
    {
        var leader = g.Leader;
        if (leader == null && g.Members.Count == 0) return;
        if (leader != null)
        {
            if (MatchRegistry.Get(leader.AccountId) != null) return;
            var la = AccountDirectory.Get(leader.AccountId);
            if (la != null && DateTime.UtcNow - la.LastLoginUtc < AbsenteeLeaderAfter) return;
        }
        var heir = g.Members.Values.Where(m => m != leader)
            .OrderByDescending(m => m.Rank)
            .ThenByDescending(m => AccountDirectory.Get(m.AccountId)?.LastLoginUtc ?? DateTime.MinValue)
            .FirstOrDefault();
        if (heir == null) return;
        if (leader != null) leader.Rank = eGuildMemberRank.Officer;
        heir.Rank = eGuildMemberRank.Leader;
        AddLog(g, eGuildTransactionLogEvent.AbsenteeLeaderReplaced, leader?.AccountId ?? 0, heir.AccountId);
        SocialStore.Save();
        if (leader != null) MemberUpdated(g, leader);
        MemberUpdated(g, heir);
        Log.Info($"[guild] {g.Name}: absentee leader replaced by {AccountDirectory.NameOf(heir.AccountId)}");
    }

    public static List<GuildLeaderboardInfoForNetwork> RankedGuilds(eGuildLeaderboardFilter filter)
    {
        foreach (var g in D.Guilds.Values) RollSeason(g);
        var ordered = filter == eGuildLeaderboardFilter.BestSeasonGuildPoints
            ? D.Guilds.Values.OrderByDescending(g => Math.Max(g.BestSeasonPoints, (uint)Math.Min(uint.MaxValue, g.ActivePoints))).ThenBy(g => g.FoundedOn)
            : D.Guilds.Values.OrderByDescending(g => g.ActivePoints).ThenByDescending(g => g.LifetimePoints).ThenBy(g => g.FoundedOn);
        uint rank = 0;
        return ordered.Select(g => new GuildLeaderboardInfoForNetwork
        {
            Rank = ++rank,
            GuildID = g.Id,
            Name = g.Name,
            Tag = g.Tag,
            Description = g.Description ?? string.Empty,
            MemberCount = (ulong)g.Members.Count,
            ActiveGuildPoints = (uint)Math.Min(uint.MaxValue, g.ActivePoints),
            BestSeasonID = g.BestSeasonId,
            BestSeasonPoints = Math.Max(g.BestSeasonPoints, (uint)Math.Min(uint.MaxValue, g.ActivePoints)),
            AcceptingApplications = g.AcceptingApplications,
            GuildMMR = GuildMmr(g),
        }).ToList();
    }

    // Find* with an empty string = top list; Find* with a value = the page around that exact guild;
    // Search* = every guild whose name/tag contains the text. Ranks are always overall ranks.
    private static ResponseGuildListInfo GuildList(eGuildLeaderboardFilter filter, bool onlyAccepting, string text, bool byTag, bool exact)
    {
        const int Page = 50;
        var all = RankedGuilds(filter);
        IEnumerable<GuildLeaderboardInfoForNetwork> pool = onlyAccepting ? all.Where(g => g.AcceptingApplications) : all;
        text = (text ?? string.Empty).Trim().Trim('[', ']');
        List<GuildLeaderboardInfoForNetwork> result;
        if (text.Length == 0)
        {
            result = pool.Take(Page).ToList();
        }
        else if (exact)
        {
            var list = pool.ToList();
            int idx = list.FindIndex(g => string.Equals(byTag ? g.Tag : g.Name, text, StringComparison.OrdinalIgnoreCase));
            result = idx < 0 ? new List<GuildLeaderboardInfoForNetwork>() : list.Skip(Math.Max(0, idx - Page / 2)).Take(Page).ToList();
        }
        else
        {
            result = pool.Where(g => (byTag ? g.Tag : g.Name).Contains(text, StringComparison.OrdinalIgnoreCase)).Take(Page).ToList();
        }
        return new ResponseGuildListInfo { Status = eGuildOperationStatus.Success, GuildList = result };
    }
}
