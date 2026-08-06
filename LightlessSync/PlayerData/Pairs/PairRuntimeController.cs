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
        public SemaphoreSlim LifecycleGate { get; } = new(1, 1);
        public ManualResetEventSlim Idle { get; } = new(initialState: true);
        public int LeaseCount; // accessed via Interlocked from lock-free lease path
        public volatile bool Ready;
        public volatile bool Initializing;
        public volatile bool Retiring;
        public volatile bool PreparingOfflineRetirement;
        public long InitializationGeneration;
        public long RetirementGeneration;
        public Task ReclaimReady = Task.CompletedTask;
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
        if (slot.Retiring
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

    public bool IsCurrentHandler(IPairHandler handler)
    {
        var slot = Volatile.Read(ref _currentSlot);
        return slot is { Ready: true, Retiring: false }
            && !slot.Initializing
            && ReferenceEquals(slot.Handler, handler);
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
            await slot.LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await slot.Handler.ClearRetainedCharacterDataAsync(reason, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                slot.LifecycleGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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

    public async Task<bool> EnsureCachedPlayerAsync()
    {
        PairRuntimeSlot? slot;
        long initializationGeneration;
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
            initializationGeneration = ++slot.InitializationGeneration;
        }

        var initialized = false;
        PairRuntimeSlot? disposeSlot = null;
        try
        {
            initialized = await InitializeCachedPlayerAsync(slot, initializationGeneration).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (slot.InitializationGeneration == initializationGeneration)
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

    public void MarkSessionUnavailable()
        => Volatile.Write(ref _onlineState, null);

    private void PrepareAndScheduleOfflineRetirement(PairRuntimeSlot detachedSlot)
    {
        _ = PrepareAndScheduleOfflineRetirementAsync(detachedSlot, detachedSlot.RetirementGeneration);
    }

    private async Task PrepareAndScheduleOfflineRetirementAsync(PairRuntimeSlot detachedSlot, long retirementGeneration)
    {
        try
        {
            if (detachedSlot.Handler.TryGetPendingPauseTransition(out var pauseTransition))
            {
                _logger.LogTrace("Waiting for pause transition before retiring offline runtime for {uid}", _pair.UserData.UID);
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
            }

            if (await TryPrepareDetachedSlotForOfflineRetirementAsync(detachedSlot).ConfigureAwait(false))
            {
                ScheduleOfflineRetirement(detachedSlot);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed preparing offline runtime retirement for {uid}", _pair.UserData.UID);
            ScheduleDetachedSlotDisposal(DetachRetiredOfflineSlot(detachedSlot, retirementGeneration));
        }
    }

    private async Task<bool> TryPrepareDetachedSlotForOfflineRetirementAsync(PairRuntimeSlot detachedSlot)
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
            await detachedSlot.LifecycleGate.WaitAsync().ConfigureAwait(false);
            try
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
            finally
            {
                detachedSlot.LifecycleGate.Release();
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

    private async Task<bool> InitializeCachedPlayerAsync(PairRuntimeSlot? slot, long initializationGeneration)
    {
        if (slot is null)
        {
            return false;
        }

        await slot.ReclaimReady.ConfigureAwait(false);
        await slot.LifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_currentSlot, slot)
                    || slot.InitializationGeneration != initializationGeneration)
                {
                    return false;
                }
            }

            await slot.Handler.SetPaused(_pair.IsEffectivelyPaused).ConfigureAwait(false);
            await slot.Handler.InitializeAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            slot.LifecycleGate.Release();
        }
    }

    private void DisposeDetachedSlot(PairRuntimeSlot? slot)
    {
        if (slot is null)
        {
            return;
        }

        slot.Idle.Wait();
        slot.LifecycleGate.Wait();
        try
        {
            slot.Handler.Dispose();
        }
        finally
        {
            slot.LifecycleGate.Release();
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
            var currentSlot = DetachCurrentSlotUnsafe(clearOnlineState: true);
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
            slot.InitializationGeneration++;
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
            retiredSlot.ReclaimReady = retiredSlot.Handler.CancelDetachedDisposal();
            slot = retiredSlot;
            return true;
        }

        slot = null!;
        return false;
    }

    private void TryFinalizeRetiredOfflineSlot(PairRuntimeSlot retiredSlot, long retirementGeneration)
    {
        DisposeDetachedSlot(DetachRetiredOfflineSlot(retiredSlot, retirementGeneration));
    }

    private PairRuntimeSlot? DetachRetiredOfflineSlot(PairRuntimeSlot retiredSlot, long retirementGeneration)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_retiredOfflineSlot, retiredSlot)
                && retiredSlot.RetirementGeneration == retirementGeneration)
            {
                _retiredOfflineSlot = null;
                return retiredSlot;
            }
        }

        return null;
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
