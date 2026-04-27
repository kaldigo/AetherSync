using LightlessSync.Objects.Api;
using System.Text.Json;

namespace LightlessSync.Objects.Utils;

internal static class ObjectLayoutFileUtility
{
    public static string ResolveImportedLayoutName(string fileName, string path)
    {
        var sanitizedName = string.IsNullOrWhiteSpace(fileName)
            ? Path.GetFileNameWithoutExtension(path)
            : ObjectStringUtility.TrimOrEmpty(fileName);
        return string.IsNullOrWhiteSpace(sanitizedName)
            ? "Imported Layout"
            : sanitizedName;
    }

    public static string BuildExportFileName(string layoutName)
    {
        var sanitizedName = string.IsNullOrWhiteSpace(layoutName)
            ? "layout"
            : string.Join("_", layoutName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (string.IsNullOrWhiteSpace(sanitizedName))
        {
            sanitizedName = "layout";
        }

        return sanitizedName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? sanitizedName
            : $"{sanitizedName}.json";
    }

    public static bool LooksLikeObjectLayout(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
           && TryGetPropertyCaseInsensitive(root, nameof(ObjectLayoutFileDocument.FormatVersion), out _)
           && TryGetPropertyCaseInsensitive(root, nameof(ObjectLayoutFileDocument.Objects), out _);

    public static bool LooksLikeMakePlaceLayout(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
           && (TryGetPropertyCaseInsensitive(root, "interiorFurniture", out _)
               || TryGetPropertyCaseInsensitive(root, "exteriorFurniture", out _));

    public static bool TryGetPropertyCaseInsensitive(JsonElement element, string propertyName, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            value = property.Value;
            return true;
        }

        value = default;
        return false;
    }
}
