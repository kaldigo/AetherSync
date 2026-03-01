namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates pair metrics cache and compute entrypoints </summary>
internal interface IPairMetricsCoordinator
{
    bool FetchPerformanceMetricsFromCache();
    Task EnsurePerformanceMetricsAsync(CancellationToken cancellationToken);
}
