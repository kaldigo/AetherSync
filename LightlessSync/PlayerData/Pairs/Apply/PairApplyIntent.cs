namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply intent for one inbound pair update </summary>
internal readonly record struct PairApplyIntent(
    bool ForceApplyCustomization = false,
    bool ForceApplyMods = false,
    bool IsOptimizationReplay = false)
{
    public static PairApplyIntent None => default;

    public static PairApplyIntent FromForcedReplay(bool forceReplay)
        => forceReplay
            ? new PairApplyIntent(ForceApplyCustomization: true, ForceApplyMods: true)
            : None;

    public static PairApplyIntent FromForceCustomization(bool forceApplyCustomization)
    {
        return forceApplyCustomization
            ? new PairApplyIntent(ForceApplyCustomization: true)
            : None;
    }

    public static PairApplyIntent FromOptimizationCompletion()
        => new(ForceApplyMods: true, IsOptimizationReplay: true);
}
