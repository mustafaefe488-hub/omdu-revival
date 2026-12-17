// Stub: only the RCardFilters enum of the client's RCardMgr (copied).
public class RCardMgr
{
	// RPostGameRewardDataSource.Awake: "if (!Initialized && !LoadingCards) Initialize()".
	private static readonly RCardMgr _inst = new RCardMgr();
	public static RCardMgr GetInstance() => _inst;
	public bool Initialized => true;
	public bool LoadingCards => false;
	public void Initialize() { }

	public enum RCardFilters
	{
		All,
		AllDeckCards,
		Collection,
		Gear,
		Traps,
		AllMinions,
		Minion1,
		Minion2,
		Minion3,
		Minion4,
		Heroes,
		Bosses,
		Guardians,
		AllTraits,
		TraitA,
		TraitB,
		TraitC,
		Vanity,
		OffensiveHeroes,
		DefensiveHeroes,
		Components,
		Consumables,
		ConsumablesPotion,
		ConsumablesScroll,
		ConsumablesSpell,
		ConsumablesMinion,
		ConsumablesBoss,
		Parts,
		Keystones,
		ConsumablesNonSabotage
	}
}
