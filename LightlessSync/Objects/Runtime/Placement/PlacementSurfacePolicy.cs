using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Utils;

namespace LightlessSync.Objects.Runtime;

internal static class PlacementSurfacePolicy
{
    public const ulong FloorMaterial = 0x10000;
    public const ulong TabletopMaterial = 0x80000;
    public const ulong WallMaterial = 0x100000;

    public static bool TryValidateSurface(
        HousingFurnitureMetadata metadata,
        ObjectSurfaceHit hit,
        out string errorMessage)
    {
        if (hit.Material == 0)
        {
            errorMessage = "Housing mode requires a collision material hit.";
            return false;
        }

        if (AllowsSurface(metadata, hit))
        {
            errorMessage = string.Empty;
            return true;
        }

        errorMessage = metadata.Surface switch
        {
            HousingPlacementSurface.Wall     => "Wall-mounted furniture requires a wall placement surface.",
            HousingPlacementSurface.Tabletop => "Tabletop furniture requires a floor or tabletop placement surface.",
            _                                => "Floor furniture requires a floor placement surface.",
        };
        return false;
    }

    public static bool AllowsSurface(HousingFurnitureMetadata metadata, ObjectSurfaceHit hit)
        => hit.HasMaterial(ResolveAllowedMaterialMask(metadata));

    public static ulong ResolveAllowedMaterialMask(HousingFurnitureMetadata metadata)
        => metadata.Surface switch
        {
            HousingPlacementSurface.Wall     => WallMaterial,
            HousingPlacementSurface.Tabletop => FloorMaterial | TabletopMaterial,
            _                                => FloorMaterial,
        };
}
