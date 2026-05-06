using LightlessSync.API.Data.Enum;
using LightlessSync.Utils;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    internal PairSoundActivityInfo? GetRecentSoundActivity()
        => _soundActivityMonitor.GetActivityFor(this);

    internal void ClearRecentSoundActivity()
        => _soundActivityMonitor.ClearFor(this);

    internal bool TryResolveSoundSource(nint address, out ObjectKind sourceObjectKind)
    {
        if (address == nint.Zero)
        {
            sourceObjectKind = ObjectKind.Player;
            return false;
        }

        if (_actorObjectService.TryResolveDescriptorByAddressOnFrameworkThread(address, out var descriptor))
        {
            if (descriptor.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Pc
                && (descriptor.Address == PlayerCharacter
                    || (!string.IsNullOrEmpty(descriptor.HashedContentId) && IsIdentHash(descriptor.HashedContentId))))
            {
                sourceObjectKind = ObjectKind.Player;
                return true;
            }

            var playerEntityId = PlayerCharacterId;
            if (descriptor.OwnedKind.HasValue
                && ActorEntityIdUtils.IsValid(descriptor.OwnerEntityId)
                && ActorEntityIdUtils.IsValid(playerEntityId)
                && descriptor.OwnerEntityId == playerEntityId)
            {
                sourceObjectKind = descriptor.OwnedKind.Value;
                return true;
            }
        }

        if (address == PlayerCharacter)
        {
            sourceObjectKind = ObjectKind.Player;
            return true;
        }

        foreach (var (objectKind, ownedHandler) in _ownedObjectHandlers)
        {
            if (ownedHandler.MatchesRenderedAddress(address))
            {
                sourceObjectKind = objectKind;
                return true;
            }
        }

        sourceObjectKind = ObjectKind.Player;
        return false;
    }

}
