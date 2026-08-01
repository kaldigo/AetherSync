namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates pair cleanup across disconnect, reconnect, and plugin shutdown </summary>
internal sealed class PairSessionCleanupCoordinator : IDisposable
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cleanupCts;
    private Task _cleanupTask = Task.CompletedTask;
    private long _generation;
    private bool _disposed;

    public void Start(Func<CancellationToken, Task> cleanup)
    {
        ArgumentNullException.ThrowIfNull(cleanup);

        lock (_lock)
        {
            if (_disposed || !_cleanupTask.IsCompleted)
            {
                return;
            }

            _cleanupCts?.Dispose();
            _cleanupCts = new CancellationTokenSource();
            _generation++;
            _cleanupTask = cleanup(_cleanupCts.Token);
        }
    }

    public Task WaitAsync(CancellationToken cancellationToken)
        => WaitForStableCleanupAsync(cancellationToken);

    private async Task WaitForStableCleanupAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task cleanupTask;
            long generation;
            lock (_lock)
            {
                cleanupTask = _cleanupTask;
                generation = _generation;
            }

            await cleanupTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            lock (_lock)
            {
                if (generation == _generation)
                {
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cleanupCts;
        Task cleanupTask;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            cleanupCts = _cleanupCts;
            cleanupTask = _cleanupTask;
            cleanupCts?.Cancel();
        }

        if (cleanupCts is null)
        {
            return;
        }

        _ = cleanupTask.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cleanupCts,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
