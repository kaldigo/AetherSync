using System.Collections.Concurrent;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using System.Runtime.InteropServices;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using BattleNpcSubKind = FFXIVClientStructs.FFXIV.Client.Game.Object.BattleNpcSubKind;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.Services.ActorTracking;

public sealed class ActorObjectService : IHostedService, IDisposable, IMediatorSubscriber
{
    public readonly record struct ActorDescriptor(
        string Name,
        string HashedContentId,
        nint Address,
        ushort ObjectIndex,
        bool IsLocalPlayer,
        bool IsInGpose,
        DalamudObjectKind ObjectKind,
        LightlessObjectKind? OwnedKind,
        uint OwnerEntityId);

    private readonly ILogger<ActorObjectService> _logger;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _interop;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly LightlessMediator _mediator;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly DrawObjectTrackingService _drawObjectTracking;

    private readonly ConcurrentDictionary<nint, ActorDescriptor> _activePlayers = new();
    private readonly ConcurrentDictionary<nint, ActorDescriptor> _gposePlayers = new();
    private readonly ConcurrentDictionary<string, nint> _playersByHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<nint, byte> _pendingHashBackfill = new();
    private IReadOnlyDictionary<string, ActorDescriptor> _visiblePlayersByHash = new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);
    private int _visibilityGeneration;
    private readonly ConcurrentDictionary<nint, byte> _renderedPlayers = new();
    private readonly ConcurrentDictionary<nint, byte> _renderedCompanions = new();
    private ActorSnapshot _snapshot = ActorSnapshot.Empty;
    private GposeSnapshot _gposeSnapshot = GposeSnapshot.Empty;

    private Hook<Character.Delegates.OnInitialize>? _onInitializeHook;
    private Hook<Character.Delegates.Terminate>? _onTerminateHook;
    private Hook<Character.Delegates.Dtor>? _onDestructorHook;
    private Hook<Companion.Delegates.OnInitialize>? _onCompanionInitializeHook;
    private Hook<Companion.Delegates.Terminate>? _onCompanionTerminateHook;

    private bool _hooksActive;

    public ActorObjectService(
        ILogger<ActorObjectService> logger,
        IFramework framework,
        IGameInteropProvider interop,
        IClientState clientState,
        ICondition condition,
        LightlessMediator mediator,
        PerformanceCollectorService performanceCollector,
        DrawObjectTrackingService drawObjectTracking)
    {
        _logger = logger;
        _framework = framework;
        _interop = interop;
        _clientState = clientState;
        _condition = condition;
        _mediator = mediator;
        _performanceCollector = performanceCollector;
        _drawObjectTracking = drawObjectTracking;

        _mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearTrackingState());
        _mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
            _performanceCollector.LogPerformance(this, $"DelayedFrameworkUpdate", RefreshVisibilitySnapshot));
        _mediator.Subscribe<GposeStartMessage>(this, _ => RefreshTrackedActors());
        _mediator.Subscribe<GposeEndMessage>(this, _ => ClearGposeTracking());
        _mediator.Subscribe<DrawObjectLinkedMessage>(this, HandleDrawObjectLinked);
        _mediator.Subscribe<DrawObjectUnlinkedMessage>(this, HandleDrawObjectUnlinked);
    }

    private bool IsZoning => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    private ActorSnapshot Snapshot => Volatile.Read(ref _snapshot);
    private GposeSnapshot CurrentGposeSnapshot => Volatile.Read(ref _gposeSnapshot);

    public IReadOnlyList<nint> PlayerAddresses => Snapshot.PlayerAddresses;

    public IEnumerable<ActorDescriptor> ObjectDescriptors => _activePlayers.Values;
    public IReadOnlyList<ActorDescriptor> PlayerDescriptors => Snapshot.PlayerDescriptors;
    public IReadOnlyList<ActorDescriptor> OwnedDescriptors => Snapshot.OwnedDescriptors;
    public IReadOnlyList<ActorDescriptor> GposeDescriptors => CurrentGposeSnapshot.GposeDescriptors;
    public LightlessMediator Mediator => _mediator;
    public int VisibilityGeneration => Volatile.Read(ref _visibilityGeneration);
    public IReadOnlyDictionary<string, ActorDescriptor> VisiblePlayersByHash => Volatile.Read(ref _visiblePlayersByHash);
    public readonly record struct TrackingStats(
        int Active,
        int Players,
        int Gpose,
        int Visible,
        int Hashes,
        int PendingHash,
        int RenderedPlayers,
        int RenderedCompanions,
        bool HooksActive,
        bool IsGpose);

    public TrackingStats GetTrackingStatsSnapshot()
    {
        var snapshot = Snapshot;
        var gposeSnapshot = CurrentGposeSnapshot;
        var visible = VisiblePlayersByHash;
        return new TrackingStats(
            _activePlayers.Count,
            snapshot.PlayerDescriptors.Count,
            gposeSnapshot.GposeDescriptors.Count,
            visible.Count,
            _playersByHash.Count,
            _pendingHashBackfill.Count,
            _renderedPlayers.Count,
            _renderedCompanions.Count,
            _hooksActive,
            _clientState.IsGPosing);
    }

    public bool TryGetTrackedDescriptor(nint address, out ActorDescriptor descriptor)
    {
        if (_activePlayers.TryGetValue(address, out descriptor))
            return true;
        if (_gposePlayers.TryGetValue(address, out descriptor))
            return true;

        descriptor = default;
        return false;
    }

    public bool TryGetTrackedActorByHash(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        if (_framework.IsInFrameworkUpdateThread)
            return TryGetTrackedActorByHashInternal(hash, out descriptor);

        var resolved = _framework.RunOnFrameworkThread(() =>
        {
            var success = TryGetTrackedActorByHashInternal(hash, out var candidate);
            return (success, candidate);
        }).GetAwaiter().GetResult();

        descriptor = resolved.candidate;
        return resolved.success;
    }

    public bool TryGetVisibleActorByHash(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        return VisiblePlayersByHash.TryGetValue(hash, out descriptor);
    }

    public bool TryGetValidatedActorByHash(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        if (_framework.IsInFrameworkUpdateThread)
        {
            return TryFindActorByHashInternal(hash, out descriptor);
        }

        var resolved = _framework.RunOnFrameworkThread(() =>
        {
            var success = TryFindActorByHashInternal(hash, out var candidate);
            return (success, candidate);
        }).GetAwaiter().GetResult();

        descriptor = resolved.candidate;
        return resolved.success;
    }

    public bool HooksActive => _hooksActive;
    public IReadOnlyList<nint> RenderedPlayerAddresses => Snapshot.OwnedObjects.RenderedPlayers;
    public IReadOnlyList<nint> RenderedCompanionAddresses => Snapshot.OwnedObjects.RenderedCompanions;
    public IReadOnlyList<nint> OwnedObjectAddresses => Snapshot.OwnedObjects.OwnedAddresses;
    public IReadOnlyDictionary<nint, LightlessObjectKind> OwnedObjects => Snapshot.OwnedObjects.Map;
    public nint LocalPlayerAddress => Snapshot.OwnedObjects.LocalPlayer;
    public nint LocalPetAddress => Snapshot.OwnedObjects.LocalPet;
    public nint LocalMinionOrMountAddress => Snapshot.OwnedObjects.LocalMinionOrMount;
    public nint LocalCompanionAddress => Snapshot.OwnedObjects.LocalCompanion;

    public bool TryGetHashedCidFromAddress(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (_framework.IsInFrameworkUpdateThread)
        {
            return TryGetHashedCidFromPointerInternal(address, out hashedCid);
        }

        var resolved = _framework.RunOnFrameworkThread(() =>
        {
            var success = TryGetHashedCidFromPointerInternal(address, out var candidate);
            return (success, candidate);
        }).GetAwaiter().GetResult();

        hashedCid = resolved.candidate;
        return resolved.success;
    }

    private void HandleDrawObjectLinked(DrawObjectLinkedMessage msg)
    {
        if (msg.GameObject == nint.Zero)
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            EnsureTrackedFromDrawLink(msg.GameObject);
            UpdateRenderedState(msg.GameObject, linked: true);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() =>
        {
            EnsureTrackedFromDrawLink(msg.GameObject);
            UpdateRenderedState(msg.GameObject, linked: true);
        });
    }

    private void EnsureTrackedFromDrawLink(nint address)
    {
        if (address == nint.Zero)
            return;

        if (_activePlayers.ContainsKey(address) || _gposePlayers.ContainsKey(address))
            return;

        if (!TryResolveDescriptorByAddressInternal(address, out var descriptor))
            return;

        if (descriptor.ObjectKind != DalamudObjectKind.Player && descriptor.OwnedKind is null)
            return;

        TrackDescriptor(descriptor);
    }

    private void HandleDrawObjectUnlinked(DrawObjectUnlinkedMessage msg)
    {
        if (msg.GameObject == nint.Zero)
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            UpdateRenderedState(msg.GameObject, linked: false);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => UpdateRenderedState(msg.GameObject, linked: false));
    }

    private void UpdateRenderedState(nint address, bool linked)
    {
        if (address == nint.Zero)
            return;

        if (!linked)
        {
            ClearRenderedAddress(address);
            PublishSnapshot();
            return;
        }

        if (TryGetTrackedDescriptor(address, out var descriptor))
        {
            MarkRendered(descriptor);
        }

        PublishSnapshot();
    }

    private void MarkRendered(ActorDescriptor descriptor)
    {
        if (descriptor.ObjectKind == DalamudObjectKind.Player)
        {
            _renderedPlayers[descriptor.Address] = 1;
            _renderedCompanions.TryRemove(descriptor.Address, out _);
            return;
        }

        if (descriptor.ObjectKind == DalamudObjectKind.Companion)
        {
            _renderedCompanions[descriptor.Address] = 1;
            _renderedPlayers.TryRemove(descriptor.Address, out _);
        }
    }

    private void SyncRenderedState(ActorDescriptor descriptor)
    {
        if (_drawObjectTracking.HooksActive && _drawObjectTracking.HasDrawObjectLinked(descriptor.Address))
        {
            MarkRendered(descriptor);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Player)
        {
            _renderedPlayers.TryRemove(descriptor.Address, out _);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Companion)
        {
            _renderedCompanions.TryRemove(descriptor.Address, out _);
        }
    }

    private void ClearRenderedAddress(nint address)
    {
        _renderedPlayers.TryRemove(address, out _);
        _renderedCompanions.TryRemove(address, out _);
    }

    public void AdoptDescriptor(ActorDescriptor descriptor)
    {
        if (descriptor.Address == nint.Zero)
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            TrackDescriptor(descriptor);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => TrackDescriptor(descriptor));
    }

    public bool TryGetOwnedActor(LightlessObjectKind kind, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (!TryGetOwnedObject(kind, out var address))
            return false;
        return TryGetDescriptor(address, out descriptor);
    }

    public bool TryGetOwnedActor(uint ownerEntityId, LightlessObjectKind? kindFilter, out ActorDescriptor descriptor)
    {
        descriptor = default;
        foreach (var candidate in _activePlayers.Values)
        {
            if (candidate.OwnerEntityId != ownerEntityId)
                continue;

            if (kindFilter.HasValue && candidate.OwnedKind != kindFilter)
                continue;

            descriptor = candidate;
            return true;
        }

        return false;
    }

    public bool TryResolveDescriptorByAddress(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
            return false;

        if (_framework.IsInFrameworkUpdateThread)
            return TryResolveDescriptorByAddressInternal(address, out descriptor);

        var resolved = _framework.RunOnFrameworkThread(() =>
        {
            var success = TryResolveDescriptorByAddressInternal(address, out var candidate);
            return (success, candidate);
        }).GetAwaiter().GetResult();

        descriptor = resolved.candidate;
        return resolved.success;
    }

    public bool TryGetOwnedObject(LightlessObjectKind kind, out nint address)
    {
        var ownedSnapshot = Snapshot.OwnedObjects;
        address = kind switch
        {
            LightlessObjectKind.Player => ownedSnapshot.LocalPlayer,
            LightlessObjectKind.Pet => ownedSnapshot.LocalPet,
            LightlessObjectKind.MinionOrMount => ownedSnapshot.LocalMinionOrMount,
            LightlessObjectKind.Companion => ownedSnapshot.LocalCompanion,
            _ => nint.Zero
        };

        return address != nint.Zero;
    }

    public async Task<bool> WaitForFullyLoadedAsync(nint address, CancellationToken cancellationToken = default, int timeOutMs = 30000)
    {
        if (address == nint.Zero)
            throw new ArgumentException("Address cannot be zero.", nameof(address));

        var timeoutAt = timeOutMs > 0 ? Environment.TickCount64 + timeOutMs : long.MaxValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var loadState = await _framework.RunOnFrameworkThread(() => GetObjectLoadState(address)).ConfigureAwait(false);
            if (!loadState.IsValid)
                return false;

            if (!IsZoning && loadState.IsLoaded)
                return true;

            if (Environment.TickCount64 >= timeoutAt)
                return false;

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private unsafe bool TryResolveDescriptorByAddressInternal(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (!TryGetGameObjectByAddress(address, out var gameObject))
            return false;

        var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
        if (!IsSupportedObjectKind(objectKind))
            return false;

        if (!IsValidTrackingIndex(gameObject->ObjectIndex))
            return false;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        if (BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId) is not { } built)
            return false;

        descriptor = built;
        return true;
    }

    private unsafe bool TryFindActorByHashInternal(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return false;

        var objects = manager->Objects.IndexSorted;
        var max = Math.Min(GposeIndexUtils.GposeCameraIndex, objects.Length);
        for (var i = 0; i < max; i++)
        {
            var obj = objects[i].Value;
            if (obj == null)
                continue;

            if ((DalamudObjectKind)obj->ObjectKind != DalamudObjectKind.Player)
                continue;

            var foundHash = DalamudUtilService.GetHashedCIDFromPlayerPointer((nint)obj);
            if (!string.Equals(foundHash, hash, StringComparison.OrdinalIgnoreCase))
                continue;

            if (BuildDescriptor(obj, DalamudObjectKind.Player) is not { } built)
                return false;

            descriptor = built;
            return true;
        }

        if (!_clientState.IsGPosing)
            return false;

        var gposeStart = Math.Min(GposeIndexUtils.GposePlayerIndexStart, objects.Length);
        var gposeEnd = Math.Min(GposeIndexUtils.GposePlayerIndexEnd, objects.Length);
        for (var i = gposeStart; i < gposeEnd; i++)
        {
            var obj = objects[i].Value;
            if (obj == null)
                continue;

            if ((DalamudObjectKind)obj->ObjectKind != DalamudObjectKind.Player)
                continue;

            var foundHash = DalamudUtilService.GetHashedCIDFromPlayerPointer((nint)obj);
            if (!string.Equals(foundHash, hash, StringComparison.OrdinalIgnoreCase))
                continue;

            if (BuildDescriptor(obj, DalamudObjectKind.Player) is not { } built)
                return false;

            descriptor = built;
            return true;
        }

        return false;
    }

    public void RefreshTrackedActors()
    {
        if (_framework.IsInFrameworkUpdateThread)
        {
            SeedExistingActorsInternal();
        }
        else
        {
            _ = _framework.RunOnFrameworkThread(SeedExistingActorsInternal);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeHooks();
            var warmupTask = WarmupExistingActors();
            return warmupTask;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize ActorObjectService hooks, falling back to empty cache.");
            DisposeHooks();
            return Task.CompletedTask;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeHooks();
        ClearTrackingState();
        _mediator.UnsubscribeAll(this);
        return Task.CompletedTask;
    }

    private unsafe void InitializeHooks()
    {
        if (_hooksActive)
            return;

        _onInitializeHook = _interop.HookFromAddress<Character.Delegates.OnInitialize>(
            (nint)Character.StaticVirtualTablePointer->OnInitialize,
            OnCharacterInitialized);

        _onTerminateHook = _interop.HookFromAddress<Character.Delegates.Terminate>(
            (nint)Character.StaticVirtualTablePointer->Terminate,
            OnCharacterTerminated);

        _onDestructorHook = _interop.HookFromAddress<Character.Delegates.Dtor>(
            (nint)Character.StaticVirtualTablePointer->Dtor,
            OnCharacterDisposed);

        _onCompanionInitializeHook = _interop.HookFromAddress<Companion.Delegates.OnInitialize>(
            (nint)Companion.StaticVirtualTablePointer->OnInitialize,
            OnCompanionInitialized);

        _onCompanionTerminateHook = _interop.HookFromAddress<Companion.Delegates.Terminate>(
            (nint)Companion.StaticVirtualTablePointer->Terminate,
            OnCompanionTerminated);

        _onInitializeHook.Enable();
        _onTerminateHook.Enable();
        _onDestructorHook.Enable();
        _onCompanionInitializeHook.Enable();
        _onCompanionTerminateHook.Enable();

        _hooksActive = true;
        _logger.LogTrace("ActorObjectService hooks enabled.");
    }

    private Task WarmupExistingActors()
    {
        return _framework.RunOnFrameworkThread(() =>
        {
            SeedExistingActorsInternal();
        });
    }

    private unsafe void OnCharacterInitialized(Character* chara)
    {
        ExecuteOriginal(() => _onInitializeHook!.Original(chara), "Error invoking original character initialize.");
        QueueTrack((GameObject*)chara);
    }

    private unsafe void OnCharacterTerminated(Character* chara)
    {
        var address = (nint)chara;
        UntrackGameObject(address);
        ExecuteOriginal(() => _onTerminateHook!.Original(chara), "Error invoking original character terminate.");
    }

    private unsafe GameObject* OnCharacterDisposed(Character* chara, byte freeMemory)
    {
        var address = (nint)chara;
        UntrackGameObject(address);
        try
        {
            return _onDestructorHook!.Original(chara, freeMemory);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error invoking original character destructor.");
            return null;
        }
    }

    private unsafe void TrackGameObject(GameObject* gameObject)
    {
        if (gameObject == null)
            return;

        var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
        if (!IsSupportedObjectKind(objectKind))
            return;

        if (!IsValidTrackingIndex(gameObject->ObjectIndex))
            return;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        if (BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId) is not { } descriptor)
            return;

        if (descriptor.ObjectKind != DalamudObjectKind.Player && descriptor.OwnedKind is null)
            return;

        TrackDescriptor(descriptor);
    }

    private void TrackDescriptor(ActorDescriptor descriptor)
    {
        if (_activePlayers.TryGetValue(descriptor.Address, out var existing))
        {
            PublishUntrackIfReplaced(existing, descriptor);
            RemoveDescriptor(existing);
        }

        AddDescriptor(descriptor);

        if (descriptor.ObjectKind == DalamudObjectKind.Player && !string.IsNullOrEmpty(descriptor.HashedContentId))
        {
            _playersByHash[descriptor.HashedContentId] = descriptor.Address;
        }
        else if (descriptor.ObjectKind == DalamudObjectKind.Player && _logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Tracked player with empty hash: addr={Address:X} name={Name}", descriptor.Address, descriptor.Name);
            _pendingHashBackfill[descriptor.Address] = 0;
        }

        if (descriptor.ObjectKind == DalamudObjectKind.Player && descriptor.IsInGpose)
        {
            _gposePlayers[descriptor.Address] = descriptor;
            PublishGposeSnapshot();
        }

        PublishAddressTracked(descriptor);
        PublishOwnedTracked(descriptor);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogTrace("Actor tracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind} local={Local} gpose={Gpose}",
                descriptor.Name,
                descriptor.Address,
                descriptor.ObjectIndex,
                descriptor.OwnedKind?.ToString() ?? "<none>",
                descriptor.IsLocalPlayer,
                descriptor.IsInGpose);
        }

    }

    private unsafe ActorDescriptor? BuildDescriptor(GameObject* gameObject, DalamudObjectKind objectKind)
    {
        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        return BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId);
    }

    private unsafe ActorDescriptor? BuildDescriptor(GameObject* gameObject, DalamudObjectKind objectKind, nint localPlayerAddress, uint localEntityId)
    {
        if (gameObject == null)
            return null;

        var address = (nint)gameObject;
        var name = gameObject->NameString ?? string.Empty;
        var objectIndex = gameObject->ObjectIndex;
        var isInGpose = _clientState.IsGPosing && GposeIndexUtils.IsGposePlayerIndex(objectIndex);
        var isLocal = address == localPlayerAddress;
        var hashedCid = string.Empty;

        var (ownedKind, ownerEntityId) = DetermineOwnedKind(gameObject, objectKind, isLocal, localEntityId);
        if (objectKind == DalamudObjectKind.Player
            && TryGetHashedCidFromPointerInternal(address, out var resolved))
        {
            hashedCid = resolved;
        }

        return new ActorDescriptor(name, hashedCid, address, objectIndex, isLocal, isInGpose, objectKind, ownedKind, ownerEntityId);
    }

    private bool TryGetTrackedActorByHashInternal(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (_playersByHash.TryGetValue(hash, out var address)
            && TryGetTrackedDescriptor(address, out var tracked)
            && tracked.ObjectKind == DalamudObjectKind.Player)
        {
            if (TryGetHashedCidFromPointerInternal(tracked.Address, out var liveHash))
            {
                if (!string.Equals(liveHash, tracked.HashedContentId, StringComparison.OrdinalIgnoreCase))
                {
                    UpdateTrackedDescriptorHash(tracked, liveHash);
                    tracked = tracked with { HashedContentId = liveHash };
                }

                if (string.Equals(liveHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    descriptor = tracked;
                    return true;
                }
            }
            else if (!string.IsNullOrEmpty(tracked.HashedContentId)
                && string.Equals(tracked.HashedContentId, hash, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = tracked;
                return true;
            }
        }

        var snapshot = Snapshot;
        var players = snapshot.PlayerDescriptors;
        for (var i = 0; i < players.Count; i++)
        {
            var candidate = players[i];
            if (candidate.ObjectKind != DalamudObjectKind.Player)
                continue;

            var candidateHash = candidate.HashedContentId;
            var updatedHash = string.Empty;
            var hasUpdatedHash = TryGetHashedCidFromPointerInternal(candidate.Address, out updatedHash);
            if (string.IsNullOrEmpty(candidateHash))
            {
                if (!hasUpdatedHash)
                    continue;

                candidateHash = updatedHash;
                UpdateTrackedDescriptorHash(candidate, candidateHash);
                candidate = candidate with { HashedContentId = candidateHash };
            }
            else if (hasUpdatedHash && !string.Equals(updatedHash, candidateHash, StringComparison.OrdinalIgnoreCase))
            {
                candidateHash = updatedHash;
                UpdateTrackedDescriptorHash(candidate, candidateHash);
                candidate = candidate with { HashedContentId = candidateHash };
            }

            if (string.Equals(candidateHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                descriptor = candidate;
                return true;
            }
        }

        return false;
    }

    private void UpdateTrackedDescriptorHash(ActorDescriptor existing, string hashedCid)
    {
        if (string.IsNullOrEmpty(hashedCid)
            || string.Equals(existing.HashedContentId, hashedCid, StringComparison.OrdinalIgnoreCase))
            return;

        if (!string.IsNullOrEmpty(existing.HashedContentId))
        {
            _playersByHash.TryRemove(existing.HashedContentId, out _);
        }

        var updated = existing with { HashedContentId = hashedCid };
        _activePlayers[updated.Address] = updated;
        _playersByHash[hashedCid] = updated.Address;
        _pendingHashBackfill.TryRemove(updated.Address, out _);
        if (updated.ObjectKind == DalamudObjectKind.Player && updated.IsInGpose)
        {
            _gposePlayers[updated.Address] = updated;
            PublishGposeSnapshot();
        }
        PublishSnapshot();
        if (updated.ObjectKind == DalamudObjectKind.Player)
        {
            PublishAddressTracked(updated);
        }
    }

    private void RefreshVisibilitySnapshot()
    {
        if (!_framework.IsInFrameworkUpdateThread)
        {
            _ = _framework.RunOnFrameworkThread(RefreshVisibilitySnapshot);
            return;
        }

        if (!_hooksActive)
        {
            SeedExistingActorsInternal();
        }

        var players = Snapshot.PlayerDescriptors;
        if (players.Count == 0)
        {
            UpdateVisiblePlayersSnapshot(new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
            return;
        }

        var visible = new Dictionary<string, ActorDescriptor>(players.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < players.Count; i++)
        {
            var descriptor = players[i];
            if (descriptor.ObjectKind != DalamudObjectKind.Player)
                continue;

            if (descriptor.IsInGpose && !_clientState.IsGPosing)
                continue;

            var hash = descriptor.HashedContentId;
            if (string.IsNullOrEmpty(hash))
            {
                if (!TryGetHashedCidFromPointerInternal(descriptor.Address, out var resolved))
                {
                    _pendingHashBackfill.TryAdd(descriptor.Address, 1);
                    continue;
                }

                UpdateTrackedDescriptorHash(descriptor, resolved);
                hash = resolved;
                descriptor = descriptor with { HashedContentId = resolved };
            }
            else if (TryGetHashedCidFromPointerInternal(descriptor.Address, out var liveHash)
                && !string.Equals(liveHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                UpdateTrackedDescriptorHash(descriptor, liveHash);
                hash = liveHash;
                descriptor = descriptor with { HashedContentId = liveHash };
            }

            if (string.IsNullOrEmpty(hash))
                continue;

            if (!visible.TryGetValue(hash, out var existing) || IsBetterNameMatch(descriptor, existing))
            {
                visible[hash] = descriptor;
            }
        }

        UpdateVisiblePlayersSnapshot(visible);
    }

    private void UpdateVisiblePlayersSnapshot(Dictionary<string, ActorDescriptor> visible)
    {
        var previous = VisiblePlayersByHash;
        if (VisiblePlayersEqual(previous, visible))
            return;

        Volatile.Write(ref _visiblePlayersByHash, visible);
        Interlocked.Increment(ref _visibilityGeneration);
    }

    private static bool VisiblePlayersEqual(IReadOnlyDictionary<string, ActorDescriptor> left, Dictionary<string, ActorDescriptor> right)
    {
        if (left.Count != right.Count)
            return false;

        foreach (var entry in right)
        {
            if (!left.TryGetValue(entry.Key, out var existing))
                return false;

            if (!existing.Equals(entry.Value))
                return false;
        }

        return true;
    }

    private static unsafe bool TryGetHashedCidFromPointerInternal(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        var chara = (BattleChara*)address;
        var contentId = chara->Character.ContentId;
        if (contentId == 0)
            return false;

        hashedCid = contentId.ToString().GetHash256();
        return true;
    }

    private static unsafe (LightlessObjectKind? OwnedKind, uint OwnerEntityId) DetermineOwnedKind(GameObject* gameObject, DalamudObjectKind objectKind, bool isLocalPlayer, uint localEntityId)
    {
        if (gameObject == null)
            return (null, 0);

        if (objectKind == DalamudObjectKind.Player)
        {
            var entityId = ((Character*)gameObject)->EntityId;
            return (isLocalPlayer ? LightlessObjectKind.Player : null, entityId);
        }

        var ownerId = ResolveOwnerId(gameObject);
        if (localEntityId == 0)
            return (null, ownerId);

        if (!IsLocalPlayerRelated(gameObject->ObjectIndex, ownerId, localEntityId))
            return (null, ownerId);

        var resolvedOwner = ownerId != 0 ? ownerId : localEntityId;

        if (objectKind is DalamudObjectKind.MountType or DalamudObjectKind.Companion)
            return (LightlessObjectKind.MinionOrMount, resolvedOwner);

        if (objectKind == DalamudObjectKind.BattleNpc)
        {
            var subKind = gameObject->BattleNpcSubKind;
            if (subKind == BattleNpcSubKind.Pet)
                return (LightlessObjectKind.Pet, resolvedOwner);
            if (subKind == BattleNpcSubKind.Buddy)
                return (LightlessObjectKind.Companion, resolvedOwner);
        }

        return (null, resolvedOwner);
    }

    private static bool IsLocalPlayerRelated(ushort objectIndex, uint ownerId, uint localEntityId)
    {
        if (objectIndex < 2)
            return true;

        if (objectIndex < GposeIndexUtils.GposeCameraIndex)
        {
            if ((objectIndex & 1) != 0)
                return false;

            return ownerId != 0 && ownerId == localEntityId;
        }

        if (GposeIndexUtils.IsGposePlayerIndex(objectIndex))
            return ownerId != 0 && ownerId == localEntityId;

        return false;
    }

    private static unsafe nint GetLocalPlayerAddress()
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return nint.Zero;

        var objects = manager->Objects.IndexSorted;
        if (objects.Length == 0)
            return nint.Zero;

        var obj = objects[0].Value;
        if (obj == null)
            return nint.Zero;

        return (DalamudObjectKind)obj->ObjectKind == DalamudObjectKind.Player
            ? (nint)obj
            : nint.Zero;
    }

    private static unsafe nint GetObjectAddressByIndex(ushort objectIndex)
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return nint.Zero;

        var objects = manager->Objects.IndexSorted;
        if (objectIndex >= objects.Length)
            return nint.Zero;

        var obj = objects[objectIndex].Value;
        return obj != null ? (nint)obj : nint.Zero;
    }

    private static unsafe nint GetMinionOrMountAddress(nint localPlayerAddress, uint ownerEntityId)
    {
        if (localPlayerAddress == nint.Zero)
            return nint.Zero;

        if (ownerEntityId == 0)
            return nint.Zero;

        var playerObject = (GameObject*)localPlayerAddress;
        var candidateIndex = (ushort)(playerObject->ObjectIndex + 1);
        var candidateAddress = GetObjectAddressByIndex(candidateIndex);
        if (candidateAddress == nint.Zero)
            return nint.Zero;

        var candidate = (GameObject*)candidateAddress;
        var candidateKind = (DalamudObjectKind)candidate->ObjectKind;
        return candidateKind is DalamudObjectKind.MountType or DalamudObjectKind.Companion
            ? candidateAddress
            : nint.Zero;
    }

    private static unsafe nint GetPetAddress(nint localPlayerAddress, uint ownerEntityId)
    {
        if (localPlayerAddress == nint.Zero || ownerEntityId == 0)
            return nint.Zero;

        var manager = CharacterManager.Instance();
        if (manager != null)
        {
            var candidate = (nint)manager->LookupPetByOwnerObject((BattleChara*)localPlayerAddress);
            if (candidate != nint.Zero)
            {
                var candidateObj = (GameObject*)candidate;
                if (IsPetMatch(candidateObj, ownerEntityId))
                    return candidate;
            }
        }

        return nint.Zero;
    }

    private static unsafe nint GetCompanionAddress(nint localPlayerAddress, uint ownerEntityId)
    {
        if (localPlayerAddress == nint.Zero || ownerEntityId == 0)
            return nint.Zero;

        var manager = CharacterManager.Instance();
        if (manager != null)
        {
            var candidate = (nint)manager->LookupBuddyByOwnerObject((BattleChara*)localPlayerAddress);
            if (candidate != nint.Zero)
            {
                var candidateObj = (GameObject*)candidate;
                if (IsCompanionMatch(candidateObj, ownerEntityId))
                    return candidate;
            }
        }
        return nint.Zero;
    }

    private static unsafe bool IsPetMatch(GameObject* candidate, uint ownerEntityId)
    {
        if (candidate == null)
            return false;

        if ((DalamudObjectKind)candidate->ObjectKind != DalamudObjectKind.BattleNpc)
            return false;

        if (candidate->BattleNpcSubKind != BattleNpcSubKind.Pet)
            return false;

        return ResolveOwnerId(candidate) == ownerEntityId;
    }

    private static unsafe bool IsCompanionMatch(GameObject* candidate, uint ownerEntityId)
    {
        if (candidate == null)
            return false;

        if ((DalamudObjectKind)candidate->ObjectKind != DalamudObjectKind.BattleNpc)
            return false;

        if (candidate->BattleNpcSubKind != BattleNpcSubKind.Buddy)
            return false;

        return ResolveOwnerId(candidate) == ownerEntityId;
    }

    private static unsafe uint ResolveOwnerId(GameObject* gameObject)
    {
        if (gameObject == null)
            return 0;

        if (gameObject->OwnerId != 0)
            return gameObject->OwnerId;

        var character = (Character*)gameObject;
        if (character == null)
            return 0;

        if (character->CompanionOwnerId != 0)
            return character->CompanionOwnerId;

        var parent = character->GetParentCharacter();
        return parent != null ? parent->EntityId : 0;
    }

    private void UntrackGameObject(nint address)
    {
        if (address == nint.Zero)
            return;

        if (_activePlayers.TryRemove(address, out var descriptor))
        {
            RemoveDescriptor(descriptor);
            if (descriptor.ObjectKind == DalamudObjectKind.Player)
            {
                _pendingHashBackfill.TryRemove(descriptor.Address, out _);
            }
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogTrace("Actor untracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind}",
                    descriptor.Name,
                    descriptor.Address,
                    descriptor.ObjectIndex,
                    descriptor.OwnedKind?.ToString() ?? "<none>");
            }

            PublishAddressUntracked(descriptor.Address);
        }
    }

    private unsafe void SeedExistingActorsInternal()
    {
        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        var manager = GameObjectManager.Instance();
        if (manager != null)
        {
            var seenAddresses = new HashSet<nint>();
            var objects = manager->Objects.IndexSorted;
            var limit = Math.Min(GposeIndexUtils.GposeCameraIndex, objects.Length);
            for (var i = 0; i < limit; i++)
            {
                var obj = objects[i].Value;
                if (obj == null)
                    continue;

                var objectKind = (DalamudObjectKind)obj->ObjectKind;
                if (!IsSupportedObjectKind(objectKind))
                    continue;

                var address = (nint)obj;
                var hasExisting = _activePlayers.ContainsKey(address);
                if (BuildDescriptor(obj, objectKind, localPlayerAddress, localEntityId) is not { } descriptor)
                    continue;

                if (descriptor.ObjectKind != DalamudObjectKind.Player && descriptor.OwnedKind is null)
                    continue;

                if (!seenAddresses.Add(address))
                    continue;

                if (hasExisting)
                {
                    continue;
                }

                TrackDescriptor(descriptor);
            }

            if (_clientState.IsGPosing)
            {
                var gposeStart = Math.Min(GposeIndexUtils.GposePlayerIndexStart, objects.Length);
                var gposeEnd = Math.Min(GposeIndexUtils.GposePlayerIndexEnd, objects.Length);
                for (var i = gposeStart; i < gposeEnd; i++)
                {
                    var obj = objects[i].Value;
                    if (obj == null)
                        continue;

                    var objectKind = (DalamudObjectKind)obj->ObjectKind;
                    if (!IsSupportedObjectKind(objectKind))
                        continue;

                    var address = (nint)obj;
                    var hasExisting = _activePlayers.ContainsKey(address);
                    if (BuildDescriptor(obj, objectKind, localPlayerAddress, localEntityId) is not { } descriptor)
                        continue;

                    if (descriptor.ObjectKind != DalamudObjectKind.Player && descriptor.OwnedKind is null)
                        continue;

                    if (!seenAddresses.Add(address))
                        continue;

                    if (hasExisting)
                        continue;

                    TrackDescriptor(descriptor);
                }
            }
        }
    }





    private void PublishUntrackIfReplaced(ActorDescriptor existing, ActorDescriptor updated)
    {
        if (!ShouldPublishUntrack(existing, updated))
            return;

        PublishAddressUntracked(existing.Address);
    }

    private static bool ShouldPublishUntrack(ActorDescriptor existing, ActorDescriptor updated)
    {
        if (existing.ObjectKind == DalamudObjectKind.Player)
        {
            if (updated.ObjectKind != DalamudObjectKind.Player)
                return true;

            if (!string.IsNullOrEmpty(existing.HashedContentId)
                && (string.IsNullOrEmpty(updated.HashedContentId)
                    || !string.Equals(existing.HashedContentId, updated.HashedContentId, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        if (existing.OwnedKind.HasValue)
        {
            if (!updated.OwnedKind.HasValue)
                return true;

            if (existing.OwnedKind.Value != updated.OwnedKind.Value)
                return true;

            if (existing.OwnerEntityId != updated.OwnerEntityId)
                return true;
        }

        return false;
    }

    private static bool IsBetterNameMatch(ActorDescriptor candidate, ActorDescriptor current)
    {
        if (!candidate.IsInGpose && current.IsInGpose)
            return true;
        if (candidate.IsInGpose && !current.IsInGpose)
            return false;

        return candidate.ObjectIndex < current.ObjectIndex;
    }

    private bool TryGetDescriptor(nint address, out ActorDescriptor descriptor)
        => _activePlayers.TryGetValue(address, out descriptor);

    private unsafe void OnCompanionInitialized(Companion* companion)
    {
        ExecuteOriginal(() => _onCompanionInitializeHook!.Original(companion), "Error invoking original companion initialize.");
        QueueTrack((GameObject*)companion);
    }

    private unsafe void OnCompanionTerminated(Companion* companion)
    {
        var address = (nint)companion;
        UntrackGameObject(address);
        ExecuteOriginal(() => _onCompanionTerminateHook!.Original(companion), "Error invoking original companion terminate.");
    }

    private void AddDescriptor(ActorDescriptor descriptor)
    {
        _activePlayers[descriptor.Address] = descriptor;
        SyncRenderedState(descriptor);
        PublishSnapshot();
    }

    private void RemoveDescriptor(ActorDescriptor descriptor)
    {
        PublishOwnedUntracked(descriptor);
        ClearRenderedAddress(descriptor.Address);
        if (descriptor.ObjectKind == DalamudObjectKind.Player && !string.IsNullOrEmpty(descriptor.HashedContentId))
        {
            _playersByHash.TryRemove(descriptor.HashedContentId, out _);
        }

        if (descriptor.ObjectKind == DalamudObjectKind.Player
            && descriptor.IsInGpose
            && _gposePlayers.TryRemove(descriptor.Address, out _))
        {
            PublishGposeSnapshot();
        }
        PublishSnapshot();
    }

    private void PublishSnapshot()
    {
        var descriptors = _activePlayers.Values.ToArray();
        var playerCount = 0;
        var ownedCount = 0;
        var renderedPlayerCount = 0;
        var renderedCompanionCount = 0;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Player)
                playerCount++;

            if (descriptor.OwnedKind is not null)
                ownedCount++;

            if (descriptor.ObjectKind == DalamudObjectKind.Player
                && _renderedPlayers.ContainsKey(descriptor.Address))
            {
                renderedPlayerCount++;
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion
                && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanionCount++;
            }
        }

        var playerDescriptors = new ActorDescriptor[playerCount];
        var ownedDescriptors = new ActorDescriptor[ownedCount];
        var playerAddresses = new nint[playerCount];
        var renderedPlayers = new nint[renderedPlayerCount];
        var renderedCompanions = new nint[renderedCompanionCount];
        var ownedAddresses = new nint[ownedCount];
        var ownedMap = new Dictionary<nint, LightlessObjectKind>(ownedCount);
        nint localPlayer = nint.Zero;
        nint localPet = nint.Zero;
        nint localMinionOrMount = nint.Zero;
        nint localCompanion = nint.Zero;

        var playerIndex = 0;
        var ownedIndex = 0;
        var renderedPlayerIndex = 0;
        var renderedCompanionIndex = 0;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Player)
            {
                playerDescriptors[playerIndex] = descriptor;
                playerAddresses[playerIndex] = descriptor.Address;
                playerIndex++;

                if (_renderedPlayers.ContainsKey(descriptor.Address))
                {
                    renderedPlayers[renderedPlayerIndex] = descriptor.Address;
                    renderedPlayerIndex++;
                }
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion
                && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanions[renderedCompanionIndex] = descriptor.Address;
                renderedCompanionIndex++;
            }

            if (descriptor.OwnedKind is not { } ownedKind)
            {
                continue;
            }

            ownedDescriptors[ownedIndex] = descriptor;
            ownedAddresses[ownedIndex] = descriptor.Address;
            ownedMap[descriptor.Address] = ownedKind;

            switch (ownedKind)
            {
                case LightlessObjectKind.Player:
                    localPlayer = descriptor.Address;
                    break;
                case LightlessObjectKind.Pet:
                    localPet = descriptor.Address;
                    break;
                case LightlessObjectKind.MinionOrMount:
                    localMinionOrMount = descriptor.Address;
                    break;
                case LightlessObjectKind.Companion:
                    localCompanion = descriptor.Address;
                    break;
            }

            ownedIndex++;
        }

        var ownedSnapshot = new OwnedObjectSnapshot(
            renderedPlayers,
            renderedCompanions,
            ownedAddresses,
            ownedMap,
            localPlayer,
            localPet,
            localMinionOrMount,
            localCompanion);
        var nextGeneration = Snapshot.Generation + 1;
        var snapshot = new ActorSnapshot(playerDescriptors, ownedDescriptors, playerAddresses, ownedSnapshot, nextGeneration);
        Volatile.Write(ref _snapshot, snapshot);
    }

    private void ExecuteOriginal(Action action, string errorMessage)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, errorMessage);
        }
    }

    private void PublishAddressTracked(ActorDescriptor descriptor)
    {
        var message = new ActorAddressTrackedMessage(descriptor.Address, descriptor.ObjectIndex, descriptor.ObjectKind, descriptor.IsInGpose);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishAddressUntracked(nint address)
    {
        var message = new ActorAddressUntrackedMessage(address);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishOwnedTracked(ActorDescriptor descriptor)
    {
        if (descriptor.OwnedKind is not { } ownedKind)
            return;

        var message = new OwnedObjectTrackedMessage(descriptor.Address, ownedKind, descriptor.OwnerEntityId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishOwnedUntracked(ActorDescriptor descriptor)
    {
        if (descriptor.OwnedKind is not { } ownedKind)
            return;

        var message = new OwnedObjectUntrackedMessage(descriptor.Address, ownedKind, descriptor.OwnerEntityId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private unsafe void QueueTrack(GameObject* gameObject)
    {
        if (gameObject == null)
            return;

        var address = (nint)gameObject;
        _ = _framework.RunOnFrameworkThread(() => TrackGameObject((GameObject*)address));
    }

    private void DisposeHooks()
    {
        var hadHooks = _hooksActive
            || _onInitializeHook is not null
            || _onTerminateHook is not null
            || _onDestructorHook is not null
            || _onCompanionInitializeHook is not null
            || _onCompanionTerminateHook is not null;

        _onInitializeHook?.Disable();
        _onTerminateHook?.Disable();
        _onDestructorHook?.Disable();
        _onCompanionInitializeHook?.Disable();
        _onCompanionTerminateHook?.Disable();

        _onInitializeHook?.Dispose();
        _onTerminateHook?.Dispose();
        _onDestructorHook?.Dispose();
        _onCompanionInitializeHook?.Dispose();
        _onCompanionTerminateHook?.Dispose();

        _onInitializeHook = null;
        _onTerminateHook = null;
        _onDestructorHook = null;
        _onCompanionInitializeHook = null;
        _onCompanionTerminateHook = null;

        _hooksActive = false;

        if (hadHooks)
        {
            _logger.LogTrace("ActorObjectService hooks disabled.");
        }
    }

    private void ClearTrackingState()
    {
        _activePlayers.Clear();
        _gposePlayers.Clear();
        _playersByHash.Clear();
        _pendingHashBackfill.Clear();
        _renderedPlayers.Clear();
        _renderedCompanions.Clear();
        Volatile.Write(ref _visiblePlayersByHash, new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
        Volatile.Write(ref _visibilityGeneration, 0);
        Volatile.Write(ref _snapshot, ActorSnapshot.Empty);
        Volatile.Write(ref _gposeSnapshot, GposeSnapshot.Empty);
    }

    public void Dispose()
    {
        DisposeHooks();
        _mediator.UnsubscribeAll(this);
        GC.SuppressFinalize(this);
    }

    private static bool IsSupportedObjectKind(DalamudObjectKind objectKind) =>
        objectKind is DalamudObjectKind.Player
            or DalamudObjectKind.BattleNpc
            or DalamudObjectKind.Companion
            or DalamudObjectKind.MountType;

    private bool IsValidTrackingIndex(ushort objectIndex)
    {
        if (objectIndex < GposeIndexUtils.GposeCameraIndex)
            return true;

        if (!_clientState.IsGPosing)
            return false;

        return GposeIndexUtils.IsGposePlayerIndex(objectIndex);
    }


    private void PublishGposeSnapshot()
    {
        var gposeDescriptors = _gposePlayers.Values.ToArray();
        var gposeAddresses = new nint[gposeDescriptors.Length];
        for (var i = 0; i < gposeDescriptors.Length; i++)
            gposeAddresses[i] = gposeDescriptors[i].Address;

        var nextGeneration = CurrentGposeSnapshot.Generation + 1;
        var snapshot = new GposeSnapshot(gposeDescriptors, gposeAddresses, nextGeneration);
        Volatile.Write(ref _gposeSnapshot, snapshot);
    }

    private void ClearGposeTracking()
    {
        if (_framework.IsInFrameworkUpdateThread)
        {
            ClearGposeTrackingInternal();
            return;
        }

        _ = _framework.RunOnFrameworkThread(ClearGposeTrackingInternal);
    }

    private void ClearGposeTrackingInternal()
    {
        var gposeAddresses = _gposePlayers.Keys.ToArray();
        foreach (var address in gposeAddresses)
        {
            UntrackGameObject(address);
        }

        var staleGpose = _activePlayers.Values
            .Where(descriptor => descriptor.ObjectIndex >= GposeIndexUtils.GposeCameraIndex)
            .Select(descriptor => descriptor.Address)
            .ToList();
        foreach (var address in staleGpose)
        {
            UntrackGameObject(address);
        }

        if (!_gposePlayers.IsEmpty)
        {
            _gposePlayers.Clear();
        }

        PublishGposeSnapshot();
    }

    private unsafe LoadState GetObjectLoadState(nint address)
    {
        if (address == nint.Zero)
            return LoadState.Invalid;

        if (!TryGetGameObjectByAddress(address, out var gameObject))
            return LoadState.Invalid;

        return new LoadState(true, IsObjectFullyLoaded(gameObject));
    }

    private unsafe bool TryGetGameObjectByAddress(nint address, out GameObject* gameObject)
    {
        gameObject = null;
        if (address == nint.Zero)
            return false;

        if (_activePlayers.TryGetValue(address, out var descriptor)
            || _gposePlayers.TryGetValue(address, out descriptor))
        {
            var candidateAddress = GetObjectAddressByIndex(descriptor.ObjectIndex);
            if (candidateAddress == address)
            {
                gameObject = (GameObject*)candidateAddress;
                return true;
            }

            UntrackGameObject(address);
            return false;
        }

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return false;

        var objects = manager->Objects.IndexSorted;
        for (var i = 0; i < objects.Length; i++)
        {
            var obj = objects[i].Value;
            if (obj == null)
                continue;

            if ((nint)obj == address)
            {
                gameObject = obj;
                return true;
            }
        }

        return false;
    }

    private static unsafe bool IsObjectFullyLoaded(GameObject* gameObject)
    {
        if (gameObject == null)
            return false;

        var drawObject = gameObject->DrawObject;
        if (drawObject == null)
            return false;

        if ((ulong)gameObject->RenderFlags == 2048)
            return false;

        var characterBase = (CharacterBase*)drawObject;
        if (characterBase->HasModelInSlotLoaded != 0)
            return false;

        if (characterBase->HasModelFilesInSlotLoaded != 0)
            return false;

        return true;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LoadState(bool IsValid, bool IsLoaded)
    {
        public static LoadState Invalid => new(false, false);
    }

    private sealed record OwnedObjectSnapshot(
        IReadOnlyList<nint> RenderedPlayers,
        IReadOnlyList<nint> RenderedCompanions,
        IReadOnlyList<nint> OwnedAddresses,
        IReadOnlyDictionary<nint, LightlessObjectKind> Map,
        nint LocalPlayer,
        nint LocalPet,
        nint LocalMinionOrMount,
        nint LocalCompanion)
    {
        public static OwnedObjectSnapshot Empty { get; } = new(
            Array.Empty<nint>(),
            Array.Empty<nint>(),
            Array.Empty<nint>(),
            new Dictionary<nint, LightlessObjectKind>(),
            nint.Zero,
            nint.Zero,
            nint.Zero,
            nint.Zero);
    }

    private sealed record ActorSnapshot(
        IReadOnlyList<ActorDescriptor> PlayerDescriptors,
        IReadOnlyList<ActorDescriptor> OwnedDescriptors,
        IReadOnlyList<nint> PlayerAddresses,
        OwnedObjectSnapshot OwnedObjects,
        int Generation)
    {
        public static ActorSnapshot Empty { get; } = new(
            Array.Empty<ActorDescriptor>(),
            Array.Empty<ActorDescriptor>(),
            Array.Empty<nint>(),
            OwnedObjectSnapshot.Empty,
            0);
    }

    private sealed record GposeSnapshot(
        IReadOnlyList<ActorDescriptor> GposeDescriptors,
        IReadOnlyList<nint> GposeAddresses,
        int Generation)
    {
        public static GposeSnapshot Empty { get; } = new(
            Array.Empty<ActorDescriptor>(),
            Array.Empty<nint>(),
            0);
    }
}
