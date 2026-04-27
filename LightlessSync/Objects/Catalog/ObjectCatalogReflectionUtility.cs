using System.Collections.Concurrent;
using System.Reflection;

namespace LightlessSync.Objects.Catalog;

internal static class ObjectCatalogReflectionUtility
{
    private static readonly BindingFlags PublicInstance = BindingFlags.Instance | BindingFlags.Public;
    private static readonly ConcurrentDictionary<(Type Type, string Name), PropertyInfo?> NamedPropertyCache = new();
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> ReadablePropertyCache = new();

    public static PropertyInfo? GetReadableProperty(Type type, string propertyName)
        => NamedPropertyCache.GetOrAdd((type, propertyName), static key =>
        {
            PropertyInfo? property = key.Type.GetProperty(key.Name, PublicInstance);
            return property is not null && property.GetIndexParameters().Length == 0
                ? property
                : null;
        });

    public static PropertyInfo[] GetReadableProperties(Type type)
        => ReadablePropertyCache.GetOrAdd(type, static resolvedType =>
            resolvedType
                .GetProperties(PublicInstance)
                .Where(static property => property.GetIndexParameters().Length == 0)
                .ToArray());

    public static object? TryGetValue(object? value, string propertyName)
    {
        if (value is null)
        {
            return null;
        }

        PropertyInfo? property = GetReadableProperty(value.GetType(), propertyName);
        if (property is null)
        {
            return null;
        }

        try
        {
            return property.GetValue(value);
        }
        catch
        {
            return null;
        }
    }
}
