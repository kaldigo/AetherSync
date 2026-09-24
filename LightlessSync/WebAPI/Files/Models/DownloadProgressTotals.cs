namespace LightlessSync.WebAPI.Files.Models;

/// <summary> maintains session totals as file statuses change, without retaining the files </summary>
public sealed class DownloadProgressTotals
{
    internal readonly Lock SyncRoot = new();
    private readonly SortedDictionary<long, int> _retryDeadlines = new();
    private DownloadProgressMetrics _metrics;
    private int _count;
    private long _generation;
    private long _nextRetry;

    /// <summary> reads consistent totals and the earliest outstanding server retry </summary>
    public DownloadProgressSnapshot GetSnapshot()
    {
        lock (SyncRoot)
        {
            return new(_metrics, _count, _nextRetry != 0 ? new DateTime(_nextRetry, DateTimeKind.Utc) : null);
        }
    }

    /// <summary> clears totals and excludes subsequent updates from previously registered statuses </summary>
    public void Clear()
    {
        lock (SyncRoot)
        {
            _generation++;
            _count = 0;
            _metrics = default;
            _retryDeadlines.Clear();
            _nextRetry = 0;
        }
    }

    internal long Register(in FileDownloadSnapshot status)
    {
        lock (SyncRoot)
        {
            _count++;
            _metrics.Add(status, 1);
            return _generation;
        }
    }

    // callers hold the session lock while changing file state and its contribution
    internal void AddTransferredBytes(long generation, long delta, bool completedNetwork)
    {
        if (generation == _generation)
            _metrics.AddTransferredBytes(delta, completedNetwork);
    }

    internal void Replace(long generation, in FileDownloadSnapshot previous, in FileDownloadSnapshot current)
    {
        if (generation != _generation)
            return;

        _metrics.Add(previous, -1);
        _metrics.Add(current, 1);
        var oldRetry = previous.DownloadStatus == DownloadStatus.WaitingForServer ? previous.RetryAtUtcTicks : 0;
        var newRetry = current.DownloadStatus == DownloadStatus.WaitingForServer ? current.RetryAtUtcTicks : 0;
        if (oldRetry == newRetry)
            return;

        if (oldRetry != 0)
        {
            var count = _retryDeadlines[oldRetry];
            if (count == 1)
                _retryDeadlines.Remove(oldRetry);
            else
                _retryDeadlines[oldRetry] = count - 1;
        }
        if (newRetry != 0)
        {
            _retryDeadlines.TryGetValue(newRetry, out var count);
            _retryDeadlines[newRetry] = count + 1;
        }
        _nextRetry = _retryDeadlines.Count > 0 ? _retryDeadlines.First().Key : 0;
    }
}

/// <summary> a consistent value copy of the current session progress </summary>
public readonly record struct DownloadProgressSnapshot(DownloadProgressMetrics Metrics, int StatusCount, DateTime? RetryAtUtc);

internal readonly record struct FileDownloadSnapshot(
    DownloadStatus DownloadStatus,
    long TotalBytes,
    int TotalFiles,
    long TransferredBytes,
    long NetworkBytes,
    int TransferredFiles,
    int ProcessedFiles,
    bool IsProcessing,
    long RetryAtUtcTicks);
