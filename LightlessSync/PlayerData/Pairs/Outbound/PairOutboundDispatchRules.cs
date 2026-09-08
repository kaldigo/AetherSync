using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairOutboundRoute
{
    None = 0,
    Full = 1,
    Visual = 2,
    Mods = 3
}

/// <summary> summarizes which outbound payload routes are valid for current pending state </summary>
internal readonly record struct PairOutboundDispatchPlan(PairOutboundRoute Route, bool HasManipulationChanges);

/// <summary>Chooses the full, visual, or mod update used to send pending fields.</summary>
internal sealed class PairOutboundDispatchRules(CharacterSyncAlgebra algebra)
{
    private const PairChangeType ManipulationType = PairChangeType.Manipulation;

    public PairOutboundDispatchPlan ResolveDispatchPlan(IEnumerable<CharacterFieldKey> fields)
    {
        var types = fields.Aggregate(PairChangeType.None, static (current, key) => current | key.Type);
        var hasManipulationChanges = (types & ManipulationType) != PairChangeType.None;
        var hasOrdinaryVisualChanges = algebra
            .EnumerateBindings(types & ~ManipulationType)
            .Any(static field => !field.IsFile);
        var hasModChanges = algebra.EnumerateBindings(types).Any(static field => field.IsFile);
        var requiresFull = hasModChanges && hasOrdinaryVisualChanges;
        var route = requiresFull ? PairOutboundRoute.Full :
            hasModChanges ? PairOutboundRoute.Mods :
            hasManipulationChanges || hasOrdinaryVisualChanges ? PairOutboundRoute.Visual : PairOutboundRoute.None;

        return new PairOutboundDispatchPlan(route, hasManipulationChanges);
    }
}
