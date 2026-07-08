using System.Runtime.CompilerServices;

namespace LightlessSync.UI.Optimization;

internal static class UiSelectionRows
{
    public readonly record struct CacheKey(int SourceId, int Count, string Filter);

    public readonly record struct Row<TItem>(TItem Item, string Id, string Name);

    public static IReadOnlyList<Row<TItem>> Get<TItem>(
        UiDerivedListCache<CacheKey, Row<TItem>> cache,
        IReadOnlyCollection<TItem> items,
        string filterText,
        Func<TItem, string> idSelector,
        Func<TItem, string> nameSelector,
        Func<Row<TItem>, string, bool>? matchesFilter = null)
    {
        var filter = UiSearch.Normalize(filterText);
        var key = new CacheKey(RuntimeHelpers.GetHashCode(items), items.Count, filter);
        return cache.Get(key, () => Build(items, filter, idSelector, nameSelector, matchesFilter));
    }

    private static IReadOnlyList<Row<TItem>> Build<TItem>(
        IReadOnlyCollection<TItem> items,
        string filter,
        Func<TItem, string> idSelector,
        Func<TItem, string> nameSelector,
        Func<Row<TItem>, string, bool>? matchesFilter)
    {
        var rows = new List<Row<TItem>>(items.Count);
        foreach (var item in items)
        {
            var id = UiSearch.Normalize(idSelector(item));
            if (id.Length == 0)
            {
                continue;
            }

            var name = UiSearch.Normalize(nameSelector(item));
            if (name.Length == 0)
            {
                name = id;
            }

            var row = new Row<TItem>(item, id, name);
            if (matchesFilter?.Invoke(row, filter) ?? (UiSearch.Matches(row.Name, filter) || UiSearch.Matches(row.Id, filter)))
            {
                rows.Add(row);
            }
        }

        rows.Sort(static (left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return rows;
    }
}
