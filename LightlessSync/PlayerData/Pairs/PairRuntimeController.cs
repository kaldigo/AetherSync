using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Creates, lends, and retires the current PairHandler for a pair.</summary>
internal sealed class PairRuntimeController(
    IPairRuntimeOwner owner,
    Func<IPairHandler> createHandler,
    PairRuntimeDisposalService runtimeDisposalService)
{
    private sealed class PairRuntimeSlot(IPairHandler handler)
    {
        public IPairHandler Handler { get; } = handler;
        public SemaphoreSlim LifecycleGate { get; } = new(1, 1);
        public ManualResetEventSlim Idle { get; } = new(initialState: true);
        public DateTime ActivatedAt { get; set; }
        public int LeaseCount;
        public volatile bool Ready;
    }

    private readonly Lock _lock = new();

    private OnlineUserIdentDto? _onlineState;
    private string _lastKnownIdent = string.Empty;
    private PairRuntimeSlot? _currentSlot;
    private Task _retirementBoundary = Task.CompletedTask;

    public bool HasCachedPlayer
    {
        get
        {
            var slot = Volatile.Read(ref _currentSlot);
            return slot is { Ready: true };
        }
    }

    public bool HasUnresolvedRuntimeLifetime
    {
        get
        {
            lock (_lock)
            {
                return _currentSlot is not null || !_retirementBoundary.IsCompletedSuccessfully;
            }
        }
    }

    public bool IsOnline => !string.IsNullOrWhiteSpace(Volatile.Read(ref _onlineState)?.Ident);
    public string Ident => Volatile.Read(ref _onlineState)?.Ident ?? string.Empty;

    public string LastKnownIdent
    {
        get
        {
            lock (_lock)
            {
                return _lastKnownIdent;
            }
        }
    }

    public ClientCapabilitiesDto? Capabilities => Volatile.Read(ref _onlineState)?.Capabilities;

    public string SetOnlineState(OnlineUserIdentDto dto)
    {
        lock (_lock)
        {
            var previousIdent = _onlineState?.Ident ?? string.Empty;
            _lastKnownIdent = dto.Ident;
            Volatile.Write(ref _onlineState, dto);

            if (_currentSlot is { } slot && !string.Equals(slot.Handler.Ident, dto.Ident, StringComparison.Ordinal))
            {
                _ = RetireCurrentUnsafe(false, "online ident changed");
            }

            return previousIdent;
        }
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
        lock (_lock)
        {
            if (_currentSlot is not { Ready: true } slot)
            {
                lease = default;
                return false;
            }

            if (++slot.LeaseCount == 1)
                slot.Idle.Reset();

            lease = new PairRuntimeLease(this, slot, slot.Handler, slot.ActivatedAt);
            return true;
        }
    }

    internal void ReleaseLease(object slotToken)
    {
        lock (_lock)
        {
            if (slotToken is PairRuntimeSlot slot && --slot.LeaseCount == 0)
                slot.Idle.Set();
        }
    }

    public bool TryReleaseCachedPlayer(PairRuntimeLease lease)
    {
        if (!lease.BelongsTo(this) || lease.SlotToken is not PairRuntimeSlot expectedSlot)
        {
            return false;
        }

        lock (_lock)
        {
            if (!ReferenceEquals(_currentSlot, expectedSlot))
            {
                return false;
            }

            _ = RetireCurrentUnsafe(false, "runtime released");
            return true;
        }
    }

    public Task ClearCachedPlayerAsync(string reason, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return RetireCurrentUnsafe(false, reason, cancellationToken);
        }
    }

    public async Task<bool> EnsureCachedPlayerAsync(CancellationToken cancellationToken = default)
    {
        PairRuntimeSlot? slot = null;
        while (slot is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task retirementBoundary;
            lock (_lock)
            {
                var onlineState = _onlineState;
                if (onlineState is null || string.IsNullOrWhiteSpace(onlineState.Ident))
                {
                    return false;
                }

                if (_currentSlot is { Ready: true })
                {
                    return false;
                }

                if (_currentSlot is not null)
                {
                    return false;
                }

                retirementBoundary = _retirementBoundary;
                if (retirementBoundary.IsCompletedSuccessfully)
                {
                    slot = new PairRuntimeSlot(createHandler());
                    slot.LifecycleGate.Wait();
                    _currentSlot = slot;
                }
            }

            if (slot is null)
            {
                await retirementBoundary.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        var initialized = false;
        try
        {
            initialized = await InitializeCachedPlayerAsync(slot, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                initialized &= ReferenceEquals(_currentSlot, slot) &&
                               string.Equals(_onlineState?.Ident, slot.Handler.Ident, StringComparison.Ordinal);

                if (!initialized && ReferenceEquals(_currentSlot, slot))
                {
                    slot.Ready = false;
                    _ = RetireCurrentUnsafe(false, "runtime initialization failed");
                }
            }
        }

        return initialized;
    }

    public void MarkOffline()
    {
        lock (_lock)
        {
            _ = RetireCurrentUnsafe(true, "pair offline");
        }
    }

    private async Task<bool> InitializeCachedPlayerAsync(PairRuntimeSlot slot, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_lock)
            {
                if (!ReferenceEquals(_currentSlot, slot))
                {
                    return false;
                }
            }

            var paused = owner.IsEffectivelyPaused;
            await slot.Handler.SetPaused(paused).ConfigureAwait(false);
            await slot.Handler.InitializeAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lock (_lock)
                {
                    if (!ReferenceEquals(_currentSlot, slot) ||
                        !string.Equals(_onlineState?.Ident, slot.Handler.Ident, StringComparison.Ordinal))
                    {
                        return false;
                    }

                    var currentPaused = owner.IsEffectivelyPaused;
                    if (currentPaused == paused)
                    {
                        slot.ActivatedAt = DateTime.UtcNow;
                        slot.Ready = true;
                        return true;
                    }

                    paused = currentPaused;
                }

                await slot.Handler.SetPaused(paused).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_lock)
                slot.LifecycleGate.Release();
        }
    }

    private Task RetireCurrentUnsafe(bool clearOnlineState, string reason, CancellationToken cancellationToken = default)
    {
        var slot = _currentSlot;
        if (slot is not null)
        {
            var retirementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var retirementBoundary = runtimeDisposalService.ScheduleAsync(owner.RuntimeUid, slot.Handler.Ident,
                async (retirementToken, appearanceRelease) =>
                {
                    await retirementStarted.Task.ConfigureAwait(false);
                    await RetireSlotAsync(slot, reason, appearanceRelease, retirementToken).ConfigureAwait(false);
                }, cancellationToken);

            _currentSlot = null;
            slot.Ready = false;
            _retirementBoundary = retirementBoundary;
            retirementStarted.TrySetResult();
        }

        if (clearOnlineState)
        {
            Volatile.Write(ref _onlineState, null);
        }

        return _retirementBoundary;
    }

    private async Task RetireSlotAsync(PairRuntimeSlot slot, string reason, Task appearanceRelease, CancellationToken cancellationToken)
    {
        // Wait for callers already using this handler before disposing it.
        // The cancellation token only limits cleanup after those callers finish.
        await Task.Run(slot.Idle.Wait).ConfigureAwait(false);

        await slot.LifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await slot.Handler.RetireAsync(reason, cancellationToken, appearanceRelease).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                slot.LifecycleGate.Dispose();
                slot.Idle.Dispose();
            }
        }
    }
}

internal readonly struct PairRuntimeLease(
    PairRuntimeController owner,
    object slotToken,
    IPairHandler handler,
    DateTime activatedAt) : IDisposable
{
    private readonly PairRuntimeController? _owner = owner;
    private readonly object? _slotToken = slotToken;

    public IPairHandler Handler { get; } = handler;
    public DateTime ActivatedAt { get; } = activatedAt;
    internal object? SlotToken => _slotToken;

    internal bool BelongsTo(PairRuntimeController owner)
    {
        return ReferenceEquals(_owner, owner);
    }

    public void Dispose()
    {
        _owner?.ReleaseLease(_slotToken!);
    }
}
