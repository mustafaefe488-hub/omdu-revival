// Stand-ins for the Unity/UI pieces the copied post-game data classes (ClientSrc/PostGame, verbatim from the
// decompiled client) touch: RPostGameRewardDataSource is a MonoBehaviour, UIPostGameRewardPanel2 only lends its eType.
namespace UnityEngine
{
    public class MonoBehaviour : Object { }
}

public class UIPostGameRewardPanel2
{
    // Copied from UIPostGameRewardPanel2.eType (order matters: SortedList orders the panels by it).
    public enum eType
    {
        None,
        MapSummary,
        QuestsComplete,
        GameSummary,
        BucketUnlocked,
        RewardSummary,
        KeystoneSummary
    }
}
