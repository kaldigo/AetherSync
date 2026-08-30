using System.Collections.Concurrent;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationInflightOperation<T> : IDisposable
{
    private readonly Lazy<Task<T>> _task;

    public AnimationInflightOperation(Func<CancellationToken, Task<T>> taskFactory, CancellationTokenSource cancellation)
    {
        Cancellation = cancellation;
        _task = new Lazy<Task<T>>(
            () => RunAsync(taskFactory, cancellation.Token),
            LazyThreadSafetyMode.ExecutionAndPublication);
        WaiterCount = 1;
    }

    public Task<T> Task => _task.Value;
    public CancellationTokenSource Cancellation { get; }
    public int WaiterCount;

    public void Dispose()
        => Cancellation.Dispose();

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
        CancellationToken cancellationToken)
    {
        var waiterLease = new WaiterLease<T>(entry);
        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((WaiterLease<T>)state!).Release(), waiterLease)
            : default;

        try
        {
            return await entry.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            waiterLease.Release();
        }
    }

    public static async Task<T> GetOrStartAsync<T>(
        ConcurrentDictionary<string, AnimationInflightOperation<T>> inflightOperations,
        string cacheKey,
        Func<CancellationToken, Task<T>> taskFactory,
        CancellationToken cancellationToken)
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

                Interlocked.Increment(ref existing.WaiterCount);
                try
                {
                    return await WaitAsync(existing, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            var operationCancellation = new CancellationTokenSource();
            var created = new AnimationInflightOperation<T>(taskFactory, operationCancellation);

            if (inflightOperations.TryAdd(cacheKey, created))
            {
                _ = RemoveWhenCompletedAsync(inflightOperations, cacheKey, created);

                try
                {
                    return await WaitAsync(created, cancellationToken).ConfigureAwait(false);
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
        CancellationToken cancellationToken)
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

            Interlocked.Increment(ref existing.WaiterCount);
            try
            {
                return (true, await WaitAsync(existing, cancellationToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                continue;
            }
        }
    }
}
