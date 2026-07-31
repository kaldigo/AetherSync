using LightlessSync.Services.Diagnostics.Profiling;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply dispatch planning with state callbacks </summary>
internal sealed class PairApplyDispatchPlanner(
    PairApplyDispatchPlanner.Runtime runtime,
    PairPlayerDispatchProjection playerDispatchProjection)
{
    internal sealed record Runtime(
        Func<bool> GetForceApplyCustomization,
        Func<bool> GetForceApplyMods,
        Action<bool> SetForceApplyCustomization,
        Action<bool> SetForceApplyMods,
        Func<bool> ConsumeForceApplyMods,
        Func<string?> GetCurrentDataHash,
        Func<PairInboundUpdate, string?> GetProjectedDataHash,
        Func<bool> GetRedrawOnNextApplication,
        Func<Guid, PairInboundUpdate, IReadOnlyList<PairInboundDeltaHint>?, bool, bool, PairApplyChangeSet> ResolveChangeSet);

    public bool TryPlanDispatch(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, out PairApplyDispatchPlan plan)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairApplyDispatch);
        var intent = inboundUpdate.Intent;
        var effectiveForceApplyCustomization = intent.ForceApplyCustomization || runtime.GetForceApplyCustomization();
        var effectiveForceApplyMods = intent.ForceApplyMods || runtime.GetForceApplyMods() || effectiveForceApplyCustomization;

        if (!effectiveForceApplyCustomization
            && !effectiveForceApplyMods
            && !runtime.GetRedrawOnNextApplication())
        {
            var projectedHash = runtime.GetProjectedDataHash(inboundUpdate);
            if (!string.IsNullOrEmpty(projectedHash)
                && string.Equals(projectedHash, runtime.GetCurrentDataHash() ?? string.Empty, StringComparison.Ordinal))
            {
                plan = default;
                return false;
            }
        }

        var changeSet = runtime.ResolveChangeSet(applicationBase, inboundUpdate, deltaHints, effectiveForceApplyCustomization, effectiveForceApplyMods);
        changeSet = playerDispatchProjection.ProjectForDispatch(changeSet);
        if (!changeSet.HasChanges)
        {
            plan = default;
            return false;
        }

        runtime.SetForceApplyCustomization(effectiveForceApplyCustomization);
        runtime.SetForceApplyMods(effectiveForceApplyMods);
        var consumedForceApplyMods = runtime.ConsumeForceApplyMods();

        plan = new PairApplyDispatchPlan(changeSet, consumedForceApplyMods);
        return true;
    }
}
