using LightlessSync.API.Data.Enum;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.FileCache;

public sealed class TransientResourceManager : DisposableMediatorSubscriberBase
{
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
    private readonly Lock _sendTransientLock = new();
    private readonly Dictionary<nint, GameObjectHandler> _ownedHandlers = new();
    private IReadOnlyDictionary<nint, GameObjectHandler> _playerRelatedByAddressSnapshot = new Dictionary<nint, GameObjectHandler>();
    private IReadOnlyDictionary<nint, ObjectKind> _cachedAddressesSnapshot = new Dictionary<nint, ObjectKind>();
    private IReadOnlyDictionary<ObjectKind, IReadOnlySet<string>> _semiTransientResourcesSnapshot = new Dictionary<ObjectKind, IReadOnlySet<string>>();
    private IReadOnlyDictionary<ObjectKind, IReadOnlySet<string>> _transientResourcesSnapshot = new Dictionary<ObjectKind, IReadOnlySet<string>>();
    private IReadOnlySet<TransientRecord> _recordedTransientsSnapshot = new HashSet<TransientRecord>();
    private ConcurrentDictionary<ObjectKind, HashSet<string>>? _semiTransientResources = null;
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

        foreach (var descriptor in _actorObjectService.OwnedDescriptors)
        {
            if (descriptor.OwnedKind is ObjectKind ownedKind)
            {
                _ = _dalamudUtil.RunOnFrameworkThread(() =>
                    HandleOwnedObjectTracked(new OwnedObjectTrackedMessage(descriptor.Address, ownedKind, descriptor.OwnerEntityId)));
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

    public void CleanUpSemiTransientResources(ObjectKind objectKind, List<FileReplacement>? fileReplacement = null)
    {
        if (fileReplacement == null)
        {
            lock (_semiTransientResourcesLock)
            {
                var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
                if (semiTransientResources.TryGetValue(objectKind, out var value))
                {
                    value.Clear();
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
            return;
        }

        List<string> removedGamePaths = [];
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (!semiTransientResources.TryGetValue(objectKind, out var value))
            {
                return;
            }

            foreach (var replacement in fileReplacement.Where(p => !p.HasFileReplacement).SelectMany(p => p.GamePaths).ToList())
            {
                if (value.Remove(replacement))
                {
                    removedGamePaths.Add(replacement);
                }
            }

            if (removedGamePaths.Count > 0)
            {
                PublishSemiTransientSnapshotUnsafe();
            }
        }

        var removedPaths = 0;
        foreach (var replacement in removedGamePaths)
        {
            removedPaths += PlayerConfig.RemovePath(replacement, objectKind);
        }

        if (removedPaths > 0)
        {
            Logger.LogTrace("Removed {amount} of SemiTransient paths during CleanUp, Saving from {name}", removedPaths, nameof(CleanUpSemiTransientResources));
            // force reload semi transient resources
            _configurationService.Save();
        }
    }

    public HashSet<string> GetSemiTransientResources(ObjectKind objectKind)
    {
        var snapshot = Volatile.Read(ref _semiTransientResourcesSnapshot);
        return snapshot.TryGetValue(objectKind, out var result)
            ? new HashSet<string>(result, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

    public void PersistTransientResources(ObjectKind objectKind)
    {
        List<string> transientResources;
        lock (_transientResourcesLock)
        {
            if (!TransientResources.TryGetValue(objectKind, out var resources)
                || resources.Count == 0)
            {
                return;
            }

            transientResources = resources.ToList();
            TransientResources[objectKind] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PublishTransientSnapshotUnsafe();
        }

        List<string> playerEmoteResources = [];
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
        List<string> newlyAddedGamePaths;
        List<string> newlyAddedPlayerEmotePaths;
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResourcesByKind = EnsureSemiTransientResourcesUnsafe();
            newlyAddedGamePaths = AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, objectKind, transientResources);
            newlyAddedPlayerEmotePaths = AddSemiTransientResourcesUnsafe(semiTransientResourcesByKind, ObjectKind.Player, playerEmoteResources);

            if (newlyAddedGamePaths.Count != 0 || newlyAddedPlayerEmotePaths.Count != 0)
            {
                PublishSemiTransientSnapshotUnsafe();
            }
        }

        bool saveConfig = false;
        if (objectKind == ObjectKind.Player && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;
            foreach (var item in newlyAddedGamePaths.Where(f => !string.IsNullOrEmpty(f)))
            {
                PlayerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
            }
        }
        else if (objectKind == ObjectKind.Pet && newlyAddedGamePaths.Count != 0)
        {
            saveConfig = true;

            if (!PlayerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petPerma))
            {
                PlayerConfig.JobSpecificPetCache[_dalamudUtil.ClassJobId] = petPerma = [];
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
                PlayerConfig.AddOrElevate(_dalamudUtil.ClassJobId, item);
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

    internal void ClearTransientPaths(ObjectKind objectKind, List<string> list)
    {
        // ignore all recording only datatypes
        int recordingOnlyRemoved = list.RemoveAll(entry =>
            _handledRecordingFileTypes.Any(ext => entry.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            || (objectKind == ObjectKind.Pet && entry.EndsWith("sklb", StringComparison.OrdinalIgnoreCase)));
        if (recordingOnlyRemoved > 0)
        {
            Logger.LogTrace("Ignored {0} game paths when clearing transients", recordingOnlyRemoved);
        }

        lock (_transientResourcesLock)
        {
            if (TransientResources.TryGetValue(objectKind, out var set))
            {
                foreach (var file in set.Where(p => list.Contains(p, StringComparer.OrdinalIgnoreCase)))
                {
                    Logger.LogTrace("Removing From Transient: {file}", file);
                }

                int removed = set.RemoveWhere(p => list.Contains(p, StringComparer.OrdinalIgnoreCase));
                Logger.LogDebug("Removed {removed} previously existing transient paths", removed);
                if (removed > 0)
                {
                    PublishTransientSnapshotUnsafe();
                }
            }
        }

        bool reloadSemiTransient = false;
        List<string> removedSemiTransientPaths = [];
        lock (_semiTransientResourcesLock)
        {
            var semiTransientResources = EnsureSemiTransientResourcesUnsafe();
            if (objectKind == ObjectKind.Player && semiTransientResources.TryGetValue(objectKind, out var semiset))
            {
                foreach (var file in semiset.Where(p => list.Contains(p, StringComparer.OrdinalIgnoreCase)))
                {
                    Logger.LogTrace("Removing From SemiTransient: {file}", file);
                    removedSemiTransientPaths.Add(file);
                }

                int removed = semiset.RemoveWhere(p => list.Contains(p, StringComparer.OrdinalIgnoreCase));
                Logger.LogDebug("Removed {removed} previously existing semi transient paths", removed);
                reloadSemiTransient = removed > 0;
                if (reloadSemiTransient)
                {
                    _semiTransientResources = null;
                    PublishSemiTransientSnapshotUnsafe();
                }
            }
        }

        foreach (var file in removedSemiTransientPaths)
        {
            PlayerConfig.RemovePath(file, objectKind);
        }

        if (reloadSemiTransient)
        {
            Logger.LogTrace("Saving transient.json from {method}", nameof(ClearTransientPaths));
            _configurationService.Save();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        lock (_sendTransientLock)
        {
            try
            {
                _sendTransientCts.Cancel();
                _sendTransientCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // ignore dispose race
            }
        }

        lock (_transientResourcesLock)
        {
            TransientResources.Clear();
            PublishTransientSnapshotUnsafe();
        }

        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources?.Clear();
            _semiTransientResources = null;
            Volatile.Write(ref _semiTransientResourcesSnapshot, new Dictionary<ObjectKind, IReadOnlySet<string>>());
        }

        lock (_recordedTransientsLock)
        {
            _recordedTransients.Clear();
            Volatile.Write(ref _recordedTransientsSnapshot, new HashSet<TransientRecord>());
        }

        lock (_ownedHandlerLock)
        {
            foreach (var handler in _ownedHandlers.Values)
            {
                handler.Dispose();
            }
            _ownedHandlers.Clear();
        }

        lock (_trackedAddressLock)
        {
            _playerRelatedAddresses.Clear();
            _ownedAddresses.Clear();
            PublishTrackedAddressSnapshotsUnsafe();
        }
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

    public void RebuildSemiTransientResources()
    {
        lock (_semiTransientResourcesLock)
        {
            _semiTransientResources = null;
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

        if (ownedKind == ObjectKind.Player)
            return;

        lock (_ownedHandlerLock)
        {
            if (_ownedHandlers.ContainsKey(descriptor.Address))
                return;

            _ = CreateOwnedHandlerAsync(descriptor, ownedKind);
        }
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
        }

        lock (_ownedHandlerLock)
        {
            if (_ownedHandlers.Remove(msg.Address, out var handler))
            {
                handler.Dispose();
            }
        }
    }

    private async Task CreateOwnedHandlerAsync(ActorObjectService.ActorDescriptor descriptor, ObjectKind kind)
    {
        try
        {
            var handler = await _gameObjectHandlerFactory.CreateAsync(
                kind,
                () =>
                {
                    return descriptor.Address;
                },
                true).ConfigureAwait(false);

            if (handler.Address == IntPtr.Zero)
            {
                handler.Dispose();
                return;
            }

            lock (_ownedHandlerLock)
            {
                if (!IsCurrentOwnedDescriptor(descriptor, kind))
                {
                    Logger.LogDebug("ActorObject handler discarded (stale): addr={address:X}", descriptor.Address);
                    handler.Dispose();
                    return;
                }

                if (_ownedHandlers.ContainsKey(descriptor.Address))
                {
                    handler.Dispose();
                    return;
                }

                _ownedHandlers[descriptor.Address] = handler;
            }

            Logger.LogDebug("ActorObject handler created: {kind} addr={address:X}", kind, descriptor.Address);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to create owned handler for {kind} at {address:X}", kind, descriptor.Address);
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
        var semiTransientContains = HasSemiTransientResource(objectKind, replacedGamePath);
        bool transientContains;
        bool isAdded = false;
        lock (_transientResourcesLock)
        {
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
                _recordedTransients.Add(new TransientRecord(owner, replacedGamePath, filePath, alreadyTransient) { AddTransient = !alreadyTransient });
                PublishRecordedTransientsSnapshotUnsafe();
            }
        }
    }

    private void SendTransients(nint gameObject, ObjectKind objectKind)
    {
        CancellationToken token;
        lock (_sendTransientLock)
        {
            try
            {
                _sendTransientCts.Cancel();
                _sendTransientCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
                // ignore dispose race
            }

            _sendTransientCts = new CancellationTokenSource();
            token = _sendTransientCts.Token;
        }

        _ = Task.Run(async () =>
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
            catch (OperationCanceledException)
            {
                // probably when the transient debounce is cancelled
            }
        });
    }

    public void StartRecording(CancellationToken token)
    {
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
        _ = Task.Run(async () =>
        {
            try
            {
                while (RecordTimeRemaining.Value > TimeSpan.Zero && !token.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    RecordTimeRemaining.Value = RecordTimeRemaining.Value.Subtract(TimeSpan.FromSeconds(1));
                }
            }
            finally
            {
                Volatile.Write(ref _isTransientRecording, 0);
            }
        });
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
                var transient = GetOrCreateTransientResourceSetUnsafe(item.Owner.ObjectKind);

                Logger.LogTrace("Adding recorded: {gamePath} => {filePath}", item.GamePath, item.FilePath);

                transient.Add(item.GamePath);
                addedTransients.Add(item.Owner.Address);
            }

            if (recordedTransients.Count > 0)
            {
                PublishTransientSnapshotUnsafe();
            }
        }

        foreach (var item in addedTransients)
        {
            Mediator.Publish(new TransientResourceChangedMessage(item));
        }
    }

    public void SetRecordedTransientSelection(TransientRecord record, bool addTransient)
    {
        ArgumentNullException.ThrowIfNull(record);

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
    public IReadOnlySet<TransientRecord> RecordedTransients
    {
        get
        {
            return Volatile.Read(ref _recordedTransientsSnapshot);
        }
    }

    public ValueProgress<TimeSpan> RecordTimeRemaining { get; } = new();
    private CancellationTokenSource _sendTransientCts = new();

    public record TransientRecord(GameObjectHandler Owner, string GamePath, string FilePath, bool AlreadyTransient)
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

    private ConcurrentDictionary<ObjectKind, HashSet<string>> EnsureSemiTransientResourcesUnsafe()
    {
        if (_semiTransientResources != null)
        {
            return _semiTransientResources;
        }

        _semiTransientResources = new();
        PlayerConfig.JobSpecificCache.TryGetValue(_dalamudUtil.ClassJobId, out var jobSpecificData);
        _semiTransientResources[ObjectKind.Player] = PlayerConfig.GlobalPersistentCache.Concat(jobSpecificData ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        PlayerConfig.JobSpecificPetCache.TryGetValue(_dalamudUtil.ClassJobId, out var petSpecificData);
        _semiTransientResources[ObjectKind.Pet] = new HashSet<string>(
            petSpecificData ?? [],
            StringComparer.OrdinalIgnoreCase);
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
