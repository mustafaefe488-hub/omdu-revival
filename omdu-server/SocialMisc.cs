using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using NetworkProtocols;

namespace OmduServer;

// Leftovers from the client's request list that belong to no other area:
//  * lobby extras: keystone modifiers (PushLobbyJoined.KeystoneModifierGUIDs, shown on hero select) and the
//    matchmade hero-select countdown (DataLobbyEvent LaunchCountdownUpdate, value = ms left; launches at 0);
//  * leaver penalty bookkeeping;
//  * Discord voice/RPC (not available: answered with failures so the UI stays usable);
//  * the non-Steam login/registration/confirmation-code path (UserLoginRequest etc.), mapped onto a local account.
public static class SocialMisc
{
    // GUESS: live matchmade hero select lasted about a minute.
    public static readonly TimeSpan MatchmadeHeroSelect = TimeSpan.FromSeconds(75);

    private static readonly HashSet<(ulong lobby, ulong account)> _keystoneSent = new();
    private static readonly Dictionary<ulong, DateTime> _countdownEnds = new();
    private static Timer _timer;

    public static void Start() => _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));

    private static int _ticks;

    private static void Tick()
    {
        try
        {
            lock (MatchState.Sync)
            {
                var lobbies = LobbyManager.All.ToList();
                var live = lobbies.Select(l => l.Id).ToHashSet();
                _keystoneSent.RemoveWhere(k => !live.Contains(k.lobby));
                foreach (var id in _countdownEnds.Keys.Where(id => !live.Contains(id)).ToList()) _countdownEnds.Remove(id);

                bool secondTick = (++_ticks % 2) == 0;
                foreach (var l in lobbies)
                {
                    if (l.Type == eGameType.PVEDirectKeystone && l.KeystoneId != 0) SendKeystoneModifiers(l);
                    if (l.IsMatchmade) Countdown(l, secondTick);
                }
            }
        }
        catch (Exception ex) { Log.Warn("[lobby-extras] tick failed: " + ex.Message); }
    }

    public static void SendKeystoneModifiers(Lobby l)
    {
        var owner = MatchRegistry.Get(l.OwnerAccountId)?.Account ?? AccountDirectory.Get(l.OwnerAccountId);
        var k = owner?.Keystones?.FirstOrDefault(x => x.Id == l.KeystoneId);
        foreach (var m in l.Humans.ToList())
        {
            if (m.Session == null || !_keystoneSent.Add((l.Id, m.AccountId))) continue;
            m.Session.SafeSend(new PushLobbyJoined
            {
                LobbyID = l.Id,
                Name = l.Name ?? string.Empty,
                GameType = l.Type,
                OwnerSessionToken = l.Owner?.Session?.SessionId ?? 0,
                CurrentState = l.State,
                KeystoneModifierGUIDs = k?.Modifiers?.ToList() ?? new List<ulong>(),
            });
        }
    }

    private static void Countdown(Lobby l, bool secondTick)
    {
        if (l.State != eLobbyState.LobbyState_Game_SelectCharacters)
        {
            _countdownEnds.Remove(l.Id);
            return;
        }
        if (!_countdownEnds.TryGetValue(l.Id, out var end))
            _countdownEnds[l.Id] = end = DateTime.UtcNow + MatchmadeHeroSelect;
        var left = end - DateTime.UtcNow;
        if (left <= TimeSpan.Zero)
        {
            _countdownEnds.Remove(l.Id);
            Log.Info($"[lobby-extras] hero select timer ran out for lobby {l.Id}, launching");
            foreach (var m in l.Humans) { m.Net.Ready = true; m.Net.IsCharacterSelected = true; }
            LobbyManager.Broadcast(l);
            MatchHost.Launch(l);
            return;
        }
        if (secondTick) LobbyManager.SendEvent(l, eLobbyEventCodes.LaunchCountdownUpdate, (ulong)left.TotalMilliseconds);
    }

    // Login: is this account still seated in a running game? (SteamLoginResponse.GameInProgress makes the client
    // offer "rejoin", then it sends ReadyToReconnectRequest, which the match area answers.)
    public static (bool inProgress, eGameType type) GameInProgress(ulong accountId)
    {
        lock (MatchState.Sync)
        {
            var l = LobbyManager.ForAccount(accountId);
            if (l == null || l.ResultsSent) return (false, eGameType.None);
            bool running = l.State is eLobbyState.LobbyState_Game_Launching or eLobbyState.LobbyState_Game_InGame;
            return (running, running ? l.Type : eGameType.None);
        }
    }

    public static void Register()
    {
        // Sent by hero select when the game exited with the "kicked/left early" flag. Recorded per account
        // (count + last time); GUESS: live matchmaking cooldowns are unknown, so nothing is enforced.
        ClientSession.OnSocial<RequestApplyLeaverPenalty>((s, m) =>
        {
            var d = SocialStore.Data;
            if (!d.Leavers.TryGetValue(s.Account.AccountId, out var rec)) d.Leavers[s.Account.AccountId] = rec = new LeaverRecord();
            rec.Count++;
            rec.LastUtc = DateTime.UtcNow;
            rec.LastLobbyId = m.LobbyID;
            SocialStore.Save();
            Log.Info($"[{s.SessionId}] leaver penalty recorded for {s.Account.Name} (lobby {m.LobbyID}, total {rec.Count})");
        });

        // Discord: no OAuth app exists any more. Authentication is silently dropped (the client keeps Discord off);
        // channel requests fail cleanly.
        ClientSession.OnSocial<RequestDiscordAuthentication>((s, m) => { });
        ClientSession.OnSocial<RequestJoinDiscordChannel>((s, m) =>
            s.SafeSend(new ResponseJoinDiscordChannel { ChatID = m.ChatID, Status = eJoinDiscordChannelStatus.UserNotAuthenticated, ChannelID = string.Empty }, m));
        ClientSession.OnSocial<RequestLeaveDiscordChannel>((s, m) =>
            s.SafeSend(new ResponseLeaveDiscordChannel { ChatID = m.ChatID, Status = eLeaveDiscordChannelStatus.UserNotInChannel }, m));

        // Region-transfer (EU publisher migration) flow: nothing to migrate.
        ClientSession.On<RequestRegisterEUPlayer>((s, m) => s.SafeSend(new ResponseRegisterEUPlayer { Status = eRegistrationStatus.eRegistrationStatus_ServerError, Username = string.Empty }, m));
        ClientSession.On<RequestMergeEUPlayer>((s, m) => s.SafeSend(new ResponseMergeEUPlayer { Status = eAuthLoginUserStatus.AuthLoginUserStatus_TransferCodeInvalid }, m));

        // E-mail accounts (non-Steam login page): no mail server, so codes are always accepted.
        ClientSession.On<UserRegisterRequest>((s, m) => s.SafeSend(new UserRegisterResponse
        {
            Username = m.Username ?? string.Empty,
            Status = string.IsNullOrWhiteSpace(m.EmailAddress) && string.IsNullOrWhiteSpace(m.Username) ? eRegistrationStatus.eRegistrationStatus_InvalidEmail : eRegistrationStatus.eRegistrationStatus_Success,
        }, m));
        ClientSession.On<RequestSubmitConfirmationCode>((s, m) => s.SafeSend(new ResponseSubmitConfirmationCode { Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success }, m));
        ClientSession.On<RequestResendConfirmationCode>((s, m) => s.SafeSend(new ResponseResendConfirmationCode { Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success }, m));
        ClientSession.On<RequestSubmitSteamConfirmationCode>((s, m) => s.SafeSend(new ResponseSubmitSteamConfirmationCode { Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success }, m));
        ClientSession.On<RequestResendSteamConfirmationCode>((s, m) => s.SafeSend(new ResponseResendSteamConfirmationCode { Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success }, m));
        ClientSession.On<UserLoginRequest>((s, m) => s.LoginWithUsername(m));
        ClientSession.On<UserLogoutRequest>((s, m) => s.SafeSend(new UserLogoutResponse(), m));
    }
}

public sealed class LeaverRecord
{
    public uint Count { get; set; }
    public DateTime LastUtc { get; set; }
    public ulong LastLobbyId { get; set; }
}
