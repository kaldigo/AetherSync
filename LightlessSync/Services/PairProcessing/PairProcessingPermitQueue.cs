namespace LightlessSync.Services.PairProcessing;

/// <summary> grants download and application leases under atomic lane and combined limits </summary>
internal sealed class PairProcessingPermitQueue : IDisposable
{
    private const int ApplicationGrantBurst = 2;

    private readonly Lock _lock = new();
    private readonly Queue<Waiter> _downloads = [];
    private readonly Queue<Waiter> _applications = [];
    private int _downloadLimit;
    private int _applicationLimit;
    private int _combinedLimit;
    private int _activeDownloads;
    private int _activeApplications;
    private int _applicationGrantsSinceDownload;
    private bool _enabled;
    private bool _disposed;

    public PairProcessingPermitQueue(int laneLimit, int combinedLimit, bool enabled = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(laneLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(combinedLimit, 1);
        _downloadLimit = laneLimit;
        _applicationLimit = laneLimit;
        _combinedLimit = combinedLimit;
        _enabled = enabled;
    }

    public ValueTask<IAsyncDisposable> AcquireAsync(PairProcessingWorkKind kind, CancellationToken token)
    {
        Waiter waiter;
        List<Waiter> grants;
        lock (_lock)
        {
            if (_disposed || !_enabled)
                return ValueTask.FromResult<IAsyncDisposable>(NoopLease.Instance);
            if (token.IsCancellationRequested)
                return ValueTask.FromCanceled<IAsyncDisposable>(token);

            waiter = new Waiter(this, kind, token);
            GetQueue(kind).Enqueue(waiter);
            grants = GrantAvailableUnsafe();
        }

        waiter.RegisterCancellation();
        CompleteGrants(grants);
        return new ValueTask<IAsyncDisposable>(waiter.Completion.Task);
    }

    public Snapshot GetSnapshot()
    {
        lock (_lock)
        {
            return new Snapshot(
                _enabled,
                _downloadLimit,
                _applicationLimit,
                _combinedLimit,
                _activeDownloads,
                _activeApplications,
                CountWaiting(_downloads),
                CountWaiting(_applications));
        }
    }

    public void Configure(int downloadLimit, int applicationLimit, int combinedLimit, bool enabled)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(downloadLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(applicationLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(combinedLimit, 1);

        List<Waiter> waiters;
        lock (_lock)
        {
            if (_disposed)
                return;

            _downloadLimit = downloadLimit;
            _applicationLimit = applicationLimit;
            _combinedLimit = combinedLimit;
            _enabled = enabled;
            waiters = enabled ? GrantAvailableUnsafe() : DrainWaitersUnsafe();
        }

        if (enabled)
            CompleteGrants(waiters);
        else
            CompleteBypasses(waiters);
    }

    public void Dispose()
    {
        List<Waiter> waiters;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _enabled = false;
            waiters = DrainWaitersUnsafe();
        }

        foreach (var waiter in waiters)
            waiter.DisposeWaiting();
    }

    private void Release(PairProcessingWorkKind kind)
    {
        List<Waiter> grants;
        lock (_lock)
        {
            if (kind == PairProcessingWorkKind.Download)
                _activeDownloads = Math.Max(0, _activeDownloads - 1);
            else
                _activeApplications = Math.Max(0, _activeApplications - 1);

            grants = _disposed ? [] : GrantAvailableUnsafe();
        }

        CompleteGrants(grants);
    }

    private List<Waiter> GrantAvailableUnsafe()
    {
        List<Waiter> grants = [];
        while (SelectNextKindUnsafe() is { } kind)
        {
            var waiter = GetQueue(kind).Dequeue();
            if (!waiter.TryGrant())
            {
                waiter.DisposeRegistration();
                continue;
            }

            if (kind == PairProcessingWorkKind.Download)
            {
                _activeDownloads++;
                _applicationGrantsSinceDownload = 0;
            }
            else
            {
                _activeApplications++;
                _applicationGrantsSinceDownload++;
            }

            grants.Add(waiter);
        }

        return grants;
    }

    private PairProcessingWorkKind? SelectNextKindUnsafe()
    {
        if (_activeDownloads + _activeApplications >= _combinedLimit)
            return null;

        var canDownload = HasWaitingUnsafe(_downloads) && _activeDownloads < _downloadLimit;
        var canApply = HasWaitingUnsafe(_applications) && _activeApplications < _applicationLimit;
        if (canDownload && canApply)
        {
            return _applicationGrantsSinceDownload < ApplicationGrantBurst
                ? PairProcessingWorkKind.Application
                : PairProcessingWorkKind.Download;
        }

        if (canApply)
            return PairProcessingWorkKind.Application;

        return canDownload ? PairProcessingWorkKind.Download : null;
    }

    private Queue<Waiter> GetQueue(PairProcessingWorkKind kind)
        => kind == PairProcessingWorkKind.Download ? _downloads : _applications;

    private List<Waiter> DrainWaitersUnsafe()
    {
        List<Waiter> waiters = [.. _downloads, .. _applications];
        _downloads.Clear();
        _applications.Clear();
        return waiters;
    }

    private static bool HasWaitingUnsafe(Queue<Waiter> queue)
    {
        while (queue.TryPeek(out var waiter) && !waiter.IsWaiting)
        {
            queue.Dequeue();
            waiter.DisposeRegistration();
        }

        return queue.Count > 0;
    }

    private static int CountWaiting(Queue<Waiter> queue)
    {
        var count = 0;
        foreach (var waiter in queue)
        {
            if (waiter.IsWaiting)
                count++;
        }

        return count;
    }

    private static void CompleteGrants(List<Waiter> grants)
    {
        foreach (var waiter in grants)
            waiter.CompleteGrant();
    }

    private static void CompleteBypasses(List<Waiter> waiters)
    {
        foreach (var waiter in waiters)
            waiter.Bypass();
    }

    internal readonly record struct Snapshot(
        bool IsEnabled,
        int DownloadLimit,
        int ApplicationLimit,
        int CombinedLimit,
        int ActiveDownloads,
        int ActiveApplications,
        int WaitingDownloads,
        int WaitingApplications);

    private sealed class Waiter(
        PairProcessingPermitQueue owner,
        PairProcessingWorkKind kind,
        CancellationToken token)
    {
        private const int Waiting = 0;
        private const int Granted = 1;
        private const int Canceled = 2;
        private const int Bypassed = 3;
        private const int Disposed = 4;

        private CancellationTokenRegistration _registration;
        private int _state;

        public TaskCompletionSource<IAsyncDisposable> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsWaiting => Volatile.Read(ref _state) == Waiting;

        public void RegisterCancellation()
        {
            var registration = token.UnsafeRegister(static state => ((Waiter)state!).Cancel(), this);
            _registration = registration;
            if (!IsWaiting)
                registration.Dispose();
        }

        public bool TryGrant()
            => Interlocked.CompareExchange(ref _state, Granted, Waiting) == Waiting;

        public void CompleteGrant()
        {
            DisposeRegistration();
            Completion.TrySetResult(new Lease(owner, kind));
        }

        public void Bypass()
        {
            if (Interlocked.CompareExchange(ref _state, Bypassed, Waiting) == Waiting)
                Completion.TrySetResult(NoopLease.Instance);
            DisposeRegistration();
        }

        public void DisposeWaiting()
        {
            if (Interlocked.CompareExchange(ref _state, Disposed, Waiting) == Waiting)
                Completion.TrySetException(new ObjectDisposedException(nameof(PairProcessingPermitQueue)));
            DisposeRegistration();
        }

        public void DisposeRegistration()
            => _registration.Dispose();

        private void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, Canceled, Waiting) == Waiting)
                Completion.TrySetCanceled(token);
        }
    }

    private sealed class Lease(
        PairProcessingPermitQueue owner,
        PairProcessingWorkKind kind) : IAsyncDisposable
    {
        private PairProcessingPermitQueue? _owner = owner;

        public ValueTask DisposeAsync()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(kind);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopLease : IAsyncDisposable
    {
        public static readonly NoopLease Instance = new();

        private NoopLease()
        {
        }

        public ValueTask DisposeAsync()
            => ValueTask.CompletedTask;
    }
}
