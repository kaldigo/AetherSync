using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace LightlessSync.FileCache;

public sealed class TransientResourceManager : DisposableMediatorSubscriberBase
{
    internal readonly record struct MinionOrMountCaptureStamp(
        nint Address,
        ActorObjectService.MinionOrMountIdentity Identity,
        long Generation);

    private readonly TransientConfigService _configurationService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly Lock _ownedHandlerLock = new();
    private readonly string[] _handledFileTypes = ["tmb", "pap", "avfx", "atex", "sklb", "eid", "phyb", "scd", "skp", "shpk", "kdb"];
    private readonly string[] _handledRecordingFileTypes = ["tex", "mdl", "mtrl"];
    private readonly Dictionary<GameObjectHandler, nint> _playerRelatedAddresses = [];
    private readonly Dictionary<nint, ObjectKind> _ownedAddresses = [];
    private readonly Lock _trackedAddressLock = new();
    private readonly Lock _semiTransientResourcesLock = new();
    private readonly Lock _transientResourcesLock = new();
    private readonly Lock _recordedTransientsLock = new();
    private readonly RuntimeScopeWorkTracker _workTracker = new();
    private readonly Dictionary<nint, GameObjectHandler> _ownedHandlers = new();
    private IReadOnlyDictionary<nint, GameObjectHandler> _playerRelatedByAddressSnapshot = new Dictionary<nint, GameObjectHandler>();
    private IReadOnlyDictionary<nint, ObjectKind> _cachedAddressesSnapshot = new Dictionary<nint, ObjectKind>();
    private IReadOnlyDictionary<ObjectKind, IReadOnlySet<string>> _semiTransientResourcesSnapshot = new Dictionary<ObjectKind, IReadOnlySet<string>>();
    private IReadOnlyDictionary<ObjectKind, IReadOnlySet<string>> _transientResourcesSnapshot = new Dictionary<ObjectKind, IReadOnlySet<string>>();
    private IReadOnlySet<TransientRecord> _recordedTransientsSnapshot = new HashSet<TransientRecord>();
    private ConcurrentDictionary<ObjectKind, HashSet<string>>? _semiTransientResources = null;
    private ActorObjectService.MinionOrMountIdentity? _activeMinionOrMountIdentity;
    private nint _activeMinionOrMountAddress;
    private long _minionOrMountGeneration;
    private uint _lastClassJobId = uint.MaxValue;
    private int _isTransientRecording;

    public bool IsTransientRecording => Volatile.Read(ref _isTransientRecording) != 0;

    public TransientResourceManager(ILogger<TransientResourceManager> logger, TransientConfigService configurationService,
            DalamudUtilService dalamudUtil, LightlessMediator mediator, ActorObjectService actorObjectService, GameObjectHandlerFactory gameObjectHandlerFactory) : base(logger, mediator)
    {
        _configurationService = configurationService;
        _dalamudUtil = dalamudUtil;
        _actorObjectService = actorObjectService;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        Mediator.Subscribe<PenumbraResourceLoadMessage>(this, Manager_PenumbraResourceLoadEvent);
        Mediator.Subscribe<OwnedObjectTrackedMessage>(this, msg => HandleOwnedObjectTracked(msg));
        Mediator.Subscribe<OwnedObjectUntrackedMessage>(this, msg => HandleOwnedObjectUntracked(msg));
        Mediator.Subscribe<GameObjectHandlerCreatedMessage>(this, msg => RefreshPlayerRelatedAddress(msg.GameObjectHandler));
        Mediator.Subscribe<GameObjectHandlerDestroyedMessage>(this, msg => RemovePlayerRelatedAddress(msg.GameObjectHandler));
        Mediator.Subscribe<CreateCacheForObjectMessage>(this, msg => RefreshPlayerRelatedAddress(msg.ObjectToCreateFor));
        Mediator.Subscribe<ClearCacheForObjectMessage>(this, msg => RefreshPlayerRelatedAddress(msg.ObjectToCreateFor));
        Mediator.Subscribe<ClassJobChangedMessage>(this, msg => UpdateClassJobCache(msg.GameObjectHandler));
        Mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearRuntimeTransientState());

        foreach (var descriptor in _actorObjectService.OwnedDescriptors)
        {
            if (descriptor.OwnedKind is ObjectKind ownedKind)
            {
                _workTracker.TryRun(
                    _ => _dalamudUtil.RunOnFrameworkThread(() =>
                        HandleOwnedObjectTracked(new OwnedObjectTrackedMessage(descriptor.Address, ownedKind,
                            descriptor.OwnerEntityId))), out _);
            }
        }

        lock (_semiTransientResourcesLock)
        {
            PublishSemiTransientSnapshotUnsafe();
        }

        lock (_transientResourcesLock)
        {
            PublishTransientSnapshotUnsafe();
        }

        lock (_recordedTransientsLock)
        {
            PublishRecordedTransientsSnapshotUnsafe();
        }
    }

    private TransientConfig.TransientPlayerConfig PlayerConfig
    {
        get
        {
            if (!_configurationService.Current.TransientConfigs.TryGetValue(PlayerPersistentDataKey, out var transientConfig))
            {
                _configurationService.Current.TransientConfigs[PlayerPersistentDataKey] = transientConfig = new();
            }

            return transientConfig;
        }
    }

    private string PlayerPersistentDataKey => _dalamudUtil.GetPlayerName() + "_" + _dalamudUtil.GetHomeWorldId();
    private ConcurrentDictionary<ObjectKind, HashSet<string>> TransientResources { get; } = new();

    internal void CleanUpSemiTransientResources(ObjectKind objectKind, IEnumerable<FileReplacement> fileReplacements,
        MinionOrMountCaptureStamp? captureStamp)
    {
        List<string> removedGamePaths = [];
        var playerConfig = PlayerConfig;
        var removedPaths = 0;
        lock (_semiTransientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
            if (!semiTransientResources.TryGetValue(objectKind, out var value))
            {
                return;
            }

            foreach (var replacement in fileReplacements.Where(static replacement => !replacement.HasFileReplacement)
                         .SelectMany(static replacement => replacement.GamePaths))
            {
                if (value.Remove(replacement))
                {
                    removedGamePaths.Add(replacement);
                }
            }

            if (removedGamePaths.Count > 0)
            {
                if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                {
                    removedPaths = playerConfig.RemoveMinionOrMountPaths(
                        ToPersistentIdentity(activeIdentity), removedGamePaths);
                }

                PublishSemiTransientSnapshotUnsafe();
            }

            EnsureCaptureCurrent(objectKind, captureStamp);
        }

        if (objectKind != ObjectKind.MinionOrMount)
        {
            foreach (var replacement in removedGamePaths)
            {
                removedPaths += playerConfig.RemovePath(replacement, objectKind);
            }
        }

        if (removedPaths > 0)
        {
            Logger.LogTrace("Removed {amount} of SemiTransient paths during CleanUp, Saving from {name}", removedPaths,
                nameof(CleanUpSemiTransientResources));
            // force reload semi transient resources
            _configurationService.Save();
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    internal HashSet<string> GetSemiTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        EnsureCaptureCurrent(objectKind, captureStamp);
        var snapshot = Volatile.Read(ref _semiTransientResourcesSnapshot);
        var resources = snapshot.TryGetValue(objectKind, out var result)
            ? new HashSet<string>(result, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        EnsureCaptureCurrent(objectKind, captureStamp);
        return resources;
    }

    public HashSet<string> GetActiveTransientResources(ObjectKind objectKind)
    {
        HashSet<string> result = new(StringComparer.OrdinalIgnoreCase);
        var transientSnapshot = Volatile.Read(ref _transientResourcesSnapshot);
        if (transientSnapshot.TryGetValue(objectKind, out var transientResources))
        {
            result.UnionWith(transientResources);
        }

        var semiTransientSnapshot = Volatile.Read(ref _semiTransientResourcesSnapshot);
        if (semiTransientSnapshot.TryGetValue(objectKind, out var semiTransientResources))
        {
            result.UnionWith(semiTransientResources);
        }
        return result;
    }

    internal HashSet<string> GetActiveTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        EnsureCaptureCurrent(objectKind, captureStamp);
        var resources = GetActiveTransientResources(objectKind);
        EnsureCaptureCurrent(objectKind, captureStamp);
        return resources;
    }

    internal void PersistTransientResources(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        List<string> transientResources;
        List<string> playerEmoteResources = [];
        List<string> newlyAddedGamePaths;
        List<string> newlyAddedPlayerEmotePaths;
        var playerConfig = PlayerConfig;
        var saveConfig = false;
        lock (_transientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            if (!TransientResources.TryGetValue(objectKind, out var resources)
                || resources.Count == 0)
            {
                return;
            }

            transientResources = resources.ToList();
            if (objectKind == ObjectKind.Pet)
            {
                var remainingPetResources = new List<string>(transientResources.Count);
                var movedPlayerEmoteResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var gamePath in transientResources)
                {
                    if (TransientConfig.TransientPlayerConfig.IsHumanCommonEmotePapPath(gamePath))
                    {
                        if (movedPlayerEmoteResources.Add(gamePath))
                        {
                            playerEmoteResources.Add(gamePath);
                        }

                        continue;
                    }

                    remainingPetResources.Add(gamePath);
                }

                transientResources = remainingPetResources;
            }

            Logger.LogDebug("Persisting {count} transient resources", transientResources.Count + playerEmoteResources.Count);
            lock (_semiTransientResourcesLock)
            {
                EnsureCaptureCurrent(objectKind, captureStamp);
                var semiTransientResourcesByKind = EnsureSemiTransientResourcesUnsafe(playerConfig);
                newlyAddedGamePaths =
                    AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, objectKind, transientResources);
                newlyAddedPlayerEmotePaths = AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, ObjectKind.Player,
                    playerEmoteResources);
                if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                {
                    saveConfig = playerConfig.AddMinionOrMountPaths(ToPersistentIdentity(activeIdentity),
                                     newlyAddedGamePaths) !=
                                 0;
                }

                if (newlyAddedGamePaths.Count != 0 || newlyAddedPlayerEmotePaths.Count != 0)
                {
                    PublishSemiTransientSnapshotUnsafe();
                }

                EnsureCaptureCurrent(objectKind, captureStamp);
            }

            TransientResources[objectKind] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PublishTransientSnapshotUnsafe();
        }

        if (objectKind == ObjectKind.Player && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                playerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }
        else if (objectKind == ObjectKind.Pet && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;

            if (!playerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petPerma))
            {
                playerConfig.JobSpecificPetCache[_dalamudUtil.ClassJobId] = petPerma = [];
            }

            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                petPerma.Add(item);
            }
        }
        if (newlyAddedPlayerEmotePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedPlayerEmotePaths)
            {
                playerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }

        if (saveConfig)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(PersistTransientResources));
            _configurationService.Save();
        }

        if (newlyAddedPlayerEmotePaths.Count != 0
            && TryGetCachedObjectAddress(ObjectKind.Player, out var playerAddress))
        {
            Logger.LogDebug("Moved {count} human common emote transient paths from Pet to Player", newlyAddedPlayerEmotePaths.Count);
            Mediator.Publish(new TransientResourceChangedMessage(playerAddress));
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    public void RemoveTransientResource(ObjectKind objectKind, string path)
    {
        var normalizedPath = NormalizeGamePath(path);
        var removed = false;
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (semiTransientResources.TryGetValue(objectKind, out var resources))
            {
                removed = resources.Remove(normalizedPath);
                if (removed)
                {
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
        }

        if (!removed || objectKind != ObjectKind.Player)
        {
            return;
        }

        PlayerConfig.RemovePath(normalizedPath, objectKind);
        Logger.LogTrace("Saving transient.json from {method}", nameof(RemoveTransientResource));
        _configurationService.Save();
    }

    internal bool AddTransientResource(ObjectKind objectKind, string item)
    {
        var normalizedItem = NormalizeGamePath(item);
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (semiTransientResources.TryGetValue(objectKind, out var semiTransient)
                && semiTransient.Contains(normalizedItem))
            {
                return false;
            }
        }

        lock (_transientResourcesLock)
        {
            var transientResource = GetOrCreateTransientResourceSetUnsafe(objectKind);
            var added = transientResource.Add(normalizedItem);
            if (added)
            {
                PublishTransientSnapshotUnsafe();
            }

            return added;
        }
    }

    internal void ClearTransientPaths(ObjectKind objectKind, IEnumerable<string> paths,
        MinionOrMountCaptureStamp? captureStamp)
    {
        var staticPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recordingOnlyRemoved = 0;
        foreach (var path in paths)
        {
            if (_handledRecordingFileTypes.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) ||
                (objectKind == ObjectKind.Pet && path.EndsWith("sklb", StringComparison.OrdinalIgnoreCase)))
            {
                recordingOnlyRemoved++;
                continue;
            }

            staticPaths.Add(path);
        }

        if (recordingOnlyRemoved > 0)
        {
            Logger.LogTrace("Ignored {0} game paths when clearing transients", recordingOnlyRemoved);
        }

        var reloadSemiTransient = false;
        List<string> removedSemiTransientPaths = [];
        var playerConfig = PlayerConfig;
        lock (_transientResourcesLock)
        {
            EnsureCaptureCurrent(objectKind, captureStamp);
            if (TransientResources.TryGetValue(objectKind, out var set))
            {
                foreach (var file in set.Where(staticPaths.Contains))
                {
                    Logger.LogTrace("Removing From Transient: {file}", file);
                }

                var removed = set.RemoveWhere(staticPaths.Contains);
                Logger.LogDebug("Removed {removed} previously existing transient paths", removed);
                if (removed > 0)
                {
                    PublishTransientSnapshotUnsafe();
                }
            }

            lock (_semiTransientResourcesLock)
            {
                EnsureCaptureCurrent(objectKind, captureStamp);
                var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
                if (objectKind is ObjectKind.Player or ObjectKind.MinionOrMount &&
                    semiTransientResources.TryGetValue(objectKind, out var semiset))
                {
                    foreach (var file in semiset.Where(staticPaths.Contains))
                    {
                        Logger.LogTrace("Removing From SemiTransient: {file}", file);
                        removedSemiTransientPaths.Add(file);
                    }

                    var removed = semiset.RemoveWhere(staticPaths.Contains);
                    Logger.LogDebug("Removed {removed} previously existing semi transient paths", removed);
                    reloadSemiTransient = removed > 0;
                    if (reloadSemiTransient)
                    {
                        if (objectKind == ObjectKind.MinionOrMount && _activeMinionOrMountIdentity is { } activeIdentity)
                        {
                            playerConfig.RemoveMinionOrMountPaths(ToPersistentIdentity(activeIdentity),
                                removedSemiTransientPaths);
                        }

                        PublishSemiTransientSnapshotUnsafe();
                    }
                }

                EnsureCaptureCurrent(objectKind, captureStamp);
            }
        }

        if (objectKind != ObjectKind.MinionOrMount)
        {
            foreach (var file in removedSemiTransientPaths)
            {
                playerConfig.RemovePath(file, objectKind);
            }
        }

        if (reloadSemiTransient)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(ClearTransientPaths));
            _configurationService.Save();
        }

        EnsureCaptureCurrent(objectKind, captureStamp);
    }

    protected override void Dispose(bool disposing)
    {
        List<Exception> failures = [];

        void Run(Action action)
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }

        Run(() => base.Dispose(disposing));
        Run(_workTracker.Dispose);
        Interlocked.Exchange(ref _sendTransientCts, null).CancelDispose();

        lock (_transientResourcesLock)
        {
            TransientResources.Clear();
            PublishTransientSnapshotUnsafe();
        }

        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources = null;
            Volatile.Write(ref _semiTransientResourcesSnapshot, new Dictionary<ObjectKind, IReadOnlySet<string>>());
        }

        lock (_recordedTransientsLock)
        {
            _recordedTransients.Clear();
            Volatile.Write(ref _recordedTransientsSnapshot, new HashSet<TransientRecord>());
        }

        GameObjectHandler[] ownedHandlers;
        lock (_ownedHandlerLock)
        {
            ownedHandlers = [.. _ownedHandlers.Values];
            _ownedHandlers.Clear();
        }

        foreach (var handler in ownedHandlers)
        {
            Run(handler.Dispose);
        }

        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.Clear();
            _ownedAddresses.Clear();
            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (failures.Count == 1)
        {
            ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }

        if (failures.Count > 1)
        {
            throw new AggregateException(failures);
        }
    }

    public Task ShutdownAsync()
    {
        return _workTracker.ShutdownAsync();
    }

    private void RefreshPlayerRelatedAddress(GameObjectHandler handler)
    {
        if (!handler.IsPlayerRelated)
            return;

        var previousAddress = nint.Zero;
        var currentAddress = handler.Address;
        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.TryGetValue(handler, out previousAddress);
            if (currentAddress == nint.Zero)
            {
                _playerRelatedAddresses.Remove(handler);
            }
            else
            {
                _playerRelatedAddresses[handler] = currentAddress;
            }

            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (previousAddress != nint.Zero && previousAddress != currentAddress)
        {
            CleanupAbsentObject(handler.ObjectKind);
        }
    }

    private void RemovePlayerRelatedAddress(GameObjectHandler handler)
    {
        if (!handler.IsPlayerRelated)
            return;

        var previousAddress = nint.Zero;
        lock (_trackedAddressLock)
        {
            if (_playerRelatedAddresses.Remove(handler, out previousAddress))
            {
                PublishTrackedAddressSnapshotsUnsafe();
            }
        }

        if (previousAddress != nint.Zero)
        {
            CleanupAbsentObject(handler.ObjectKind);
        }
    }

    private void PublishTrackedAddressSnapshotsUnsafe()
    {
        var cachedAddresses = new Dictionary<nint, ObjectKind>(_playerRelatedAddresses.Count + _ownedAddresses.Count);
        var playerRelatedByAddress = new Dictionary<nint, GameObjectHandler>(_playerRelatedAddresses.Count);

        foreach (var (handler, address) in _playerRelatedAddresses)
        {
            if (address == nint.Zero)
                continue;

            cachedAddresses[address] = handler.ObjectKind;
            playerRelatedByAddress[address] = handler;
        }

        foreach (var (address, objectKind) in _ownedAddresses)
        {
            if (address != nint.Zero)
            {
                cachedAddresses[address] = objectKind;
            }
        }

        Volatile.Write(ref _cachedAddressesSnapshot, cachedAddresses);
        Volatile.Write(ref _playerRelatedByAddressSnapshot, playerRelatedByAddress);
    }

    private void UpdateClassJobCache(GameObjectHandler handler)
    {
        if (!handler.IsPlayerRelated || handler.ObjectKind != ObjectKind.Player)
            return;

        var classJobId = _dalamudUtil.ClassJobId;
        if (_lastClassJobId == classJobId)
            return;

        _lastClassJobId = classJobId;
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (semiTransientResources.TryGetValue(ObjectKind.Pet, out var value))
            {
                value.Clear();
            }

            PlayerConfig.JobSpecificCache.TryGetValue(classJobId, out var jobSpecificData);
            semiTransientResources[ObjectKind.Player] = PlayerConfig.GlobalPersistentCache
                .Concat(jobSpecificData ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            PlayerConfig.JobSpecificPetCache.TryGetValue(classJobId, out var petSpecificData);
            semiTransientResources[ObjectKind.Pet] = new HashSet<string>(
                petSpecificData ?? [],
                StringComparer.OrdinalIgnoreCase);

            PublishSemiTransientSnapshotUnsafe();
        }
    }

    private void CleanupAbsentObject(ObjectKind objectKind)
    {
        lock (_transientResourcesLock)
        {
            if (Volatile.Read(ref _cachedAddressesSnapshot).Any(kvp => kvp.Value == objectKind)
                || !TransientResources.Remove(objectKind, out _))
            {
                return;
            }

            Logger.LogDebug("Object not present anymore: {kind}", objectKind);
            PublishTransientSnapshotUnsafe();
        }
    }

    internal MinionOrMountCaptureStamp? BeginCapture(ObjectKind objectKind, nint address)
    {
        if (objectKind != ObjectKind.MinionOrMount)
        {
            return null;
        }

        return TryActivateMinionOrMountIdentity(address) ??
               throw new InvalidOperationException("The local minion or mount changed before Penumbra capture began");
    }

    internal void EnsureCaptureCurrent(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        if (!IsCaptureCurrent(objectKind, captureStamp))
        {
            throw new InvalidOperationException("The local minion or mount changed during Penumbra capture");
        }
    }

    private bool IsCaptureCurrent(ObjectKind objectKind, MinionOrMountCaptureStamp? captureStamp)
    {
        if (objectKind != ObjectKind.MinionOrMount)
        {
            return true;
        }

        if (captureStamp is not { } stamp ||
            Volatile.Read(ref _minionOrMountGeneration) != stamp.Generation ||
            !_actorObjectService.TryGetLocalMinionOrMount(out var liveAddress, out var liveIdentity) ||
            liveAddress != stamp.Address ||
            liveIdentity != stamp.Identity)
        {
            return false;
        }

        return Volatile.Read(ref _minionOrMountGeneration) == stamp.Generation;
    }

    private MinionOrMountCaptureStamp? TryActivateMinionOrMountIdentity(nint address)
    {
        var configChanged = false;
        var notifyCapture = false;
        var captureGeneration = 0L;
        ActorObjectService.MinionOrMountIdentity identity;
        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                if (!_actorObjectService.TryGetLocalMinionOrMount(out var liveAddress, out identity) ||
                    liveAddress != address)
                {
                    return null;
                }

                var identityChanged = _activeMinionOrMountIdentity != identity;
                var addressChanged = _activeMinionOrMountAddress != address;
                if (!identityChanged && !addressChanged && _semiTransientResources is not null)
                {
                    return new MinionOrMountCaptureStamp(address, identity, Volatile.Read(ref _minionOrMountGeneration));
                }

                var persistentIdentity = ToPersistentIdentity(identity);
                var playerConfig = PlayerConfig;
                configChanged = playerConfig.ReplaceMinionOrMountIdentity(persistentIdentity);
                playerConfig.TryGetMinionOrMountPaths(persistentIdentity, out var persistedPaths);

                if (identityChanged && TransientResources.Remove(ObjectKind.MinionOrMount, out _))
                {
                    PublishTransientSnapshotUnsafe();
                }

                _activeMinionOrMountIdentity = identity;
                _activeMinionOrMountAddress = address;

                var semiTransientResources = EnsureSemiTransientResourcesUnsafe(playerConfig);
                var nextPaths = persistedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var pathsChanged = !semiTransientResources.TryGetValue(ObjectKind.MinionOrMount, out var currentPaths) ||
                                   !currentPaths.SetEquals(nextPaths);
                if (pathsChanged)
                {
                    semiTransientResources[ObjectKind.MinionOrMount] = nextPaths;
                    PublishSemiTransientSnapshotUnsafe();
                    notifyCapture = true;
                }

                if (identityChanged || addressChanged || configChanged || pathsChanged)
                {
                    Interlocked.Increment(ref _minionOrMountGeneration);
                }

                captureGeneration = Volatile.Read(ref _minionOrMountGeneration);
                notifyCapture |= identityChanged || addressChanged || configChanged;
            }
        }

        if (configChanged)
        {
            Logger.LogDebug(
                "Changed MinionOrMount transient identity to {kind}:{dataId}; resetting persisted paths for its native kind",
                identity.ObjectKind, identity.DataId);
            _configurationService.Save();
        }

        if (notifyCapture)
        {
            Mediator.Publish(new TransientResourceChangedMessage(address));
        }

        return new MinionOrMountCaptureStamp(address, identity, captureGeneration);
    }

    private void DeactivateMinionOrMountIdentity(nint address)
    {
        var notifyAddress = nint.Zero;
        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                if (_activeMinionOrMountAddress == nint.Zero ||
                    (address != nint.Zero && _activeMinionOrMountAddress != address))
                {
                    return;
                }

                notifyAddress = _activeMinionOrMountAddress;
                _activeMinionOrMountIdentity = null;
                _activeMinionOrMountAddress = nint.Zero;
                Interlocked.Increment(ref _minionOrMountGeneration);
                if (TransientResources.Remove(ObjectKind.MinionOrMount, out _))
                {
                    PublishTransientSnapshotUnsafe();
                }

                var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
                if (semiTransientResources.Remove(ObjectKind.MinionOrMount, out _))
                {
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
        }

        Mediator.Publish(new TransientResourceChangedMessage(notifyAddress));
    }

    private void ClearRuntimeTransientState()
    {
        Interlocked.Exchange(ref _sendTransientCts, null).CancelDispose();
        Volatile.Write(ref _isTransientRecording, 0);
        RecordTimeRemaining.Value = TimeSpan.Zero;
        _lastClassJobId = uint.MaxValue;

        lock (_transientResourcesLock)
        {
            lock (_semiTransientResourcesLock)
            {
                TransientResources.Clear();
                PublishTransientSnapshotUnsafe();
                _activeMinionOrMountIdentity = null;
                _activeMinionOrMountAddress = nint.Zero;
                Interlocked.Increment(ref _minionOrMountGeneration);
                _semiTransientResources = null;
                Volatile.Write(ref _semiTransientResourcesSnapshot, new Dictionary<ObjectKind, IReadOnlySet<string>>());
            }
        }

        lock (_recordedTransientsLock)
        {
            _recordedTransients.Clear();
            PublishRecordedTransientsSnapshotUnsafe();
        }
    }

    public void RebuildSemiTransientResources()
    {
        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources = null;
            if (_activeMinionOrMountIdentity is not null)
            {
                Interlocked.Increment(ref _minionOrMountGeneration);
            }
            PublishSemiTransientSnapshotUnsafe();
        }
    }

    private static List<string> AddSemiTransientResourcesUnsafe(
        ConcurrentDictionary<ObjectKind, HashSet<string>> resourcesByKind,
        ObjectKind objectKind,
        IReadOnlyList<string> gamePaths)
    {
        if (gamePaths.Count == 0)
        {
            return [];
        }

        if (!resourcesByKind.TryGetValue(objectKind, out var resources))
        {
            resourcesByKind[objectKind] = resources = new(StringComparer.OrdinalIgnoreCase);
        }

        List<string> newlyAdded = [];
        foreach (var gamePath in gamePaths)
        {
            if (resources.Add(gamePath))
            {
                newlyAdded.Add(gamePath);
            }
        }

        return newlyAdded;
    }

    private bool TryGetCachedObjectAddress(ObjectKind objectKind, out nint address)
    {
        foreach (var kvp in Volatile.Read(ref _cachedAddressesSnapshot))
        {
            if (kvp.Value != objectKind)
            {
                continue;
            }

            address = kvp.Key;
            return true;
        }

        address = nint.Zero;
        return false;
    }

    private void HandleOwnedObjectTracked(OwnedObjectTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        if (!_actorObjectService.IsLocalOwnerEntity(msg.OwnerEntityId))
            return;

        if (!_actorObjectService.TryResolveDescriptorByAddress(msg.Address, out var descriptor))
            return;

        if (descriptor.IsInGpose)
            return;

        var ownedKind = msg.OwnedKind;

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("ActorObject tracked: {kind} addr={address:X} name={name}", ownedKind, descriptor.Address, descriptor.Name);
        }

        lock (_trackedAddressLock)
        {
            _ownedAddresses[descriptor.Address] = ownedKind;
            PublishTrackedAddressSnapshotsUnsafe();
        }

        if (ownedKind == ObjectKind.MinionOrMount)
        {
            _ = TryActivateMinionOrMountIdentity(descriptor.Address);
        }

        if (ownedKind == ObjectKind.Player)
            return;

        lock (_ownedHandlerLock)
        {
            if (_ownedHandlers.ContainsKey(descriptor.Address))
                return;
        }

        _workTracker.TryRun(token => CreateOwnedHandlerAsync(descriptor, ownedKind, token), out _);
    }

    private void HandleOwnedObjectUntracked(OwnedObjectUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        var removedKind = (ObjectKind?)null;
        lock (_trackedAddressLock)
        {
            if (_ownedAddresses.TryGetValue(msg.Address, out var objectKind) && objectKind == msg.OwnedKind)
            {
                removedKind = objectKind;
                _ownedAddresses.Remove(msg.Address);
                PublishTrackedAddressSnapshotsUnsafe();
            }
        }

        if (removedKind is { } kind)
        {
            CleanupAbsentObject(kind);
            if (kind == ObjectKind.MinionOrMount)
            {
                DeactivateMinionOrMountIdentity(msg.Address);
            }
        }

        GameObjectHandler? handler;
        lock (_ownedHandlerLock)
        {
            _ownedHandlers.Remove(msg.Address, out handler);
        }

        handler?.Dispose();
    }

    private async Task CreateOwnedHandlerAsync(ActorObjectService.ActorDescriptor descriptor, ObjectKind kind,
        CancellationToken cancellationToken)
    {
        GameObjectHandler? handler = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            handler = await _gameObjectHandlerFactory.CreateAsync(kind, () => descriptor.Address, true, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (handler.Address == IntPtr.Zero)
            {
                return;
            }

            lock (_ownedHandlerLock)
            {
                if (!IsCurrentOwnedDescriptor(descriptor, kind))
                {
                    Logger.LogDebug("ActorObject handler discarded (stale): addr={address:X}", descriptor.Address);
                    return;
                }

                if (!_ownedHandlers.TryAdd(descriptor.Address, handler))
                {
                    return;
                }

                handler = null;
            }

            Logger.LogDebug("ActorObject handler created: {kind} addr={address:X}", kind, descriptor.Address);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "Failed to create owned handler for {kind} at {address:X}", kind, descriptor.Address);
        }
        finally
        {
            handler?.Dispose();
        }
    }

    private bool IsCurrentOwnedDescriptor(ActorObjectService.ActorDescriptor expected, ObjectKind kind)
    {
        if (!_actorObjectService.TryGetTrackedDescriptor(expected.Address, out var current))
            return false;

        return current.ObjectIndex == expected.ObjectIndex
            && current.ObjectKind == expected.ObjectKind
            && current.OwnedKind == kind
            && current.OwnerEntityId == expected.OwnerEntityId;
    }

    private static string NormalizeGamePath(string path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        return path.Replace("\\", "/", StringComparison.Ordinal).ToLowerInvariant();
    }

    private static TransientConfig.MinionOrMountIdentity ToPersistentIdentity(
        ActorObjectService.MinionOrMountIdentity identity)
    {
        return new TransientConfig.MinionOrMountIdentity((byte)identity.ObjectKind, identity.DataId);
    }

    private void Manager_PenumbraResourceLoadEvent(PenumbraResourceLoadMessage msg)
    {
        var gamePath = NormalizeGamePath(msg.GamePath);
        var gameObjectAddress = msg.GameObject;
        var filePath = msg.FilePath;

        // replace individual mtrl stuff
        if (filePath.StartsWith("|", StringComparison.OrdinalIgnoreCase))
        {
            filePath = filePath.Split("|")[2];
        }
        filePath = NormalizeGamePath(filePath);

        // ignore files that are the same
        var replacedGamePath = gamePath;
        if (string.Equals(filePath, replacedGamePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // ignore files not belonging to anything player related
        var cachedAddresses = Volatile.Read(ref _cachedAddressesSnapshot);
        if (!cachedAddresses.TryGetValue(gameObjectAddress, out var objectKind))
        {
            return;
        }

        MinionOrMountCaptureStamp? captureStamp = null;
        if (objectKind == ObjectKind.MinionOrMount)
        {
            captureStamp = TryActivateMinionOrMountIdentity(gameObjectAddress);
            if (captureStamp is null)
            {
                return;
            }
        }

        if (objectKind == ObjectKind.Pet
            && TransientConfig.TransientPlayerConfig.IsHumanCommonEmotePapPath(replacedGamePath)
            && TryGetCachedObjectAddress(ObjectKind.Player, out var playerAddress))
        {
            Logger.LogDebug("Moved human common emote transient {path} from Pet to Player", replacedGamePath);
            objectKind = ObjectKind.Player;
            gameObjectAddress = playerAddress;
        }

        // ^ all of the code above is just to sanitize the data

        var isManagedTransientType = _handledFileTypes.Any(type => gamePath.EndsWith(type, StringComparison.OrdinalIgnoreCase));
        var isRecordingObservedType = IsTransientRecording
            && _handledRecordingFileTypes.Any(type => gamePath.EndsWith(type, StringComparison.OrdinalIgnoreCase));

        Mediator.Publish(new TrackedModResourceObservedMessage(objectKind, replacedGamePath, filePath, isManagedTransientType));

        if (!isManagedTransientType && !isRecordingObservedType)
        {
            return;
        }

        Volatile.Read(ref _playerRelatedByAddressSnapshot).TryGetValue(gameObjectAddress, out var owner);
        bool semiTransientContains;
        bool transientContains;
        bool isAdded = false;
        lock (_transientResourcesLock)
        {
            if (!IsCaptureCurrent(objectKind, captureStamp))
            {
                return;
            }

            semiTransientContains = HasSemiTransientResource(objectKind, replacedGamePath);
            var transientResources = GetOrCreateTransientResourceSetUnsafe(objectKind);
            transientContains = transientResources.Contains(replacedGamePath);
            if (!transientContains && !semiTransientContains && !IsTransientRecording)
            {
                isAdded = transientResources.Add(replacedGamePath);
                if (isAdded)
                {
                    PublishTransientSnapshotUnsafe();
                }
            }
        }

        var alreadyTransient = transientContains || semiTransientContains;
        if (transientContains || semiTransientContains)
        {
            if (!IsTransientRecording)
                Logger.LogTrace("Not adding {replacedPath} => {filePath}, Reason: Transient: {contains}, SemiTransient: {contains2}", replacedGamePath, filePath,
                    transientContains, semiTransientContains);
        }
        else
        {
            if (!IsTransientRecording && isAdded)
            {
                Logger.LogDebug("Adding {replacedGamePath} for {gameObject} ({filePath})", replacedGamePath, owner?.ToString() ?? gameObjectAddress.ToString("X"), filePath);
                SendTransients(gameObjectAddress, objectKind);
            }
        }

        if (owner != null && IsTransientRecording)
        {
            lock (_recordedTransientsLock)
            {
                _recordedTransients.Add(
                    new TransientRecord(owner, replacedGamePath, filePath, alreadyTransient, captureStamp)
                    {
                        AddTransient = !alreadyTransient
                    });
                PublishRecordedTransientsSnapshotUnsafe();
            }
        }
    }

    private void SendTransients(nint gameObject, ObjectKind objectKind)
    {
        if (_workTracker.IsClosed)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        var debounceToken = cancellation.Token;
        Interlocked.Exchange(ref _sendTransientCts, cancellation).CancelDispose();
        if (!_workTracker.TryRun(async token =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    lock (_transientResourcesLock)
                    {
                        if (HasTransientResourcesUnsafe(objectKind))
                        {
                            Logger.LogTrace("Sending Transients for {kind}", objectKind);
                            Mediator.Publish(new TransientResourceChangedMessage(gameObject));
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }, debounceToken, out _))
        {
            Interlocked.CompareExchange(ref _sendTransientCts, null, cancellation);
            cancellation.CancelDispose();
        }
    }

    public void StartRecording(CancellationToken token)
    {
        if (_workTracker.IsClosed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _isTransientRecording, 1, 0) != 0)
        {
            return;
        }

        lock (_recordedTransientsLock)
        {
            _recordedTransients.Clear();
            PublishRecordedTransientsSnapshotUnsafe();
        }

        RecordTimeRemaining.Value = TimeSpan.FromSeconds(150);
        if (!_workTracker.TryRun(RunRecordingAsync, token, out _))
        {
            Volatile.Write(ref _isTransientRecording, 0);
        }
    }

    private async Task RunRecordingAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (RecordTimeRemaining.Value > TimeSpan.Zero)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                RecordTimeRemaining.Value = RecordTimeRemaining.Value.Subtract(TimeSpan.FromSeconds(1));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            Volatile.Write(ref _isTransientRecording, 0);
        }
    }

    public async Task WaitForRecording(CancellationToken token)
    {
        while (IsTransientRecording)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
        }
    }

    internal void SaveRecording()
    {
        List<TransientRecord> recordedTransients;
        lock (_recordedTransientsLock)
        {
            recordedTransients = [.. _recordedTransients];
            _recordedTransients.Clear();
            PublishRecordedTransientsSnapshotUnsafe();
        }

        HashSet<nint> addedTransients = [];
        lock (_transientResourcesLock)
        {
            foreach (var item in recordedTransients)
            {
                if (!item.AddTransient || item.AlreadyTransient) continue;
                if (!IsCaptureCurrent(item.Owner.ObjectKind, item.CaptureStamp))
                {
                    Logger.LogDebug("Ignoring recorded transient for a minion or mount that is no longer active: {gamePath}",
                        item.GamePath);
                    continue;
                }

                var transient = GetOrCreateTransientResourceSetUnsafe(item.Owner.ObjectKind);

                Logger.LogTrace("Adding recorded: {gamePath} => {filePath}", item.GamePath, item.FilePath);

                if (transient.Add(item.GamePath))
                {
                    addedTransients.Add(item.CaptureStamp?.Address ?? item.Owner.Address);
                }
            }

            if (addedTransients.Count > 0)
            {
                PublishTransientSnapshotUnsafe();
            }
        }

        foreach (var item in addedTransients)
        {
            Mediator.Publish(new TransientResourceChangedMessage(item));
        }
    }

    internal void SetRecordedTransientSelection(TransientRecord record, bool addTransient)
    {
        lock (_recordedTransientsLock)
        {
            foreach (var existingRecord in _recordedTransients)
            {
                if (!existingRecord.Equals(record))
                {
                    continue;
                }

                existingRecord.AddTransient = addTransient;
                PublishRecordedTransientsSnapshotUnsafe();
                break;
            }
        }
    }

    private readonly HashSet<TransientRecord> _recordedTransients = [];

    internal IReadOnlySet<TransientRecord> RecordedTransients
    {
        get
        {
            return Volatile.Read(ref _recordedTransientsSnapshot);
        }
    }

    public ValueProgress<TimeSpan> RecordTimeRemaining { get; } = new();
    private CancellationTokenSource? _sendTransientCts;

    internal record TransientRecord(
        GameObjectHandler Owner,
        string GamePath,
        string FilePath,
        bool AlreadyTransient,
        MinionOrMountCaptureStamp? CaptureStamp)
    {
        public bool AddTransient { get; set; }
    }

    private void PublishSemiTransientSnapshotUnsafe()
    {
        var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
        Volatile.Write(
            ref _semiTransientResourcesSnapshot,
            semiTransientResources.ToDictionary(
                static kvp => kvp.Key,
                static kvp => (IReadOnlySet<string>)new HashSet<string>(kvp.Value, StringComparer.OrdinalIgnoreCase)));
    }

    private void PublishTransientSnapshotUnsafe()
    {
        Volatile.Write(
            ref _transientResourcesSnapshot,
            TransientResources.ToDictionary(
                static kvp => kvp.Key,
                static kvp => (IReadOnlySet<string>)new HashSet<string>(kvp.Value, StringComparer.OrdinalIgnoreCase)));
    }

    private void PublishRecordedTransientsSnapshotUnsafe()
    {
        Volatile.Write(
            ref _recordedTransientsSnapshot,
            _recordedTransients
                .Select(static record => record with { AddTransient = record.AddTransient })
                .ToHashSet());
    }

    private ConcurrentDictionary<ObjectKind, HashSet<string>> EnsureSemiTransientResourcesUnsafe(
        TransientConfig.TransientPlayerConfig? playerConfig = null)
    {
        if (_semiTransientResources != null)
        {
            return _semiTransientResources;
        }

        playerConfig ??= PlayerConfig;
        _semiTransientResources = new();
        playerConfig.JobSpecificCache.TryGetValue(_dalamudUtil.ClassJobId, out var jobSpecificData);
        _semiTransientResources[ObjectKind.Player] = playerConfig.GlobalPersistentCache.Concat(jobSpecificData ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        playerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petSpecificData);
        _semiTransientResources[ObjectKind.Pet] = new HashSet<string>(
            petSpecificData ?? [],
            StringComparer.OrdinalIgnoreCase);
        if (_activeMinionOrMountIdentity is { } activeIdentity &&
            playerConfig.TryGetMinionOrMountPaths(ToPersistentIdentity(activeIdentity), out var minionOrMountPaths))
        {
            _semiTransientResources[ObjectKind.MinionOrMount] = new HashSet<string>(
                minionOrMountPaths, StringComparer.OrdinalIgnoreCase);
        }

        return _semiTransientResources;
    }

    private HashSet<string> GetOrCreateTransientResourceSetUnsafe(ObjectKind objectKind)
    {
        if (!TransientResources.TryGetValue(objectKind, out var transientResources))
        {
            transientResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            TransientResources[objectKind] = transientResources;
        }

        return transientResources;
    }

    private bool HasSemiTransientResource(ObjectKind objectKind, string path)
        => Volatile.Read(ref _semiTransientResourcesSnapshot).TryGetValue(objectKind, out var resources)
           && resources.Contains(path);

    private bool HasTransientResourcesUnsafe(ObjectKind objectKind)
        => TransientResources.TryGetValue(objectKind, out var transientResources)
           && transientResources.Count > 0;
}
