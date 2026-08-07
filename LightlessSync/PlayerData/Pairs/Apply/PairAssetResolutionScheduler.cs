using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> bounds asset resolution work across all active pairs </summary>
internal sealed class PairAssetResolutionScheduler : IAsyncDisposable
{
    private const int MaximumWorkers = 8;
    private const int HashLockCount = 64;
    private const int WorkQuantum = 8;

    private readonly Channel<IWorkBatch> _queue;
    private readonly Lock[] _hashLocks = Enumerable.Range(0, HashLockCount).Select(static _ => new Lock()).ToArray();
    private readonly Task[] _workers;

    public PairAssetResolutionScheduler()
        : this(Math.Clamp(Environment.ProcessorCount, 2, MaximumWorkers))
    {
    }

    internal PairAssetResolutionScheduler(int workerCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        _queue = Channel.CreateUnbounded<IWorkBatch>(new UnboundedChannelOptions
        {
            AllowSynchronousContinuations = false,
            SingleReader = false,
            SingleWriter = false,
        });
        _workers = Enumerable.Range(0, workerCount)
            .Select(_ => Task.Run(ProcessQueueAsync))
            .ToArray();
    }

    public Task RunAsync<T>(
        IReadOnlyList<T> items,
        Func<T, string> getKey,
        Action<T> action,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(getKey);
        ArgumentNullException.ThrowIfNull(action);
        if (items.Count == 0)
        {
            return Task.CompletedTask;
        }

        var laneCount = Math.Min(items.Count, _workers.Length);
        var batch = new WorkBatch<T>(items, getKey, action, token, laneCount);
        for (var lane = 0; lane < laneCount; lane++)
        {
            if (_queue.Writer.TryWrite(batch))
            {
                continue;
            }

            batch.Fail(new ObjectDisposedException(nameof(PairAssetResolutionScheduler)));
            batch.CompleteLanes(laneCount - lane);
            break;
        }

        return batch.Completion;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await Task.WhenAll(_workers).ConfigureAwait(false);
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (!work.Process(_hashLocks))
            {
                continue;
            }

            if (!_queue.Writer.TryWrite(work))
            {
                work.Fail(new ObjectDisposedException(nameof(PairAssetResolutionScheduler)));
                work.CompleteLanes(1);
            }
        }
    }

    /// <summary> non-generic work batch consumed by the shared worker queue </summary>
    private interface IWorkBatch
    {
        /// <summary> completes after every scheduled batch lane exits </summary>
        Task Completion { get; }

        /// <summary> processes one bounded slice and returns whether its lane has more work </summary>
        bool Process(Lock[] hashLocks);

        /// <summary> records the first batch failure </summary>
        void Fail(Exception exception);

        /// <summary> releases scheduled lanes that will perform no more work </summary>
        void CompleteLanes(int count);
    }

    private sealed class WorkBatch<T>(
        IReadOnlyList<T> items,
        Func<T, string> getKey,
        Action<T> action,
        CancellationToken token,
        int laneCount) : IWorkBatch
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _failure;
        private int _nextIndex = -1;
        private int _remainingLanes = laneCount;

        public Task Completion => _completion.Task;

        public bool Process(Lock[] hashLocks)
        {
            for (var count = 0; count < WorkQuantum; count++)
            {
                if (Volatile.Read(ref _failure) is not null)
                {
                    CompleteLanes(1);
                    return false;
                }

                var index = Interlocked.Increment(ref _nextIndex);
                if (index >= items.Count)
                {
                    CompleteLanes(1);
                    return false;
                }

                try
                {
                    token.ThrowIfCancellationRequested();
                    var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(getKey(items[index]) ?? string.Empty);
                    lock (hashLocks[(int)((uint)hash % HashLockCount)])
                    {
                        token.ThrowIfCancellationRequested();
                        action(items[index]);
                    }
                }
                catch (Exception ex)
                {
                    Fail(ex);
                }
            }

            return true;
        }

        public void Fail(Exception exception)
            => Interlocked.CompareExchange(ref _failure, exception, null);

        public void CompleteLanes(int count)
        {
            if (Interlocked.Add(ref _remainingLanes, -count) != 0)
            {
                return;
            }

            var failure = Volatile.Read(ref _failure);
            if (failure is OperationCanceledException && token.IsCancellationRequested)
            {
                _completion.TrySetCanceled(token);
            }
            else if (failure is not null)
            {
                _completion.TrySetException(failure);
            }
            else
            {
                _completion.TrySetResult();
            }
        }
    }
}
