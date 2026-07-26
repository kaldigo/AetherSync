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
        public volatile bool PreparingOfflineRetirement;
        public long RetirementGeneration;
    }

    private readonly ILogger<PairRuntimeController> _logger;
    private readonly Pair                           _pair;
    private readonly PairHandlerFactory             _pairHandlerFactory;
    private readonly PairRuntimeDisposalService     _runtimeDisposalService;
    private readonly Lock                           _lock = new();
    private OnlineUserIdentDto? _onlineState;
    private string _lastKnownIdent = string.Empty;
    private PairRuntimeSlot? _currentSlot;
    private PairRuntimeSlot? _retiredOfflineSlot;
    private int _applyLatestStateWhenRuntimeReadyScheduled;

    private static readonly TimeSpan RuntimeReadyReplayPollInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan OfflineRetirementPauseWaitTimeout = TimeSpan.FromSeconds(30);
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
            if (!_pair.CanSync)
            {
                return false;
            }

            var slot = Volatile.Read(ref _currentSlot);
            return slot is { Ready: true, Retiring: false };
        }
    }

    public bool IsOnline => !string.IsNullOrWhiteSpace(GetOnlineState()?.Ident);
    public string Ident => GetOnlineState()?.Ident ?? string.Empty;
    public string LastKnownIdent => GetLastKnownIdent();
    public ClientCapabilitiesDto? Capabilities => GetOnlineState()?.Capabilities;

    public string SetOnlineState(OnlineUserIdentDto dto)
    {
        ArgumentNullException.ThrowIfNull(dto);

        lock (_lock)
        {
            var previousIdent = _onlineState?.Ident ?? string.Empty;
            _lastKnownIdent = dto.Ident;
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
        if (!_pair.CanSync)
        {
            lease = default;
            return false;
        }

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
        if (!_pair.CanSync
            || slot.Retiring
            || !ReferenceEquals(Volatile.Read(ref _currentSlot), slot))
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

    public async Task ClearCachedPlayerAsync(string reason, CancellationToken cancellationToken)
    {
        var (currentSlot, retiredSlot) = DetachSlotsForCleanup();
        var cleanupCanceled = false;
        try
        {
            await CleanupDetachedSlotAsync(currentSlot, reason, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cleanupCanceled = true;
        }

        try
        {
            await CleanupDetachedSlotAsync(retiredSlot, reason, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cleanupCanceled = true;
        }

        if (cleanupCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task CleanupDetachedSlotAsync(PairRuntimeSlot? slot, string reason, CancellationToken cancellationToken)
    {
        if (slot is null)
        {
            return;
        }

        var cleanupCanceled = false;
        try
        {
            await Task.Run(() => slot.Idle.Wait(cancellationToken), cancellationToken).ConfigureAwait(false);
            Task cleanupTask;
            lock (slot.LifecycleLock)
            {
                cleanupTask = slot.Handler.ClearRetainedCharacterDataAsync(reason, cancellationToken);
            }

            await cleanupTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            slot.Handler.SuppressExternalCleanup();
            cleanupCanceled = true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed cleaning up retained pair data for {uid} during {reason}", _pair.UserData.UID, reason);
        }

        await _runtimeDisposalService.ScheduleDetachedDisposalAsync(
            _pair.UserData.UID,
            slot.Handler.Ident,
            () => DisposeDetachedSlot(slot)).ConfigureAwait(false);

        if (cleanupCanceled)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    public bool EnsureCachedPlayer()
    {
        PairRuntimeSlot? slot;
        lock (_lock)
        {
            if (!_pair.CanSync)
            {
                return false;
            }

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
        }
        finally
        {
            lock (_lock)
            {
                initialized &= _pair.CanSync;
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

        return initialized;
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
                detachedSlot.RetirementGeneration++;
                detachedSlot.Handler.ScheduledForDeletion = true;
            }
        }

        ScheduleDetachedSlotDisposal(replacedRetiredSlot);
        if (detachedSlot is null)
        {
            return;
        }

        PrepareAndScheduleOfflineRetirement(detachedSlot);
    }

    private void PrepareAndScheduleOfflineRetirement(PairRuntimeSlot detachedSlot)
    {
        if (detachedSlot.Handler.TryGetPendingPauseTransition(out var pauseTransition))
        {
            _logger.LogTrace("Waiting for pause transition before retiring offline runtime for {uid}", _pair.UserData.UID);
            _ = PrepareAndScheduleOfflineRetirementAfterPauseAsync(detachedSlot, pauseTransition);
            return;
        }

        if (TryPrepareDetachedSlotForOfflineRetirement(detachedSlot))
        {
            ScheduleOfflineRetirement(detachedSlot);
        }
    }

    private async Task PrepareAndScheduleOfflineRetirementAfterPauseAsync(PairRuntimeSlot detachedSlot, Task pauseTransition)
    {
        try
        {
            await pauseTransition.WaitAsync(OfflineRetirementPauseWaitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Timed out waiting for pause transition before retiring offline runtime for {uid}", _pair.UserData.UID);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Pause transition failed before offline retirement for {uid}", _pair.UserData.UID);
        }

        if (TryPrepareDetachedSlotForOfflineRetirement(detachedSlot))
        {
            ScheduleOfflineRetirement(detachedSlot);
        }
    }

    private bool TryPrepareDetachedSlotForOfflineRetirement(PairRuntimeSlot detachedSlot)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_retiredOfflineSlot, detachedSlot) || !detachedSlot.Retiring)
            {
                return false;
            }

            detachedSlot.PreparingOfflineRetirement = true;
        }

        try
        {
            lock (detachedSlot.LifecycleLock)
            {
                lock (_lock)
                {
                    if (!ReferenceEquals(_retiredOfflineSlot, detachedSlot) || !detachedSlot.Retiring)
                    {
                        return false;
                    }
                }

                detachedSlot.Handler.PrepareForDetachedDisposal();
                return true;
            }
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_retiredOfflineSlot, detachedSlot))
                {
                    detachedSlot.PreparingOfflineRetirement = false;
                }
            }
        }
    }

    private void ScheduleOfflineRetirement(PairRuntimeSlot detachedSlot)
    {
        long retirementGeneration = detachedSlot.RetirementGeneration;
        _runtimeDisposalService.ScheduleOfflineRetirement(
            _pair.UserData.UID,
            detachedSlot.Handler.Ident,
            () => TryFinalizeRetiredOfflineSlot(detachedSlot, retirementGeneration));
    }

    private OnlineUserIdentDto? GetOnlineState()
        => Volatile.Read(ref _onlineState);

    private string GetLastKnownIdent()
    {
        lock (_lock)
        {
            return _lastKnownIdent;
        }
    }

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
                if (!ReferenceEquals(_currentSlot, slot) || !_pair.CanSync)
                {
                    return false;
                }
            }

            _ = slot.Handler.SetPaused(_pair.IsEffectivelyPaused);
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

    private (PairRuntimeSlot? Current, PairRuntimeSlot? Retired) DetachSlotsForCleanup()
    {
        lock (_lock)
        {
            var currentSlot = DetachCurrentSlotUnsafe(clearOnlineState: false);
            var retiredSlot = _retiredOfflineSlot;
            _retiredOfflineSlot = null;
            return (currentSlot, retiredSlot);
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
            slot.PreparingOfflineRetirement = false;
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
            if (retiredSlot.PreparingOfflineRetirement)
            {
                slot = null!;
                return false;
            }

            _retiredOfflineSlot = null;
            retiredSlot.RetirementGeneration++;
            retiredSlot.Retiring = false;
            retiredSlot.PreparingOfflineRetirement = false;
            retiredSlot.Handler.CancelDetachedDisposal();
            slot = retiredSlot;
            return true;
        }

        slot = null!;
        return false;
    }

    private void TryFinalizeRetiredOfflineSlot(PairRuntimeSlot retiredSlot, long retirementGeneration)
    {
        PairRuntimeSlot? slotToDispose = null;
        lock (_lock)
        {
            if (ReferenceEquals(_retiredOfflineSlot, retiredSlot)
                && retiredSlot.RetirementGeneration == retirementGeneration)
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
