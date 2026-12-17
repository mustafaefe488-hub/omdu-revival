using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Handler registry. Each feature area lives in its own partial file and registers its handlers in
// its own partial Register* method, so several people can work on different files at once:
//   Handlers.Core.cs    - handshake, ping, login (Steam + e-mail), server proto data dispatch; registers the social
//                         areas last: SocialFriends.cs (friends, presence, chat rooms), GuildSystem.cs,
//                         LeaderboardSystem.cs, ProfileHandlers.cs, CommunityEvents.cs, SocialMisc.cs
//   Handlers.Config.cs  - RegisterConfig(): static game config (level curve, unlocks, chests, campaign...)
//   Handlers.Account.cs - RegisterAccount(): player account, inventory, decks, upgrades, progression
//   Handlers.Match.cs   - RegisterMatch(): party, lobby, matchmaking, hero select, game launch, results
// Registration order matters only where two areas register the same request: the later one wins. The social
// areas are registered last on purpose (they replace the earlier placeholder friends/leaderboard/profile answers).
public sealed partial class ClientSession
{
    public static readonly Dictionary<Type, Action<ClientSession, BotNetMessage>> Handlers = new();

    public static void On<T>(Action<ClientSession, T> handler) where T : BotNetMessage
    {
        Handlers[typeof(T)] = (s, m) => handler(s, (T)m);
    }

    // Social handlers: logged in only, registered as online (MatchRegistry), run under MatchState.Sync (which also
    // guards SocialStore.Data).
    public static void OnSocial<T>(Action<ClientSession, T> handler) where T : BotNetMessage
    {
        On<T>((s, m) =>
        {
            if (s.Account == null)
            {
                Log.Warn($"[{s.SessionId}] {typeof(T).Name} before login, ignored");
                return;
            }
            MatchRegistry.Touch(s);
            lock (MatchState.Sync) handler(s, m);
        });
    }

    static ClientSession()
    {
        RegisterCore();
        RegisterConfig();
        RegisterAccount();
        RegisterMatch();
        RegisterSocialAll();
    }

    static partial void RegisterConfig();
    static partial void RegisterAccount();
    static partial void RegisterMatch();

    // Called right after the client handshake. Config area sends every server-only config message
    // the client waits for (see RServiceConfigs.HaveAllConfigsArrived in the client).
    partial void SendServerProtoData(BotNetMessage request);

    // Called once login succeeded. Account area sends the full account state (PushPlayerAccount etc.).
    partial void SendFullAccount(BotNetMessage request);

    // Called on RequestPostLoginPackets. Account area sends post-login pushes (daily rewards, messages...).
    partial void SendPostLoginPackets(BotNetMessage request);

    private static void RegisterSocialAll()
    {
        SocialFriends.Register();
        GuildSystem.Register();
        LeaderboardSystem.Register();
        ProfileHandlers.Register();
        CommunityEvents.Register();
        SocialMisc.Register();
        SocialPresence.Start();
        SocialMisc.Start();
    }

    private static void RegisterCore()
    {
        On<ClientPingRequest>((s, m) => s.Send(new ClientPingResponse(), m));

        On<RequestClientHandshake>((s, m) =>
        {
            Log.Info($"[{s.SessionId}] client protocol version {m.ProtocolVersion}");
            s.Send(new ResponseClientHandshake
            {
                Outcome = eClientHandshakeOutcome.ClientHandshake_Success,
                Reason = string.Empty
            }, m);
        });

        On<RequestServerProtoData>((s, m) => s.SendServerProtoData(m));

        // Steam login. A new account (no nickname yet) gets AuthLoginUserStatus_NeedUsername, which makes the login
        // page show its nickname popup; that sends RequestValidateNickname / RequestValidateAccountForSteam (account
        // area) and, on success, logs in again with this same request.
        On<SteamLoginRequest>((s, m) =>
        {
            try { s.Account = s._db.LoadOrCreate(m.SteamID); }
            catch (AccountUnavailableException ex)
            {
                // Never hand out a fresh account while the real file exists but cannot be read right now.
                Log.Warn($"[{s.SessionId}] {ex.Message}: login refused, try again / HESAP DOSYASI OKUNAMADI, tekrar deneyin");
                s.Send(new SteamLoginResponse { Username = string.Empty, GuildTag = string.Empty, GuildName = string.Empty,
                    Status = eAuthLoginUserStatus.AuthLoginUserStatus_Maintenance, PlayerCurrency = ePriceCurrencyType.USD }, m);
                return;
            }
            if (!HasNickname(s.Account))
            {
                Log.Info($"[{s.SessionId}] steam {m.SteamID}: no nickname yet, asking for one");
                s.Send(new SteamLoginResponse
                {
                    Username = string.Empty,
                    AccountSUID = s.Account.AccountId,
                    GuildTag = string.Empty,
                    GuildName = string.Empty,
                    ResponseSecurityToken = s.SessionId ^ 0x5EC0DE,
                    Status = eAuthLoginUserStatus.AuthLoginUserStatus_NeedUsername,
                    PlayerCurrency = ePriceCurrencyType.USD,
                }, m);
                return;
            }
            var (gid, gname, gtag) = SocialStore.GuildInfo(s.Account.AccountId);
            var (inGame, gameType) = SocialMisc.GameInProgress(s.Account.AccountId);
            s.Send(new SteamLoginResponse
            {
                Username = s.Account.Name,
                AccountSUID = s.Account.AccountId,
                GuildTag = gtag,
                GuildName = gname,
                GuildID = gid,
                ResponseSecurityToken = s.SessionId ^ 0x5EC0DE,
                Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success,
                PlayerCurrency = ePriceCurrencyType.USD,
                GameInProgress = inGame,
                GameType = gameType,
            }, m);
            s.FinishLogin(m);
        });

        On<RequestFullPlayerAccountPush>((s, m) => s.SendFullAccount(m));
        On<RequestPostLoginPackets>((s, m) => s.SendPostLoginPackets(m));
    }

    // Accounts made before the nickname flow existed already carry a real name.
    private static bool HasNickname(PlayerAccount a) =>
        a.NameChosen || (!string.IsNullOrWhiteSpace(a.Name) && a.Name != "Player");

    // Common tail of every successful login: account state, online registration (friends/invites see the player),
    // chat rooms.
    private void FinishLogin(BotNetMessage request)
    {
        SendFullAccount(request);
        MatchRegistry.Touch(this);
        lock (MatchState.Sync)
        {
            SocialFriends.JoinLoginRooms(this);
            var g = SocialStore.GuildOf(Account.AccountId);
            if (g != null) GuildSystem.CheckAbsenteeLeader(g);
        }
        SocialPresence.Poke();
        Log.Info($"[{SessionId}] {Account.Name} logged in");
    }

    // E-mail login (non-Steam build of the login page). The account lives under a pseudo Steam id derived from the
    // user name; the first login fixes the password digest the client sends.
    internal void LoginWithUsername(UserLoginRequest m)
    {
        string user = (m.Username ?? string.Empty).Trim().ToLowerInvariant();
        string digest = Convert.ToBase64String((m.Password ?? new List<byte>()).ToArray());
        var fail = new UserLoginResponse { Username = m.Username ?? string.Empty, GuildTag = string.Empty, GuildName = string.Empty };
        if (user.Length == 0) { fail.Status = eAuthLoginUserStatus.AuthLoginUserStatus_Email; SafeSend(fail, m); return; }

        EmailLoginRecord rec;
        lock (MatchState.Sync)
        {
            var d = SocialStore.Data;
            if (!d.EmailLogins.TryGetValue(user, out rec))
            {
                ulong h = 14695981039346656037ul;
                foreach (char c in user) { h ^= c; h *= 1099511628211ul; }
                rec = d.EmailLogins[user] = new EmailLoginRecord { PseudoSteamId = 0x7000_0000_0000_0000ul | (h & 0x0FFF_FFFF_FFFF_FFFFul), PasswordDigest = digest };
                SocialStore.Save();
            }
        }
        if (!string.IsNullOrEmpty(rec.PasswordDigest) && rec.PasswordDigest != digest)
        {
            fail.Status = eAuthLoginUserStatus.AuthLoginUserStatus_Password;
            SafeSend(fail, m);
            return;
        }
        try { Account = _db.LoadOrCreate(rec.PseudoSteamId); }
        catch (AccountUnavailableException ex)
        {
            Log.Warn($"[{SessionId}] {ex.Message}: login refused");
            fail.Status = eAuthLoginUserStatus.AuthLoginUserStatus_Maintenance;
            SafeSend(fail, m);
            return;
        }
        if (!HasNickname(Account))
        {
            string nick = (m.Nickname ?? string.Empty).Trim();
            if (nick.Length == 0) nick = user.Split('@')[0];
            nick = new string(nick.Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray());
            if (nick.Length > 16) nick = nick[..16];
            if (nick.Length < 3 || AccountDirectory.IsNameTaken(nick, Account.AccountId)) nick = "Player" + (Account.AccountId % 100000);
            Account.Name = nick;
            Account.NameChosen = true;
            SaveAccount();
        }
        var (gid, gname, gtag) = SocialStore.GuildInfo(Account.AccountId);
        var (inGame, gameType) = SocialMisc.GameInProgress(Account.AccountId);
        Send(new UserLoginResponse
        {
            Username = Account.Name,
            AccountSUID = Account.AccountId,
            GuildTag = gtag,
            GuildName = gname,
            GuildID = gid,
            ResponseSecurityToken = SessionId ^ 0x5EC0DE,
            Status = eAuthLoginUserStatus.AuthLoginUserStatus_Success,
            CurrentStoreRegion = ePriceCurrencyType.USD,
            GameInProgress = inGame,
            GameType = gameType,
        }, m);
        FinishLogin(m);
    }
}
