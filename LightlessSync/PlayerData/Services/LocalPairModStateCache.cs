using LightlessSync.API.Data.Enum;
using LightlessSync.FileCache;
using LightlessSync.PlayerData.Data;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Services;

/// <summary> stores observed local mod state from live resource events and exposes object snapshots </summary>
public sealed partial class LocalPairModStateCache : DisposableMediatorSubscriberBase
{
    private readonly Func<string, string?> _resolveFileHash;
    private readonly Dictionary<ObjectKind, CachedObjectState> _cachedStates = [];
    private readonly Dictionary<ObjectKind, long> _invalidatedThrough = [];
    private readonly Lock _stateLock = new();
    private bool _disposed;

    public LocalPairModStateCache(
        ILogger<LocalPairModStateCache> logger, LightlessMediator mediator, FileCacheManager fileCacheManager)
        : this(logger, mediator, path => fileCacheManager.GetFileHashByPath(path))
    {
    }

    internal LocalPairModStateCache(ILogger<LocalPairModStateCache> logger, LightlessMediator mediator,
        Func<string, string?> resolveFileHash) : base(logger, mediator)
    {
        _resolveFileHash = resolveFileHash;

        Mediator.Subscribe<TrackedModResourceObservedMessage>(this, HandleTrackedModResourceObserved);
        Mediator.Subscribe<CreateCacheForObjectMessage>(this,
            msg => InvalidateObjectState(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<ClearCacheForObjectMessage>(this, msg => InvalidateObjectState(msg.ObjectToCreateFor.ObjectKind));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg =>
        {
            if (msg.GameObjectHandler.ObjectKind == ObjectKind.Player)
            {
                InvalidateObjectState(ObjectKind.Player);
                InvalidateObjectState(ObjectKind.Pet);
            }
            else
            {
                InvalidateObjectState(msg.GameObjectHandler.ObjectKind);
            }
        });
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => ClearAllState());
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearAllState());
    }

    public void ClearObjectState(ObjectKind objectKind)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _invalidatedThrough[objectKind] = TransientResourceManager.ResourceObservationStamp.AdvanceSequence();
            _cachedStates[objectKind] = new CachedObjectState(null);
        }
    }

    public void InvalidateObjectState(ObjectKind objectKind)
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _invalidatedThrough[objectKind] = TransientResourceManager.ResourceObservationStamp.AdvanceSequence();
            _cachedStates.Remove(objectKind);
        }
    }

    internal void ReplaceObjectState(
        ObjectKind objectKind, IReadOnlyCollection<FileReplacement> replacements,
        IReadOnlySet<string> activeTransientGamePaths, TransientResourceManager.ResourceObservationStamp captureStamp)
    {
        lock (_stateLock)
        {
            if (_disposed || !captureStamp.Source.IsCurrent || captureStamp.Source.ObjectKind != objectKind
                || _invalidatedThrough.TryGetValue(objectKind, out var invalidated) && captureStamp.Sequence < invalidated)
            {
                return;
            }

            _cachedStates.TryGetValue(objectKind, out var previous);
            if (previous?.CaptureStamp is { } previousStamp
                && ReferenceEquals(previousStamp.Source, captureStamp.Source) && previousStamp.Sequence > captureStamp.Sequence)
            {
                return;
            }

            var state = new CachedObjectState(captureStamp.Source, captureStamp);
            if (previous is not null && ReferenceEquals(previous.Source, captureStamp.Source))
            {
                state.LastRefreshCaptureSequence = previous.LastRefreshCaptureSequence;
            }
            foreach (var replacement in replacements)
            {
                var isFileSwap = replacement.IsFileSwap;
                foreach (var gamePath in replacement.GamePaths)
                {
                    SetMapping(state, gamePath, replacement.ResolvedPath, isFileSwap, replacement.Hash,
                        activeTransientGamePaths.Contains(gamePath));
                }
            }

            if (previous is not null && ReferenceEquals(previous.Source, captureStamp.Source)
                && previous.LatestObservationSequence > captureStamp.Sequence)
            {
                foreach (var (gamePath, sequence) in previous.Observations)
                {
                    if (sequence <= captureStamp.Sequence)
                    {
                        continue;
                    }

                    var resolved = previous.IsObservationResolved(gamePath);
                    if (resolved)
                    {
                        var replacement = previous.GamePaths[gamePath];
                        SetMapping(state, gamePath, replacement.ResolvedPath, replacement.IsFileSwap, replacement.Hash,
                            previous.IsTransientManaged(gamePath));
                    }
                    state.RecordObservation(gamePath, sequence, resolved);
                }
            }

            _cachedStates[objectKind] = state;
        }
    }

    public bool TryCaptureObjectSnapshot(ObjectKind objectKind, IReadOnlySet<string>? activeTransientGamePaths,
        out HashSet<FileReplacement> snapshot)
    {
        return TryCaptureObjectSnapshot(objectKind, activeTransientGamePaths, out snapshot, out _);
    }

    internal bool TryCaptureObjectSnapshot(ObjectKind objectKind, IReadOnlySet<string>? activeTransientGamePaths,
        out HashSet<FileReplacement> snapshot, out TransientResourceManager.ResourceObservationStamp? captureStamp)
    {
        lock (_stateLock)
        {
            if (_disposed || !_cachedStates.TryGetValue(objectKind, out var state)
                || state.Source is { IsCurrent: false } || !state.IsComplete)
            {
                snapshot = [];
                captureStamp = null;
                return false;
            }

            snapshot = BuildLocalReplacements(state, activeTransientGamePaths);
            captureStamp = state.CaptureStamp;
            return true;
        }
    }

    private void ClearAllState()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }
            _cachedStates.Clear();
            var sequence = TransientResourceManager.ResourceObservationStamp.AdvanceSequence();
            foreach (var objectKind in Enum.GetValues<ObjectKind>())
            {
                _invalidatedThrough[objectKind] = sequence;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_stateLock)
            {
                _disposed = true;
                _cachedStates.Clear();
                _invalidatedThrough.Clear();
            }
        }

        base.Dispose(disposing);
    }

    private void HandleTrackedModResourceObserved(TrackedModResourceObservedMessage message)
    {
        if (message.Source.TryTakeObservation(message, out var observation))
        {
            HandleTrackedModResourceObserved(observation);
        }
    }

    private void HandleTrackedModResourceObserved(TrackedModResourceObservation message)
    {
        if (string.IsNullOrEmpty(message.GamePath) || string.IsNullOrEmpty(message.FilePath))
        {
            return;
        }

        var gamePath = FileReplacement.NormalizeGamePath(message.GamePath);
        lock (_stateLock)
        {
            if (ShouldIgnoreObservationUnsafe(message, gamePath))
            {
                return;
            }
        }

        var resolvedPath = FileReplacement.NormalizeResolvedPath(message.FilePath);
        if (string.Equals(gamePath, resolvedPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var isFileSwap = !Path.IsPathRooted(resolvedPath) && !Path.IsPathRooted(gamePath);
        string hash;
        try
        {
            hash = isFileSwap ? string.Empty : _resolveFileHash(resolvedPath) ?? string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Logger.LogDebug(exception, "Could not read observed resource {filePath}", resolvedPath);
            hash = string.Empty;
        }
        var resolved = isFileSwap || !string.IsNullOrEmpty(hash);

        TrackedModStateChangeReason refreshReason;
        lock (_stateLock)
        {
            if (ShouldIgnoreObservationUnsafe(message, gamePath))
            {
                return;
            }

            if (!_cachedStates.TryGetValue(message.ObjectKind, out var objectState)
                || !ReferenceEquals(objectState.Source, message.Stamp.Source))
            {
                _cachedStates[message.ObjectKind] = objectState = new CachedObjectState(message.Stamp.Source);
            }

            var hasBaseline = objectState.CaptureStamp.HasValue;
            objectState.RecordObservation(gamePath, message.Stamp.Sequence, resolved);
            refreshReason = !hasBaseline ? TrackedModStateChangeReason.MissingBaseline
                : resolved ? TrackedModStateChangeReason.MappingChanged : TrackedModStateChangeReason.MissingHash;
            if (resolved)
            {
                var change = SetMapping(objectState, gamePath, resolvedPath, isFileSwap, hash, message.IsTransientManaged);
                if (hasBaseline && !change.MappingChanged)
                {
                    if (change.TrackingChanged)
                    {
                        Logger.LogTrace("Observed mod tracking changed for {objectKind}: {gamePath}, transient managed={managed}",
                            message.ObjectKind, gamePath, message.IsTransientManaged);
                    }
                    return;
                }

                if (hasBaseline && message.IsTransientManaged && Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(
                        "Observed mod mapping updated for {objectKind}: {gamePath}, {previousPath} ({previousHash}) => {filePath} ({hash})",
                        message.ObjectKind, gamePath, change.PreviousPath ?? "none", change.PreviousHash ?? string.Empty,
                        resolvedPath, hash);
                }
            }
        }

        if (message.IsTransientManaged)
        {
            PublishStateChange(message, refreshReason, resolvedPath);
        }
    }

    private void PublishStateChange(TrackedModResourceObservation message, TrackedModStateChangeReason reason,
        string filePath)
    {
        TrackedModStateChangedMessage refresh;
        lock (_stateLock)
        {
            if (IsStampCoveredOrRetiredUnsafe(message.Stamp))
            {
                return;
            }

            var state = _cachedStates[message.ObjectKind];
            var captureSequence = message.Stamp.Source.CaptureSequence;
            if (state.LastRefreshCaptureSequence == captureSequence)
            {
                return;
            }

            state.LastRefreshCaptureSequence = captureSequence;
            refresh = new TrackedModStateChangedMessage(message.Stamp, reason, message.GamePath, filePath);
        }

        Mediator.Publish(refresh);
    }

    internal bool NeedsRefresh(TransientResourceManager.ResourceObservationStamp stamp)
    {
        lock (_stateLock)
        {
            return !IsStampCoveredOrRetiredUnsafe(stamp);
        }
    }

    private bool IsStampCoveredOrRetiredUnsafe(TransientResourceManager.ResourceObservationStamp stamp)
    {
        if (_disposed || !stamp.Source.IsCurrent
            || _invalidatedThrough.TryGetValue(stamp.Source.ObjectKind, out var invalidated) && stamp.Sequence <= invalidated)
        {
            return true;
        }

        if (!_cachedStates.TryGetValue(stamp.Source.ObjectKind, out var state) || state.CaptureStamp is not { } captured
            || !ReferenceEquals(captured.Source, stamp.Source))
        {
            return false;
        }

        return stamp.Sequence <= captured.Sequence;
    }

    private bool ShouldIgnoreObservationUnsafe(TrackedModResourceObservation message, string gamePath)
    {
        return IsStampCoveredOrRetiredUnsafe(message.Stamp)
            || _cachedStates.TryGetValue(message.ObjectKind, out var state)
            && ReferenceEquals(state.Source, message.Stamp.Source)
            && state.Observations.TryGetValue(gamePath, out var latest)
            && message.Stamp.Sequence <= latest;
    }

}