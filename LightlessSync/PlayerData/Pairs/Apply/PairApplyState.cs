namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply state coordinator backed by pair state callbacks </summary>
internal sealed class PairApplyState : IPairApplyState
{
    private readonly Func<bool> _forceApplyCustomization;
    private readonly Action<bool> _setForceApplyCustomization;
    private readonly Func<bool> _forceApplyMods;
    private readonly Action<bool> _setForceApplyMods;
    private readonly Action _resetTransientApplyState;
    private readonly Func<long> _lastAppliedApproximateVramBytes;
    private readonly Func<long> _lastAppliedApproximateEffectiveVramBytes;
    private readonly Func<long> _lastAppliedDataTris;
    private readonly Func<long> _lastAppliedApproximateEffectiveTris;

    private int _performanceMetricsDirty = 1;

    public PairApplyState(
        Func<bool> forceApplyCustomization,
        Action<bool> setForceApplyCustomization,
        Func<bool> forceApplyMods,
        Action<bool> setForceApplyMods,
        Action resetTransientApplyState,
        Func<long> lastAppliedApproximateVramBytes,
        Func<long> lastAppliedApproximateEffectiveVramBytes,
        Func<long> lastAppliedDataTris,
        Func<long> lastAppliedApproximateEffectiveTris)
    {
        _forceApplyCustomization = forceApplyCustomization;
        _setForceApplyCustomization = setForceApplyCustomization;
        _forceApplyMods = forceApplyMods;
        _setForceApplyMods = setForceApplyMods;
        _resetTransientApplyState = resetTransientApplyState;
        _lastAppliedApproximateVramBytes = lastAppliedApproximateVramBytes;
        _lastAppliedApproximateEffectiveVramBytes = lastAppliedApproximateEffectiveVramBytes;
        _lastAppliedDataTris = lastAppliedDataTris;
        _lastAppliedApproximateEffectiveTris = lastAppliedApproximateEffectiveTris;
    }

    public void SetForceApplyCustomization(bool value)
    {
        if (_forceApplyCustomization() == value)
        {
            return;
        }

        _setForceApplyCustomization(value);
    }

    public void SetForceApplyMods(bool value)
    {
        if (_forceApplyMods() == value)
        {
            return;
        }

        _setForceApplyMods(value);
    }

    public bool ConsumeForceApplyMods()
    {
        if (!_forceApplyMods())
        {
            return false;
        }

        SetForceApplyMods(false);
        return true;
    }

    public void ResetApplyState()
    {
        _setForceApplyCustomization(false);
        _setForceApplyMods(false);
        _resetTransientApplyState();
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
    {
        return Volatile.Read(ref _performanceMetricsDirty) != 0;
    }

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

        return _lastAppliedApproximateVramBytes() < 0
            || _lastAppliedApproximateEffectiveVramBytes() < 0
            || _lastAppliedDataTris() < 0
            || _lastAppliedApproximateEffectiveTris() < 0;
    }

    public bool ShouldRecomputePerformanceMetrics(string dataHash, bool forceRecompute = false)
    {
        _ = dataHash;
        return ShouldRecomputePerformanceMetrics(forceRecompute);
    }
}
