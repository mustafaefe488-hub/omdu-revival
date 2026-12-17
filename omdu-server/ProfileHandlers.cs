using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// RequestGetPlayerProfile (guild roster "view profile", applications and invites): any account, online or not.
// Replaces the account area's self-only answer (registered after it, see Handlers.Core RegisterSocialAll).
public static class ProfileHandlers
{
    public static AccountPlayerProfile ToProfile(PlayerAccount a) => new()
    {
        AccountSUID = a.AccountId,
        Name = a.Name ?? "Player",
        AccountLevel = Math.Max(1u, a.Level),
        AvatarKey = a.Nameplate?.Avatar ?? 0,
        Badge = a.Nameplate?.Badge ?? 0,
        Background = a.Nameplate?.Background ?? 0,
        Title = a.Nameplate?.Title ?? 0,
        SiegeWins = a.Stats?.SiegeWins ?? 0,
        SurvivalWins = a.Stats?.SurvivalWins ?? 0,
    };

    public static void Register()
    {
        ClientSession.OnSocial<RequestGetPlayerProfile>((s, m) =>
        {
            ulong id = m.TargetAccountSUID == 0 ? s.Account.AccountId : m.TargetAccountSUID;
            var a = id == s.Account.AccountId ? s.Account : AccountDirectory.Get(id);
            if (a == null)
            {
                s.SafeSend(new ResponseGetPlayerProfile { Status = eGuildOperationStatus.PlayerNotFound, MemberDetail = new AccountPlayerProfile { Name = string.Empty } }, m);
                return;
            }
            s.SafeSend(new ResponseGetPlayerProfile
            {
                Status = eGuildOperationStatus.Success,
                MemberDetail = ToProfile(a),
                PlayerBoosts = (a.Boosts ?? new List<PlayerBoostRecord>()).Where(b => b.ExpiresUtc > DateTime.UtcNow)
                    .Select(b => new PlayerBoostStatus { BoostType = b.Type, IsActive = true, Expiration = b.ExpiresUtc }).ToList(),
            }, m);
        });
    }
}
