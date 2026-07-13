using ApiFileReplacementData = LightlessSync.API.Data.FileReplacementData;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UtilsEnum.Enum;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Services;

internal sealed class CacheCreationService : DisposableMediatorSubscriberBase
{
    private readonly record struct PairOutboundLiveDelta(
        PairVisualDeltaDto VisualDelta,
        PairModDeltaDto ModDelta,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> LocalFileReplacements)
    {
        public bool HasChanges
            => VisualDelta.Entries.Count > 0
                || ModDelta.FileReplacements.Count > 0;
    }

    public readonly record struct FullOutboundSnapshot(
        API.Data.CharacterData CharacterData,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> LocalFileReplacements,
        IReadOnlyCollection<ObjectKind> ChangedObjectKinds,
        long Generation);

    private static readonly IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> EmptyLocalFileReplacements
        = new Dictionary<ObjectKind, List<LocalFileReplacementData>>();

    private static readonly TimeSpan CacheDebounceDelay = TimeSpan.FromMilliseconds(150);
    private readonly Lock _cacheCreateLock = new();
    private readonly Lock _workerLock = new();
    private readonly SemaphoreSlim _directUpdateLock = new(1, 1);
    private readonly HashSet<ObjectKind> _cachesToCreate = [];
    private readonly HashSet<Task> _workers = [];
    private readonly PlayerDataFactory _characterDataFactory;
    private readonly IpcManager _ipcManager;
    private readonly LocalPairModStateCache _localPairModStateCache;
    private readonly TransientResourceManager _transientResourceManager;
    private readonly Lock _immediateFragmentRefreshLock = new();
    private readonly HashSet<ObjectKind> _pendingImmediateFragmentRefreshKinds = [];
    private readonly HashSet<ObjectKind> _activeImmediateFragmentRefreshKinds = [];
    private readonly CharacterData _playerData = new();
    private readonly Dictionary<ObjectKind, GameObjectHandler> _playerRelatedObjects = [];
    private readonly CancellationTokenSource _runtimeCts = new();
    private CancellationTokenSource? _creationCts;
    private DateTimeOffset? _cacheCreateDueAt;
    private int _disposeState;
    private int _frameworkUpdateSubscribed;
    private bool _haltCharaDataCreation;
    private bool _immediateFragmentRefreshWorkerQueued;
    private bool _isZoning = false;
    private long _latestRequestedGeneration;
    private long _lastPublishedGeneration;
    private int _activeSourceUpdateWorkers;

    internal CacheCreationService(ILogger<CacheCreationService> logger, LightlessMediator mediator, GameObjectHandlerFactory gameObjectHandlerFactory,
        PlayerDataFactory characterDataFactory, DalamudUtilService dalamudUtil, IpcManager ipcManager,
        LocalPairModStateCache localPairModStateCache, TransientResourceManager transientResourceManager) : base(logger, mediator)
    {
        _characterDataFactory = characterDataFactory;
        _ipcManager = ipcManager;
        _localPairModStateCache = localPairModStateCache;
        _transientResourceManager = transientResourceManager;

        _playerRelatedObjects[ObjectKind.Player] = gameObjectHandlerFactory.Create(ObjectKind.Player, dalamudUtil.GetPlayerPtr, isPlayerRelated: true, initializeImmediately: false)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.MinionOrMount] = gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => dalamudUtil.GetMinionOrMountPtr(), isPlayerRelated: true, initializeImmediately: false)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.Pet] = gameObjectHandlerFactory.Create(ObjectKind.Pet, () => dalamudUtil.GetPetPtr(), isPlayerRelated: true, initializeImmediately: false)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.Companion] = gameObjectHandlerFactory.Create(ObjectKind.Companion, () => dalamudUtil.GetCompanionPtr(), isPlayerRelated: true, initializeImmediately: false)
            .GetAwaiter().GetResult();
        _playerRelatedObjects[ObjectKind.FashionAccessory] = gameObjectHandlerFactory.Create(ObjectKind.FashionAccessory, () => dalamudUtil.GetFashionAccessoryPtr(), isPlayerRelated: true, initializeImmediately: false)
            .GetAwaiter().GetResult();
    }

    public void HandleZoneSwitchStart()
    {
        _isZoning = true;
        StopFrameworkUpdateProcessing();
    }

    public void HandleZoneSwitchEnd()
    {
        _isZoning = false;
        RequestFrameworkUpdateProcessing();
    }

    public void HandleHaltCharaDataCreation(bool resume)
    {
        _haltCharaDataCreation = !resume;
        if (_haltCharaDataCreation)
        {
            StopFrameworkUpdateProcessing();
        }
        else
        {
            RequestFrameworkUpdateProcessing();
        }
    }

    internal bool HasPendingSourceRefresh
    {
        get
        {
            if (Volatile.Read(ref _activeSourceUpdateWorkers) > 0)
            {
                return true;
            }

            lock (_cacheCreateLock)
            {
                if (_cachesToCreate.Count > 0)
                {
                    return true;
                }
            }

            lock (_immediateFragmentRefreshLock)
            {
                return _immediateFragmentRefreshWorkerQueued
                    || _pendingImmediateFragmentRefreshKinds.Count > 0
                    || _activeImmediateFragmentRefreshKinds.Count > 0;
            }
        }
    }

    internal void HandleLocalOutboundChangeBatch(LocalOutboundChangeBatch batch)
    {
        ApplyObjectKinds(batch.CreateCacheKinds, HandleCreateCacheForObjectKind);
        ApplyObjectKinds(batch.ClearCacheKinds, HandleClearCacheForObjectKind);
        ApplyObjectKinds(batch.ClassJobKinds, HandleClassJobChanged);

        if (batch.HasPenumbraModdedPathChange)
        {
            HandlePenumbraModStateChanged();
        }

        if (batch.HasPenumbraManipulationChange)
        {
            HandlePenumbraManipulationChanged();
        }

        ApplyAddresses(batch.TransientResourceAddresses, HandleTransientResourceChanged);

        if (batch.HasUnknownCustomizePlusAddress)
        {
            HandleCustomizePlusChanged(null);
        }
        else
        {
            ApplyNullableAddresses(batch.CustomizePlusAddresses, HandleCustomizePlusChanged);
        }

        ApplyIntPtrAddresses(batch.GlamourerAddresses, HandleGlamourerChanged);

        if (batch.HeelsChanged)
        {
            HandleHeelsOffsetChanged();
        }

        if (batch.HonorificChanged)
        {
            HandleHonorificChanged(batch.HonorificTitle);
        }

        if (batch.HasMoodlesClear)
        {
            HandleMoodlesCleared();
        }

        ApplyIntPtrAddresses(batch.MoodlesAddresses, HandleMoodlesChanged);

        if (batch.PetNamesChanged)
        {
            HandlePetNamesChanged(batch.PetNamesData);
        }
    }

    private void HandleCreateCacheForObjectKind(ObjectKind objectKind)
    {
        Logger.LogDebug("Received CreateCacheForObject for {kind}, updating", objectKind);
        RequestImmediateStateReseed([objectKind], $"create cache for {objectKind}");
    }

    private void HandleClassJobChanged(ObjectKind objectKind)
    {
        if (objectKind == ObjectKind.Player)
        {
            RequestImmediateStateReseed([ObjectKind.Player, ObjectKind.Pet], "class job change");
        }
    }

    private void HandleClearCacheForObjectKind(ObjectKind objectKind)
    {
        if (objectKind == ObjectKind.Pet)
        {
            Logger.LogTrace("Received clear cache for {obj}, ignoring", objectKind);
            return;
        }

        Logger.LogDebug("Clearing cache for {obj}", objectKind);
        RequestImmediateStateReseed([objectKind], $"clear cache for {objectKind}");
    }

    private void HandleCustomizePlusChanged(nint? address)
    {
        if (_isZoning) return;
        if (address is null)
        {
            Logger.LogDebug("Received CustomizePlus change without object address, refreshing tracked customize plus state");
            RequestImmediateTrackedObjectVisualUpdate(
                "customize plus change without address",
                PairChangeType.CustomizePlus,
                _playerRelatedObjects.Keys,
                async (objectAddress, _) => await _ipcManager.CustomizePlus.GetScaleAsync(objectAddress).ConfigureAwait(false) ?? string.Empty,
                _playerData.CustomizePlusScale);
            return;
        }

        if (!TryGetTrackedObjectKind(address.Value, out var objectKind))
        {
            Logger.LogDebug("Received CustomizePlus change for unknown address {address}, refreshing tracked customize plus state", address.Value.ToString("X"));
            RequestImmediateTrackedObjectVisualUpdate(
                "customize plus change with unknown address",
                PairChangeType.CustomizePlus,
                _playerRelatedObjects.Keys,
                async (objectAddress, _) => await _ipcManager.CustomizePlus.GetScaleAsync(objectAddress).ConfigureAwait(false) ?? string.Empty,
                _playerData.CustomizePlusScale);
            return;
        }

        Logger.LogDebug("Received CustomizePlus change, updating {obj}", objectKind);
        RequestImmediateStateUpdate(
            $"customize plus {objectKind}",
            async _ =>
            {
                var newScale = await _ipcManager.CustomizePlus.GetScaleAsync(address.Value).ConfigureAwait(false) ?? string.Empty;
                if (_playerData.CustomizePlusScale.TryGetValue(objectKind, out var currentScale)
                    && string.Equals(currentScale, newScale, StringComparison.Ordinal))
                {
                    return null;
                }

                _playerData.CustomizePlusScale[objectKind] = newScale;
                return CreateVisualLiveDelta(objectKind, PairChangeType.CustomizePlus, newScale);
            },
            [objectKind]);
    }

    private void HandleHeelsOffsetChanged()
    {
        if (_isZoning) return;

        Logger.LogDebug("Received Heels Offset change, updating player");
        RequestImmediateStateUpdate(
            "heels offset",
            async _ =>
            {
                var newOffset = await _ipcManager.Heels.GetOffsetAsync().ConfigureAwait(false);
                if (string.Equals(_playerData.HeelsData, newOffset, StringComparison.Ordinal))
                {
                    return null;
                }

                _playerData.HeelsData = newOffset;
                return CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.Heels, newOffset);
            },
            [ObjectKind.Player]);
    }

    private void HandleGlamourerChanged(IntPtr address)
    {
        if (_isZoning) return;
        if (!TryGetTrackedObjectKind(address, out var objectKind))
        {
            Logger.LogDebug("Received GlamourerChangedMessage for unknown address {address}, refreshing tracked glamourer state", address.ToString("X"));
            RequestImmediateTrackedObjectVisualUpdate(
                "glamourer change with unknown address",
                PairChangeType.Glamourer,
                _playerRelatedObjects.Keys,
                (objectAddress, _) => _ipcManager.Glamourer.GetCharacterCustomizationAsync(objectAddress),
                _playerData.GlamourerString);
            return;
        }

        Logger.LogDebug("Received GlamourerChangedMessage for {kind}", objectKind);
        RequestImmediateTrackedObjectVisualUpdate(
            $"glamourer {objectKind}",
            PairChangeType.Glamourer,
            [objectKind],
            (objectAddress, _) => _ipcManager.Glamourer.GetCharacterCustomizationAsync(objectAddress),
            _playerData.GlamourerString);
    }

    private void HandleHonorificChanged(string newHonorificTitle)
    {
        if (_isZoning) return;

        Logger.LogDebug("Received Honorific change, updating player");
        RequestImmediateStateUpdate(
            "honorific",
            _ =>
            {
                if (string.Equals(newHonorificTitle, _playerData.HonorificData, StringComparison.Ordinal))
                {
                    return Task.FromResult<PairOutboundLiveDelta?>(null);
                }

                _playerData.HonorificData = newHonorificTitle;
                return Task.FromResult<PairOutboundLiveDelta?>(CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.Honorific, newHonorificTitle));
            },
            [ObjectKind.Player]);
    }

    private void HandleMoodlesChanged(IntPtr address)
    {
        if (_isZoning) return;

        var statusAddress = address;
        if (!TryGetTrackedObjectKind(address, out var objectKind))
        {
            Logger.LogDebug("Received Moodles change for unknown address {address}, refreshing tracked player moodles state", address.ToString("X"));
            objectKind = ObjectKind.Player;
            statusAddress = _playerRelatedObjects[ObjectKind.Player].Address;
        }

        if (objectKind != ObjectKind.Player)
        {
            return;
        }

        Logger.LogDebug("Received Moodles change, updating player");
        RequestImmediateStateUpdate(
            "moodles",
            async _ =>
            {
                var newData = statusAddress == IntPtr.Zero
                    ? string.Empty
                    : await _ipcManager.Moodles.GetStatusAsync(statusAddress).ConfigureAwait(false) ?? string.Empty;
                if (string.Equals(_playerData.MoodlesData, newData, StringComparison.Ordinal))
                {
                    return null;
                }

                _playerData.MoodlesData = newData;
                return CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.Moodles, newData);
            },
            [ObjectKind.Player]);
    }

    private void HandleMoodlesCleared()
    {
        if (_isZoning) return;

        Logger.LogDebug("Received Moodles clear, updating player");
        RequestImmediateStateUpdate(
            "moodles clear",
            _ =>
            {
                if (string.IsNullOrEmpty(_playerData.MoodlesData))
                {
                    return Task.FromResult<PairOutboundLiveDelta?>(null);
                }

                _playerData.MoodlesData = string.Empty;
                return Task.FromResult<PairOutboundLiveDelta?>(CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.Moodles, string.Empty));
            },
            [ObjectKind.Player]);
    }

    private void HandlePetNamesChanged(string petNicknamesData)
    {
        if (_isZoning) return;

        Logger.LogDebug("Received Pet Nicknames change, updating player");
        RequestImmediateStateUpdate(
            "pet names",
            _ =>
            {
                if (string.Equals(petNicknamesData, _playerData.PetNamesData, StringComparison.Ordinal))
                {
                    return Task.FromResult<PairOutboundLiveDelta?>(null);
                }

                _playerData.PetNamesData = petNicknamesData;
                return Task.FromResult<PairOutboundLiveDelta?>(CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.PetNames, petNicknamesData));
            },
            [ObjectKind.Player]);
    }

    private void HandleTransientResourceChanged(IntPtr address)
    {
        if (_isZoning) return;
        if (!TryGetTrackedObjectKind(address, out var objectKind))
        {
            return;
        }

        Logger.LogDebug("Received transient mod resource change for {obj}, refreshing tracked mod state", objectKind);
        _localPairModStateCache.ReconcileObservedTransientPaths(
            objectKind,
            _transientResourceManager.GetActiveTransientResources(objectKind));
        RequestImmediateTrackedModCacheUpdate(
            $"transient mod resources {objectKind}",
            objectKind);
    }

    private void HandlePenumbraModStateChanged()
    {
        Logger.LogDebug("Received Penumbra mod state change, rebuilding outbound mod fragments");
        RequestImmediateStateUpdate(
            "penumbra mod state change",
            RefreshPenumbraModdedPathFragmentsAsync);
    }

    private void HandlePenumbraManipulationChanged()
    {
        Logger.LogDebug("Received Penumbra manipulation change, rebuilding outbound manipulation fragment");
        RequestImmediateStateUpdate(
            "penumbra manipulation change",
            _ =>
            {
                var nextManipulationData = _ipcManager.Penumbra.GetMetaManipulations();
                if (string.Equals(_playerData.ManipulationString, nextManipulationData, StringComparison.Ordinal))
                {
                    return Task.FromResult<PairOutboundLiveDelta?>(null);
                }

                _playerData.ManipulationString = nextManipulationData;
                return Task.FromResult<PairOutboundLiveDelta?>(CreateVisualLiveDelta(ObjectKind.Player, PairChangeType.Manipulation, nextManipulationData));
            });
    }

    private void HandleFrameworkUpdate()
    {
        if (!ProcessCacheCreation())
        {
            StopFrameworkUpdateProcessing();
        }
    }

    private static void ApplyObjectKinds(IEnumerable<ObjectKind> objectKinds, Action<ObjectKind> handler)
    {
        foreach (var objectKind in objectKinds)
        {
            handler(objectKind);
        }
    }

    private static void ApplyAddresses(IEnumerable<nint> addresses, Action<nint> handler)
    {
        foreach (var address in addresses)
        {
            handler(address);
        }
    }

    private static void ApplyNullableAddresses(IEnumerable<nint> addresses, Action<nint?> handler)
    {
        foreach (var address in addresses)
        {
            handler(address);
        }
    }

    private static void ApplyIntPtrAddresses(IEnumerable<nint> addresses, Action<IntPtr> handler)
    {
        foreach (var address in addresses)
        {
            handler((IntPtr)address);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing || Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            base.Dispose(disposing);
            return;
        }

        base.Dispose(disposing);
        _runtimeCts.Cancel();
        Task[] workers;
        lock (_workerLock)
        {
            _creationCts?.Cancel();
            workers = [.. _workers];
        }

        try
        {
            Task.WhenAll(workers).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Source update worker failed during cache creation shutdown");
        }

        foreach (var handler in _playerRelatedObjects.Values)
        {
            handler.Dispose();
        }
        _directUpdateLock.Dispose();
        _runtimeCts.Dispose();
    }

    private void AddCacheToCreate(ObjectKind kind = ObjectKind.Player)
    {
        if (IsDisposed)
        {
            return;
        }

        Interlocked.Increment(ref _latestRequestedGeneration);
        lock (_cacheCreateLock)
        {
            _cachesToCreate.Add(kind);
            _cacheCreateDueAt = DateTimeOffset.UtcNow.Add(CacheDebounceDelay);
        }

        RequestFrameworkUpdateProcessing();
    }

    private bool ProcessCacheCreation()
    {
        if (IsDisposed)
        {
            return false;
        }

        if (_isZoning || _haltCharaDataCreation) return HasPendingCacheCreation();

        bool hasCaches;
        DateTimeOffset? cacheCreateDueAt;
        lock (_cacheCreateLock)
        {
            hasCaches = _cachesToCreate.Count > 0;
            cacheCreateDueAt = _cacheCreateDueAt;
        }

        if (!hasCaches) return false;
        if (cacheCreateDueAt is { } dueAt && dueAt > DateTimeOffset.UtcNow) return true;

        if (_playerRelatedObjects.Any(p => p.Value.CurrentDrawCondition is
            not (GameObjectHandler.DrawCondition.None or GameObjectHandler.DrawCondition.DrawObjectZero or GameObjectHandler.DrawCondition.ObjectZero)))
        {
            return true;
        }

        List<ObjectKind> objectKindsToCreate;
        long buildTargetGeneration;
        lock (_cacheCreateLock)
        {
            objectKindsToCreate = _cachesToCreate.ToList();
            if (objectKindsToCreate.Count == 0)
            {
                return false;
            }

            _cachesToCreate.Clear();
            _cacheCreateDueAt = null;
            buildTargetGeneration = Volatile.Read(ref _latestRequestedGeneration);
        }

        StartCreationWorker(async creationToken =>
        {
            var lockAcquired = false;

            Logger.LogDebug("Creating Caches for {objectKinds}", string.Join(", ", objectKindsToCreate));

            try
            {
                await _directUpdateLock.WaitAsync(creationToken).ConfigureAwait(false);
                lockAcquired = true;
                var apiData = await RebuildFullOutboundCharacterDataAsync(objectKindsToCreate, creationToken).ConfigureAwait(false);
                var localFileReplacements = _playerData.BuildLocalFileReplacementMap();

                var latestRequestedGeneration = Volatile.Read(ref _latestRequestedGeneration);
                if (buildTargetGeneration != latestRequestedGeneration)
                {
                    Logger.LogDebug(
                        "Skipping stale cache publish (buildGeneration={buildGeneration}, latestGeneration={latestGeneration})",
                        buildTargetGeneration,
                        latestRequestedGeneration);
                    return;
                }

                var lastPublishedGeneration = Volatile.Read(ref _lastPublishedGeneration);
                if (buildTargetGeneration <= lastPublishedGeneration)
                {
                    Logger.LogDebug(
                        "Skipping duplicate cache publish (buildGeneration={buildGeneration}, lastPublishedGeneration={lastPublishedGeneration})",
                        buildTargetGeneration,
                        lastPublishedGeneration);
                    return;
                }

                PublishPairOutboundStateReseed(apiData, localFileReplacements, objectKindsToCreate, buildTargetGeneration, PairOutboundRefreshOrigin.DelayedRebuild);
                CommitPublishedGeneration(buildTargetGeneration);
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("Cache Creation cancelled");
            }
            catch (Exception ex)
            {
                Logger.LogCritical(ex, "Error during Cache Creation Processing");
            }
            finally
            {
                if (lockAcquired)
                {
                    ReleaseDirectUpdateLock();
                }
                Logger.LogDebug("Cache Creation complete");
            }
        });

        return HasPendingCacheCreation();
    }

    private void BeginSourceUpdateWorker()
        => Interlocked.Increment(ref _activeSourceUpdateWorkers);

    private void EndSourceUpdateWorker()
        => Interlocked.Decrement(ref _activeSourceUpdateWorkers);

    private bool HasPendingCacheCreation()
    {
        lock (_cacheCreateLock)
        {
            return _cachesToCreate.Count > 0;
        }
    }

    private void RequestFrameworkUpdateProcessing()
    {
        if (IsDisposed || _isZoning || _haltCharaDataCreation || !HasPendingCacheCreation())
        {
            return;
        }

        if (Interlocked.Exchange(ref _frameworkUpdateSubscribed, 1) != 0)
        {
            return;
        }

        Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => HandleFrameworkUpdate());
    }

    private void StopFrameworkUpdateProcessing()
    {
        if (Interlocked.Exchange(ref _frameworkUpdateSubscribed, 0) == 0)
        {
            return;
        }

        Mediator.Unsubscribe<FrameworkUpdateMessage>(this);
    }

    private void RequestImmediateStateUpdate(
        string reason,
        Func<CancellationToken, Task<PairOutboundLiveDelta?>> applyUpdate,
        IReadOnlyCollection<ObjectKind>? fallbackObjectKinds = null)
    {
        if (IsDisposed)
        {
            return;
        }

        var buildTargetGeneration = Interlocked.Increment(ref _latestRequestedGeneration);
        StartOwnedWorker(async () =>
        {
            var lockAcquired = false;
            try
            {
                await _directUpdateLock.WaitAsync(_runtimeCts.Token).ConfigureAwait(false);
                lockAcquired = true;

                var delta = await applyUpdate(_runtimeCts.Token).ConfigureAwait(false);
                if (delta is not { HasChanges: true })
                {
                    return;
                }

                PublishPairOutboundLiveDelta(delta.Value.VisualDelta, delta.Value.ModDelta, delta.Value.LocalFileReplacements, buildTargetGeneration);
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("Immediate source update cancelled for {reason}", reason);
            }
            catch (Exception ex)
            {
                if (fallbackObjectKinds is not { Count: > 0 })
                {
                    Logger.LogWarning(ex, "Immediate source update failed for {reason}", reason);
                    return;
                }

                Logger.LogWarning(ex, "Immediate source update failed for {reason}, falling back to delayed cache build", reason);
                foreach (var objectKind in fallbackObjectKinds)
                {
                    AddCacheToCreate(objectKind);
                }
            }
            finally
            {
                if (lockAcquired)
                {
                    ReleaseDirectUpdateLock();
                }
            }
        }, countAsSourceUpdate: true);
    }

    private void RequestImmediateStateReseed(IEnumerable<ObjectKind> objectKinds, string reason)
    {
        if (IsDisposed)
        {
            return;
        }

        var refreshKinds = objectKinds.Distinct().ToArray();
        if (refreshKinds.Length == 0)
        {
            return;
        }

        var addedKinds = 0;
        var startWorker = false;
        lock (_immediateFragmentRefreshLock)
        {
            foreach (var objectKind in refreshKinds)
            {
                if (_pendingImmediateFragmentRefreshKinds.Contains(objectKind))
                {
                    continue;
                }

                if (_activeImmediateFragmentRefreshKinds.Contains(objectKind))
                {
                    Logger.LogTrace("Queueing repeat immediate state reseed for {obj} after active rebuild", objectKind);
                    _pendingImmediateFragmentRefreshKinds.Add(objectKind);
                    addedKinds++;
                    continue;
                }

                _pendingImmediateFragmentRefreshKinds.Add(objectKind);
                addedKinds++;
            }

            if (addedKinds > 0)
            {
                Interlocked.Increment(ref _latestRequestedGeneration);

                if (!_immediateFragmentRefreshWorkerQueued)
                {
                    _immediateFragmentRefreshWorkerQueued = true;
                    startWorker = true;
                }
            }
        }

        if (addedKinds == 0)
        {
            Logger.LogTrace("Skipping repeated immediate state reseed for {reason}", reason);
            return;
        }

        if (startWorker)
        {
            StartOwnedWorker(StartImmediateStateReseedWorkerAsync);
        }
    }

    private void StartCreationWorker(Func<CancellationToken, Task> worker)
    {
        Task task;
        lock (_workerLock)
        {
            if (IsDisposed)
                return;

            _creationCts?.Cancel();
            var creationCts = CancellationTokenSource.CreateLinkedTokenSource(_runtimeCts.Token);
            _creationCts = creationCts;
            BeginSourceUpdateWorker();
            task = Task.Run(() => RunCreationWorkerAsync(creationCts, worker));
            _workers.Add(task);
        }

        _ = RemoveWorkerWhenCompleteAsync(task);
    }

    private void StartOwnedWorker(Func<Task> worker, bool countAsSourceUpdate = false)
    {
        Task task;
        lock (_workerLock)
        {
            if (IsDisposed)
                return;

            if (countAsSourceUpdate)
            {
                BeginSourceUpdateWorker();
            }

            task = Task.Run(async () =>
            {
                try
                {
                    await worker().ConfigureAwait(false);
                }
                finally
                {
                    if (countAsSourceUpdate)
                    {
                        EndSourceUpdateWorker();
                    }
                }
            });
            _workers.Add(task);
        }

        _ = RemoveWorkerWhenCompleteAsync(task);
    }

    private Task<T> StartOwnedWorker<T>(Func<Task<T>> worker)
    {
        Task<T> task;
        lock (_workerLock)
        {
            if (IsDisposed)
                throw new OperationCanceledException("cache creation service is disposed");

            task = Task.Run(worker);
            _workers.Add(task);
        }

        _ = RemoveWorkerWhenCompleteAsync(task);
        return task;
    }

    private async Task RunCreationWorkerAsync(CancellationTokenSource creationCts, Func<CancellationToken, Task> worker)
    {
        try
        {
            await worker(creationCts.Token).ConfigureAwait(false);
        }
        finally
        {
            EndSourceUpdateWorker();
            lock (_workerLock)
            {
                if (ReferenceEquals(_creationCts, creationCts))
                {
                    _creationCts = null;
                }

                creationCts.Dispose();
            }
        }
    }

    private async Task RemoveWorkerWhenCompleteAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Source update worker failed");
        }
        finally
        {
            lock (_workerLock)
            {
                _workers.Remove(task);
            }
        }
    }

    private async Task StartImmediateStateReseedWorkerAsync()
    {
        try
        {
            await ProcessImmediateStateReseedQueueAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_immediateFragmentRefreshLock)
            {
                _pendingImmediateFragmentRefreshKinds.Clear();
                _activeImmediateFragmentRefreshKinds.Clear();
                _immediateFragmentRefreshWorkerQueued = false;
            }
        }
    }

    private async Task ProcessImmediateStateReseedQueueAsync()
    {
        while (true)
        {
            ObjectKind[] refreshKinds;
            lock (_immediateFragmentRefreshLock)
            {
                if (_pendingImmediateFragmentRefreshKinds.Count == 0)
                {
                    _activeImmediateFragmentRefreshKinds.Clear();
                    _immediateFragmentRefreshWorkerQueued = false;
                    return;
                }

                refreshKinds = _pendingImmediateFragmentRefreshKinds.ToArray();
                _pendingImmediateFragmentRefreshKinds.Clear();
                _activeImmediateFragmentRefreshKinds.Clear();
                foreach (var objectKind in refreshKinds)
                {
                    _activeImmediateFragmentRefreshKinds.Add(objectKind);
                }
            }

            var buildTargetGeneration = Volatile.Read(ref _latestRequestedGeneration);
            var lockAcquired = false;
            try
            {
                await _directUpdateLock.WaitAsync(_runtimeCts.Token).ConfigureAwait(false);
                lockAcquired = true;
                var currentApiData = await RebuildFullOutboundCharacterDataAsync(refreshKinds, _runtimeCts.Token).ConfigureAwait(false);
                var localFileReplacements = _playerData.BuildLocalFileReplacementMap();
                PublishPairOutboundStateReseed(currentApiData, localFileReplacements, refreshKinds, buildTargetGeneration, PairOutboundRefreshOrigin.ImmediateSource);
                TryCommitPublishedGeneration(buildTargetGeneration);
            }
            catch (OperationCanceledException)
            {
                Logger.LogDebug("Immediate state reseed worker cancelled");
                lock (_immediateFragmentRefreshLock)
                {
                    _pendingImmediateFragmentRefreshKinds.Clear();
                    _activeImmediateFragmentRefreshKinds.Clear();
                    _immediateFragmentRefreshWorkerQueued = false;
                }
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Immediate state reseed failed, falling back to delayed cache build");
                foreach (var objectKind in refreshKinds)
                {
                    AddCacheToCreate(objectKind);
                }
            }
            finally
            {
                if (lockAcquired)
                {
                    ReleaseDirectUpdateLock();
                }

                lock (_immediateFragmentRefreshLock)
                {
                    foreach (var objectKind in refreshKinds)
                    {
                        _activeImmediateFragmentRefreshKinds.Remove(objectKind);
                    }
                }
            }
        }
    }

    private bool TryApplyTrackedModSnapshotFromCache(ObjectKind objectKind, out bool hasChanges)
    {
        if (_localPairModStateCache.TryCaptureObjectSnapshot(objectKind, out var cachedSnapshot))
        {
            hasChanges = HasTrackedModObjectStateChanged(objectKind, cachedSnapshot);
            return true;
        }

        hasChanges = false;
        return false;
    }

    private bool IsDisposed
        => Volatile.Read(ref _disposeState) != 0;

    public async Task<FullOutboundSnapshot> BuildFullOutboundSnapshotAsync(
        IEnumerable<ObjectKind> objectKinds,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var refreshKinds = objectKinds.Distinct().ToArray();
        if (refreshKinds.Length == 0)
        {
            throw new ArgumentException("At least one object kind is required", nameof(objectKinds));
        }

        return await StartOwnedWorker(
            () => BuildFullOutboundSnapshotCoreAsync(refreshKinds, reason, cancellationToken)).ConfigureAwait(false);
    }

    private async Task<FullOutboundSnapshot> BuildFullOutboundSnapshotCoreAsync(
        ObjectKind[] refreshKinds,
        string reason,
        CancellationToken cancellationToken)
    {
        var generation = Interlocked.Increment(ref _latestRequestedGeneration);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _runtimeCts.Token);

        await _directUpdateLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        try
        {
            Logger.LogDebug(
                "Building full outbound snapshot for {reason} ({objectKinds})",
                reason,
                string.Join(", ", refreshKinds));

            var currentApiData = await RebuildFullOutboundCharacterDataAsync(refreshKinds, linkedCts.Token).ConfigureAwait(false);
            var localFileReplacements = _playerData.BuildLocalFileReplacementMap();
            TryCommitPublishedGeneration(generation);
            return new FullOutboundSnapshot(currentApiData, localFileReplacements, refreshKinds, generation);
        }
        finally
        {
            ReleaseDirectUpdateLock();
        }
    }

    private async Task<PairOutboundLiveDelta?> RefreshPenumbraModdedPathFragmentsAsync(CancellationToken token)
    {
        Dictionary<ObjectKind, List<ApiFileReplacementData>> modChanges = [];
        Dictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements = [];

        foreach (ObjectKind objectKind in Enum.GetValues<ObjectKind>())
        {
            token.ThrowIfCancellationRequested();
            if (!_playerRelatedObjects.TryGetValue(objectKind, out var handler))
            {
                continue;
            }

            HashSet<FileReplacement> nextReplacements = await _characterDataFactory.BuildCurrentFileReplacementsAsync(handler, token).ConfigureAwait(false);
            if (!ApplyCurrentFileReplacementState(objectKind, nextReplacements, out var apiReplacements))
            {
                continue;
            }

            modChanges[objectKind] = apiReplacements;
            localFileReplacements[objectKind] = CharacterData.BuildLocalFileReplacementList(nextReplacements);
        }

        if (modChanges.Count == 0)
        {
            return null;
        }

        return new PairOutboundLiveDelta(
            new PairVisualDeltaDto(),
            new PairModDeltaDto
            {
                FileReplacements = modChanges,
            },
            localFileReplacements);
    }

    private void ReleaseDirectUpdateLock()
    {
        try
        {
            _directUpdateLock.Release();
        }
        catch (ObjectDisposedException)
        {
            Logger.LogDebug("Skipping direct update lock release during service disposal");
        }
    }

    private void RequestImmediateTrackedObjectVisualUpdate(
        string reason,
        PairChangeType type,
        IEnumerable<ObjectKind> objectKinds,
        Func<nint, CancellationToken, Task<string>> resolveValue,
        Dictionary<ObjectKind, string> currentValues)
    {
        var refreshKinds = objectKinds.Distinct().ToArray();
        if (refreshKinds.Length == 0)
        {
            return;
        }

        RequestImmediateStateUpdate(
            reason,
            async token =>
            {
                List<PairVisualDeltaEntryDto> entries = [];
                List<ObjectKind> changedModKinds = [];
                List<ObjectKind> recoveryKinds = [];
                foreach (var objectKind in refreshKinds)
                {
                    token.ThrowIfCancellationRequested();

                    var address = _playerRelatedObjects[objectKind].Address;
                    var newData = address == IntPtr.Zero
                        ? string.Empty
                        : await resolveValue(address, token).ConfigureAwait(false);
                    currentValues.TryGetValue(objectKind, out var currentData);
                    currentData ??= string.Empty;
                    if (string.Equals(currentData, newData, StringComparison.Ordinal))
                    {
                        if (ShouldRefreshTrackedModState(type))
                        {
                            if (TryApplyTrackedModSnapshotFromCache(objectKind, out var hasChanges))
                            {
                                if (hasChanges)
                                {
                                    changedModKinds.Add(objectKind);
                                }
                            }
                            else
                            {
                                recoveryKinds.Add(objectKind);
                            }
                        }

                        continue;
                    }

                    var requiresImmediateReseed = false;
                    if (ShouldRefreshTrackedModState(type))
                    {
                        if (TryApplyTrackedModSnapshotFromCache(objectKind, out var hasChanges))
                        {
                            if (hasChanges)
                            {
                                changedModKinds.Add(objectKind);
                                requiresImmediateReseed = true;
                            }
                        }
                        else
                        {
                            recoveryKinds.Add(objectKind);
                            requiresImmediateReseed = true;
                        }
                    }

                    if (requiresImmediateReseed)
                    {
                        continue;
                    }

                    currentValues[objectKind] = newData;
                    entries.Add(new PairVisualDeltaEntryDto(objectKind, type, newData));
                }

                HashSet<ObjectKind> immediateReseedKinds = [.. changedModKinds, .. recoveryKinds];
                if (immediateReseedKinds.Count > 0)
                {
                    RequestImmediateStateReseed(immediateReseedKinds, $"{reason} immediate reseed");
                    entries.RemoveAll(entry => immediateReseedKinds.Contains(entry.TargetObject));
                }

                if (entries.Count == 0)
                {
                    return null;
                }

                return new PairOutboundLiveDelta(
                    new PairVisualDeltaDto(entries),
                    new PairModDeltaDto(),
                    EmptyLocalFileReplacements);
            },
            refreshKinds);
    }

    private static bool ShouldRefreshTrackedModState(PairChangeType type)
        => type == PairChangeType.Glamourer;

    private void RequestImmediateTrackedModCacheUpdate(string reason, ObjectKind objectKind)
    {
        RequestImmediateStateUpdate(
            reason,
            _ =>
            {
                if (_localPairModStateCache.TryCaptureObjectSnapshot(objectKind, out var cachedSnapshot))
                {
                    if (HasTrackedModObjectStateChanged(objectKind, cachedSnapshot))
                    {
                        RequestImmediateStateReseed([objectKind], $"{reason} immediate reseed");
                    }

                    return Task.FromResult<PairOutboundLiveDelta?>(null);
                }

                RequestImmediateStateReseed([objectKind], $"{reason} immediate reseed");
                return Task.FromResult<PairOutboundLiveDelta?>(null);
            },
            [objectKind]);
    }

    private bool HasTrackedModObjectStateChanged(
        ObjectKind objectKind,
        LocalPairModStateCache.ObjectSnapshot snapshot)
    {
        _playerData.FileReplacements.TryGetValue(objectKind, out var currentReplacements);
        return !AreFileReplacementSetsEqual(currentReplacements, snapshot.LocalReplacements);
    }

    private void TryCommitPublishedGeneration(long buildTargetGeneration)
    {
        var latestRequestedGeneration = Volatile.Read(ref _latestRequestedGeneration);
        if (buildTargetGeneration != latestRequestedGeneration)
        {
            Logger.LogDebug(
                "Skipping stale immediate publish generation commit (buildGeneration={buildGeneration}, latestGeneration={latestGeneration})",
                buildTargetGeneration,
                latestRequestedGeneration);
            return;
        }
        CommitPublishedGeneration(buildTargetGeneration);
    }

    private void CommitPublishedGeneration(long generation)
    {
        Interlocked.Exchange(ref _lastPublishedGeneration, generation);
    }

    private static PairOutboundLiveDelta CreateVisualLiveDelta(ObjectKind objectKind, PairChangeType type, string data)
    {
        return new PairOutboundLiveDelta(
            new PairVisualDeltaDto(new List<PairVisualDeltaEntryDto>
            {
                new(objectKind, type, data),
            }),
            new PairModDeltaDto(),
            EmptyLocalFileReplacements);
    }

    private bool ApplyCurrentFileReplacementState(
        ObjectKind objectKind,
        HashSet<FileReplacement> nextReplacements,
        out List<ApiFileReplacementData> apiReplacements)
    {
        _playerData.FileReplacements.TryGetValue(objectKind, out var currentReplacements);
        if (AreFileReplacementSetsEqual(currentReplacements, nextReplacements))
        {
            apiReplacements = [];
            return false;
        }

        if (nextReplacements.Count == 0)
        {
            _playerData.FileReplacements.Remove(objectKind);
        }
        else
        {
            _playerData.FileReplacements[objectKind] = nextReplacements;
        }

        SyncLocalModStateCache(objectKind);
        apiReplacements = CharacterData.BuildApiFileReplacementList(nextReplacements);
        return true;
    }

    private void SyncLocalModStateCache(ObjectKind objectKind)
    {
        if (_playerData.FileReplacements.TryGetValue(objectKind, out var replacements))
        {
            _localPairModStateCache.ReplaceObjectState(
                objectKind,
                replacements,
                _transientResourceManager.GetActiveTransientResources(objectKind));
        }
        else
        {
            _localPairModStateCache.ClearObjectState(objectKind);
        }
    }

    private static bool AreFileReplacementSetsEqual(HashSet<FileReplacement>? currentReplacements, HashSet<FileReplacement> newReplacements)
    {
        var currentCount = currentReplacements?.Count ?? 0;
        if (currentCount != newReplacements.Count)
        {
            return false;
        }

        if (currentCount == 0)
        {
            return true;
        }

        HashSet<FileReplacementStateKey> currentKeys = [.. currentReplacements!.Select(BuildFileReplacementStateKey)];
        foreach (var replacement in newReplacements)
        {
            if (!currentKeys.Contains(BuildFileReplacementStateKey(replacement)))
            {
                return false;
            }
        }

        return true;
    }

    private static FileReplacementStateKey BuildFileReplacementStateKey(FileReplacement replacement)
        => new(
            replacement.Hash.ToLowerInvariant(),
            replacement.ResolvedPath.ToLowerInvariant(),
            replacement.IsFileSwap,
            string.Join("\n", replacement.GamePaths.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)));

    private readonly record struct FileReplacementStateKey(
        string Hash,
        string ResolvedPath,
        bool IsFileSwap,
        string GamePaths);

    private async Task<API.Data.CharacterData> RebuildFullOutboundCharacterDataAsync(
        IReadOnlyCollection<ObjectKind> objectKinds,
        CancellationToken cancellationToken)
    {
        foreach (var objectKind in objectKinds)
        {
            var fragment = await _characterDataFactory.BuildCharacterData(_playerRelatedObjects[objectKind], cancellationToken).ConfigureAwait(false);
            _playerData.SetFragment(objectKind, fragment);
            SyncLocalModStateCache(objectKind);
        }

        return _playerData.ToAPI();
    }

    private void PublishPairOutboundLiveDelta(
        PairVisualDeltaDto visualDelta,
        PairModDeltaDto modDelta,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements,
        long generation)
    {
        if (visualDelta.Entries.Count == 0 && modDelta.FileReplacements.Count == 0)
        {
            return;
        }

        Mediator.Publish(new PairOutboundLiveStateDeltaMessage(visualDelta, modDelta, generation, localFileReplacements));
    }

    private void PublishPairOutboundStateReseed(
        API.Data.CharacterData currentData,
        IReadOnlyDictionary<ObjectKind, List<LocalFileReplacementData>> localFileReplacements,
        IReadOnlyCollection<ObjectKind> changedObjectKinds,
        long generation,
        PairOutboundRefreshOrigin origin)
    {
        if (changedObjectKinds.Count == 0)
        {
            return;
        }

        Mediator.Publish(new PairOutboundLiveStateReseedMessage(currentData, changedObjectKinds, generation, origin, localFileReplacements));
    }

    private bool TryGetTrackedObjectKind(nint address, out ObjectKind objectKind)
    {
        foreach (var (kind, handler) in _playerRelatedObjects)
        {
            if (handler.Address == address)
            {
                objectKind = kind;
                return true;
            }
        }

        objectKind = ObjectKind.Player;
        return false;
    }
}
