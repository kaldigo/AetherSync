using LightlessSync.Objects.Models;
using LightlessSync.Objects.Runtime;

namespace LightlessSync.Objects.UI.TitleBar;

internal readonly record struct TitleBarIndicatorContext(
    IReadOnlyList<ObjectSnapshot> PlacedObjects,
    int FurnitureCount)
{
    public static TitleBarIndicatorContext Create(IReadOnlyList<ObjectSnapshot> placedObjects)
        => new(placedObjects, HousingFurnitureCounter.Count(placedObjects));
}
