using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NetworkProtocols;

// The per-player [RCharacterData_<key> RCharacterData] section of an upgraded account: what live's server gave the game
// for a player with levels, trap upgrades, parts and traits. The account is written to disk before its first login
// (a copy of the test account with a level-30 profile, Arrow Wall at tier 4 with two parts, two traits in the deck and
// no Battle Pass), then a second client plays it: solo lobby -> deck -> hero-select deck edit -> Maximilian -> launch.
public static partial class Program
{
    const ulong ArrowWall = 100036, ControlledResonator = 101023, ChargingSpring = 101039;
    const ulong TraitTrapDamageA = 100795, TraitRespawnB = 100789;   // TraitType A (bonus 100978) / B (bonus 100986)

    static void UpgradedLoadout()
    {
        if (string.IsNullOrEmpty(ServerDir) || !Directory.Exists(AccountsDir)) { Checks.Note("OMDU_SERVER_DIR not set: upgraded-loadout stage skipped"); return; }
        string results = Environment.GetEnvironmentVariable("OMDU_RESULTS");
        if (string.IsNullOrEmpty(results)) { Checks.Note("OMDU_RESULTS not set: upgraded-loadout stage skipped"); return; }
        string template = Path.Combine(AccountsDir, SteamId + ".json");
        if (!Checks.Expect(File.Exists(template), "loadout+", "the test account was never saved to " + template)) return;

        ulong sid = NewSteamId();
        string name = "Vet" + sid % 100000;
        const uint level = 30, xp = 1234;
        var node = JsonNode.Parse(AccountJson(template, sid, name, level))!.AsObject();
        node["Xp"] = xp;
        node["Boosts"] = new JsonArray();   // no Battle Pass: SurvivalPassActive must stay off
        var inv = node["Inventory"]!.AsObject();
        if (!Checks.Expect(inv.ContainsKey(ArrowWall.ToString()), "loadout+", "test account has no Arrow Wall")) return;
        inv[ArrowWall.ToString()]!["Strength"] = 3;   // tier 4
        inv[ArrowWall.ToString()]!["Slots"] = new JsonArray(0, ControlledResonator, ChargingSpring, 0);
        foreach (ulong t in new[] { TraitTrapDamageA, TraitRespawnB })
            inv[t.ToString()] = new JsonObject { ["Guid"] = t, ["Type"] = (int)eInventoryProtoType.Trait, ["Count"] = 1, ["Owned"] = true, ["Strength"] = 0, ["Slots"] = new JsonArray() };
        var deck = node["Decks"]!.AsArray().FirstOrDefault()?.AsObject();
        if (!Checks.Expect(deck != null, "loadout+", "test account has no deck")) return;
        var slots = deck["Slots"]!.AsObject();
        slots["11"] = TraitTrapDamageA;   // slot A (pentagon): matching -> bonus trait
        slots["13"] = TraitRespawnB;      // slot C (triangle): not matching -> no bonus
        ulong deckId = deck["Id"]!.GetValue<ulong>();
        File.WriteAllText(Path.Combine(AccountsDir, sid + ".json"), node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        using var c = new SecondClient("127.0.0.1", GamePort);
        if (!c.Login(sid, name)) return;
        var map = DB.LobbyService.MapList.FirstOrDefault(m => m.GameType == eMapGameType.MapGameType_Survival && m.ID != 444048);
        if (!Checks.Expect(map != null, "loadout+", "no survival map")) return;
        int gm = c.Mark();
        c.Send(new RequestDirectLobbyCreate { PlayerName = name, LobbyName = "CampaignSolo", IsPrivate = true, GameType = eGameType.PVEDirectSurvival, MapGUID = map.ID });
        var created = c.Wait<ResponseLobbyRequest>(gm);
        if (created == null || !Checks.Expect(created.Result == eLobbyRequestResult.LobbyRequest_Succeeded, "loadout+", $"lobby create: {created?.Result}")) return;
        ulong lobbyId = created.LobbyID;
        gm = c.Mark();
        c.Send(new RequestLobbySelectDeck { LobbyID = lobbyId, SelectedDeck = deckId });
        c.Wait<ResponseLobbyRequest>(gm);
        // Hero select's deck editor posts the deck again (RServiceLobby.LobbyUpdateDeck: GUIDs and slots only).
        var items = slots.Select(kv => new RequestPlayerPostDeckUpdateDetail { InventoryProtoGUID = kv.Value!.GetValue<ulong>(), Slot = uint.Parse(kv.Key) }).ToList();
        c.Send(new RequestLobbyUpdateDeck { LobbyID = lobbyId, DeckGUID = deckId, Name = "Default Deck", Items = items });
        gm = c.Mark();
        c.Send(new RequestLobbySelectCharacter { LobbyID = lobbyId, SelectedCharacter = 100005, IsCharacterSelected = true });   // Maximilian
        c.Wait<ResponseLobbyRequest>(gm);
        gm = c.Mark();
        c.Send(new RequestLobbySelectReady { LobbyID = lobbyId, Ready = true });
        c.Wait<ResponseLobbyRequest>(gm);
        gm = c.Mark();
        c.Send(new RequestLobbyStartGame { LobbyID = lobbyId });
        var start = c.Wait<DataStartGame>(gm, 15);
        if (start == null) return;
        int key = start.PlayerJoinKey;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            string body = http.GetStringAsync($"{results}/match/config?key={key}").Result;
            using var doc = JsonDocument.Parse(body);
            var me = doc.RootElement.GetProperty("players").EnumerateArray().First(p => p.GetProperty("joinKey").GetInt32() == key);
            var lines = me.GetProperty("characterData").EnumerateArray().Select(kv => (k: kv[0].GetString(), v: kv[1].GetString())).ToList();
            CheckSeatLines(lines, key, "loadout+");
            string Get(string k) => lines.FirstOrDefault(l => l.k == k).v;
            Checks.Expect(Get("Level") == "30" && Get("OriginalLevel") == "30", "loadout+", $"level-30 account: Level={Get("Level")} OriginalLevel={Get("OriginalLevel")} (Level drives LevelScalingDamageBonus 1.014^(L-1))");
            Checks.Expect(Get("XP") == xp.ToString(), "loadout+", $"XP={Get("XP")}, account has {xp}");
            Checks.Expect(Get("AccountSUID") == c.Suid.ToString(), "loadout+", $"AccountSUID={Get("AccountSUID")}, account {c.Suid}");
            Checks.Expect(Get("PawnTemplateName") == "PawnWeapon_Warmage.Pawn_warmage", "loadout+", "Maximilian's pawn: " + Get("PawnTemplateName"));
            Checks.Expect(Get("SurvivalPassActive") == null, "loadout+", "SurvivalPassActive written for an account without a Battle Pass");
            Checks.Expect(Get("PartyLeader") == "True", "loadout+", "the lobby owner is not PartyLeader");
            var inventory = lines.Where(l => l.k == "EquippableInventory").Select(l => l.v).ToList();
            Checks.Expect(inventory.FirstOrDefault() == "(ItemTemplateName=\"PawnWeapon_Warmage.Weapon_Warmage\")", "loadout+", "hero weapon is not the first EquippableInventory: " + inventory.FirstOrDefault());
            string arrow = inventory.FirstOrDefault(v => v.Contains("\"SpitfireGame.RItemTrapArrowWall\""));
            Checks.Expect(arrow == "(ItemTemplateName=\"SpitfireGame.RItemTrapArrowWall\", Strength=3, ItemTinkerEffects=(\"SpitfireGame.RTrapTinkeringEffectControlledResonator\", \"SpitfireGame.RTrapTinkeringEffectChargingSpring\"))",
                "loadout+", "tier-4 Arrow Wall with two parts after a hero-select deck edit: " + arrow);
            Checks.Expect(inventory.Where(v => v.Contains("RItemTrap") && v != arrow).All(v => v.Contains("Strength=0")), "loadout+", "un-upgraded traps must stay Strength=0");
            var passive = lines.Where(l => l.k == "PassiveUpgrades").Select(l => l.v).ToList();
            var want = new[] { "SpitfireGame.RTraitTrapDamageIncrease3", "", "SpitfireGame.RTraitRespawnTime3", "", "SpitfireGame.RWeaverBonusTraitPrimaryDamage", "", "", "" };
            Checks.Expect(passive.SequenceEqual(want), "loadout+", $"PassiveUpgrades [{string.Join(", ", passive)}], want [{string.Join(", ", want)}]");
            Checks.Note($"upgraded loadout: {string.Join(" | ", lines.Select(l => l.k + "=" + l.v))}");

            // The server PC wrote the same section into its game install (UTF-16 DefaultCharacterData.ini).
            string root = Environment.GetEnvironmentVariable("OMDU_GAME_ROOT");
            string chars = string.IsNullOrEmpty(root) ? null : Path.Combine(root, "SpitfireGame", "Config", "DefaultCharacterData.ini");
            if (chars != null && File.Exists(chars))
            {
                string ct = File.ReadAllText(chars);
                int at = ct.IndexOf($"[RCharacterData_{key} RCharacterData]", StringComparison.Ordinal);
                if (Checks.Expect(at >= 0, "loadout+", "no ini section for the upgraded account"))
                {
                    int next = ct.IndexOf("\n[", at + 1, StringComparison.Ordinal);
                    string sec = next < 0 ? ct[at..] : ct[at..next];
                    Checks.Expect(sec.Contains("Level=30\r\n") && sec.Contains(arrow ?? "<none>") && sec.Contains("PassiveUpgrades=SpitfireGame.RWeaverBonusTraitPrimaryDamage\r\n"),
                        "loadout+", "ini section differs from /match/config: " + sec.Replace("\r\n", " | "));
                }
            }
        }
        catch (Exception ex) { Checks.Fail("loadout+", "/match/config: " + ex.GetBaseException().Message); }
        finally
        {
            try { http.GetAsync($"{results}/match/finish?result=cancel&key={key}").Wait(); } catch { }
            gm = c.Mark();
            c.Send(new RequestLobbyLeave { LobbyID = lobbyId });
            c.Wait<ResponseLobbyRequest>(gm, 5);
            Settle(c);
        }
    }

    // Keys every seat gets (fresh or upgraded, host or guest).
    static void CheckSeatLines(List<(string k, string v)> lines, int key, string area)
    {
        string Get(string k) => lines.FirstOrDefault(l => l.k == k).v;
        Checks.Expect(uint.TryParse(Get("Level"), out uint lv) && lv >= 1, area, $"Level={Get("Level")}: 0/missing means no RWeaverUpgradePlayerByLevel (no level/player-count damage bonus)");
        Checks.Expect(Get("OriginalLevel") == Get("Level"), area, $"OriginalLevel={Get("OriginalLevel")}, Level={Get("Level")}");
        Checks.Expect(Get("CharacterGUID") == key.ToString(), area, $"CharacterGUID={Get("CharacterGUID")}, section key {key}");
        Checks.Expect(ulong.TryParse(Get("AccountSUID"), out ulong suid) && suid != 0, area, "no AccountSUID");
        Checks.Expect(Get("XP") != null, area, "no XP");
        var inv = lines.Where(l => l.k == "EquippableInventory").Select(l => l.v).ToList();
        string pawn = Get("PawnTemplateName") ?? "";
        string pkg = pawn.Split('.')[0];
        Checks.Expect(inv.FirstOrDefault()?.StartsWith($"(ItemTemplateName=\"{pkg}.Weapon_", StringComparison.OrdinalIgnoreCase) == true, area, $"hero weapon missing for {pawn}: {inv.FirstOrDefault()}");
        Checks.Expect(lines.Count(l => l.k == "PassiveUpgrades") == 8, area, "PassiveUpgrades must have 8 entries");
        Checks.Expect(!lines.Any(l => l.k == "PassiveUpgrades" && (l.v.StartsWith("Trait.Upgrades.Feels_Safe") || l.v.StartsWith("Trait.Upgrades.Execution_Advantage"))), area,
            "trait without a template in Trait.upk (use SpitfireGame.RTraitFeelsSafeAtHome / RTraitExecutionAdvantage)");
    }
}
