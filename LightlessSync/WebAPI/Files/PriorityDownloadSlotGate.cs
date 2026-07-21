using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.WebAPI.Files;

/// <summary>
/// An async, priority-aware replacement for a SemaphoreSlim used to gate the number of
/// concurrent downloads. Behaves like a counting semaphore with a configurable number of slots.
internal sealed class PriorityDownloadSlotGate : IDisposable
{
    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _highWaiters = new();
    private readonly LinkedList<Waiter> _normalWaiters = new();
    private int _maxSlots;
    private int _availableSlots;
    private bool _disposed;

    public PriorityDownloadSlotGate(int maxSlots)
    {
        _maxSlots = Math.Max(1, maxSlots);
        _availableSlots = _maxSlots;
    }

    /// <summary>
    /// Configured slot count (max concurrent downloads).
    /// </summary>
    public int MaxSlots
    {
        get { lock (_lock) return _maxSlots; }
    }

    /// <summary>
    /// Slots not currently held by a download.
    /// </summary>
    public int AvailableSlots
    {
        get { lock (_lock) return _availableSlots; }
    }

    /// <summary>
    /// Slots currently held by an in-flight download.
    /// </summary>
    public int UsedSlots
    {
        get { lock (_lock) return _maxSlots - _availableSlots; }
    }

    /// <summary>
    /// Waiter for a slot. Contains the TCS to complete when granted, the queue it is in, and the node in that queue.
    /// </summary>
    private sealed class Waiter
    {
        public required TaskCompletionSource Tcs { get; init; }
        public required LinkedList<Waiter> Queue { get; init; }
        public LinkedListNode<Waiter>? Node { get; set; }
        public CancellationTokenRegistration Registration { get; set; }
    }

    /// <summary>
    /// Waits for a slot. Completes synchronously when a slot is free, otherwise queues by priority and
    /// completes once a slot is released to this waiter. Honors <paramref name="ct"/>.
    /// </summary>
    public Task WaitAsync(DownloadPriority priority, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromCanceled(ct);

        Waiter waiter;
        lock (_lock)
        {
            if (_disposed)
                return Task.FromException(new ObjectDisposedException(nameof(PriorityDownloadSlotGate)));

            if (_availableSlots > 0)
            {
                _availableSlots--;
                return Task.CompletedTask;
            }

            var queue = priority == DownloadPriority.High ? _highWaiters : _normalWaiters;
            waiter = new Waiter
            {
                Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Queue = queue,
            };
            waiter.Node = queue.AddLast(waiter);
        }

        waiter.Registration = ct.Register(() => CancelWaiter(waiter));
        return waiter.Tcs.Task;
    }

    /// <summary>
    /// Releases a slot, granting it to the high priority waiter if one is queued. otherwise grants to to normal priority waiters.
    /// </summary>
    public void Release()
    {
        Waiter? granted;
        lock (_lock)
        {
            if (_disposed)
                return;

            if (_availableSlots < _maxSlots)
                _availableSlots++;

            granted = TryDequeueWaiterLocked();
        }

        CompleteGrant(granted);
    }

    /// <summary>
    /// Adjusts the number of slots live, granting freed slots to waiters when growing.
    /// </summary>
    public void SetMaxSlots(int desired)
    {
        desired = Math.Max(1, desired);
        List<Waiter>? grants = null;
        lock (_lock)
        {
            if (_disposed || desired == _maxSlots)
                return;

            var used = _maxSlots - _availableSlots;
            _maxSlots = desired;
            _availableSlots = Math.Max(0, desired - used);

            while (_availableSlots > 0)
            {
                var next = TryDequeueWaiterLocked();
                if (next is null)
                    break;

                (grants ??= []).Add(next);
            }
        }

        if (grants is null)
            return;

        foreach (var grant in grants)
            CompleteGrant(grant);
    }

    /// <summary>
    /// Tries to dequeue a waiter from the high priority queue first, then the normal priority queue. 
    /// Returns null if no waiters are queued or no slots are available.
    /// </summary>
    /// <returns></returns>
    private Waiter? TryDequeueWaiterLocked()
    {
        var node = _highWaiters.First ?? _normalWaiters.First;
        if (node is null || _availableSlots <= 0)
            return null;

        var waiter = node.Value;
        waiter.Queue.Remove(node);
        waiter.Node = null;
        _availableSlots--;
        return waiter;
    }

    /// <summary>
    /// Complets the waiter, disposing of its cancellation registration and setting its TCS.
    /// If the TCS was already canceled, releases the slot back to the gate.
    /// </summary>
    /// <param name="granted">The waiter to complete.</param>
    private void CompleteGrant(Waiter? granted)
    {
        if (granted is null)
            return;

        granted.Registration.Dispose();
        if (!granted.Tcs.TrySetResult())
        {
            // Waiter was canceled after we picked it; reclaim the slot for someone else.
            Release();
        }
    }

    /// <summary>
    /// Cancels a waiter, removing it from its queue and disposing of its cancellation registration.
    /// If the waiter was already granted a slot, does nothing.
    /// </summary>
    /// <param name="waiter">The waiter to cancel.</param>
    private void CancelWaiter(Waiter waiter)
    {
        lock (_lock)
        {
            if (waiter.Node is null)
                return; // already granted a slot

            waiter.Queue.Remove(waiter.Node);
            waiter.Node = null;
        }

        waiter.Registration.Dispose();
        waiter.Tcs.TrySetCanceled(waiter.Registration.Token);
    }

    /// <summary>
    /// Disposes the gate, canceling all pending waiters and preventing further waits or releases. 
    /// Any waiters that were granted a slot before disposal will continue to hold their slot until they release it.
    /// </summary>
    public void Dispose()
    {
        List<Waiter> pending;
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            pending = [.. _highWaiters, .. _normalWaiters];
            _highWaiters.Clear();
            _normalWaiters.Clear();
        }

        foreach (var waiter in pending)
        {
            waiter.Node = null;
            waiter.Registration.Dispose();
            waiter.Tcs.TrySetCanceled(waiter.Registration.Token);
        }
    }
}
