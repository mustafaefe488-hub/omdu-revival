using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

namespace OmduServer;

// Per-mode game parameters a live RServerManager handed RGameState.PreMatch.BeginState, and what the game uses offline.
// Live (serverMgr branch, re/uc RGameState.uc PreMatch.BeginState):
//   SetStarRatingInfo(StarSystemDisabled, NormalParTime, EndlessWaveRatingThresholds)
//   KeystoneManager.SetKeystoneModifiers(KeystoneModifiers); KeystoneManager.SetGRIKeystoneList(GRI)
//   SetKeystoneInformation(KeystoneTier, KeystoneBucketNameLocKey, KeystoneAttemptsRemaining, KeystoneAttemptsAllowed)
//   SetPauseInformation(PauseTimerDurationInSeconds); SetRestartInformation(MaximumRestartCount, ...)
// Offline (our listen-server host has no ServerManager): SetStarRatingInfo(false, 300, [0,0,0,0,0]) for every map, no
// keystone modifiers at all (so GRI.KeystoneMode stays false: no Chaos Trial scaling, modifiers or HUD), and the
// DefaultOffline* ini values for the rest. The hook (omdu-hook modes.cpp) re-applies the live calls after PreMatch from
// the "modes" block of /match/config; the keystone information goes through the DefaultOfflineKeystone* ini keys, which
// the offline branch passes to SetKeystoneInformation unchanged.
public static class MatchModes
{
    // GameMap.NormalParTime of the map: the par-time star (GRI.GetSurvivalStarRating: GetTimeInGameFromFirstWave() <=
    // ParTimeForStar). SOURCE: ConfigData SurvivalStats / ChallengeTable par times (rechained). 0 = not rated by time.
    public static int ParTime(MatchMapInfo map) => map == null ? 0 : (int)Math.Min(map.ParTimeSeconds, int.MaxValue);

    // EndlessWaveRatingThresholds[5]: waves cleared for 1..5 stars (GetSurvivalStarRating, Endless branch). Only Endless
    // maps carry them (GameMap.EndlessWaveRatingThresholds); all-zero (the offline value) elsewhere.
    public static int[] EndlessThresholds(MatchMapInfo map)
    {
        var t = new int[5];
        if (map?.Type == eMapGameType.MapGameType_Rift && map.EndlessThresholds is { Length: > 0 } src)
            for (int i = 0; i < 5; i++) t[i] = src[Math.Min(i, src.Length - 1)];
        return t;
    }

    // The keystone (Chaos Key) a Chaos Trial lobby plays, from its owner's account.
    public static KeystoneRecord Keystone(Lobby l)
    {
        if (l == null || l.Type != eGameType.PVEDirectKeystone || l.KeystoneId == 0) return null;
        var owner = MatchRegistry.Get(l.OwnerAccountId)?.Account ?? AccountDirectory.Get(l.OwnerAccountId);
        return owner?.Keystones?.FirstOrDefault(x => x.Id == l.KeystoneId);
    }

    public static KeystoneTemplateDef KeystoneTemplate(KeystoneRecord k) =>
        k == null ? null : AccountGameData.KeystoneTemplates.FirstOrDefault(t => t.Guid == k.TemplateGuid);

    // GRI SuggestedLevel (minion level: game.MapLevel in the minion stat expressions) for a Chaos Trial: the key's
    // KeystoneLevelDefinition.MinionScalingLevel, 1 / 11 / 26 / 46 for Apprentice / War Mage / Master / Rift Lord at every
    // tier (DataMap.xml RDBKeystoneTemplate 102187/102188/102189/102190), which is the bucket's enemy level. Difficulty grows
    // with the tier through game.KeystoneTier instead (RAIMinionPawn/RPawnBoss: x (1.17 + ...) ^ (KeystoneTier - 1)).
    // The same level falls into the same onslaught wave block as the key's OnslaughtSuggestedLevel (10/25/45/75).
    public static int? KeystoneSuggestedLevel(Lobby l)
    {
        var tpl = KeystoneTemplate(Keystone(l));
        return tpl == null ? null : ConfigData.FindBucket(tpl.BucketId)?.EnemyLevel;
    }

    // DefaultOfflineKeystoneBucketNameLocKey. GRI.GetLocalizedKeystoneBucketName splits it at '.' and localizes
    // <section>.<key> from SpitfireGame.int (native rva 0xea63e0); a value without a '.' gives "" (the shipped default
    // "Apprentice" does that). The live section/key is unknown (the .int file is not available): send the bucket name.
    public static string KeystoneBucketName(KeystoneTemplateDef tpl) =>
        ConfigData.FindBucket(tpl?.BucketId ?? 1)?.Name ?? "Apprentice";

    // RKeystoneManager.SetKeystoneModifiers takes template names (FName -> template lookup; "Tried to add a non-keystone
    // modifier %s" otherwise, rva 0xe0bcf0). The template is the RDBKeystoneModifierTemplate's localization path without
    // ".DisplayName", like heroes (DataMap "PawnWeapon_Hogarth.Pawn_Hogarth.MenuName" -> template "PawnWeapon_Hogarth.Pawn_Hogarth").
    // SOURCE: client DataMap.xml KeystoneModifierTemplates (Name), all 67.
    public static readonly IReadOnlyDictionary<ulong, string> ModifierTemplates = new Dictionary<ulong, string>
    {
        [102126] = "KeystoneModifiers.BarricadePersistantRubble.PersistantRubble",
        [102127] = "KeystoneModifiers.BonusAggro.BonusAggro",
        [102128] = "KeystoneModifiers.DeathSpawnMerc.DeathSpawnMerc",
        [102129] = "KeystoneModifiers.DecreaseCostBarricades.DecreaseCostBarricades",
        [102130] = "KeystoneModifiers.DecreaseCostSupportTraps.DecreaseCostSupportTraps",
        [102131] = "KeystoneModifiers.DisableCameraWhenLow.DisableCameraWhenLow",
        [102132] = "KeystoneModifiers.DoubleHealthDrops.Modify_Health_DropRate_Modifier",
        [102133] = "KeystoneModifiers.DoubleManaDrop.Modify_Mana_DropRate_Modifier",
        [102134] = "KeystoneModifiers.FastMinionHealth.FastMinionHealth",
        [102135] = "KeystoneModifiers.GearDisabled.GearDisable",
        [102136] = "KeystoneModifiers.IncreaseCostBarricades.IncreaseCostBarricades",
        [102137] = "KeystoneModifiers.IncreaseCostBigGame.IncreaseCostBigGame",
        [102138] = "KeystoneModifiers.IncreaseCostCeilingTraps.IncreaseCostCeilingTraps",
        [102139] = "KeystoneModifiers.IncreaseCostFloorTraps.IncreaseCostFloorTraps",
        [102140] = "KeystoneModifiers.IncreaseCostPhysicsTraps.IncreaseCostPhysicsTraps",
        [102141] = "KeystoneModifiers.IncreaseCostWallTraps.IncreaseCostWallTraps",
        [102142] = "KeystoneModifiers.PowerupSpudge.PowerupSpudge",
        [102143] = "KeystoneModifiers.LongCooldownsE.LongCooldownsE",
        [102144] = "KeystoneModifiers.MeleeMinionDamage.MeleeMinionDamage",
        [102145] = "KeystoneModifiers.MinionArcaneArmor.BonusArcaneArmor",
        [102146] = "KeystoneModifiers.MinionControlResist.MinionControlResist",
        [102147] = "KeystoneModifiers.MinionFireArmor.BonusFireArmor",
        [102148] = "KeystoneModifiers.MinionIceArmor.BonusIceArmor",
        [102149] = "KeystoneModifiers.MinionLightningArmor.BonusLightningArmor",
        [102150] = "KeystoneModifiers.MinionPhysicalArmor.BonusPhysicalArmor",
        [102151] = "KeystoneModifiers.MinionSlow.BonusMinionSlow",
        [102152] = "KeystoneModifiers.MinionSpeed.BonusMinionSpeed",
        [102153] = "KeystoneModifiers.NoHealthDrop.Modify_Health_DropRate_Modifier_Zero",
        [102154] = "KeystoneModifiers.NoManaDrop.Modify_Mana_DropRate_Modifier_Zero",
        [102155] = "KeystoneModifiers.PeriodicBomb.PeriodicBomb",
        [102156] = "KeystoneModifiers.PeriodicPrimaryKnockback.PeriodicPrimaryKnockback",
        [102157] = "KeystoneModifiers.PlayerCoinDrain.PlayerCoinDrain",
        [102158] = "KeystoneModifiers.PlayerHealthDrain.PlayerHealthDrain",
        [102159] = "KeystoneModifiers.PlayerLowHealthDamage.PlayerLowHealthDamage",
        [102160] = "KeystoneModifiers.PlayerManaDrain.PlayerManaDrain",
        [102161] = "KeystoneModifiers.PlayerSpeedBonus.PlayerSpeedBonus",
        [102162] = "KeystoneModifiers.RiftPointLossDeath.RiftPointLossDeath",
        [102163] = "KeystoneModifiers.SpawnArmoredOgres.SpawnArmoredOgres",
        [102164] = "KeystoneModifiers.SpawnCyclops.SpawnCyclops",
        [102165] = "KeystoneModifiers.SpawnDynamiteArchers.SpawnDynamiteArchers",
        [102166] = "KeystoneModifiers.SpawnFireFiendRunners.SpawnFireFiendRunners",
        [102167] = "KeystoneModifiers.SpawnFireMages.SpawnFireMages",
        [102168] = "KeystoneModifiers.SpawnFireOgres.SpawnFireOgres",
        [102169] = "KeystoneModifiers.SpawnGnollGrenadiers.SpawnGnollGrenadiers",
        [102170] = "KeystoneModifiers.SpawnHunters.SpawnHunters",
        [102172] = "KeystoneModifiers.SpawnIceArchers.SpawnIceArchers",
        [102173] = "KeystoneModifiers.SpawnKamiKobolds.SpawnKamiKobolds",
        [102174] = "KeystoneModifiers.SpawnMercenary.SpawnMercenary",
        [102176] = "KeystoneModifiers.SpawnMountainGiants.SpawnMountainGiants",
        [102178] = "KeystoneModifiers.SpawnMountainTrolls.SpawnMountainTrolls",
        [102179] = "KeystoneModifiers.SpawnShieldTrolls.SpawnShieldTrolls",
        [102180] = "KeystoneModifiers.SpawnUnstableRift.SpawnUnstableRift",
        [102181] = "KeystoneModifiers.TeamDance.TestKeystone_TeamDance",
        [102182] = "KeystoneModifiers.TripleUnchainedDrop.Modify_Unchained_DropRate_Modifier",
        [102201] = "KeystoneModifiers.LongCooldownsQ.LongCooldownsQ",
        [102202] = "KeystoneModifiers.LongCooldownsRC.LongCooldownsRC",
        [102223] = "KeystoneModifiers.TimerEnrage.TimerEnrage",
        [102224] = "KeystoneModifiers.MinionSpawnProtection.MinionSpawnProtection",
        [102229] = "KeystoneModifiers.OneRiftPoint.OneRiftPoint",
        [102230] = "KeystoneModifiers.DoubleRiftPoint.DoubleRiftPoint",
        [102231] = "KeystoneModifiers.NoGoBreaks.NoGoBreaks",
        [102453] = "KeystoneModifiers.MinionsDropGrenades.MinionsDropGrenades",
        [102454] = "KeystoneModifiers.PeriodicHealAura.PeriodicHealAura",
        [102524] = "KeystoneModifiers.UnstableRiftPolymorph.UnstableRiftPolymorph",
        [102526] = "KeystoneModifiers.GuardianFriendlyFire.GuardianFriendlyFire",
        [102600] = "KeystoneModifiers.SpawnTerracottaGiants.SpawnTerracottaGiants",
        [102601] = "KeystoneModifiers.HideMinimap.HideMinimap",
    };

    public static List<string> ModifierTemplateNames(IEnumerable<ulong> guids) =>
        (guids ?? Enumerable.Empty<ulong>()).Select(g => ModifierTemplates.TryGetValue(g, out var n) ? n : null).Where(n => n != null).ToList();

    // The "modes" block of /match/config (omdu-hook match.cpp / modes.cpp).
    public static object Describe(Lobby l)
    {
        var map = l?.Map;
        var k = Keystone(l);
        var tpl = KeystoneTemplate(k);
        return new
        {
            // GUESS: the star system stayed on in every PvE mode (no evidence of StarSystemDisabled being set).
            starSystemDisabled = false,
            parTime = ParTime(map),
            endlessThresholds = EndlessThresholds(map),
            keystone = k == null ? null : new
            {
                id = k.Id,
                tier = Math.Max(1, k.Level),                              // KeystoneTier: the key's tier 1..12 [wiki Chaos Trials]
                bucketNameLocKey = KeystoneBucketName(tpl),
                attemptsRemaining = Math.Max(0, k.LivesRemaining),        // the key's lives (3) [wiki]
                attemptsAllowed = Math.Max(1, k.LivesStarting),
                suggestedLevel = KeystoneSuggestedLevel(l) ?? map?.SuggestedLevel ?? 1,
                modifiers = ModifierTemplateNames(k.Modifiers),
            },
        };
    }
}
