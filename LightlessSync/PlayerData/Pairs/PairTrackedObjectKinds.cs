using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared object kind and value rules for pair change types </summary>
internal static class PairTrackedObjectKinds
{
    public static readonly ObjectKind[] All =
    [
        ObjectKind.Player,
        ObjectKind.MinionOrMount,
        ObjectKind.Pet,
        ObjectKind.Companion,
        ObjectKind.FashionAccessory
    ];

    public static readonly ObjectKind[] Owned = [.. All.Where(static kind => kind != ObjectKind.Player)];
}