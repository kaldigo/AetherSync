using LightlessSync.API.Dto.User;
using LightlessSync.PlayerData.Factories;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns handler runtime lifecycle for a pair </summary>
internal sealed class PairRuntimeController
{
    private sealed class PairRuntimeSlot
    {
        public PairRuntimeSlot(IPairHandler handler)
        {
            Handler = handler;
        }

        public IPairHandler Handler { get; }
        public object LifecycleLock { get; } = new();
        public ManualResetEventSlim Idle { get; } = new(initialState: true);
        public int LeaseCount; // accessed via Interlocked from lock-free lease path
        public volatile bool Ready;
        public volatile bool Initializing;
        public volatile bool Retiring;
    }

    private readonly ILogger<PairRuntimeController> _logger;
    private readonly Pair                         _pair;
    private readonly PairHandlerFactory           _pairHandlerFactory;
    private readonly PairRuntimeDisposalService _runtimeDisposalService;
    private readonly Lock                         _lock = new();
    private OnlineUserIdentDto? _onlineState;
    private PairRuntimeSlot? _currentSlot;
    private PairRuntimeSlot? _retiredOfflineSlot;
    private int _applyLatestStateWhenRuntimeReadyScheduled;

    private static readonly TimeSpan RuntimeReadyReplayPollInterval = TimeSpan.FromMilliseconds(50);
    private const int RuntimeReadyReplayTimeoutMs = 10000;

    public PairRuntimeController(
        ILogger<PairRuntimeController> logger,
        Pair pair,
        PairHandlerFactory pairHandlerFactory,
        PairRuntimeDisposalService runtimeDisposalService)
    {
        _logger                 = logger;
        _pair                   = pair;
        _pairHandlerFactory     = pairHandlerFactory;
        _runtimeDisposalService = runtimeDisposalService;
    }

    public bool HasCachedPlayer
    {
        get
        {
            var slot = Volatile.Read(ref _currentSlot);
            return slot is { Ready: true, Retiring: false };
        }
    }

    public bool IsOnline => !string.IsNullOrWhiteSpace(GetOnlineState()?.Ident);
    public string Ident => GetOnlineState()?.Ident ?? string.Empty;

    public string SetOnlineState(OnlineUserIdentDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        lock (_lock)
        {
            var previousIdent = _onlineState?.Ident ?? string.Empty;
            Volatile.Write(ref _onlineState, dto);
            return previousIdent;
        }
    }

    public bool TryScheduleApplyLatestStateWhenRuntimeReady()
    {
        lock (_lock)
        {
            if (_currentSlot is not { Initializing: true, Retiring: false })
            {
                return false;
            }
        }

        if (Interlocked.Exchange(ref _applyLatestStateWhenRuntimeReadyScheduled, 1) != 0)
        {
            return true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var timeoutAt = Environment.TickCount64 + RuntimeReadyReplayTimeoutMs;
                while (Environment.TickCount64 < timeoutAt)
                {
                    if (!IsOnline || !_pair.HasReceivedState)
                    {
                        return;
                    }

                    if (HasCachedPlayer)
                    {
                        _pair.ApplyLastReceivedData();
                        return;
                    }

                    lock (_lock)
                    {
                        if (_currentSlot is not { Initializing: true, Retiring: false })
                        {
                            return;
                        }
                    }

                    await Task.Delay(RuntimeReadyReplayPollInterval).ConfigureAwait(false);
                }

                _logger.LogDebug("Timed out waiting for runtime init replay on {uid}", _pair.UserData.UID);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed waiting for runtime init replay on {uid}", _pair.UserData.UID);
            }
            finally
            {
                Interlocked.Exchange(ref _applyLatestStateWhenRuntimeReadyScheduled, 0);
            }
        });

        return true;
    }

    public T GetCachedPlayerValue<T>(Func<IPairHandler, T> selector, T fallback)
    {
        if (!TryLeaseCachedPlayer(out var lease))
        {
            return fallback;
        }

        using (lease)
        {
            return selector(lease.Handler);
        }
    }

    public bool TryInvokeCachedPlayer(Action<IPairHandler> action)
    {
        if (!TryLeaseCachedPlayer(out var lease))
        {
            return false;
        }

        using (lease)
        {
            action(lease.Handler);
            return true;
        }
    }

    public bool TryLeaseCachedPlayer(out PairRuntimeLease lease)
    {
        var slot = Volatile.Read(ref _currentSlot);
        if (slot is not { Ready: true, Retiring: false } || slot.Initializing)
        {
            lease = default;
            return false;
        }

        if (Interlocked.Increment(ref slot.LeaseCount) == 1)
        {
            slot.Idle.Reset();
        }

        // Interlocked.Increment is a full fence. If the slot got retired between the
        // first check and the increment, that should be visible now, so check it.
        if (slot.Retiring || !ReferenceEquals(Volatile.Read(ref _currentSlot), slot))
        {
            // If it was retired, we need to undo the increment we did above.
            if (Interlocked.Decrement(ref slot.LeaseCount) == 0)
            {
                slot.Idle.Set();
            }

            lease = default;
            return false;
        }

        lease = new PairRuntimeLease(this, slot, slot.Handler);
        return true;
    }

    // Called by PairRuntimeLease.Dispose()
    internal void ReleaseLease(object slotToken)
    {
        if (slotToken is not PairRuntimeSlot slot)
        {
            return;
        }

        if (Interlocked.Decrement(ref slot.LeaseCount) == 0)
        {
            slot.Idle.Set();
        }
    }

    public void ReleaseCachedPlayer()
    {
        ScheduleDetachedSlotDisposal(DetachCurrentSlot(clearOnlineState: false));
    }

    public bool EnsureCachedPlayer()
    {
        PairRuntimeSlot? slot;
        lock (_lock)
        {
            if (_currentSlot is { Ready: true, Retiring: false })
            {
                return true;
            }

            if (_currentSlot is { Initializing: true } or { Retiring: true })
            {
                return false;
            }

            var onlineState = _onlineState;
            if (onlineState == null || string.IsNullOrWhiteSpace(onlineState.Ident))
            {
                return false;
            }

            slot = _currentSlot;
            if (slot is null)
            {
                if (TryReclaimOfflineSlotUnsafe(onlineState.Ident, out var reclaimedSlot))
                {
                    slot = reclaimedSlot;
                }
                else
                {
                    slot = new PairRuntimeSlot(_pairHandlerFactory.Create(_pair));
                }

                _currentSlot = slot;
            }

            slot.Ready = false;
            slot.Initializing = true;
        }

        var initialized = false;
        PairRuntimeSlot? disposeSlot = null;
        try
        {
            initialized = InitializeCachedPlayer(slot);
            return initialized;
        }
        finally
        {
            lock (_lock)
            {
                slot.Initializing = false;
                if (ReferenceEquals(_currentSlot, slot))
                {
                    slot.Ready = initialized;
                    if (!initialized)
                    {
                        _currentSlot = null;
                        slot.Retiring = true;
                        disposeSlot = slot;
                    }
                }
            }

            ScheduleDetachedSlotDisposal(disposeSlot);
        }
    }

    public void MarkOffline()
    {
        PairRuntimeSlot? detachedSlot;
        PairRuntimeSlot? replacedRetiredSlot = null;
        lock (_lock)
        {
            detachedSlot = DetachCurrentSlotUnsafe(clearOnlineState: true);
            if (detachedSlot is not null)
            {
                replacedRetiredSlot = _retiredOfflineSlot;
                _retiredOfflineSlot = detachedSlot;
                detachedSlot.Handler.ScheduledForDeletion = true;
            }
        }

        ScheduleDetachedSlotDisposal(replacedRetiredSlot);
        if (detachedSlot is null)
        {
            return;
        }

        detachedSlot.Handler.PrepareForDetachedDisposal();
        _runtimeDisposalService.ScheduleOfflineRetirement(
            _pair.UserData.UID,
            detachedSlot.Handler.Ident,
            () => TryFinalizeRetiredOfflineSlot(detachedSlot));
    }

    private OnlineUserIdentDto? GetOnlineState()
        => Volatile.Read(ref _onlineState);

    private bool InitializeCachedPlayer(PairRuntimeSlot? slot)
    {
        if (slot is null)
        {
            return false;
        }

        lock (slot.LifecycleLock)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_currentSlot, slot))
                {
                    return false;
                }
            }

            slot.Handler.Initialize();
            return true;
        }
    }

    private void DisposeDetachedSlot(PairRuntimeSlot? slot)
    {
        if (slot is null)
        {
            return;
        }

        lock (slot.LifecycleLock)
        {
            slot.Idle.Wait();
            slot.Handler.Dispose();
        }
        // note: we let GC dispose slot.Idle, since we don't have locks around its uses anymore
    }

    private PairRuntimeSlot? DetachCurrentSlot(bool clearOnlineState)
    {
        lock (_lock)
        {
            return DetachCurrentSlotUnsafe(clearOnlineState);
        }
    }

    private PairRuntimeSlot? DetachCurrentSlotUnsafe(bool clearOnlineState)
    {
        var slot = _currentSlot;
        _currentSlot = null;
        if (slot is not null)
        {
            slot.Initializing = false;
            slot.Retiring = true;
        }

        if (clearOnlineState)
        {
            Volatile.Write(ref _onlineState, null);
        }

        return slot;
    }

    private bool TryReclaimOfflineSlotUnsafe(string ident, out PairRuntimeSlot slot)
    {
        if (_retiredOfflineSlot is { } retiredSlot
            && string.Equals(retiredSlot.Handler.Ident, ident, StringComparison.Ordinal))
        {
            _retiredOfflineSlot = null;
            retiredSlot.Retiring = false;
            retiredSlot.Handler.CancelDetachedDisposal();
            slot = retiredSlot;
            return true;
        }

        slot = null!;
        return false;
    }

    private void TryFinalizeRetiredOfflineSlot(PairRuntimeSlot retiredSlot)
    {
        PairRuntimeSlot? slotToDispose = null;
        lock (_lock)
        {
            if (ReferenceEquals(_retiredOfflineSlot, retiredSlot))
            {
                _retiredOfflineSlot = null;
                slotToDispose = retiredSlot;
            }
        }

        DisposeDetachedSlot(slotToDispose);
    }

    private void ScheduleDetachedSlotDisposal(PairRuntimeSlot? slot)
    {
        if (slot is null)
        {
            return;
        }

        _runtimeDisposalService.ScheduleDetachedDisposal(
            _pair.UserData.UID,
            slot.Handler.Ident,
            () => DisposeDetachedSlot(slot));
    }
}

internal readonly struct PairRuntimeLease : IDisposable
{
    private readonly PairRuntimeController _owner;
    private readonly object _slotToken;

    internal PairRuntimeLease(PairRuntimeController owner, object slotToken, IPairHandler handler)
    {
        _owner = owner;
        _slotToken = slotToken;
        Handler = handler;
    }

    public IPairHandler Handler { get; }

    public void Dispose()
        => _owner.ReleaseLease(_slotToken);
}
