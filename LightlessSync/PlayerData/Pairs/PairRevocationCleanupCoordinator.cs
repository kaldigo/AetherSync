using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns bounded runtime cleanup after the final pairing authorization is revoked </summary>
internal sealed class PairRevocationCleanupCoordinator : IDisposable
{
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<Pair, Task> _activeCleanups = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _parallelism;
    private bool _disposed;
    private bool _cancellationIssued;
    private bool _resourcesDisposed;

    public PairRevocationCleanupCoordinator(ILogger logger, int maxParallelism)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxParallelism);

        _logger = logger;
        _parallelism = new SemaphoreSlim(maxParallelism, maxParallelism);
    }

    public void Schedule(Pair pair, string reason)
    {
        ArgumentNullException.ThrowIfNull(pair);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        TaskCompletionSource completion;
        lock (_lock)
        {
            if (_disposed || _activeCleanups.ContainsKey(pair))
            {
                return;
            }

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeCleanups.Add(pair, completion.Task);
        }

        _ = CleanupAsync(pair, reason, completion);
    }

    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] activeCleanups;
            lock (_lock)
            {
                activeCleanups = _activeCleanups.Values.ToArray();
            }

            if (activeCleanups.Length == 0)
            {
                return;
            }

            await Task.WhenAll(activeCleanups).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CleanupAsync(Pair pair, string reason, TaskCompletionSource completion)
    {
        bool enteredParallelSection = false;
        try
        {
            await _parallelism.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
            enteredParallelSection = true;
            await pair.ClearRuntimeDataAsync(reason, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed cleaning revoked pair runtime for {uid} during {reason}", pair.UserData.UID, reason);
        }
        finally
        {
            if (enteredParallelSection)
            {
                _parallelism.Release();
            }

            lock (_lock)
            {
                _activeCleanups.Remove(pair);
                completion.TrySetResult();
                DisposeResourcesIfReady();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _disposeCts.Cancel();
        lock (_lock)
        {
            _cancellationIssued = true;
            DisposeResourcesIfReady();
        }
    }

    private void DisposeResourcesIfReady()
    {
        if (!_disposed || !_cancellationIssued || _activeCleanups.Count != 0 || _resourcesDisposed)
        {
            return;
        }

        _resourcesDisposed = true;
        _parallelism.Dispose();
        _disposeCts.Dispose();
    }
}
