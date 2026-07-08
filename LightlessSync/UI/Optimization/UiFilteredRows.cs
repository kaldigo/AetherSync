namespace LightlessSync.UI.Optimization;

internal static class UiFilteredRows
{
    public static List<TItem> Build<TItem>(
        IEnumerable<TItem> items,
        int capacity,
        Func<TItem, bool> include,
        Comparison<TItem>? comparison = null)
    {
        var rows = new List<TItem>(Math.Max(0, capacity));
        foreach (var item in items)
        {
            if (include(item))
            {
                rows.Add(item);
            }
        }

        if (comparison is not null)
        {
            rows.Sort(comparison);
        }

        return rows;
    }
}
