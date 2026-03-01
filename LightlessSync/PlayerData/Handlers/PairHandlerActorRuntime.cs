using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    private void HandleActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind != DalamudObjectKind.Player)
        {
            return;
        }

        if (string.IsNullOrEmpty(Ident))
        {
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.Address, out var descriptor)
            && !_actorObjectService.TryResolveDescriptorByAddress(msg.Address, out descriptor))
        {
            return;
        }

        if (!TryResolveDescriptorHashFromAddressLive(descriptor, out var hashedCid))
        {
            return;
        }

        if (!IsIdentHash(hashedCid))
        {
            if (_charaHandler is not null && _charaHandler.Address == msg.Address)
            {
                HandleVisibilityLoss(logChange: true, cancellationReason: "hash mismatch");
            }

            return;
        }

        HandleActorTracked(descriptor);
    }

    private void HandleActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (_charaHandler is null || _charaHandler.Address != msg.Address)
        {
            return;
        }

        HandleVisibilityLoss(logChange: true);
    }

    private void TryAdoptLastKnownAddress()
    {
        if (!_pendingLastKnownAdopt)
            return;

        _pendingLastKnownAdopt = false;
        if (IsVisible || IsPaused())
            return;

        if (_lastKnownAddress == nint.Zero)
            return;

        if (!_actorObjectService.TryResolveDescriptorByAddress(_lastKnownAddress, out var descriptor))
            return;

        // adopt descriptor first so downstream visibility handling can use normal tracked lookup
        _actorObjectService.AdoptDescriptor(descriptor);
        if (TryResolveDescriptorHash(descriptor, out var hashedCid)
            && IsIdentHash(hashedCid))
        {
            HandleActorTracked(descriptor);
        }
    }

    private void HandleActorTracked(ActorObjectService.ActorDescriptor descriptor)
    {
        if (!TryResolveDescriptorHash(descriptor, out var hashedCid))
            return;

        if (!IsIdentHash(hashedCid))
            return;

        if (descriptor.Address == nint.Zero)
            return;

        UpdateLastKnownActor(descriptor);
        RefreshTrackedHandler(descriptor);
        QueueActorInitialization(descriptor);
        if (!IsVisible
            && !IsPaused()
            && _charaHandler is not null
            && PlayerCharacter != nint.Zero)
        {
            HandleVisibilityGain(Guid.NewGuid());
        }
    }

    public PairVisibilityDebugInfo GetVisibilityDebugInfo()
    {
        var handlerAddress = _charaHandler?.Address ?? nint.Zero;
        var currentTracked = _currentTrackedAddress;
        var lastKnown = _lastKnownAddress;
        var lastKnownName = _lastKnownName;
        var hooksActive = _actorObjectService.HooksActive;
        var trackedByHash = nint.Zero;
        if (!string.IsNullOrEmpty(Ident)
            && _actorObjectService.TryGetTrackedActorByHash(Ident, out var byHash))
        {
            trackedByHash = byHash.Address;
        }

        var isTracked = false;
        string? resolvedHash = null;
        if (handlerAddress != nint.Zero
            && _actorObjectService.TryGetTrackedDescriptor(handlerAddress, out var tracked))
        {
            isTracked = true;
            if (TryResolveDescriptorHashFromAddress(tracked, out var resolved))
                resolvedHash = resolved;
        }

        return new PairVisibilityDebugInfo(
            hooksActive,
            handlerAddress,
            currentTracked,
            lastKnown,
            lastKnownName,
            isTracked,
            trackedByHash,
            resolvedHash,
            _runtimeCoordinator.LastVisibilityLossReason,
            _runtimeCoordinator.LastVisibilityLossAt);
    }

    private void SubscribeAddressTracking()
    {
        lock (_addressTrackingGate)
        {
            if (_addressTrackingSubscribed)
            {
                return;
            }

            Mediator.Subscribe<ActorAddressTrackedMessage>(this, msg => HandleActorAddressTracked(msg));
            _addressTrackingSubscribed = true;
        }
    }

    private bool TryResolveActorOnDemand()
    {
        // prefer hash lookups and known tracked addresses before visibility loss
        if (IsPaused())
            return false;

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (TryResolveActorDescriptorByHash(out var descriptor)
            || TryResolveActorDescriptorByKnownAddress(out descriptor))
        {
            if (IsVisible && _currentTrackedAddress == descriptor.Address)
                return true;

            HandleActorTracked(descriptor);
            return true;
        }

        if (IsVisible)
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "not in snapshot");
        }

        return false;
    }

    private bool HasTrackedActorCandidate()
    {
        // keep lightweight candidate checks to avoid marking handler invalid
        if (string.IsNullOrEmpty(Ident))
            return false;

        if (TryResolveActorDescriptorByHash(out var descriptor)
            || TryResolveActorDescriptorByKnownAddress(out descriptor))
        {
            UpdateLastKnownActor(descriptor);
            return true;
        }

        return _currentTrackedAddress != nint.Zero || _lastKnownAddress != nint.Zero;
    }

    private nint GetValidatedActorAddress()
    {
        // validate cached tracked address against hash and fall back to hash lookups
        var address = _currentTrackedAddress;
        if (address == nint.Zero)
        {
            if (TryResolveActorDescriptorByHash(out var byHash))
            {
                UpdateLastKnownActor(byHash);
                return byHash.Address;
            }

            LogActorAddressValidationFailure("no current tracked address", address);
            return nint.Zero;
        }

        if (_actorObjectService.HooksActive
            && _actorObjectService.TryGetTrackedDescriptor(address, out var descriptor))
        {
            if (TryResolveDescriptorHashFromAddress(descriptor, out var hash))
            {
                if (IsIdentHash(hash))
                {
                    return address;
                }

                LogActorAddressValidationFailure("tracked address hash mismatch", address);
            }
            else
            {
                // keep the tracked address while hash lookup is unavailable
                return address;
            }
        }

        if (TryResolveActorDescriptorByHash(out var trackedByHash))
        {
            UpdateLastKnownActor(trackedByHash);
            return trackedByHash.Address;
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(address, out var resolvedHash))
        {
            if (IsIdentHash(resolvedHash))
            {
                return address;
            }

            LogActorAddressValidationFailure("live hash mismatch", address);
            return nint.Zero;
        }

        LogActorAddressValidationFailure("hash lookup unavailable", address);
        return nint.Zero;
    }

    private bool TryResolveActorDescriptorByHash(out ActorObjectService.ActorDescriptor descriptor)
    {
        descriptor = default;
        if (string.IsNullOrEmpty(Ident))
        {
            return false;
        }

        if (_actorObjectService.TryGetVisibleActorByHash(Ident, out descriptor)
            && descriptor.Address != nint.Zero)
        {
            return true;
        }

        return _actorObjectService.TryGetTrackedActorByHash(Ident, out descriptor)
            && descriptor.Address != nint.Zero;
    }

    private bool TryResolveActorDescriptorByKnownAddress(out ActorObjectService.ActorDescriptor descriptor)
    {
        var handlerAddress = _charaHandler?.Address ?? nint.Zero;
        if (TryResolveActorDescriptorForAddress(handlerAddress, out descriptor))
        {
            return true;
        }

        if (_currentTrackedAddress != handlerAddress
            && TryResolveActorDescriptorForAddress(_currentTrackedAddress, out descriptor))
        {
            return true;
        }

        if (_lastKnownAddress != handlerAddress
            && _lastKnownAddress != _currentTrackedAddress
            && TryResolveActorDescriptorForAddress(_lastKnownAddress, out descriptor))
        {
            return true;
        }

        descriptor = default;
        return false;
    }

    private bool TryResolveActorDescriptorForAddress(nint address, out ActorObjectService.ActorDescriptor descriptor)
    {
        descriptor = default;
        if (address == nint.Zero)
        {
            return false;
        }

        var hasTrackedDescriptor = _actorObjectService.TryGetTrackedDescriptor(address, out descriptor);
        if (!hasTrackedDescriptor
            && !_actorObjectService.TryResolveDescriptorByAddress(address, out descriptor))
        {
            return false;
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Player
            || descriptor.Address == nint.Zero)
        {
            return false;
        }

        if (!TryResolveDescriptorHashFromAddress(descriptor, out var resolvedHash)
            || !IsIdentHash(resolvedHash))
        {
            return false;
        }

        if (!hasTrackedDescriptor)
        {
            _actorObjectService.AdoptDescriptor(descriptor);
        }

        return true;
    }

    private void LogActorAddressValidationFailure(string reason, nint candidateAddress)
    {
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug(
            "{handler}: actor address validation failed ({reason}) current=0x{current:X} last=0x{last:X} candidate=0x{candidate:X}",
            GetLogIdentifier(),
            reason,
            (long)_currentTrackedAddress,
            (long)_lastKnownAddress,
            (long)candidateAddress);
    }

    private void QueueActorInitialization(ActorObjectService.ActorDescriptor descriptor)
    {
        lock (_actorInitializationGate)
        {
            _pendingActorDescriptor = descriptor;
            if (_actorInitializationInProgress)
            {
                return;
            }

            _actorInitializationInProgress = true;
        }

        _ = Task.Run(InitializeFromTrackedAsync);
    }

    private async Task InitializeFromTrackedAsync()
    {
        try
        {
            await ActorInitializationLimiter.WaitAsync().ConfigureAwait(false);
            while (true)
            {
                ActorObjectService.ActorDescriptor? descriptor;
                lock (_actorInitializationGate)
                {
                    descriptor = _pendingActorDescriptor;
                    _pendingActorDescriptor = null;
                }

                if (!descriptor.HasValue)
                {
                    break;
                }

                if (_frameworkUpdateSubscribed && _actorObjectService.HooksActive)
                {
                    Mediator.Unsubscribe<FrameworkUpdateMessage>(this);
                    _frameworkUpdateSubscribed = false;
                }

                if (string.IsNullOrEmpty(PlayerName) || _charaHandler is null)
                {
                    Logger.LogDebug("Actor tracked for {handler}, initializing from hook", GetLogIdentifier());
                    Initialize(descriptor.Value.Name, descriptor.Value.Address);
                    Mediator.Publish(new EventMessage(new Event(PlayerName, GetPrimaryUserData(), nameof(PairHandler), EventSeverity.Informational,
                        $"Initializing User For Character {descriptor.Value.Name}")));
                }

                RefreshTrackedHandler(descriptor.Value);
                TryHandleVisibilityUpdate();
                if (!IsVisible
                    && !IsPaused()
                    && _charaHandler is not null
                    && _charaHandler.Address != nint.Zero)
                {
                    HandleVisibilityGain(Guid.NewGuid());
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to initialize {handler} from tracked actor", GetLogIdentifier());
        }
        finally
        {
            ActorInitializationLimiter.Release();
            lock (_actorInitializationGate)
            {
                _actorInitializationInProgress = false;
                if (_pendingActorDescriptor.HasValue)
                {
                    _actorInitializationInProgress = true;
                    _ = Task.Run(InitializeFromTrackedAsync);
                }
            }
        }
    }

    private void RefreshTrackedHandler(ActorObjectService.ActorDescriptor descriptor)
    {
        if (_charaHandler is null)
            return;

        if (descriptor.Address == nint.Zero)
            return;

        if (_charaHandler.Address == descriptor.Address)
            return;

        _charaHandler.Refresh();
    }

    private bool TryConstructHandlerFromTracking()
    {
        // first refresh existing handler, then construct from tracked actor only when hash validation succeeds
        if (_charaHandler is not null)
        {
            if (PlayerCharacter != IntPtr.Zero)
                return true;

            _charaHandler.Refresh();
            if (PlayerCharacter != IntPtr.Zero)
                return true;
        }

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (!TryResolveActorDescriptorByHash(out var descriptor)
            && !TryResolveActorDescriptorByKnownAddress(out descriptor))
            return false;

        UpdateLastKnownActor(descriptor);
        if (_charaHandler is not null)
        {
            _charaHandler.Refresh();
            return PlayerCharacter != IntPtr.Zero;
        }

        Logger.LogDebug("Constructing handler for {handler} from tracked actor addr=0x{addr:X}", GetLogIdentifier(), descriptor.Address);
        Initialize(descriptor.Name, descriptor.Address);

        return _charaHandler is not null && PlayerCharacter != IntPtr.Zero;
    }

    private bool TryResolveDescriptorHashFromAddress(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        return TryResolveDescriptorHashCore(
            descriptor,
            out hashedCid,
            DescriptorHashResolution.AllowActorCacheFallback | DescriptorHashResolution.AllowDescriptorFallback,
            requireLiveLookup: false);
    }

    private bool TryResolveDescriptorHashFromAddressLive(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        return TryResolveDescriptorHashCore(
            descriptor,
            out hashedCid,
            DescriptorHashResolution.AllowActorCacheFallback,
            requireLiveLookup: true);
    }

    private bool TryResolveDescriptorHash(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        return TryResolveDescriptorHashCore(
            descriptor,
            out hashedCid,
            DescriptorHashResolution.AllowDescriptorFallback,
            requireLiveLookup: false);
    }

    private bool TryResolveDescriptorHashCore(
        ActorObjectService.ActorDescriptor descriptor,
        out string hashedCid,
        DescriptorHashResolution options,
        bool requireLiveLookup)
    {
        hashedCid = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Player || descriptor.Address == nint.Zero)
        {
            return false;
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        // actor cache fallback is valid for tracked addresses when lookup misses
        if (options.HasFlag(DescriptorHashResolution.AllowActorCacheFallback)
            && _actorObjectService.TryGetHashedCidFromAddress(descriptor.Address, out resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        if (requireLiveLookup)
        {
            return false;
        }

        // descriptor fallback is last resort
        if (!options.HasFlag(DescriptorHashResolution.AllowDescriptorFallback))
        {
            return false;
        }

        hashedCid = descriptor.HashedContentId ?? string.Empty;
        return !string.IsNullOrEmpty(hashedCid);
    }

    private void UpdateLastKnownActor(ActorObjectService.ActorDescriptor descriptor)
    {
        _currentTrackedAddress = descriptor.Address;
        _lastKnownAddress = descriptor.Address;
        _lastKnownObjectIndex = descriptor.ObjectIndex;
        if (!string.IsNullOrEmpty(descriptor.Name))
        {
            _lastKnownName = descriptor.Name;
        }
    }

    private void UpdateLastKnownActor(nint address, string? name)
    {
        if (address != nint.Zero)
        {
            _currentTrackedAddress = address;
            _lastKnownAddress = address;
        }

        if (!string.IsNullOrEmpty(name))
        {
            _lastKnownName = name;
        }
    }
}
