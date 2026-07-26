using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> tracks outbound live state and dispatch snapshots </summary>
internal sealed class PairOutboundUpdateIngestor : IPairOutboundUpdateIngestor
{
    private readonly Dictionary<PairOutboundPendingUpdate, DateTimeOffset> _pendingUpdates = [];
    private readonly PairLiveState _currentState = new();
    private readonly PairLiveState _dispatchedState = new();
    private readonly Lock _stateLock = new();
    private PairChangeType _pendingTypes;
    private bool _pendingHasExplicitFullRefresh;
    private PairOutboundPendingUpdate[] _orderedPendingUpdates = Array.Empty<PairOutboundPendingUpdate>();
    private bool _orderedPendingUpdatesDirty;
    private int _sessionVersion;
    private int _stateVersion;
    private bool _currentDataHashDirty;
    private string? _currentDataHash;
    private bool _hasCurrentState;
    private bool _hasDispatchedState;

    public string? CurrentDataHash
    {
        get
        {
            lock (_stateLock)
            {
                if (!_hasCurrentState)
                {
                    return null;
                }

                if (_currentDataHashDirty || _currentDataHash is null)
                {
                    RefreshCurrentDataHashUnsafe();
                }

                return _currentDataHash;
            }
        }
    }

    public bool HasCurrentState
    {
        get
        {
            lock (_stateLock)
            {
                return _hasCurrentState;
            }
        }
    }

    public bool HasPendingChanges
    {
        get
        {
            lock (_stateLock)
            {
                return HasPendingChangesUnsafe();
            }
        }
    }

    public PairOutboundPendingStateSnapshot PendingState
    {
        get
        {
            lock (_stateLock)
            {
                return CapturePendingStateUnsafe();
            }
        }
    }

    public int SessionVersion => Volatile.Read(ref _sessionVersion);

    public void RecordPendingUpdates(IEnumerable<PairOutboundPendingUpdate> updates)
    {
        lock (_stateLock)
        {
            var timestamp = DateTimeOffset.UtcNow;
            var changed = false;
            foreach (var update in updates)
            {
                changed |= AddOrUpdatePendingUpdateUnsafe(update, timestamp);
            }

            if (changed)
            {
                TouchStateUnsafe();
            }
        }
    }

    public bool TryApplyLiveStateDelta(PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta)
    {
        lock (_stateLock)
        {
            var hadCurrentState = _hasCurrentState;
            var hasVisualPayload = visualDelta.Entries is { Count: > 0 };
            var hasModPayload = modDelta.FileReplacements.Count > 0;
            if (!hasVisualPayload && !hasModPayload)
            {
                return false;
            }

            var stateChanged = false;
            var touchedTypes = PairChangeType.None;

            if (hasVisualPayload)
            {
                stateChanged |= _currentState.ApplyVisualBatch(visualDelta) != PairChangeType.None;
                touchedTypes |= visualDelta.Types;
            }

            if (hasModPayload)
            {
                stateChanged |= _currentState.ApplyModBatch(modDelta) != PairChangeType.None;
                touchedTypes |= modDelta.Types;
            }

            _hasCurrentState = true;
            var pendingChanged = ReconcilePendingUpdatesUnsafe(touchedTypes);
            if (stateChanged || !hadCurrentState)
            {
                MarkCurrentDataHashDirtyUnsafe();
            }

            if (stateChanged || pendingChanged || !hadCurrentState)
            {
                TouchStateUnsafe();
            }

            return stateChanged || pendingChanged;
        }
    }

    public bool TryCaptureCurrentFullData(out CharacterData characterData)
    {
        lock (_stateLock)
        {
            if (!_hasCurrentState)
            {
                characterData = default!;
                return false;
            }

            characterData = _currentState.CreateCharacterDataSnapshot();
            return true;
        }
    }

    public void ReseedCurrentState(CharacterData characterData, IReadOnlyCollection<ObjectKind> fullRefreshObjectKinds, bool markPendingFullRefresh = true)
    {
        lock (_stateLock)
        {
            _currentState.ApplyReseed(characterData, fullRefreshObjectKinds);
            _hasCurrentState = true;
            MarkCurrentDataHashDirtyUnsafe();
            TouchStateUnsafe();

            if (!markPendingFullRefresh || fullRefreshObjectKinds.Count == 0)
            {
                return;
            }

            var timestamp = DateTimeOffset.UtcNow;
            foreach (var objectKind in fullRefreshObjectKinds)
            {
                AddOrUpdatePendingUpdateUnsafe(PairOutboundPendingUpdate.ForFullRefresh(objectKind), timestamp);
            }
        }
    }

    public bool TryCaptureDispatchSnapshot(out PairOutboundDispatchSnapshot snapshot)
    {
        lock (_stateLock)
        {
            if (!_hasCurrentState)
            {
                snapshot = default;
                return false;
            }

            var pendingState = CapturePendingStateUnsafe();
            snapshot = new PairOutboundDispatchSnapshot(
                _hasDispatchedState,
                pendingState,
                Volatile.Read(ref _sessionVersion),
                _stateVersion);
            return true;
        }
    }

    public bool TryPrepareDispatch(
        PairOutboundDispatchSnapshot dispatchSnapshot,
        bool includeFullData,
        bool includeVisualDelta,
        bool includeSingleVisual,
        bool includeModDelta,
        out PairOutboundPreparedDispatch preparedDispatch)
    {
        lock (_stateLock)
        {
            if (!IsDispatchCurrentUnsafe(dispatchSnapshot))
            {
                preparedDispatch = default;
                return false;
            }

            CharacterData? fullData = null;
            PairVisualDeltaDto? visualDelta = null;
            PairVisualDeltaEntryDto? singleVisualEntry = null;
            PairModDeltaDto? modDelta = null;
            var manipulationData = string.Empty;

            if (includeFullData)
            {
                fullData = _currentState.CreateCharacterDataSnapshot();
            }

            if (includeVisualDelta)
            {
                visualDelta = _currentState.BuildVisualDelta(dispatchSnapshot.PendingState.PendingUpdates);
                if (dispatchSnapshot.PendingState.HasChanges && PairOutboundDispatchRules.HasVisualChanges(dispatchSnapshot.PendingState)
                    && visualDelta.Entries is not { Count: > 0 })
                {
                    preparedDispatch = default;
                    return false;
                }
            }

            if (includeSingleVisual)
            {
                singleVisualEntry = TryBuildSingleVisualDeltaUnsafe(dispatchSnapshot.PendingState);
                if (singleVisualEntry is null)
                {
                    preparedDispatch = default;
                    return false;
                }
            }

            if (includeModDelta)
            {
                modDelta = _currentState.BuildModDelta(dispatchSnapshot.PendingState.PendingUpdates);
                if (dispatchSnapshot.PendingState.HasChanges && PairOutboundDispatchRules.HasModChanges(dispatchSnapshot.PendingState)
                    && modDelta.FileReplacements.Count == 0)
                {
                    preparedDispatch = default;
                    return false;
                }

                if (PairOutboundDispatchRules.HasManipulationChanges(dispatchSnapshot.PendingState)
                    && _currentState.TryBuildSingleVisualDelta(PairOutboundPendingUpdate.ForPlayer(PairChangeType.Manipulation), out var manipulationEntry))
                {
                    manipulationData = manipulationEntry.Data;
                }
            }

            preparedDispatch = new PairOutboundPreparedDispatch(
                dispatchSnapshot,
                fullData,
                visualDelta,
                singleVisualEntry,
                modDelta,
                manipulationData);
            return true;
        }
    }

    public bool IsDispatchCurrent(PairOutboundDispatchSnapshot dispatchSnapshot)
    {
        lock (_stateLock)
        {
            return IsDispatchCurrentUnsafe(dispatchSnapshot);
        }
    }

    public bool TryCommitDispatch(PairOutboundDispatchCommit dispatchCommit)
    {
        lock (_stateLock)
        {
            var dispatchSnapshot = dispatchCommit.DispatchSnapshot;
            if (!IsDispatchCurrentUnsafe(dispatchSnapshot))
            {
                return false;
            }

            var touchedDispatchedState = false;
            if (dispatchCommit.FullData is { } fullData)
            {
                _dispatchedState.ReplaceWith(fullData);
                _hasDispatchedState = true;
                touchedDispatchedState = true;
            }
            else
            {
                if (!dispatchSnapshot.HasDispatchedBaseline)
                {
                    _dispatchedState.ReplaceWith(new CharacterData());
                }

                if (dispatchCommit.VisualDelta?.Entries is { Count: > 0 })
                {
                    _dispatchedState.ApplyVisualBatch(dispatchCommit.VisualDelta);
                    touchedDispatchedState = true;
                }

                if (dispatchCommit.ModDelta is { FileReplacements.Count: > 0 })
                {
                    _dispatchedState.ApplyModBatch(dispatchCommit.ModDelta);
                    touchedDispatchedState = true;
                }

                if (touchedDispatchedState || !dispatchSnapshot.HasDispatchedBaseline)
                {
                    _hasDispatchedState = true;
                }
            }

            var removedPendingUpdates = false;
            foreach (var update in dispatchSnapshot.PendingState.PendingUpdates.Where(static update => update.RequiresFullRefresh))
            {
                removedPendingUpdates |= _pendingUpdates.Remove(update);
            }

            if (removedPendingUpdates)
            {
                RefreshPendingSummaryUnsafe();
            }

            var pendingChanged = ReconcilePendingUpdatesUnsafe(dispatchSnapshot.PendingState.Types);
            if (touchedDispatchedState || removedPendingUpdates || pendingChanged)
            {
                TouchStateUnsafe();
            }

            return true;
        }
    }

    public void ResetSession()
    {
        lock (_stateLock)
        {
            _pendingUpdates.Clear();
            ResetPendingSummaryUnsafe();
            _hasDispatchedState = false;
            TouchStateUnsafe();
        }

        Interlocked.Increment(ref _sessionVersion);
    }

    private PairOutboundPendingStateSnapshot CapturePendingStateUnsafe()
    {
        var pendingUpdates = GetOrderedPendingUpdatesUnsafe();

        return new PairOutboundPendingStateSnapshot(
            pendingUpdates,
            _pendingTypes,
            RequiresFullRefreshUnsafe());
    }

    private bool ReconcilePendingUpdatesUnsafe(PairChangeType touchedTypes)
    {
        if (touchedTypes == PairChangeType.None || !_hasCurrentState)
        {
            return false;
        }

        var changed = false;
        var timestamp = DateTimeOffset.UtcNow;
        var removedPendingUpdate = false;
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.Glamourer, PairTrackedObjectKinds.All, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.CustomizePlus, PairTrackedObjectKinds.All, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.Heels, PairTrackedObjectKinds.PlayerOnly, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.Honorific, PairTrackedObjectKinds.PlayerOnly, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.Moodles, PairTrackedObjectKinds.PlayerOnly, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.PetNames, PairTrackedObjectKinds.PlayerOnly, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.Manipulation, PairTrackedObjectKinds.PlayerOnly, timestamp, ref changed, ref removedPendingUpdate);
        ReconcileTrackedTypeUnsafe(touchedTypes, PairChangeType.ModdedPaths, PairTrackedObjectKinds.All, timestamp, ref changed, ref removedPendingUpdate);

        if (removedPendingUpdate)
        {
            RefreshPendingSummaryUnsafe();
        }

        return changed;
    }

    private void RefreshCurrentDataHashUnsafe()
    {
        if (!_hasCurrentState)
        {
            _currentDataHash = null;
            _currentDataHashDirty = false;
            return;
        }

        _currentDataHash = _currentState.ComputeCompatibilityDataHash();
        _currentDataHashDirty = false;
    }

    private void MarkCurrentDataHashDirtyUnsafe()
    {
        _currentDataHashDirty = _hasCurrentState;
        if (!_hasCurrentState)
        {
            _currentDataHash = null;
        }
    }

    private void TouchStateUnsafe()
        => _stateVersion++;

    private bool IsDispatchCurrentUnsafe(PairOutboundDispatchSnapshot dispatchSnapshot)
        => _hasCurrentState
            && dispatchSnapshot.SessionVersion == Volatile.Read(ref _sessionVersion)
            && dispatchSnapshot.StateVersion == _stateVersion;

    private bool HasPendingChangesUnsafe()
        => _pendingUpdates.Count > 0 || (_hasCurrentState && !_hasDispatchedState);

    private bool RequiresFullRefreshUnsafe()
        => _pendingHasExplicitFullRefresh || (_hasCurrentState && !_hasDispatchedState);

    private PairOutboundPendingUpdate[] GetOrderedPendingUpdatesUnsafe()
    {
        if (!_orderedPendingUpdatesDirty)
        {
            return _orderedPendingUpdates;
        }

        _orderedPendingUpdates = _pendingUpdates.Keys
            .OrderBy(static update => (int)update.ObjectKind)
            .ThenByDescending(static update => update.RequiresFullRefresh)
            .ThenBy(static update => (int)update.Type)
            .ToArray();
        _orderedPendingUpdatesDirty = false;
        return _orderedPendingUpdates;
    }

    private bool AddOrUpdatePendingUpdateUnsafe(PairOutboundPendingUpdate update, DateTimeOffset timestamp)
    {
        if (_pendingUpdates.TryAdd(update, timestamp))
        {
            _pendingTypes |= update.Type;
            _pendingHasExplicitFullRefresh |= update.RequiresFullRefresh;
            _orderedPendingUpdatesDirty = true;
            return true;
        }

        _pendingUpdates[update] = timestamp;
        return false;
    }

    private void RefreshPendingSummaryUnsafe()
    {
        if (_pendingUpdates.Count == 0)
        {
            ResetPendingSummaryUnsafe();
            return;
        }

        var pendingTypes = PairChangeType.None;
        var pendingHasExplicitFullRefresh = false;
        foreach (var update in _pendingUpdates.Keys)
        {
            pendingTypes |= update.Type;
            pendingHasExplicitFullRefresh |= update.RequiresFullRefresh;
        }

        _pendingTypes = pendingTypes;
        _pendingHasExplicitFullRefresh = pendingHasExplicitFullRefresh;
        _orderedPendingUpdatesDirty = true;
    }

    private void ResetPendingSummaryUnsafe()
    {
        _pendingTypes = PairChangeType.None;
        _pendingHasExplicitFullRefresh = false;
        _orderedPendingUpdates = Array.Empty<PairOutboundPendingUpdate>();
        _orderedPendingUpdatesDirty = false;
    }

    private PairVisualDeltaEntryDto? TryBuildSingleVisualDeltaUnsafe(PairOutboundPendingStateSnapshot pendingState)
    {
        if (!PairOutboundDispatchRules.CanUseSingleVisualRoute(pendingState))
        {
            return null;
        }

        var pendingUpdate = pendingState.PendingUpdates[0];
        return _currentState.TryBuildSingleVisualDelta(pendingUpdate, out var singleDelta)
            ? singleDelta
            : null;
    }

    private void ReconcileTrackedTypeUnsafe(
        PairChangeType touchedTypes,
        PairChangeType type,
        IReadOnlyList<ObjectKind> objectKinds,
        DateTimeOffset timestamp,
        ref bool changed,
        ref bool removedPendingUpdate)
    {
        if (!touchedTypes.HasFlag(type))
        {
            return;
        }

        foreach (var objectKind in objectKinds)
        {
            var update = new PairOutboundPendingUpdate(objectKind, type);
            if (!_hasDispatchedState || _currentState.HasDifference(update, _dispatchedState))
            {
                changed |= AddOrUpdatePendingUpdateUnsafe(update, timestamp);
                continue;
            }

            var removed = _pendingUpdates.Remove(update);
            changed |= removed;
            removedPendingUpdate |= removed;
        }
    }

}
