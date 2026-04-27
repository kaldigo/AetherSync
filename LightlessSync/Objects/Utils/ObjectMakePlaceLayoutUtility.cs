using LightlessSync.Objects.Api;

namespace LightlessSync.Objects.Utils;

internal static class ObjectMakePlaceLayoutUtility
{
    public static IReadOnlyList<ObjectMakePlaceFurnitureDocument> FlattenFurnitureTree(IEnumerable<ObjectMakePlaceFurnitureDocument> furniture)
    {
        List<ObjectMakePlaceFurnitureDocument> flattened = [];
        AppendFlattenedFurniture(flattened, furniture);
        return flattened;
    }

    public static int CountFurnitureTree(IEnumerable<ObjectMakePlaceFurnitureDocument> furniture)
    {
        var count = 0;
        foreach (var entry in furniture)
        {
            count++;
            count += CountFurnitureTree(entry.Attachments ?? []);
        }

        return count;
    }

    private static void AppendFlattenedFurniture(List<ObjectMakePlaceFurnitureDocument> flattened, IEnumerable<ObjectMakePlaceFurnitureDocument> furniture)
    {
        foreach (var entry in furniture)
        {
            flattened.Add(entry);
            AppendFlattenedFurniture(flattened, entry.Attachments ?? []);
        }
    }
}
