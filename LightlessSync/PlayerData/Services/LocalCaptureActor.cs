using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Services;

internal enum LocalCaptureActorAttemptKind
{
    None,
    Incremental,
    Full
}

internal readonly record struct LocalCaptureActorAttempt(
    LocalCaptureActorAttemptKind Kind,
    ObjectKindSet FullCaptureKinds = default,
    bool CoversPendingBaselineChanges = false,
    LocalModRefreshRequests ModRefreshRequests = default)
{
    public bool Started => Kind != LocalCaptureActorAttemptKind.None;
}

internal readonly record struct LocalModRefreshRequests(
    ObjectKindSet MissingBaselineKinds,
    long MissingBaselineCount,
    ObjectKindSet MissingHashKinds,
    long MissingHashCount,
    ObjectKindSet MappingChangedKinds,
    long MappingChangedCount)
{
    public bool IsEmpty => MissingBaselineCount == 0 && MissingHashCount == 0 && MappingChangedCount == 0;

    public LocalModRefreshRequests Record(ObjectKindSet kinds, TrackedModStateChangeReason reason, out bool firstRequest)
    {
        var previousKinds = reason switch
        {
            TrackedModStateChangeReason.MissingBaseline => MissingBaselineKinds,
            TrackedModStateChangeReason.MissingHash => MissingHashKinds,
            TrackedModStateChangeReason.MappingChanged => MappingChangedKinds,
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
        firstRequest = !previousKinds.Intersect(kinds).SetEquals(kinds);
        var updatedKinds = previousKinds.Union(kinds);
        return reason switch
        {
            TrackedModStateChangeReason.MissingBaseline => this with
            {
                MissingBaselineKinds = updatedKinds, MissingBaselineCount = MissingBaselineCount + 1,
            },
            TrackedModStateChangeReason.MissingHash => this with
            {
                MissingHashKinds = updatedKinds, MissingHashCount = MissingHashCount + 1,
            },
            TrackedModStateChangeReason.MappingChanged => this with
            {
                MappingChangedKinds = updatedKinds, MappingChangedCount = MappingChangedCount + 1,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(reason)),
        };
    }
}

/// <summary>
/// Waits for a capture signal or scheduled deadline, then asks CacheCreationService
/// to advance capture work.
/// </summary>
internal sealed class LocalCaptureActorWorker(
    Func<CancellationToken, Task<DateTimeOffset?>> advance)
{
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true,
        SingleWriter = false,
        AllowSynchronousContinuations = false,
        FullMode = BoundedChannelFullMode.DropWrite
    });

    public void Signal()
    {
        _wake.Writer.TryWrite(0);
    }

    public void Complete()
    {
        _wake.Writer.TryComplete();
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset? dueAt = null;
        while (await WaitForWakeOrDeadlineAsync(dueAt, cancellationToken).ConfigureAwait(false))
        {
            while (_wake.Reader.TryRead(out _)) { }
            dueAt = await advance(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitForWakeOrDeadlineAsync(DateTimeOffset? dueAt,
        CancellationToken cancellationToken)
    {
        if (dueAt is null)
        {
            return await _wake.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }

        var delay = dueAt.Value - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            return true;
        }

        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var wake = _wake.Reader.WaitToReadAsync(waitCancellation.Token).AsTask();
        var deadline = Task.Delay(delay, waitCancellation.Token);
        var completed = await Task.WhenAny(wake, deadline).ConfigureAwait(false);
        await waitCancellation.CancelAsync();

        if (completed == wake)
        {
            return await wake.ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }
}

/// <summary>
/// Tracks pending full and incremental captures, debounce and retry deadlines,
/// and whether a capture is already running.
/// </summary>
internal sealed class LocalCaptureActorState(
    IEnumerable<LocalCaptureSlot> slots,
    TimeSpan fullRetryBaseDelay,
    TimeSpan maxFullRetryDelay)
{
    private readonly Lock _gate = new();
    private readonly LocalCaptureSlot[] _slots = slots.ToArray();
    private readonly int[] _fullRetryAttempts = new int[32];
    private ObjectKindSet _activeFullCaptureKinds;
    private ObjectKindSet _pendingFullCaptureKinds;
    private LocalModRefreshRequests _pendingModRefreshRequests;
    private DateTimeOffset? _fullCaptureDueAt;
    private bool _active;

    public bool HasWork
    {
        get
        {
            lock (_gate)
            {
                if (_active || !_pendingFullCaptureKinds.IsEmpty)
                {
                    return true;
                }

                return _slots.Any(slot => slot.HasPending);
            }
        }
    }

    public DateTimeOffset? GetNextAttemptAt(bool hasBaseline)
    {
        lock (_gate)
        {
            if (_active)
            {
                return null;
            }

            if (!hasBaseline)
            {
                return _pendingFullCaptureKinds.IsEmpty ? null : _fullCaptureDueAt;
            }

            DateTimeOffset? incrementalDueAt = null;
            foreach (var slot in _slots)
            {
                if (slot.PendingDueAt is not { } slotDueAt ||
                    incrementalDueAt is { } current && current <= slotDueAt)
                {
                    continue;
                }

                incrementalDueAt = slotDueAt;
            }

            if (incrementalDueAt is not null)
            {
                return incrementalDueAt;
            }

            return _pendingFullCaptureKinds.IsEmpty ? null : _fullCaptureDueAt;
        }
    }

    public bool InvalidateFull(ObjectKindSet objectKinds, DateTimeOffset dueAt,
        TrackedModStateChangeReason? modRefreshReason = null)
    {
        if (objectKinds.IsEmpty)
        {
            return false;
        }

        lock (_gate)
        {
            foreach (var objectKind in objectKinds)
            {
                _fullRetryAttempts[(int)objectKind] = 0;
            }

            _pendingFullCaptureKinds = _pendingFullCaptureKinds.Union(objectKinds);
            MoveFullDueEarlier(dueAt);
            if (modRefreshReason is { } reason)
            {
                _pendingModRefreshRequests = _pendingModRefreshRequests.Record(objectKinds, reason, out var firstRequest);
                return firstRequest;
            }

            return false;
        }
    }

    public LocalModRefreshRequests TakeModRefreshRequests()
    {
        lock (_gate)
        {
            return TakeModRefreshRequestsUnderLock();
        }
    }

    private LocalModRefreshRequests TakeModRefreshRequestsUnderLock()
    {
        var requests = _pendingModRefreshRequests;
        _pendingModRefreshRequests = default;
        return requests;
    }

    public LocalCaptureActorAttempt TryBegin(DateTimeOffset now, bool hasBaseline, bool canCaptureIncrementally,
        bool canCaptureFull)
    {
        lock (_gate)
        {
            if (_active)
            {
                return default;
            }

            if (!hasBaseline)
            {
                return TryBeginFull(now, canCaptureFull, coversPendingBaselineChanges: true);
            }

            var hasPendingIncremental = false;
            var beganIncremental = false;
            foreach (var slot in _slots)
            {
                hasPendingIncremental |= slot.HasPending;
                if (canCaptureIncrementally && slot.TryBegin(now))
                {
                    beganIncremental = true;
                }
            }

            if (beganIncremental)
            {
                _active = true;
                return new LocalCaptureActorAttempt(LocalCaptureActorAttemptKind.Incremental);
            }

            return hasPendingIncremental ? default : TryBeginFull(now, canCaptureFull, coversPendingBaselineChanges: false);
        }
    }

    public void CompleteIncremental()
    {
        lock (_gate)
        {
            _active = false;
        }
    }

    public void AbandonIncremental(DateTimeOffset now)
    {
        foreach (var slot in _slots)
        {
            slot.CompleteActive(now, forceRetry: true);
        }

        CompleteIncremental();
    }

    public TimeSpan CompleteFull(LocalCaptureActorAttempt attempt, bool succeeded, DateTimeOffset now,
        bool applyBackoff = true)
    {
        if (attempt.Kind != LocalCaptureActorAttemptKind.Full)
        {
            throw new ArgumentException("The attempt is not a full capture.", nameof(attempt));
        }

        if (attempt.CoversPendingBaselineChanges)
        {
            foreach (var slot in _slots)
            {
                slot.CompleteBaseline(now, succeeded);
            }
        }

        var retryDelay = TimeSpan.Zero;
        lock (_gate)
        {
            if (succeeded)
            {
                foreach (var objectKind in _activeFullCaptureKinds)
                {
                    _fullRetryAttempts[(int)objectKind] = 0;
                }
            }
            else
            {
                var highestAttempt = 0;
                foreach (var objectKind in _activeFullCaptureKinds)
                {
                    var attemptIndex = (int)objectKind;
                    var nextAttempt = applyBackoff
                        ? _fullRetryAttempts[attemptIndex] + 1
                        : _fullRetryAttempts[attemptIndex];
                    _fullRetryAttempts[attemptIndex] = nextAttempt;
                    highestAttempt = Math.Max(highestAttempt, nextAttempt);
                }

                _pendingFullCaptureKinds = _pendingFullCaptureKinds.Union(_activeFullCaptureKinds);
                retryDelay = applyBackoff ? ComputeRetryDelay(highestAttempt) : TimeSpan.Zero;
                MoveFullDueEarlier(now.Add(retryDelay));
            }

            _activeFullCaptureKinds = ObjectKindSet.Empty;
            _active = false;
        }

        return retryDelay;
    }

    private LocalCaptureActorAttempt TryBeginFull(DateTimeOffset now, bool canCaptureFull,
        bool coversPendingBaselineChanges)
    {
        if (!canCaptureFull || _pendingFullCaptureKinds.IsEmpty || (_fullCaptureDueAt is { } dueAt && dueAt > now))
        {
            return default;
        }

        _activeFullCaptureKinds = _pendingFullCaptureKinds;
        _pendingFullCaptureKinds = ObjectKindSet.Empty;
        _fullCaptureDueAt = null;
        _active = true;

        if (coversPendingBaselineChanges)
        {
            foreach (var slot in _slots)
            {
                slot.TryBegin(now, ignoreDebounce: true);
            }
        }

        return new LocalCaptureActorAttempt(LocalCaptureActorAttemptKind.Full, _activeFullCaptureKinds,
            coversPendingBaselineChanges, TakeModRefreshRequestsUnderLock());
    }

    private void MoveFullDueEarlier(DateTimeOffset candidate)
    {
        if (!_fullCaptureDueAt.HasValue || _fullCaptureDueAt.Value > candidate)
        {
            _fullCaptureDueAt = candidate;
        }
    }

    private TimeSpan ComputeRetryDelay(int attempt)
    {
        var exponent = Math.Min(Math.Max(attempt - 1, 0), 10);
        var delayMilliseconds = fullRetryBaseDelay.TotalMilliseconds * (1 << exponent);
        return TimeSpan.FromMilliseconds(Math.Min(delayMilliseconds, maxFullRetryDelay.TotalMilliseconds));
    }
}
