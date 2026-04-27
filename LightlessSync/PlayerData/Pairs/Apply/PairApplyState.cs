namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns transient apply intent and performance metric dirtiness </summary>
internal sealed class PairApplyState(PairApplyState.Runtime runtime)
{
    private int _performanceMetricsDirty = 1;
    public bool ForceApplyCustomization { get; private set; }
    public bool ForceApplyMods { get; private set; }

    internal sealed record Runtime(
        Action ResetTransientApplyState,
        Func<long> LastAppliedApproximateVramBytes,
        Func<long> LastAppliedApproximateEffectiveVramBytes,
        Func<long> LastAppliedDataTris,
        Func<long> LastAppliedApproximateEffectiveTris);

    public void SetForceApplyCustomization(bool value)
    {
        if (ForceApplyCustomization == value)
        {
            return;
        }

        ForceApplyCustomization = value;
    }

    public void SetForceApplyMods(bool value)
    {
        if (ForceApplyMods == value)
        {
            return;
        }

        ForceApplyMods = value;
    }

    public void AccumulateRetryIntent(bool forceApplyCustomization, bool forceApplyMods)
    {
        SetForceApplyCustomization(ForceApplyCustomization || forceApplyCustomization);
        SetForceApplyMods(ForceApplyMods || forceApplyMods);
    }

    public bool ConsumeForceApplyMods()
    {
        if (!ForceApplyMods)
        {
            return false;
        }

        SetForceApplyMods(false);
        return true;
    }

    public void ResetApplyState()
    {
        ForceApplyCustomization = false;
        ForceApplyMods = false;
        runtime.ResetTransientApplyState();
    }

    public void MarkPerformanceMetricsDirty()
    {
        Interlocked.Exchange(ref _performanceMetricsDirty, 1);
    }

    public void MarkPerformanceMetricsClean()
    {
        Interlocked.Exchange(ref _performanceMetricsDirty, 0);
    }

    private bool IsPerformanceMetricsDirty()
        => Volatile.Read(ref _performanceMetricsDirty) != 0;

    public bool ShouldRecomputePerformanceMetrics(bool forceRecompute = false)
    {
        if (forceRecompute)
        {
            return true;
        }

        if (IsPerformanceMetricsDirty())
        {
            return true;
        }

        return runtime.LastAppliedApproximateVramBytes() < 0
            || runtime.LastAppliedApproximateEffectiveVramBytes() < 0
            || runtime.LastAppliedDataTris() < 0
            || runtime.LastAppliedApproximateEffectiveTris() < 0;
    }
}
