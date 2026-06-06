using LightlessSync.API.Data.Enum;
using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared owned object address resolution rules for pair runtime and handler paths </summary>
internal static class PairOwnedObjectAddressResolver
{
    public static Task<nint> ResolveAddressAsync(
        DalamudUtilService dalamudUtil,
        ObjectKind objectKind,
        nint playerAddress)
        => objectKind switch
        {
            ObjectKind.Companion        => dalamudUtil.GetCompanionAsync(playerAddress),
            ObjectKind.FashionAccessory => dalamudUtil.GetFashionAccessoryAsync(playerAddress),
            ObjectKind.MinionOrMount    => dalamudUtil.GetMinionOrMountAsync(playerAddress),
            ObjectKind.Pet              => dalamudUtil.GetPetAsync(playerAddress),
            _                           => Task.FromResult(nint.Zero),
        };

}
