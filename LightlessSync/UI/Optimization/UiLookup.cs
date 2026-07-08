namespace LightlessSync.UI.Optimization;

internal static class UiLookup
{
    public static Dictionary<TKey, TItem> IndexFirst<TItem, TKey>(
        IEnumerable<TItem> items,
        Func<TItem, TKey?> keySelector,
        int capacity = 0,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        var indexed = new Dictionary<TKey, TItem>(Math.Max(0, capacity), comparer);
        foreach (var item in items)
        {
            var key = keySelector(item);
            if (key is not null)
            {
                indexed.TryAdd(key, item);
            }
        }

        return indexed;
    }
}
