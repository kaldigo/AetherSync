using System.Collections.Concurrent;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationInflightOperation<T> : IDisposable
{
    private readonly Lazy<Task<T>> _task;
    private readonly Action<T>? _releaseResult;
    private readonly Lock? _resultLock;
    private int _activeWaiters = 1;
    private bool _retired;
    private bool _resultReleased;

    public AnimationInflightOperation(Func<CancellationToken, Task<T>> taskFactory, CancellationTokenSource cancellation,
        Action<T>? releaseResult = null)
    {
        _releaseResult = releaseResult;
        _resultLock = releaseResult is null ? null : new();
        Cancellation = cancellation;
        _task = new Lazy<Task<T>>(
            () => RunAsync(taskFactory, cancellation.Token),
            LazyThreadSafetyMode.ExecutionAndPublication);
        WaiterCount = 1;
    }

    public Task<T> Task => _task.Value;
    public CancellationTokenSource Cancellation { get; }
    public int WaiterCount;

    internal bool TryAddWaiter()
    {
        if (_resultLock is null)
        {
            Interlocked.Increment(ref WaiterCount);
            return true;
        }
        lock (_resultLock)
        {
            if (_retired)
                return false;
            _activeWaiters++;
            Interlocked.Increment(ref WaiterCount);
            return true;
        }
    }

    internal void ReleaseWaiter()
    {
        if (_resultLock is null)
            return;
        lock (_resultLock)
        {
            _activeWaiters--;
            ReleaseResultIfUnused();
        }
    }

    public void Dispose()
    {
        Cancellation.Dispose();
        if (_resultLock is null)
            return;
        lock (_resultLock)
        {
            _retired = true;
            ReleaseResultIfUnused();
        }
    }

    private void ReleaseResultIfUnused()
    {
        if (!_retired || _activeWaiters != 0 || _resultReleased || !_task.Value.IsCompletedSuccessfully)
            return;
        _resultReleased = true;
        _releaseResult!(_task.Value.Result);
    }

    private static async Task<T> RunAsync(
        Func<CancellationToken, Task<T>> taskFactory,
        CancellationToken cancellationToken)
        => await taskFactory(cancellationToken).ConfigureAwait(false);
}

internal static class AnimationInflightUtility
{
    private sealed class WaiterLease<T>
    {
        private readonly AnimationInflightOperation<T> _entry;
        private int _released;

        public WaiterLease(AnimationInflightOperation<T> entry)
            => _entry = entry;

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
                return;

            if (Interlocked.Decrement(ref _entry.WaiterCount) == 0 && !_entry.Task.IsCompleted)
            {
                try
                {
                    _entry.Cancellation.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    public static async Task<T> WaitAsync<T>(
        AnimationInflightOperation<T> entry,
        CancellationToken cancellationToken,
        Func<T, T>? retainResult = null)
    {
        var waiterLease = new WaiterLease<T>(entry);
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((WaiterLease<T>)state!).Release(), waiterLease)
            : default;

        try
        {
            T result = await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return retainResult is null ? result : retainResult(result);
        }
        finally
        {
            waiterLease.Release();
            entry.ReleaseWaiter();
        }
    }

    public static async Task<T> GetOrStartAsync<T>(
        ConcurrentDictionary<string, AnimationInflightOperation<T>> inflightOperations,
        string cacheKey,
        Func<CancellationToken, Task<T>> taskFactory,
        CancellationToken cancellationToken,
        Func<T, T>? retainResult = null,
        Action<T>? releaseResult = null)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (inflightOperations.TryGetValue(cacheKey, out var existing))
            {
                if (existing.Cancellation.IsCancellationRequested && !existing.Task.IsCompleted)
                {
                    inflightOperations.TryRemove(new KeyValuePair<string, AnimationInflightOperation<T>>(cacheKey, existing));
                    continue;
                }

                if (!existing.TryAddWaiter())
                    continue;
                try
                {
                    return await WaitAsync(existing, cancellationToken, retainResult).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            var operationCancellation = new CancellationTokenSource();
            var created = new AnimationInflightOperation<T>(taskFactory, operationCancellation, releaseResult);

            if (inflightOperations.TryAdd(cacheKey, created))
            {
                _ = RemoveWhenCompletedAsync(inflightOperations, cacheKey, created);

                try
                {
                    return await WaitAsync(created, cancellationToken, retainResult).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            operationCancellation.Dispose();
        }
    }

    private static async Task RemoveWhenCompletedAsync<T>(
        ConcurrentDictionary<string, AnimationInflightOperation<T>> inflightOperations,
        string cacheKey,
        AnimationInflightOperation<T> operation)
    {
        try
        {
            await operation.Task.ConfigureAwait(false);
        }
        catch
        {
            // callers observe the operation result independently
        }
        finally
        {
            inflightOperations.TryRemove(new KeyValuePair<string, AnimationInflightOperation<T>>(cacheKey, operation));
            operation.Dispose();
        }
    }

    public static async Task<(bool Joined, T Result)> TryJoinAsync<T>(
        ConcurrentDictionary<string, AnimationInflightOperation<T>> inflightOperations,
        string cacheKey,
        CancellationToken cancellationToken,
        Func<T, T>? retainResult = null)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!inflightOperations.TryGetValue(cacheKey, out var existing))
                return (false, default!);

            if (existing.Cancellation.IsCancellationRequested && !existing.Task.IsCompleted)
            {
                inflightOperations.TryRemove(new KeyValuePair<string, AnimationInflightOperation<T>>(cacheKey, existing));
                continue;
            }

            if (!existing.TryAddWaiter())
                continue;
            try
            {
                return (true, await WaitAsync(existing, cancellationToken, retainResult).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }
        }
    }
}
