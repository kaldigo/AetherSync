using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    private void HandleActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind != DalamudObjectKind.Pc)
            return;

        if (string.IsNullOrEmpty(Ident))
        {
            return;
        }

        if (!_actorObjectService.TryResolveDescriptorByAddress(msg.Address, out var descriptor))
        {
            return;
        }

        var hashedCid = !string.IsNullOrEmpty(msg.HashedContentId)
            ? msg.HashedContentId
            : descriptor.HashedContentId;
        if (string.IsNullOrEmpty(hashedCid)
            && !TryResolveDescriptorHashFromAddressLive(descriptor, out hashedCid))
        {
            return;
        }

        if (!IsIdentHash(hashedCid))
        {
            if (_currentTrackedAddress == msg.Address || _lastKnownAddress == msg.Address)
            {
                HandleVisibilityLoss(cancellationReason: "hash mismatch");
            }

            return;
        }

        _ = HandleActorTracked(descriptor, trustedHashedCid: hashedCid);
    }

    private void HandleActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind != DalamudObjectKind.Pc)
            return;

        if (_currentTrackedAddress != msg.Address && _lastKnownAddress != msg.Address)
        {
            return;
        }

        if (!string.IsNullOrEmpty(msg.HashedContentId) && !IsIdentHash(msg.HashedContentId))
        {
            return;
        }

        HandleVisibilityLoss(cancellationReason: $"tracked address untracked ({msg.Name} idx={msg.ObjectIndex})");
    }

    private void HandleActorAddressReplaced(ActorAddressReplacedMessage msg)
    {
        if (msg.OldAddress == nint.Zero || msg.NewAddress == nint.Zero || msg.OldAddress == msg.NewAddress)
        {
            return;
        }

        if (msg.ObjectKind != DalamudObjectKind.Pc)
            return;

        if (_currentTrackedAddress != msg.OldAddress && _lastKnownAddress != msg.OldAddress)
        {
            return;
        }

        if (!string.IsNullOrEmpty(msg.HashedContentId) && !IsIdentHash(msg.HashedContentId))
        {
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.NewAddress, out var replacement)
            && !TryResolveActorDescriptorByHash(out replacement))
        {
            return;
        }

        if (replacement.Address == nint.Zero || replacement.Address == msg.OldAddress)
        {
            return;
        }

        var trustedHash = !string.IsNullOrEmpty(msg.HashedContentId)
            ? msg.HashedContentId
            : replacement.HashedContentId;
        _ = HandleActorTracked(replacement, allowVisibleRebind: true, trustedHashedCid: trustedHash);
    }

    private void TryAdoptLastKnownAddress()
    {
        if (!_pendingLastKnownAdopt)
            return;

        _pendingLastKnownAdopt = false;
        if (IsVisible || IsPauseBlockingRuntimeWork())
            return;

        if (_lastKnownAddress == nint.Zero)
            return;

        if (!_actorObjectService.TryResolveDescriptorByAddress(_lastKnownAddress, out var descriptor))
            return;

        // adopt descriptor first so downstream visibility handling can use normal tracked lookup
        _actorObjectService.AdoptDescriptor(descriptor);
        if (TryResolveDescriptorHashFromAddressLive(descriptor, out var hashedCid)
            && IsIdentHash(hashedCid))
        {
            _ = HandleActorTracked(descriptor);
        }
    }

    private bool HandleActorTracked(
        ActorObjectService.ActorDescriptor descriptor,
        bool allowVisibleRebind = false,
        string? trustedHashedCid = null)
    {
        var hashedCid = trustedHashedCid ?? string.Empty;
        var trustTrackedDescriptor = !string.IsNullOrEmpty(hashedCid);
        if (!trustTrackedDescriptor
            && !TryResolveDescriptorHashFromAddressLive(descriptor, out hashedCid))
        {
            return false;
        }

        if (!IsIdentHash(hashedCid))
            return false;

        if (descriptor.Address == nint.Zero)
            return false;

        if (!allowVisibleRebind
            && _actorObjectService.HooksActive
            && IsVisible
            && _currentTrackedAddress != nint.Zero
            && _currentTrackedAddress != descriptor.Address)
        {
            return false;
        }

        UpdateLastKnownActor(descriptor);
        UpdateResolvedPlayerName(descriptor.Name);
        InitializeFromTrackedDescriptor(descriptor, trustTrackedDescriptor);
        return _currentTrackedAddress == descriptor.Address;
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
            _lastVisibilityLossReason,
            _lastVisibilityLossAt);
    }

    internal void RouteActorAddressTracked(ActorAddressTrackedMessage msg)
        => HandleActorAddressTracked(msg);

    internal void RouteActorAddressUntracked(ActorAddressUntrackedMessage msg)
        => HandleActorAddressUntracked(msg);

    internal void RouteActorAddressReplaced(ActorAddressReplacedMessage msg)
        => HandleActorAddressReplaced(msg);

    internal void RouteOwnedObjectSlotChanged(OwnedObjectSlotChangedMessage msg)
    {
        _ownedObjectSyncCoordinator.HandleOwnedSlotChanged(msg);
        if (msg.OwnedKind == ObjectKind.MinionOrMount
            && msg.CurrentAddress != nint.Zero
            && PlayerCharacterId == msg.CurrentOwnerEntityId
            && _inboundFilterPolicy.RequiresMinionOrMountReevaluation)
        {
            ApplyLastReceivedData(forced: true);
        }
    }

    internal void RouteDelayedFrameworkUpdate()
        => HandleDelayedFrameworkUpdate();

    private bool TryResolveActorOnDemand(bool allowHooksBootstrap = false)
    {
        // prefer hash lookups and known tracked addresses before visibility loss
        if (IsPauseBlockingRuntimeWork())
            return false;

        // in hooks mode, allow only explicit bootstrap callers
        if (_actorObjectService.HooksActive && !allowHooksBootstrap)
            return false;

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (TryResolveActorDescriptorByHash(out var descriptor)
            || TryResolveActorDescriptorByKnownAddress(out descriptor))
        {
            if (IsVisible && _currentTrackedAddress == descriptor.Address)
            {
                return true;
            }

            return HandleActorTracked(descriptor);
        }

        return false;
    }

    private void TryBootstrapActorBindingForOnlineInit()
    {
        if (_lifecycleState == PairLifecycleState.Reloading || IsPauseBlockingRuntimeWork())
            return;

        if (_actorObjectService.HooksActive)
        {
            _ = TryBootstrapFromTrackerSnapshot();
            return;
        }

        TryAdoptLastKnownAddress();
        _ = TryResolveActorOnDemand();
    }

    private bool TryBootstrapFromTrackerSnapshot()
    {
        if (IsPauseBlockingRuntimeWork() || string.IsNullOrEmpty(Ident))
            return false;

        if (!_actorObjectService.TryGetVisibleActorByHash(Ident, out var descriptor)
            && !_actorObjectService.TryGetTrackedActorByHashSnapshot(Ident, out descriptor))
        {
            return false;
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Pc || descriptor.Address == nint.Zero)
            return false;

        if (_actorObjectService.DrawHooksActive
            && !_actorObjectService.HasRenderedPlayerAddress(descriptor.Address))
        {
            return false;
        }

        return HandleActorTracked(descriptor, trustedHashedCid: Ident);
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
            if (TryResolveDescriptorHashFromAddressLive(descriptor, out var hash))
            {
                if (IsIdentHash(hash))
                {
                    UpdateResolvedPlayerName(descriptor.Name);
                    return address;
                }

                LogActorAddressValidationFailure("tracked address hash mismatch", address);
            }
            else
            {
                LogActorAddressValidationFailure("tracked address hash unavailable", address);
            }
        }

        if (TryResolveActorDescriptorByHash(out var trackedByHash))
        {
            if (TryResolveDescriptorHashFromAddressLive(trackedByHash, out var trackedByHashLive)
                && IsIdentHash(trackedByHashLive))
            {
                UpdateLastKnownActor(trackedByHash);
                UpdateResolvedPlayerName(trackedByHash.Name);
                return trackedByHash.Address;
            }

            LogActorAddressValidationFailure("tracked-by-hash live validation failed", trackedByHash.Address);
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

        if (_actorObjectService.TryGetTrackedActorByHashSnapshot(Ident, out descriptor)
            && descriptor.Address != nint.Zero)
        {
            return true;
        }

        if (!_framework.IsInFrameworkUpdateThread)
        {
            return false;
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
        if (!hasTrackedDescriptor && !_actorObjectService.TryResolveDescriptorByAddress(address, out descriptor))
        {
            return false;
        }

        if (descriptor.ObjectKind != DalamudObjectKind.Pc
            || descriptor.Address == nint.Zero)
        {
            return false;
        }

        if (!TryResolveDescriptorHashFromAddressLive(descriptor, out var resolvedHash)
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

    private void InitializeFromTrackedDescriptor(ActorObjectService.ActorDescriptor descriptor, bool trustTrackedDescriptor = false)
    {
        var resolvedDescriptor = descriptor;
        if (!trustTrackedDescriptor
            && !TryResolveActorDescriptorForAddress(descriptor.Address, out resolvedDescriptor)
            && !TryResolveActorDescriptorByHash(out resolvedDescriptor))
        {
            return;
        }

        if (resolvedDescriptor.ObjectKind != DalamudObjectKind.Pc || resolvedDescriptor.Address == nint.Zero)
        {
            return;
        }

        if (string.IsNullOrEmpty(PlayerName)
            || _charaHandler is null
            || _charaHandler.Address == nint.Zero
            || _charaHandler.Address != resolvedDescriptor.Address)
        {
            Logger.LogDebug("Actor tracked for {handler}, initializing from hook", GetLogIdentifier());
            Initialize(resolvedDescriptor.Name, resolvedDescriptor.Address);
            Mediator.Publish(new EventMessage(new Event(PlayerName, GetPrimaryUserData(), nameof(PairHandler), EventSeverity.Informational,
                $"Initializing User For Character {resolvedDescriptor.Name}")));
        }

        TryHandleVisibilityUpdate();
        if (!IsVisible
            && !IsPauseBlockingRuntimeWork()
            && _charaHandler is not null
            && _charaHandler.Address != nint.Zero
            && CanPromoteToVisible(resolvedDescriptor))
        {
            HandleVisibilityGain(Guid.NewGuid());
        }
    }

    private bool TryConstructHandlerFromTracking()
    {
        // first refresh existing handler, then construct from tracked actor only when hash validation succeeds
        if (_charaHandler is not null)
        {
            if (PlayerCharacter != IntPtr.Zero)
                return true;

            if (!_framework.IsInFrameworkUpdateThread)
                return false;

            _charaHandler.Refresh();
            if (PlayerCharacter != IntPtr.Zero)
                return true;
        }

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (!_framework.IsInFrameworkUpdateThread)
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

    private bool CanPromoteToVisible(ActorObjectService.ActorDescriptor descriptor)
    {
        if (!_actorObjectService.DrawHooksActive)
        {
            return true;
        }

        return _actorObjectService.HasRenderedPlayerAddress(descriptor.Address);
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
            DescriptorHashResolution.None,
            requireLiveLookup: true);
    }


    private bool TryResolveDescriptorHashCore(
        ActorObjectService.ActorDescriptor descriptor,
        out string hashedCid,
        DescriptorHashResolution options,
        bool requireLiveLookup)
    {
        hashedCid = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Pc || descriptor.Address == nint.Zero)
        {
            return false;
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        if (requireLiveLookup)
        {
            return false;
        }

        // actor cache fallback is valid for tracked addresses when lookup misses
        if (options.HasFlag(DescriptorHashResolution.AllowActorCacheFallback)
            && _actorObjectService.TryGetHashedCidFromAddressSnapshot(descriptor.Address, out resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        if (options.HasFlag(DescriptorHashResolution.AllowActorCacheFallback)
            && _framework.IsInFrameworkUpdateThread
            && _actorObjectService.TryGetHashedCidFromAddressOnFrameworkThread(descriptor.Address, out resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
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

    private void UpdateResolvedPlayerName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        if (string.Equals(PlayerName, name, StringComparison.Ordinal))
        {
            return;
        }

        PlayerName = name;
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
