namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates apply force flags and performance metrics dirty state </summary>
internal interface IPairApplyState
{
    void SetForceApplyCustomization(bool value);
    void SetForceApplyMods(bool value);
    bool ConsumeForceApplyMods();
    void ResetApplyState();
    void MarkPerformanceMetricsDirty();
    void MarkPerformanceMetricsClean();
    bool ShouldRecomputePerformanceMetrics(bool forceRecompute = false);
    bool ShouldRecomputePerformanceMetrics(string dataHash, bool forceRecompute = false);
}
