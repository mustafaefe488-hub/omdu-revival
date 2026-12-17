using System;
using System.Collections.Generic;
using System.Linq;
using NetworkProtocols;

// Failure bookkeeping plus validators that encode what the real menu code assumes about server messages
// (each one cites the client code it was ported from).
public static class Checks
{
    public sealed class Failure { public string Area; public string Message; public string Step; }

    private static readonly object Lock = new();
    public static readonly List<Failure> Failures = new();
    public static readonly List<string> Notes = new();
    public static string CurrentStep = "init";
    private static readonly HashSet<string> Seen = new();

    public static void Fail(string area, string message)
    {
        lock (Lock)
        {
            if (!Seen.Add(area + "|" + message)) return;
            Failures.Add(new Failure { Area = area, Message = message, Step = CurrentStep });
        }
        Console.WriteLine($"    FAIL [{area}] {message}");
    }

    public static void Note(string message)
    {
        lock (Lock) { if (!Seen.Add("note|" + message)) return; Notes.Add($"[{CurrentStep}] {message}"); }
        Console.WriteLine($"    note: {message}");
    }

    public static bool Expect(bool cond, string area, string message)
    {
        if (!cond) Fail(area, message);
        return cond;
    }

    private static RDBDataConnectionMgr DB => RDBDataConnectionMgr.Instance;

    // Every non-zero GUID the client resolves through DataMap.FindCardObject must exist there.
    public static void CardObject(ulong guid, string what, bool fatal = true)
    {
        if (guid == 0) return;
        if (DB.DataMap.FindCardObject(guid) == null)
        {
            if (fatal) Fail("guid", $"{what}: item GUID {guid} not in client DataMap");
            else Note($"{what}: item GUID {guid} not in client DataMap");
        }
    }

    public static void Install()
    {
        TestHooks.Validate = Validate;
    }

    private static void Validate(BotNetMessage msg)
    {
        switch (msg)
        {
            // RServiceAccount.Handler_PushPlayerInventoryUpdate: an empty Items list means "inventory failed" and
            // the home page never becomes ready. Items are looked up by InventoryProtoGUID in the DataMap
            // (RDBPlayerAcct.RebuildInventory / RCardMgr.BuildCardList).
            case PushPlayerInventoryUpdate inv:
                if (inv.Items.Count == 0) Fail("account", "PushPlayerInventoryUpdate with ZERO items: client treats it as failure (OnPushPlayerInventoryUpdate(false))");
                foreach (var it in inv.Items)
                {
                    if (it.InventoryProtoType == eInventoryProtoType.Vanity)
                    {   // vanities live in DataMap <Vanities>, not in the card-object map (UINameplateEditor: FindRDBVanityItem)
                        if (DB.DataMap.FindRDBVanityItem(it.InventoryProtoGUID) == null) Note($"vanity {it.InventoryProtoGUID} not in DataMap <Vanities>");
                    }
                    else CardObject(it.InventoryProtoGUID, $"PushPlayerInventoryUpdate item ({it.InventoryProtoType})", fatal: false);
                    if (it.IsUpgradable && it.InventoryProtoType != eInventoryProtoType.Trap && it.InventoryProtoType != eInventoryProtoType.Gear)
                        Note($"upgradable inventory entry of type {it.InventoryProtoType} ({it.InventoryProtoGUID})");
                }
                break;

            // RServiceAccount.Handler_ResponsePlayerDecks: DeckProtoGUID==0 aborts the whole list ("Invalid Deck"),
            // and FindProtoDeckByGUID(...).GameMode is dereferenced without a null check.
            case ResponsePlayerDecks decks:
                foreach (var d in decks.Decks)
                {
                    if (d.DeckProtoGUID == 0) Fail("decks", $"deck {d.DeckGUID} has DeckProtoGUID 0: client aborts the deck list");
                    else if (DB.DataMap.FindProtoDeckByGUID(d.DeckProtoGUID) == null) Fail("decks", $"deck {d.DeckGUID} DeckProtoGUID {d.DeckProtoGUID} not in DataMap.ProtoDecks: client NRE");
                }
                break;

            case PushHeroStats hs:
                foreach (var h in hs.HeroStats)
                {
                    if (DB.DataMap.FindCardObject(h.HeroCardGUID) == null && DB.CardDatabase.FindCard(h.HeroCardGUID) == null)
                        Fail("guid", $"PushHeroStats hero {h.HeroCardGUID} unknown to DataMap/CardDatabase");
                }
                break;

            case ResponseLobbyDeckList ldl:
                // RHeroSelectPageMgr3 indexes MyLobbyDeckList[0] unconditionally.
                if (ldl.Decks.Count == 0) Fail("lobby", "ResponseLobbyDeckList with no decks: hero select indexes [0] and throws");
                break;

            case DataStartGame sg:
                if (sg.TargetIP == 0 || sg.Port == 0) Fail("launch", $"DataStartGame target {sg.TargetIP}:{sg.Port} is empty");
                break;
        }
    }
}
