namespace LightlessSync.Services;

internal sealed class ByteBudgetLimiter
{
    private readonly Lock _sync = new();
    private readonly Queue<Waiter> _waiters = [];
    private readonly long _capacity;
    private long _available;

    public ByteBudgetLimiter(long capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _available = capacity;
    }

    public ValueTask<IAsyncDisposable> AcquireAsync(long bytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var reservedBytes = Math.Clamp(bytes, 1, _capacity);

        lock (_sync)
        {
            if (_waiters.Count == 0 && reservedBytes <= _available)
            {
                _available -= reservedBytes;
                return ValueTask.FromResult<IAsyncDisposable>(new Lease(this, reservedBytes));
            }

            var waiter = new Waiter(reservedBytes);
            _waiters.Enqueue(waiter);
            waiter.CancellationRegistration = cancellationToken.UnsafeRegister(
                static state =>
                {
                    var cancellation = (CancellationState)state!;
                    cancellation.Owner.Cancel(cancellation.Waiter, cancellation.Token);
                },
                new CancellationState(this, waiter, cancellationToken));
            return AwaitWaiterAsync(waiter);
        }
    }

    internal bool TryAcquire(long bytes, out IAsyncDisposable? lease)
    {
        lock (_sync)
        {
            if (_waiters.Count != 0 || bytes <= 0 || bytes > _available)
            {
                lease = null;
                return false;
            }

            _available -= bytes;
            lease = new Lease(this, bytes);
            return true;
        }
    }

    private static async ValueTask<IAsyncDisposable> AwaitWaiterAsync(Waiter waiter)
    {
        try
        {
            return await waiter.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            waiter.CancellationRegistration.Dispose();
        }
    }

    private void Cancel(Waiter waiter, CancellationToken cancellationToken)
    {
        lock (_sync)
        {
            if (!waiter.Queued)
            {
                return;
            }

            waiter.Queued = false;
            waiter.Completion.TrySetCanceled(cancellationToken);
            AdmitWaiters();
        }
    }

    private void Release(long bytes)
    {
        lock (_sync)
        {
            _available += bytes;
            AdmitWaiters();
        }
    }

    private void AdmitWaiters()
    {
        while (_waiters.TryPeek(out var waiter))
        {
            if (!waiter.Queued)
            {
                _waiters.Dequeue();
                continue;
            }

            if (waiter.Bytes > _available)
            {
                return;
            }

            _waiters.Dequeue();
            waiter.Queued = false;
            _available -= waiter.Bytes;
            waiter.Completion.TrySetResult(new Lease(this, waiter.Bytes));
        }
    }

    private sealed class Lease(ByteBudgetLimiter owner, long bytes) : IAsyncDisposable
    {
        private ByteBudgetLimiter? _owner = owner;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(bytes);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Waiter(long bytes)
    {
        public long Bytes { get; } = bytes;
        public TaskCompletionSource<IAsyncDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration CancellationRegistration { get; set; }
        public bool Queued { get; set; } = true;
    }

    private readonly record struct CancellationState(
        ByteBudgetLimiter Owner,
        Waiter Waiter,
        CancellationToken Token);
}
