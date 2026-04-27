using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;
using System.Reflection;

namespace LightlessSync.Objects.Catalog;

internal static class ObjectCatalogLabelResolver
{
    private static readonly string[] PreferredNamePropertyNames =
    [
        "Item",
        "PlaceName",
        "Name",
        "Singular",
        "ItemName",
        "ValueNullable",
        "Value",
    ];

    private static readonly string[] LinkedValuePropertyNames =
    [
        "ValueNullable",
        "Value",
        "Row",
    ];

    public static string BuildItemLabel(object? itemLink, string fallback)
    {
        var name = TryExtractBestName(ResolveLinkedRowValue(itemLink), 2);
        return string.IsNullOrWhiteSpace(name)
            ? fallback
            : name;
    }

    public static string BuildPathLabel(string source, string path)
    {
        var fileName = Path.GetFileNameWithoutExtension(path);
        var name = NormalizeLabel(fileName);
        return string.IsNullOrWhiteSpace(name)
            ? source
            : name;
    }

    public static string NormalizeLabel(string text)
        => ObjectStringUtility.TrimOrEmpty(text.Replace('\n', ' ').Replace('\r', ' '));

    public static string? TryExtractLabel(object? value, int depth = 2)
        => TryExtractBestName(value, depth);

    public static object? ResolveLinkedValue(object? value)
        => ResolveLinkedRowValue(value);

    private static string? TryExtractBestName(object? value, int depth)
    {
        value = ResolveLinkedRowValue(value);
        if (value is null || depth < 0)
        {
            return null;
        }

        if (TryExtractLeafName(value, out var directName))
        {
            return directName;
        }

        var type = value.GetType();
        foreach (var propertyName in PreferredNamePropertyNames)
        {
            PropertyInfo? property = ObjectCatalogReflectionUtility.GetReadableProperty(type, propertyName);
            if (property is null)
            {
                continue;
            }

            try
            {
                var propertyValue = property.GetValue(value);
                var nestedName = TryExtractBestName(propertyValue, depth - 1);
                if (!string.IsNullOrWhiteSpace(nestedName))
                {
                    return nestedName;
                }
            }
            catch
            {
                // ignore optional row access failures
            }
        }

        foreach (PropertyInfo property in ObjectCatalogReflectionUtility.GetReadableProperties(type))
        {
            try
            {
                var nestedName = TryExtractBestName(property.GetValue(value), depth - 1);
                if (!string.IsNullOrWhiteSpace(nestedName))
                {
                    return nestedName;
                }
            }
            catch
            {
                // ignore optional row access failures
            }
        }

        return null;
    }

    private static object? ResolveLinkedRowValue(object? value)
    {
        if (value is null)
        {
            return null;
        }

        var type = value.GetType();
        foreach (string propertyName in LinkedValuePropertyNames)
        {
            PropertyInfo? property = ObjectCatalogReflectionUtility.GetReadableProperty(type, propertyName);
            if (property is null)
            {
                continue;
            }

            try
            {
                var propertyValue = property.GetValue(value);
                if (propertyValue is not null)
                {
                    return propertyValue;
                }
            }
            catch
            {
                // ignore optional row access failures while following links
            }
        }

        return value;
    }

    private static bool TryExtractLeafName(object value, out string? name)
    {
        name = null;
        if (value is string text)
        {
            var trimmed = ObjectStringUtility.TrimOrEmpty(text);
            if (IsUsefulLabel(trimmed))
            {
                name = trimmed;
                return true;
            }

            return false;
        }

        var type = value.GetType();
        if (type.IsPrimitive || type.IsEnum)
        {
            return false;
        }

        var textValue = ObjectStringUtility.TrimOrEmpty(value.ToString());
        if (!IsUsefulLabel(textValue))
        {
            return false;
        }

        name = textValue;
        return true;
    }

    private static bool IsUsefulLabel(string value)
        => !string.IsNullOrWhiteSpace(value)
            && !value.All(static c => char.IsDigit(c))
            && !ObjectPathRules.IsCatalogModelPath(value)
            && !ObjectPathRules.IsCatalogSharedGroupPath(value)
            && !ObjectPathRules.IsVfxPath(value)
            && !value.StartsWith("Lumina.", StringComparison.Ordinal)
            && !value.StartsWith("System.", StringComparison.Ordinal);
}
