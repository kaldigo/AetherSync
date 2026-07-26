using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files;

/// <summary> limits concurrent transfers and schedules waiting sessions fairly within each priority </summary>
internal sealed class DownloadTransferScheduler : IDisposable
{
    private readonly Lock _lock = new();
    private readonly SessionWaitQueue _highPriority = new();
    private readonly SessionWaitQueue _normalPriority = new();
    private int _maxSlots;
    private int _activeTransfers;
    private bool _disposed;

    public DownloadTransferScheduler(int maxSlots)
        => _maxSlots = Math.Max(1, maxSlots);

    public int MaxSlots
    {
        get { lock (_lock) return _maxSlots; }
    }

    public int AvailableSlots
    {
        get { lock (_lock) return Math.Max(0, _maxSlots - _activeTransfers); }
    }

    public int UsedSlots
    {
        get { lock (_lock) return _activeTransfers; }
    }

    public Task WaitAsync(Guid sessionId, DownloadPriority priority, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled(token);

        lock (_lock)
        {
            if (_disposed)
                return Task.FromException(new ObjectDisposedException(nameof(DownloadTransferScheduler)));

            if (_activeTransfers < _maxSlots && !HasWaiters)
            {
                _activeTransfers++;
                return Task.CompletedTask;
            }

            var waiter = new Waiter(token);
            waiter.Registration = token.UnsafeRegister(static state => ((Waiter)state!).Cancel(), waiter);
            if (!waiter.IsWaiting)
            {
                waiter.Registration.Dispose();
                return waiter.Completion.Task;
            }

            GetQueue(priority).Enqueue(sessionId, waiter);
            return waiter.Completion.Task;
        }
    }

    public void Release()
    {
        Waiter? grant;
        lock (_lock)
        {
            if (_disposed)
                return;

            if (_activeTransfers > 0)
                _activeTransfers--;
            grant = GrantNextLocked();
        }

        Complete(grant);
    }

    public void SetMaxSlots(int desired)
    {
        desired = Math.Max(1, desired);
        List<Waiter>? grants = null;
        lock (_lock)
        {
            if (_disposed || desired == _maxSlots)
                return;

            _maxSlots = desired;
            while (GrantNextLocked() is { } grant)
                (grants ??= []).Add(grant);
        }

        Complete(grants);
    }

    public void Dispose()
    {
        List<Waiter> pending;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            pending = [.. _highPriority.Drain(), .. _normalPriority.Drain()];
        }

        foreach (var waiter in pending)
        {
            waiter.Cancel();
            waiter.Registration.Dispose();
        }
    }

    private bool HasWaiters
        => _highPriority.HasWaiters || _normalPriority.HasWaiters;

    private SessionWaitQueue GetQueue(DownloadPriority priority)
        => priority == DownloadPriority.High ? _highPriority : _normalPriority;

    private Waiter? GrantNextLocked()
    {
        if (_activeTransfers >= _maxSlots)
            return null;

        var waiter = _highPriority.TryDequeue() ?? _normalPriority.TryDequeue();
        if (waiter is not null)
            _activeTransfers++;
        return waiter;
    }

    private static void Complete(Waiter? waiter)
    {
        if (waiter is null)
            return;

        waiter.Registration.Dispose();
        waiter.Completion.TrySetResult();
    }

    private static void Complete(List<Waiter>? grants)
    {
        if (grants is null)
            return;

        foreach (var waiter in grants)
            Complete(waiter);
    }

    private sealed class SessionWaitQueue
    {
        private readonly Dictionary<Guid, Queue<Waiter>> _sessions = [];
        private readonly Queue<Guid> _readySessions = [];

        public bool HasWaiters => _readySessions.Count > 0;

        public void Enqueue(Guid sessionId, Waiter waiter)
        {
            if (!_sessions.TryGetValue(sessionId, out var session))
            {
                session = new Queue<Waiter>();
                _sessions.Add(sessionId, session);
                _readySessions.Enqueue(sessionId);
            }

            session.Enqueue(waiter);
        }

        public Waiter? TryDequeue()
        {
            while (_readySessions.TryDequeue(out var sessionId))
            {
                var session = _sessions[sessionId];
                Waiter? granted = null;
                while (session.TryDequeue(out var waiter))
                {
                    if (waiter.TryGrant())
                    {
                        granted = waiter;
                        break;
                    }

                    waiter.Registration.Dispose();
                }

                if (session.Count == 0)
                    _sessions.Remove(sessionId);
                else
                    _readySessions.Enqueue(sessionId);

                if (granted is not null)
                    return granted;
            }

            return null;
        }

        public IEnumerable<Waiter> Drain()
        {
            foreach (var session in _sessions.Values)
            {
                while (session.TryDequeue(out var waiter))
                    yield return waiter;
            }

            _sessions.Clear();
            _readySessions.Clear();
        }
    }

    private sealed class Waiter(CancellationToken token)
    {
        private const int Waiting = 0;
        private const int Granted = 1;
        private const int Canceled = 2;
        private int _state;

        public CancellationToken Token { get; } = token;
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenRegistration Registration { get; set; }
        public bool IsWaiting => Volatile.Read(ref _state) == Waiting;

        public bool TryGrant()
            => Interlocked.CompareExchange(ref _state, Granted, Waiting) == Waiting;

        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, Canceled, Waiting) == Waiting)
                Completion.TrySetCanceled(Token);
        }
    }
}
