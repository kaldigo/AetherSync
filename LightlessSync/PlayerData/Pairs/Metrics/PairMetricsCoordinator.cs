namespace LightlessSync.PlayerData.Pairs;

/// <summary> thin metrics coordinator backed by delegates </summary>
internal sealed class PairMetricsCoordinator : IPairMetricsCoordinator
{
    private readonly Func<bool> _fetchPerformanceMetricsFromCache;
    private readonly Func<CancellationToken, Task> _ensurePerformanceMetrics;

    public PairMetricsCoordinator(
        Func<bool> fetchPerformanceMetricsFromCache,
        Func<CancellationToken, Task> ensurePerformanceMetrics)
    {
        _fetchPerformanceMetricsFromCache = fetchPerformanceMetricsFromCache;
        _ensurePerformanceMetrics = ensurePerformanceMetrics;
    }

    public bool FetchPerformanceMetricsFromCache()
    {
        return _fetchPerformanceMetricsFromCache();
    }

    public Task EnsurePerformanceMetricsAsync(CancellationToken cancellationToken)
    {
        return _ensurePerformanceMetrics(cancellationToken);
    }
}
