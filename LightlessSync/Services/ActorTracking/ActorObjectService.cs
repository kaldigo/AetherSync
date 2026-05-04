using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.PlayerData.Pairs;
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

    public enum ObjectDrawCondition
    {
        None,
        ObjectZero,
        DrawObjectZero,
        RenderFlags,
        ModelInSlotLoaded,
        ModelFilesInSlotLoaded,
    }

    public readonly record struct ObjectRuntimeState(
        nint Address,
        ushort ObjectIndex,
        ObjectDrawCondition DrawCondition)
    {
        public bool IsReady => Address != nint.Zero && DrawCondition == ObjectDrawCondition.None;
    }

    private readonly ILogger<ActorObjectService> _logger;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _interop;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly LightlessMediator _mediator;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly DrawObjectTrackingService _drawObjectTracking;

    private readonly ConcurrentDictionary<nint, ActorDescriptor> _trackedActors = new();
    private readonly ConcurrentDictionary<nint, byte> _renderedPlayers = new();
    private readonly ConcurrentDictionary<nint, byte> _renderedCompanions = new();

    private IReadOnlyDictionary<string, ActorDescriptor> _visiblePlayersByHash = new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);
    private int _visibilityGeneration;

    private ActorSnapshot _snapshot = ActorSnapshot.Empty;
    private GposeSnapshot _gposeSnapshot = GposeSnapshot.Empty;
    private OwnedSlotState _ownedSlotState = OwnedSlotState.Empty;
    private IReadOnlyDictionary<uint, OwnedSlotState> _ownedSlotsByOwner = new Dictionary<uint, OwnedSlotState>();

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
        _mediator.Subscribe<GposeStartMessage>(this, _ => UpdateVisiblePlayersByHashFromSnapshot());
        _mediator.Subscribe<GposeEndMessage>(this, _ => ClearGposeTracking());
        _mediator.Subscribe<DrawObjectLinkedMessage>(this, HandleDrawObjectLinked);
        _mediator.Subscribe<DrawObjectUnlinkedMessage>(this, HandleDrawObjectUnlinked);
    }

    private bool IsZoning => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    private ActorSnapshot Snapshot => Volatile.Read(ref _snapshot);
    private GposeSnapshot CurrentGposeSnapshot => Volatile.Read(ref _gposeSnapshot);

    public IReadOnlyList<nint> PlayerAddresses => Snapshot.PlayerAddresses;
    public IEnumerable<ActorDescriptor> ObjectDescriptors => Snapshot.ByAddress.Values;
    public IReadOnlyList<ActorDescriptor> PlayerDescriptors => Snapshot.PlayerDescriptors;
    public IReadOnlyList<ActorDescriptor> OwnedDescriptors => Snapshot.OwnedDescriptors;
    public IReadOnlyList<ActorDescriptor> GposeDescriptors => CurrentGposeSnapshot.GposeDescriptors;
    public LightlessMediator Mediator => _mediator;
    public int VisibilityGeneration => Volatile.Read(ref _visibilityGeneration);
    public IReadOnlyDictionary<string, ActorDescriptor> VisiblePlayersByHash => Volatile.Read(ref _visiblePlayersByHash);

    public bool HooksActive => _hooksActive;
    public bool DrawHooksActive => _drawObjectTracking.HooksActive;
    public IReadOnlyList<nint> RenderedPlayerAddresses => Snapshot.OwnedObjects.RenderedPlayers;
    public IReadOnlyList<nint> RenderedCompanionAddresses => Snapshot.OwnedObjects.RenderedCompanions;
    public IReadOnlyList<nint> OwnedObjectAddresses => Snapshot.OwnedObjects.OwnedAddresses;
    public IReadOnlyDictionary<nint, LightlessObjectKind> OwnedObjects => Snapshot.OwnedObjects.Map;
    public nint LocalPlayerAddress => Volatile.Read(ref _ownedSlotState).Player.Address;
    public nint LocalPetAddress => Volatile.Read(ref _ownedSlotState).Pet.Address;
    public nint LocalMinionOrMountAddress => Volatile.Read(ref _ownedSlotState).MinionOrMount.Address;
    public nint LocalCompanionAddress => Volatile.Read(ref _ownedSlotState).Companion.Address;

    public TrackingStats GetTrackingStatsSnapshot()
    {
        var snapshot = Snapshot;
        var gposeSnapshot = CurrentGposeSnapshot;
        var visible = VisiblePlayersByHash;
        var hashCount = snapshot.PlayerDescriptors
            .Select(descriptor => descriptor.HashedContentId)
            .Where(hash => !string.IsNullOrEmpty(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var pendingHashCount = snapshot.PlayerDescriptors.Count(descriptor => string.IsNullOrEmpty(descriptor.HashedContentId));

        return new TrackingStats(
            snapshot.ByAddress.Count,
            snapshot.PlayerDescriptors.Count,
            gposeSnapshot.GposeDescriptors.Count,
            visible.Count,
            hashCount,
            pendingHashCount,
            _renderedPlayers.Count,
            _renderedCompanions.Count,
            _hooksActive,
            _clientState.IsGPosing);
    }

    public bool TryGetTrackedDescriptor(nint address, out ActorDescriptor descriptor)
    {
        if (Snapshot.ByAddress.TryGetValue(address, out descriptor))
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

        return TryGetTrackedActorByHashSnapshot(hash, out descriptor);
    }

    public bool TryGetTrackedActorByHashSnapshot(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        return Snapshot.PlayersByHash.TryGetValue(hash, out descriptor)
               && descriptor.Address != nint.Zero;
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
            return TryGetTrackedActorByHashInternal(hash, out descriptor);

        if (TryGetVisibleActorByHash(hash, out descriptor))
            return descriptor.Address != nint.Zero;

        return TryGetTrackedActorByHashSnapshot(hash, out descriptor);
    }

    public bool TryGetHashedCidFromAddressOnFrameworkThread(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryGetHashedCidFromAddressOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryGetHashedCidFromPointerInternal(address, out hashedCid);
    }

    public async Task<(bool Success, string HashedCid)> TryGetHashedCidFromAddressAsync(nint address)
    {
        if (address == nint.Zero)
        {
            return (false, string.Empty);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryGetHashedCidFromPointerInternal(address, out var hashedCid);
            return (success, hashedCid);
        }

        return await _framework.RunOnFrameworkThread(() =>
        {
            var success = TryGetHashedCidFromPointerInternal(address, out var candidate);
            return (success, candidate);
        }).ConfigureAwait(false);
    }

    public bool TryGetHashedCidFromAddressSnapshot(nint address, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (address == nint.Zero)
            return false;

        if (!Snapshot.ByAddress.TryGetValue(address, out var descriptor))
            return false;

        if (string.IsNullOrEmpty(descriptor.HashedContentId))
            return false;

        hashedCid = descriptor.HashedContentId;
        return true;
    }

    public bool HasRenderedPlayerAddress(nint address)
    {
        if (address == nint.Zero)
            return false;

        return _renderedPlayers.ContainsKey(address);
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

        return Snapshot.ByAddress.TryGetValue(address, out descriptor);
    }

    public bool TryGetOwnedActor(uint ownerEntityId, LightlessObjectKind? kindFilter, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (!Snapshot.ByOwnerEntityId.TryGetValue(ownerEntityId, out var candidates))
            return false;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.OwnerEntityId != ownerEntityId)
                continue;

            if (kindFilter.HasValue && candidate.OwnedKind != kindFilter)
                continue;

            descriptor = candidate;
            return true;
        }

        return false;
    }

    public bool TryGetTrackedPlayerByOwnerEntityId(uint ownerEntityId, out ActorDescriptor descriptor)
    {
        if (!TryGetOwnedActor(ownerEntityId, LightlessObjectKind.Player, out descriptor))
            return false;

        return descriptor.ObjectKind == DalamudObjectKind.Pc
            && descriptor.Address != nint.Zero;
    }

    public bool TryResolveDescriptorByAddressOnFrameworkThread(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryResolveDescriptorByAddressOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryResolveDescriptorByAddressInternal(address, out descriptor);
    }

    public async Task<(bool Success, ActorDescriptor Descriptor)> TryResolveDescriptorByAddressAsync(nint address)
    {
        if (address == nint.Zero)
        {
            return (false, default);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryResolveDescriptorByAddressInternal(address, out var descriptor);
            return (success, descriptor);
        }

        return await _framework.RunOnFrameworkThread(() =>
        {
            var success = TryResolveDescriptorByAddressInternal(address, out var candidate);
            return (success, candidate);
        }).ConfigureAwait(false);
    }

    public bool TryRepairTrackedPlayerByHashOnFrameworkThread(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryRepairTrackedPlayerByHashOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryRepairTrackedPlayerByHashInternal(hash, out descriptor);
    }

    public async Task<(bool Success, ActorDescriptor Descriptor)> TryRepairTrackedPlayerByHashAsync(string hash)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return (false, default);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryRepairTrackedPlayerByHashInternal(hash, out var descriptor);
            return (success, descriptor);
        }

        return await _framework.RunOnFrameworkThread(() =>
        {
            var success = TryRepairTrackedPlayerByHashInternal(hash, out var candidate);
            return (success, candidate);
        }).ConfigureAwait(false);
    }

    public bool TryGetOwnedObject(LightlessObjectKind kind, out nint address)
    {
        var ownedSlots = Volatile.Read(ref _ownedSlotState);
        address = kind switch
        {
            LightlessObjectKind.Player => ownedSlots.Player.Address,
            LightlessObjectKind.Pet => ownedSlots.Pet.Address,
            LightlessObjectKind.MinionOrMount => ownedSlots.MinionOrMount.Address,
            LightlessObjectKind.Companion => ownedSlots.Companion.Address,
            _ => nint.Zero,
        };

        return address != nint.Zero;
    }

    public bool TryGetOwnedObject(uint ownerEntityId, LightlessObjectKind kind, out nint address, out ushort objectIndex)
    {
        address = nint.Zero;
        objectIndex = 0;
        if (ownerEntityId == 0)
            return false;

        var ownedSlotsByOwner = Volatile.Read(ref _ownedSlotsByOwner);
        if (!ownedSlotsByOwner.TryGetValue(ownerEntityId, out var ownedSlots))
            return false;

        var ownedSlot = kind switch
        {
            LightlessObjectKind.Player => ownedSlots.Player,
            LightlessObjectKind.Pet => ownedSlots.Pet,
            LightlessObjectKind.MinionOrMount => ownedSlots.MinionOrMount,
            LightlessObjectKind.Companion => ownedSlots.Companion,
            _ => OwnedSlotEntry.Empty,
        };

        address = ownedSlot.Address;
        objectIndex = address != nint.Zero ? ownedSlot.ObjectIndex : (ushort)0;
        return address != nint.Zero;
    }

    public bool TryGetObjectRuntimeStateOnFrameworkThread(nint address, out ObjectRuntimeState state)
    {
        state = default;
        if (address == nint.Zero)
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
        {
            _logger.LogWarning("TryGetObjectRuntimeStateOnFrameworkThread called outside framework thread");
            return false;
        }

        return TryGetObjectRuntimeStateInternal(address, out state);
    }

    public async Task<(bool Success, ObjectRuntimeState State)> TryGetObjectRuntimeStateAsync(nint address)
    {
        if (address == nint.Zero)
        {
            return (false, default);
        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            var success = TryGetObjectRuntimeStateInternal(address, out var state);
            return (success, state);
        }

        return await _framework.RunOnFrameworkThread(() =>
        {
            var success = TryGetObjectRuntimeStateInternal(address, out var candidate);
            return (success, candidate);
        }).ConfigureAwait(false);
    }

    public bool IsLocalOwnerEntity(uint ownerEntityId)
    {
        if (ownerEntityId == 0)
            return false;

        return Volatile.Read(ref _ownedSlotState).Player.OwnerEntityId == ownerEntityId;
    }

    public async Task<bool> WaitForFullyLoadedAsync(
        nint address,
        CancellationToken cancellationToken = default,
        int timeOutMs = 30000)
    {
        if (address == nint.Zero)
            throw new ArgumentException("Address cannot be zero.", nameof(address));

        var timeoutAt = timeOutMs > 0 ? Environment.TickCount64 + timeOutMs : long.MaxValue;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var loadState = await _framework.RunOnFrameworkThread(() => GetObjectLoadState(address)).ConfigureAwait(false);
            if (!loadState.IsValid)
            {
                return false;
            }

            if (!IsZoning && loadState.IsLoaded)
                return true;

            if (Environment.TickCount64 >= timeoutAt)
                return false;

            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeHooks();
            return _framework.RunOnFrameworkThread(CollectInitialTrackedActorsInternal);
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

    public void Dispose()
    {
        DisposeHooks();
        _mediator.UnsubscribeAll(this);
        GC.SuppressFinalize(this);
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

    private void EnsureTrackedFromDrawLink(nint address)
    {
        if (address == nint.Zero)
            return;

        if (Snapshot.ByAddress.ContainsKey(address))
            return;

        if (!TryResolveDescriptorForDrawLinkedAddress(address, out var descriptor))
            return;

        if (!IsTrackableDescriptor(descriptor))
            return;

        TrackDescriptor(descriptor);
    }

    private unsafe bool TryResolveDescriptorForDrawLinkedAddress(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
            return false;

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return false;

        var indexedObject = (GameObject*)address;
        if (indexedObject == null)
            return false;

        var objectIndex = indexedObject->ObjectIndex;
        var objects = manager->Objects.IndexSorted;
        if (objectIndex >= objects.Length)
            return false;

        var objectAtIndex = objects[objectIndex].Value;
        if (objectAtIndex == null || (nint)objectAtIndex != address)
            return false;

        var objectKind = (DalamudObjectKind)objectAtIndex->ObjectKind;
        if (!TryBuildTrackableDescriptor(objectAtIndex, objectKind, out descriptor))
            return false;

        return true;
    }

    private void UpdateRenderedState(nint address, bool linked)
    {
        if (address == nint.Zero)
            return;

        var changed = false;
        if (!linked)
        {
            changed = ClearRenderedAddress(address);
        }
        else if (TryGetTrackedDescriptor(address, out var descriptor))
        {
            changed = SyncRenderedState(descriptor);
        }

        if (changed)
            PublishSnapshots();
    }

    private bool SyncRenderedState(ActorDescriptor descriptor)
    {
        var changed = false;
        if (_drawObjectTracking.HooksActive && _drawObjectTracking.HasDrawObjectLinked(descriptor.Address))
        {
            changed |= MarkRendered(descriptor);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Pc)
        {
            changed |= _renderedPlayers.TryRemove(descriptor.Address, out _);
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Companion)
        {
            changed |= _renderedCompanions.TryRemove(descriptor.Address, out _);
        }

        return changed;
    }

    private bool MarkRendered(ActorDescriptor descriptor)
    {
        var changed = false;
        if (descriptor.ObjectKind == DalamudObjectKind.Pc)
        {
            changed |= _renderedPlayers.TryAdd(descriptor.Address, 1);
            changed |= _renderedCompanions.TryRemove(descriptor.Address, out _);
            return changed;
        }

        if (descriptor.ObjectKind == DalamudObjectKind.Companion)
        {
            changed |= _renderedCompanions.TryAdd(descriptor.Address, 1);
            changed |= _renderedPlayers.TryRemove(descriptor.Address, out _);
        }

        return changed;
    }

    private bool ClearRenderedAddress(nint address)
    {
        var changed = false;
        changed |= _renderedPlayers.TryRemove(address, out _);
        changed |= _renderedCompanions.TryRemove(address, out _);
        return changed;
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

    private unsafe void OnCharacterInitialized(Character* chara)
    {
        ExecuteOriginal(() => _onInitializeHook!.Original(chara), "Error invoking original character initialize.");
        QueueTrack((GameObject*)chara);
    }

    private unsafe void OnCharacterTerminated(Character* chara)
    {
        var address = (nint)chara;
        UntrackImmediately(address);
        ExecuteOriginal(() => _onTerminateHook!.Original(chara), "Error invoking original character terminate.");
    }

    private unsafe GameObject* OnCharacterDisposed(Character* chara, byte freeMemory)
    {
        var address = (nint)chara;
        UntrackImmediately(address);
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

    private unsafe void OnCompanionInitialized(Companion* companion)
    {
        ExecuteOriginal(() => _onCompanionInitializeHook!.Original(companion), "Error invoking original companion initialize.");
        QueueTrack((GameObject*)companion);
    }

    private unsafe void OnCompanionTerminated(Companion* companion)
    {
        var address = (nint)companion;
        UntrackImmediately(address);
        ExecuteOriginal(() => _onCompanionTerminateHook!.Original(companion), "Error invoking original companion terminate.");
    }

    private unsafe void QueueTrack(GameObject* gameObject)
    {
        if (gameObject == null)
            return;

        var address = (nint)gameObject;
        _ = _framework.RunOnFrameworkThread(() => TrackGameObject((GameObject*)address));
    }

    private void UntrackImmediately(nint address)
    {
        if (address == nint.Zero)
            return;

        UntrackGameObject(address);
    }

    private unsafe void CollectInitialTrackedActorsInternal()
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        var objects = manager->Objects.IndexSorted;
        for (var i = 0; i < objects.Length; i++)
        {
            var gameObject = objects[i].Value;
            if (gameObject == null)
                continue;

            var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
            if (!IsSupportedObjectKind(objectKind))
                continue;

            if (!IsValidTrackingIndex(gameObject->ObjectIndex))
                continue;

            var descriptor = BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId);
            if (descriptor is null || !IsTrackableDescriptor(descriptor.Value))
                continue;

            TrackDescriptor(descriptor.Value);
        }
    }

    private unsafe void TrackGameObject(GameObject* gameObject)
    {
        if (gameObject == null)
            return;

        var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
        if (!TryBuildTrackableDescriptor(gameObject, objectKind, out var descriptor))
            return;

        TrackDescriptor(descriptor);
    }

    private void TrackDescriptor(ActorDescriptor descriptor)
    {
        var plan = new MutationPlan();

        if (_trackedActors.TryGetValue(descriptor.Address, out var existingAtAddress))
        {
            if (!existingAtAddress.Equals(descriptor))
            {
                plan.Changed.Add((existingAtAddress, descriptor));
            }
        }
        else
        {
            plan.Added.Add(descriptor);
        }

        if (TryGetCanonicalReplacementDescriptor(descriptor, _trackedActors.Values, out var replacedDescriptor))
        {
            plan.Replacements.Add((replacedDescriptor, descriptor));
        }

        CommitMutation(plan);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogTrace(
                "Actor tracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind} local={Local} gpose={Gpose}",
                descriptor.Name,
                descriptor.Address,
                descriptor.ObjectIndex,
                descriptor.OwnedKind?.ToString() ?? "<none>",
                descriptor.IsLocalPlayer,
                descriptor.IsInGpose);
        }
    }

    private void UntrackGameObject(nint address)
    {
        if (address == nint.Zero)
            return;

        if (!_trackedActors.TryGetValue(address, out var descriptor))
            return;

        var candidateAddress = GetObjectAddressByIndex(descriptor.ObjectIndex);
        if (TryPromoteAddressMismatchReplacement(descriptor, candidateAddress, out _))
            return;

        var plan = new MutationPlan();
        plan.Removed.Add(descriptor);
        CommitMutation(plan);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogTrace(
                "Actor untracked: {Name} addr={Address:X} idx={Index} owned={OwnedKind}",
                descriptor.Name,
                descriptor.Address,
                descriptor.ObjectIndex,
                descriptor.OwnedKind?.ToString() ?? "<none>");
        }
    }

    private void CommitMutation(MutationPlan plan)
    {
        if (plan.IsEmpty)
            return;

        var removeByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in plan.Removed)
        {
            removeByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (oldDescriptor, _) in plan.Changed)
        {
            removeByAddress[oldDescriptor.Address] = oldDescriptor;
        }

        foreach (var (oldDescriptor, _) in plan.Replacements)
        {
            removeByAddress[oldDescriptor.Address] = oldDescriptor;
        }

        var upsertByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in plan.Added)
        {
            upsertByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (_, newDescriptor) in plan.Changed)
        {
            upsertByAddress[newDescriptor.Address] = newDescriptor;
        }

        foreach (var (_, newDescriptor) in plan.Replacements)
        {
            upsertByAddress[newDescriptor.Address] = newDescriptor;
        }

        var ownedTrackedByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in plan.Added)
        {
            ownedTrackedByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (_, newDescriptor) in plan.Changed)
        {
            ownedTrackedByAddress[newDescriptor.Address] = newDescriptor;
        }

        foreach (var (_, newDescriptor) in plan.Replacements)
        {
            ownedTrackedByAddress[newDescriptor.Address] = newDescriptor;
        }

        var anyMutation = false;
        foreach (var descriptor in removeByAddress.Values)
        {
            if (RemoveDescriptorInternal(descriptor))
            {
                anyMutation = true;
            }
        }

        foreach (var descriptor in upsertByAddress.Values)
        {
            if (AddOrUpdateDescriptorInternal(descriptor))
            {
                anyMutation = true;
            }
        }

        if (anyMutation)
        {
            PublishSnapshots();
        }

        var replacementOldAddresses = new HashSet<nint>(plan.Replacements.Select(replacement => replacement.OldDescriptor.Address));
        var untrackedDescriptors = new Dictionary<nint, ActorDescriptor>();

        foreach (var (oldDescriptor, newDescriptor) in plan.Changed)
        {
            if (ShouldPublishUntrack(oldDescriptor, newDescriptor) && !replacementOldAddresses.Contains(oldDescriptor.Address))
            {
                untrackedDescriptors[oldDescriptor.Address] = oldDescriptor;
            }
        }

        foreach (var descriptor in plan.Removed)
        {
            if (!replacementOldAddresses.Contains(descriptor.Address))
            {
                untrackedDescriptors[descriptor.Address] = descriptor;
            }
        }

        foreach (var descriptor in untrackedDescriptors.Values)
        {
            PublishAddressUntracked(descriptor);
        }

        foreach (var (oldDescriptor, newDescriptor) in plan.Replacements)
        {
            if (oldDescriptor.Address != newDescriptor.Address)
            {
                PublishAddressReplaced(oldDescriptor, newDescriptor);
            }
        }

        var trackedByAddress = new Dictionary<nint, ActorDescriptor>();
        foreach (var descriptor in upsertByAddress.Values)
        {
            trackedByAddress[descriptor.Address] = descriptor;
        }

        foreach (var (_, newDescriptor) in plan.Replacements)
        {
            trackedByAddress[newDescriptor.Address] = newDescriptor;
        }

        foreach (var descriptor in trackedByAddress.Values)
        {
            PublishAddressTracked(descriptor);
        }

        foreach (var descriptor in ownedTrackedByAddress.Values)
        {
            PublishOwnedTracked(descriptor);
        }
    }

    private bool AddOrUpdateDescriptorInternal(ActorDescriptor descriptor)
    {
        if (_trackedActors.TryGetValue(descriptor.Address, out var existing) && existing.Equals(descriptor))
        {
            return SyncRenderedState(descriptor);
        }

        _trackedActors[descriptor.Address] = descriptor;
        _ = SyncRenderedState(descriptor);
        return true;
    }

    private bool RemoveDescriptorInternal(ActorDescriptor descriptor)
    {
        if (!_trackedActors.TryRemove(descriptor.Address, out var removed))
            return false;

        PublishOwnedUntracked(removed);
        _ = ClearRenderedAddress(removed.Address);
        return true;
    }

    private bool TryGetCanonicalReplacementDescriptor(
        ActorDescriptor descriptor,
        IEnumerable<ActorDescriptor> candidates,
        out ActorDescriptor replacedDescriptor)
    {
        replacedDescriptor = default;
        if (!TryBuildCanonicalReplacementKey(descriptor, out var descriptorKey))
            return false;

        var found = false;
        var best = default(ActorDescriptor);
        foreach (var candidate in candidates)
        {
            if (candidate.Address == descriptor.Address)
                continue;

            if (!TryBuildCanonicalReplacementKey(candidate, out var candidateKey))
                continue;

            if (!string.Equals(candidateKey, descriptorKey, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!found || IsBetterNameMatch(candidate, best))
            {
                best = candidate;
                found = true;
            }
        }

        if (!found)
            return false;

        replacedDescriptor = best;
        return true;
    }

    private bool TryBuildCanonicalReplacementKey(ActorDescriptor descriptor, out string replacementKey)
    {
        replacementKey = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Pc)
            return false;

        var hash = descriptor.HashedContentId;
        if (string.IsNullOrEmpty(hash)
            && descriptor.Address != nint.Zero
            && TryGetHashedCidFromPointerInternal(descriptor.Address, out var liveHash))
        {
            hash = liveHash;
        }

        if (string.IsNullOrEmpty(hash))
            return false;

        replacementKey = hash;
        return true;
    }

    private bool TryGetTrackedActorByHashInternal(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;

        var snapshot = Snapshot;
        if (snapshot.PlayersByHash.TryGetValue(hash, out var trackedByHash)
            && TryGetHashedCidFromPointerInternal(trackedByHash.Address, out var trackedHash)
            && !string.IsNullOrEmpty(trackedHash)
            && string.Equals(trackedHash, hash, StringComparison.OrdinalIgnoreCase))
        {
            descriptor = string.Equals(trackedByHash.HashedContentId, trackedHash, StringComparison.OrdinalIgnoreCase)
                ? trackedByHash
                : trackedByHash with { HashedContentId = trackedHash };
            return true;
        }

        var found = false;
        var best = default(ActorDescriptor);
        var players = snapshot.PlayerDescriptors;
        for (var i = 0; i < players.Count; i++)
        {
            var tracked = players[i];
            if (!TryGetHashedCidFromPointerInternal(tracked.Address, out var liveHash))
                continue;

            if (string.IsNullOrEmpty(liveHash) || !string.Equals(liveHash, hash, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidate = string.Equals(liveHash, tracked.HashedContentId, StringComparison.OrdinalIgnoreCase)
                ? tracked
                : tracked with { HashedContentId = liveHash };

            if (!found || IsBetterNameMatch(candidate, best))
            {
                best = candidate;
                found = true;
            }
        }

        if (!found)
            return false;

        descriptor = best;
        return true;
    }

    private void UpdateVisiblePlayersByHashFromSnapshot()
    {
        if (!_framework.IsInFrameworkUpdateThread)
        {
            _ = _framework.RunOnFrameworkThread(UpdateVisiblePlayersByHashFromSnapshot);
            return;
        }

        var players = Snapshot.PlayerDescriptors;
        UpdateVisiblePlayersSnapshot(BuildVisiblePlayersByHash(players));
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

    private unsafe bool TryResolveDescriptorByAddressInternal(nint address, out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (!TryGetGameObjectByAddress(address, out var gameObject))
            return false;

        var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
        if (!TryBuildTrackableDescriptor(gameObject, objectKind, out descriptor))
            return false;

        return true;
    }

    private void PublishSnapshots()
    {
        var descriptors = _trackedActors.Values.ToArray();

        var playerCount = 0;
        var ownedCount = 0;
        var gposeCount = 0;
        var renderedPlayerCount = 0;
        var renderedCompanionCount = 0;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Pc)
            {
                playerCount++;
            }

            if (descriptor.OwnedKind is not null)
            {
                ownedCount++;
            }

            if (descriptor.IsInGpose)
            {
                gposeCount++;
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Pc && _renderedPlayers.ContainsKey(descriptor.Address))
            {
                renderedPlayerCount++;
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanionCount++;
            }
        }

        var playerDescriptors = new ActorDescriptor[playerCount];
        var ownedDescriptors = new ActorDescriptor[ownedCount];
        var playerAddresses = new nint[playerCount];
        var gposeDescriptors = new ActorDescriptor[gposeCount];
        var gposeAddresses = new nint[gposeCount];

        var renderedPlayers = new nint[renderedPlayerCount];
        var renderedCompanions = new nint[renderedCompanionCount];

        var descriptorsByAddress = new Dictionary<nint, ActorDescriptor>(descriptors.Length);
        var playersByHash = new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);
        var descriptorsByOwnerEntity = new Dictionary<uint, List<ActorDescriptor>>();

        var ownedAddresses = new nint[ownedCount];
        var ownedMap = new Dictionary<nint, LightlessObjectKind>(ownedCount);

        var ownedSlotsByOwner = new Dictionary<uint, OwnedSlotState>();
        var localOwnerEntityId = 0u;

        var playerIndex = 0;
        var ownedIndex = 0;
        var gposeIndex = 0;
        var renderedPlayerIndex = 0;
        var renderedCompanionIndex = 0;

        foreach (var descriptor in descriptors)
        {
            if (descriptor.ObjectKind == DalamudObjectKind.Pc)
            {
                if (descriptor.IsLocalPlayer)
                {
                    localOwnerEntityId = descriptor.OwnerEntityId;
                }

                playerDescriptors[playerIndex] = descriptor;
                playerAddresses[playerIndex] = descriptor.Address;
                playerIndex++;

                if (!string.IsNullOrEmpty(descriptor.HashedContentId)
                    && (!playersByHash.TryGetValue(descriptor.HashedContentId, out var existingByHash)
                        || IsBetterNameMatch(descriptor, existingByHash)))
                {
                    playersByHash[descriptor.HashedContentId] = descriptor;
                }

                if (_renderedPlayers.ContainsKey(descriptor.Address))
                {
                    renderedPlayers[renderedPlayerIndex] = descriptor.Address;
                    renderedPlayerIndex++;
                }
            }

            if (descriptor.ObjectKind == DalamudObjectKind.Companion && _renderedCompanions.ContainsKey(descriptor.Address))
            {
                renderedCompanions[renderedCompanionIndex] = descriptor.Address;
                renderedCompanionIndex++;
            }

            if (descriptor.IsInGpose)
            {
                gposeDescriptors[gposeIndex] = descriptor;
                gposeAddresses[gposeIndex] = descriptor.Address;
                gposeIndex++;
            }

            if (descriptor.OwnedKind is not { } ownedKind)
            {
                descriptorsByAddress[descriptor.Address] = descriptor;
                if (descriptor.OwnerEntityId != 0)
                {
                    if (!descriptorsByOwnerEntity.TryGetValue(descriptor.OwnerEntityId, out var ownerDescriptors))
                    {
                        ownerDescriptors = [];
                        descriptorsByOwnerEntity[descriptor.OwnerEntityId] = ownerDescriptors;
                    }

                    ownerDescriptors.Add(descriptor);
                }
                continue;
            }

            ownedDescriptors[ownedIndex] = descriptor;
            ownedAddresses[ownedIndex] = descriptor.Address;
            ownedMap[descriptor.Address] = ownedKind;

            if (descriptor.OwnerEntityId != 0)
            {
                if (!ownedSlotsByOwner.TryGetValue(descriptor.OwnerEntityId, out var ownerOwnedSlots))
                {
                    ownerOwnedSlots = OwnedSlotState.Empty;
                }

                switch (ownedKind)
                {
                    case LightlessObjectKind.Player:
                        if (IsBetterOwnedSlotCandidate(descriptor, ownerOwnedSlots.Player))
                        {
                            ownerOwnedSlots = ownerOwnedSlots with
                            {
                                Player = new OwnedSlotEntry(descriptor.Address, descriptor.OwnerEntityId, descriptor.ObjectIndex, descriptor.HashedContentId),
                            };
                        }
                        break;
                    case LightlessObjectKind.Pet:
                        if (IsBetterOwnedSlotCandidate(descriptor, ownerOwnedSlots.Pet))
                        {
                            ownerOwnedSlots = ownerOwnedSlots with
                            {
                                Pet = new OwnedSlotEntry(descriptor.Address, descriptor.OwnerEntityId, descriptor.ObjectIndex, descriptor.HashedContentId),
                            };
                        }
                        break;
                    case LightlessObjectKind.MinionOrMount:
                        if (IsBetterOwnedSlotCandidate(descriptor, ownerOwnedSlots.MinionOrMount))
                        {
                            ownerOwnedSlots = ownerOwnedSlots with
                            {
                                MinionOrMount = new OwnedSlotEntry(descriptor.Address, descriptor.OwnerEntityId, descriptor.ObjectIndex, descriptor.HashedContentId),
                            };
                        }
                        break;
                    case LightlessObjectKind.Companion:
                        if (IsBetterOwnedSlotCandidate(descriptor, ownerOwnedSlots.Companion))
                        {
                            ownerOwnedSlots = ownerOwnedSlots with
                            {
                                Companion = new OwnedSlotEntry(descriptor.Address, descriptor.OwnerEntityId, descriptor.ObjectIndex, descriptor.HashedContentId),
                            };
                        }
                        break;
                }

                ownedSlotsByOwner[descriptor.OwnerEntityId] = ownerOwnedSlots;
            }

            descriptorsByAddress[descriptor.Address] = descriptor;
            if (descriptor.OwnerEntityId != 0)
            {
                if (!descriptorsByOwnerEntity.TryGetValue(descriptor.OwnerEntityId, out var ownerDescriptors))
                {
                    ownerDescriptors = [];
                    descriptorsByOwnerEntity[descriptor.OwnerEntityId] = ownerDescriptors;
                }

                ownerDescriptors.Add(descriptor);
            }

            ownedIndex++;
        }

        var ownerEntityView = new Dictionary<uint, IReadOnlyList<ActorDescriptor>>(descriptorsByOwnerEntity.Count);
        foreach (var (ownerEntityId, ownerDescriptors) in descriptorsByOwnerEntity)
        {
            ownerEntityView[ownerEntityId] = ownerDescriptors.ToArray();
        }

        var nextOwnedSlotState = localOwnerEntityId != 0 && ownedSlotsByOwner.TryGetValue(localOwnerEntityId, out var localOwnedSlots)
            ? localOwnedSlots
            : OwnedSlotState.Empty;

        var ownedSnapshot = new OwnedObjectSnapshot(
            renderedPlayers,
            renderedCompanions,
            ownedAddresses,
            ownedMap,
            nextOwnedSlotState.Player.Address,
            nextOwnedSlotState.Pet.Address,
            nextOwnedSlotState.MinionOrMount.Address,
            nextOwnedSlotState.Companion.Address);

        var nextActorGeneration = Snapshot.Generation + 1;
        var nextGposeGeneration = CurrentGposeSnapshot.Generation + 1;

        var previousOwnedSlots = Volatile.Read(ref _ownedSlotState);
        var previousOwnedSlotsByOwner = Volatile.Read(ref _ownedSlotsByOwner);
        Volatile.Write(ref _ownedSlotState, nextOwnedSlotState);
        Volatile.Write(ref _ownedSlotsByOwner, ownedSlotsByOwner);
        Volatile.Write(ref _snapshot, new ActorSnapshot(
            playerDescriptors,
            ownedDescriptors,
            playerAddresses,
            descriptorsByAddress,
            playersByHash,
            ownerEntityView,
            ownedSnapshot,
            nextActorGeneration));
        Volatile.Write(ref _gposeSnapshot, new GposeSnapshot(gposeDescriptors, gposeAddresses, nextGposeGeneration));
        UpdateVisiblePlayersSnapshot(BuildVisiblePlayersByHash(playerDescriptors));
        PublishOwnedSlotChanges(previousOwnedSlotsByOwner, ownedSlotsByOwner);
    }

    private static bool IsBetterOwnedSlotCandidate(ActorDescriptor candidate, OwnedSlotEntry current)
    {
        if (current.Address == nint.Zero)
            return true;

        if (candidate.Address == current.Address)
            return false;

        var candidateIsGpose = GposeIndexUtils.IsGposePlayerIndex(candidate.ObjectIndex);
        var currentIsGpose = GposeIndexUtils.IsGposePlayerIndex(current.ObjectIndex);
        if (!candidateIsGpose && currentIsGpose)
            return true;
        if (candidateIsGpose && !currentIsGpose)
            return false;

        return candidate.ObjectIndex < current.ObjectIndex;
    }

    private void PublishOwnedSlotChanges(IReadOnlyDictionary<uint, OwnedSlotState> previous, IReadOnlyDictionary<uint, OwnedSlotState> current)
    {
        var ownerIds = new HashSet<uint>(previous.Keys);
        ownerIds.UnionWith(current.Keys);

        foreach (var ownerEntityId in ownerIds)
        {
            var previousSlots = previous.TryGetValue(ownerEntityId, out var previousOwnedSlots)
                ? previousOwnedSlots
                : OwnedSlotState.Empty;
            var currentSlots = current.TryGetValue(ownerEntityId, out var currentOwnedSlots)
                ? currentOwnedSlots
                : OwnedSlotState.Empty;

            PublishOwnedSlotChange(LightlessObjectKind.Player, previousSlots.Player, currentSlots.Player);
            PublishOwnedSlotChange(LightlessObjectKind.MinionOrMount, previousSlots.MinionOrMount, currentSlots.MinionOrMount);
            PublishOwnedSlotChange(LightlessObjectKind.Pet, previousSlots.Pet, currentSlots.Pet);
            PublishOwnedSlotChange(LightlessObjectKind.Companion, previousSlots.Companion, currentSlots.Companion);
        }
    }

    private void PublishOwnedSlotChange(LightlessObjectKind ownedKind, OwnedSlotEntry previous, OwnedSlotEntry current)
    {
        if (previous.Equals(current))
            return;

        var message = new OwnedObjectSlotChangedMessage(
            ownedKind,
            previous.Address,
            current.Address,
            previous.Address != nint.Zero ? previous.ObjectIndex : (ushort)0,
            current.Address != nint.Zero ? current.ObjectIndex : (ushort)0,
            previous.OwnerEntityId,
            current.OwnerEntityId,
            previous.HashedContentId,
            current.HashedContentId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishAddressTracked(ActorDescriptor descriptor)
    {
        var message = new ActorAddressTrackedMessage(
            descriptor.Address,
            descriptor.ObjectIndex,
            descriptor.ObjectKind,
            descriptor.IsInGpose,
            descriptor.Name,
            descriptor.HashedContentId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishAddressUntracked(ActorDescriptor descriptor)
    {
        var message = new ActorAddressUntrackedMessage(
            descriptor.Address,
            descriptor.ObjectIndex,
            descriptor.ObjectKind,
            descriptor.IsInGpose,
            descriptor.Name,
            descriptor.HashedContentId);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishAddressReplaced(ActorDescriptor oldDescriptor, ActorDescriptor newDescriptor)
    {
        var snapshotName = !string.IsNullOrEmpty(newDescriptor.Name) ? newDescriptor.Name : oldDescriptor.Name;
        var snapshotHashedCid = !string.IsNullOrEmpty(newDescriptor.HashedContentId)
            ? newDescriptor.HashedContentId
            : oldDescriptor.HashedContentId;

        var message = new ActorAddressReplacedMessage(
            oldDescriptor.Address,
            newDescriptor.Address,
            newDescriptor.ObjectIndex,
            newDescriptor.ObjectKind,
            newDescriptor.IsInGpose,
            snapshotName,
            snapshotHashedCid);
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
        _trackedActors.Clear();
        _renderedPlayers.Clear();
        _renderedCompanions.Clear();

        Volatile.Write(ref _visiblePlayersByHash, new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase));
        Volatile.Write(ref _visibilityGeneration, 0);
        Volatile.Write(ref _ownedSlotState, OwnedSlotState.Empty);
        Volatile.Write(ref _snapshot, ActorSnapshot.Empty);
        Volatile.Write(ref _gposeSnapshot, GposeSnapshot.Empty);
    }

    private static bool IsTrackableDescriptor(ActorDescriptor descriptor)
        => descriptor.ObjectKind == DalamudObjectKind.Pc || descriptor.OwnedKind is not null;

    private static bool IsSupportedObjectKind(DalamudObjectKind objectKind)
        => objectKind is DalamudObjectKind.Pc
            or DalamudObjectKind.BattleNpc
            or DalamudObjectKind.Companion
            or DalamudObjectKind.Mount;

    private bool IsValidTrackingIndex(ushort objectIndex)
    {
        if (objectIndex < GposeIndexUtils.GposeCameraIndex)
            return true;

        if (!_clientState.IsGPosing)
            return false;

        return GposeIndexUtils.IsGposePlayerIndex(objectIndex);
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
        var staleDescriptors = _trackedActors.Values
            .Where(descriptor => descriptor.IsInGpose || descriptor.ObjectIndex >= GposeIndexUtils.GposeCameraIndex)
            .ToArray();

        if (staleDescriptors.Length == 0)
            return;

        var plan = new MutationPlan();
        for (var i = 0; i < staleDescriptors.Length; i++)
        {
            plan.Removed.Add(staleDescriptors[i]);
        }

        CommitMutation(plan);
    }

    private unsafe bool TryGetGameObjectByAddress(nint address, out GameObject* gameObject)
    {
        gameObject = null;
        if (address == nint.Zero)
            return false;

        if (Snapshot.ByAddress.TryGetValue(address, out var descriptor))
        {
            var candidateAddress = GetObjectAddressByIndex(descriptor.ObjectIndex);
            if (candidateAddress == address)
            {
                gameObject = (GameObject*)candidateAddress;
                return true;
            }

            return false;
        }

        return false;
    }

    private unsafe bool TryPromoteAddressMismatchReplacement(ActorDescriptor trackedDescriptor, nint candidateAddress, out nint replacementAddress)
    {
        replacementAddress = nint.Zero;
        if (candidateAddress == nint.Zero || candidateAddress == trackedDescriptor.Address)
            return false;

        var candidateObject = (GameObject*)candidateAddress;
        if (candidateObject == null)
            return false;

        var objectKind = (DalamudObjectKind)candidateObject->ObjectKind;
        if (!TryBuildTrackableDescriptor(candidateObject, objectKind, out var candidate))
            return false;

        if (trackedDescriptor.ObjectKind == DalamudObjectKind.Pc)
        {
            if (candidate.ObjectKind != DalamudObjectKind.Pc)
                return false;

            if (!TryBuildCanonicalReplacementKey(trackedDescriptor, out var trackedKey))
                return false;

            if (!TryBuildCanonicalReplacementKey(candidate, out var candidateKey))
                return false;

            if (!string.Equals(trackedKey, candidateKey, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        else if (trackedDescriptor.OwnedKind.HasValue)
        {
            if (candidate.OwnedKind != trackedDescriptor.OwnedKind || candidate.OwnerEntityId != trackedDescriptor.OwnerEntityId)
                return false;
        }
        else
        {
            return false;
        }

        var plan = new MutationPlan();
        if (_trackedActors.TryGetValue(candidate.Address, out var existingAtAddress))
        {
            if (!existingAtAddress.Equals(candidate))
            {
                plan.Changed.Add((existingAtAddress, candidate));
            }
        }
        else
        {
            plan.Added.Add(candidate);
        }

        plan.Replacements.Add((trackedDescriptor, candidate));
        CommitMutation(plan);
        replacementAddress = candidate.Address;
        return replacementAddress != nint.Zero;
    }

    private unsafe bool TryRepairTrackedPlayerByHashInternal(string hash, out ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(hash))
            return false;

        var manager = GameObjectManager.Instance();
        if (manager == null)
            return false;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        var objects = manager->Objects.IndexSorted;
        var found = false;
        var best = default(ActorDescriptor);
        for (var i = 0; i < objects.Length; i++)
        {
            var gameObject = objects[i].Value;
            if (gameObject == null)
                continue;

            var objectKind = (DalamudObjectKind)gameObject->ObjectKind;
            if (objectKind != DalamudObjectKind.Pc)
                continue;

            if (!IsValidTrackingIndex(gameObject->ObjectIndex))
                continue;

            var candidate = BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId);
            if (candidate is null || candidate.Value.Address == nint.Zero)
                continue;

            if (string.IsNullOrEmpty(candidate.Value.HashedContentId)
                || !string.Equals(candidate.Value.HashedContentId, hash, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!found || IsBetterNameMatch(candidate.Value, best))
            {
                best = candidate.Value;
                found = true;
            }
        }

        if (!found)
            return false;

        TrackDescriptor(best);
        descriptor = best;
        return true;
    }

    private Dictionary<string, ActorDescriptor> BuildVisiblePlayersByHash(IReadOnlyList<ActorDescriptor> players)
    {
        if (players.Count == 0)
            return new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase);

        var visible = new Dictionary<string, ActorDescriptor>(players.Count, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < players.Count; i++)
        {
            var descriptor = players[i];
            if (descriptor.ObjectKind != DalamudObjectKind.Pc)
                continue;

            if (descriptor.IsInGpose && !_clientState.IsGPosing)
                continue;

            if (string.IsNullOrEmpty(descriptor.HashedContentId))
                continue;

            if (!visible.TryGetValue(descriptor.HashedContentId, out var existing)
                || IsBetterNameMatch(descriptor, existing))
            {
                visible[descriptor.HashedContentId] = descriptor;
            }
        }

        return visible;
    }

    private unsafe bool TryBuildTrackableDescriptor(GameObject* gameObject, DalamudObjectKind objectKind, out ActorDescriptor descriptor)
    {
        descriptor = default;

        if (!IsSupportedObjectKind(objectKind))
            return false;

        if (!IsValidTrackingIndex(gameObject->ObjectIndex))
            return false;

        var localPlayerAddress = GetLocalPlayerAddress();
        var localEntityId = localPlayerAddress != nint.Zero ? ((Character*)localPlayerAddress)->EntityId : 0;
        if (BuildDescriptor(gameObject, objectKind, localPlayerAddress, localEntityId) is not { } built)
            return false;

        if (!IsTrackableDescriptor(built))
            return false;

        descriptor = built;
        return true;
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

        var (ownedKind, ownerEntityId) = DetermineOwnedKind(gameObject, address, objectKind, localPlayerAddress, localEntityId);
        if (objectKind == DalamudObjectKind.Pc && TryGetHashedCidFromPointerInternal(address, out var resolved))
        {
            hashedCid = resolved;
        }

        return new ActorDescriptor(name, hashedCid, address, objectIndex, isLocal, isInGpose, objectKind, ownedKind, ownerEntityId);
    }

    private static unsafe (LightlessObjectKind? OwnedKind, uint OwnerEntityId) DetermineOwnedKind(
        GameObject* gameObject,
        nint address,
        DalamudObjectKind objectKind,
        nint localPlayerAddress,
        uint localEntityId)
    {
        if (gameObject == null)
            return (null, 0);

        if (objectKind == DalamudObjectKind.Pc)
        {
            var entityId = ((Character*)gameObject)->EntityId;
            return (LightlessObjectKind.Player, entityId);
        }

        var ownerId = ResolveOwnerId(gameObject);
        var resolvedOwner = ownerId != 0 ? ownerId : localEntityId;

        if (PairOwnedObjectTrackingRules.TryResolveLocalOwnedObjectKind(gameObject, address, objectKind, localPlayerAddress, out var ownedKind))
        {
            return (ownedKind, resolvedOwner);
        }

        if (resolvedOwner == 0)
            return (null, ownerId);

        if (objectKind is DalamudObjectKind.Mount or DalamudObjectKind.Companion)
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

        return (DalamudObjectKind)obj->ObjectKind == DalamudObjectKind.Pc ? (nint)obj : nint.Zero;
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

    private const uint InvalidObjectId = 0xE0000000u;

    private static unsafe uint ResolveOwnerId(GameObject* gameObject)
    {
        if (gameObject == null)
            return 0;

        if (gameObject->OwnerId != 0 && gameObject->OwnerId != InvalidObjectId)
            return gameObject->OwnerId;

        var character = (Character*)gameObject;
        if (character == null)
            return 0;

        if (character->CompanionOwnerId != 0 && character->CompanionOwnerId != InvalidObjectId)
            return character->CompanionOwnerId;

        var parent = character->GetParentCharacter();
        if (parent == null)
            return 0;

        return parent->EntityId != InvalidObjectId ? parent->EntityId : 0;
    }

    private static bool ShouldPublishUntrack(ActorDescriptor existing, ActorDescriptor updated)
    {
        if (existing.ObjectKind == DalamudObjectKind.Pc)
        {
            if (updated.ObjectKind != DalamudObjectKind.Pc)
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

    private unsafe bool TryGetObjectRuntimeStateInternal(nint address, out ObjectRuntimeState state)
    {
        state = default;
        if (address == nint.Zero)
            return false;

        if (!TryGetGameObjectByAddress(address, out var gameObject))
            return false;

        state = new ObjectRuntimeState(address, gameObject->ObjectIndex, GetObjectDrawCondition(gameObject));
        return true;
    }

    private unsafe LoadState GetObjectLoadState(nint address)
    {
        if (!TryGetObjectRuntimeStateInternal(address, out var state))
            return LoadState.Invalid;

        return new LoadState(true, state.IsReady);
    }

    private static unsafe ObjectDrawCondition GetObjectDrawCondition(GameObject* gameObject)
    {
        if (gameObject == null)
            return ObjectDrawCondition.ObjectZero;

        var drawObject = gameObject->DrawObject;
        if (drawObject == null)
            return ObjectDrawCondition.DrawObjectZero;

        if ((ulong)gameObject->RenderFlags == 2048)
            return ObjectDrawCondition.RenderFlags;

        var characterBase = (CharacterBase*)drawObject;
        if (characterBase->HasModelInSlotLoaded != 0)
            return ObjectDrawCondition.ModelInSlotLoaded;

        if (characterBase->HasModelFilesInSlotLoaded != 0)
            return ObjectDrawCondition.ModelFilesInSlotLoaded;

        return ObjectDrawCondition.None;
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

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct LoadState(bool IsValid, bool IsLoaded)
    {
        public static LoadState Invalid => new(false, false);
    }

    private sealed class MutationPlan
    {
        public List<ActorDescriptor> Removed { get; } = new();
        public List<(ActorDescriptor OldDescriptor, ActorDescriptor NewDescriptor)> Changed { get; } = new();
        public List<ActorDescriptor> Added { get; } = new();
        public List<(ActorDescriptor OldDescriptor, ActorDescriptor NewDescriptor)> Replacements { get; } = new();

        public bool IsEmpty
            => Removed.Count == 0
                && Changed.Count == 0
                && Added.Count == 0
                && Replacements.Count == 0;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct OwnedSlotEntry(nint Address, uint OwnerEntityId, ushort ObjectIndex, string? HashedContentId)
    {
        public static OwnedSlotEntry Empty => new(nint.Zero, 0, ushort.MaxValue, null);
    }

    private sealed record OwnedSlotState(
        OwnedSlotEntry Player,
        OwnedSlotEntry MinionOrMount,
        OwnedSlotEntry Pet,
        OwnedSlotEntry Companion)
    {
        public static OwnedSlotState Empty { get; } = new(
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty,
            OwnedSlotEntry.Empty);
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
        IReadOnlyDictionary<nint, ActorDescriptor> ByAddress,
        IReadOnlyDictionary<string, ActorDescriptor> PlayersByHash,
        IReadOnlyDictionary<uint, IReadOnlyList<ActorDescriptor>> ByOwnerEntityId,
        OwnedObjectSnapshot OwnedObjects,
        int Generation)
    {
        public static ActorSnapshot Empty { get; } = new(
            Array.Empty<ActorDescriptor>(),
            Array.Empty<ActorDescriptor>(),
            Array.Empty<nint>(),
            new Dictionary<nint, ActorDescriptor>(),
            new Dictionary<string, ActorDescriptor>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<uint, IReadOnlyList<ActorDescriptor>>(),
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
