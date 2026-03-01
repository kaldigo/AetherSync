using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply dispatch plan </summary>
internal readonly record struct PairApplyDispatchPlan(
    Dictionary<ObjectKind, HashSet<PlayerChanges>> UpdatedData,
    bool UpdateModdedPaths,
    bool UpdateManip,
    bool ConsumedForceApplyMods);

/// <summary> builds apply dispatch plan from current apply state and inbound data </summary>
internal interface IPairApplyDispatchPlanner
{
    bool TryPlanDispatch(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, out PairApplyDispatchPlan plan);
}
