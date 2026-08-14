namespace LightlessSync.FileCache;

internal readonly record struct PenumbraScopeReconciliationPlan(
    IReadOnlyList<string> RemovedScopes,
    IReadOnlyList<string> AddedScopes,
    IReadOnlyList<string> ExistingScopes)
{
    public int Count => RemovedScopes.Count + AddedScopes.Count + ExistingScopes.Count;

    public static PenumbraScopeReconciliationPlan Create(
        IEnumerable<string> diskScopes,
        IEnumerable<string> indexedScopes)
    {
        var disk = DistinctPaths(diskScopes);
        var indexed = DistinctPaths(indexedScopes);
        List<string> removed = [];
        List<string> added = [];
        List<string> existing = [];

        foreach (var scope in indexed)
        {
            if (!disk.ContainsKey(scope.Key))
            {
                removed.Add(scope.Value);
            }
        }

        foreach (var scope in disk)
        {
            (indexed.ContainsKey(scope.Key) ? existing : added).Add(scope.Value);
        }

        removed.Sort(StringComparer.OrdinalIgnoreCase);
        added.Sort(StringComparer.OrdinalIgnoreCase);
        existing.Sort(StringComparer.OrdinalIgnoreCase);
        return new(removed, added, existing);
    }

    private static Dictionary<string, string> DistinctPaths(IEnumerable<string> paths)
    {
        Dictionary<string, string> distinct = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            distinct.TryAdd(path, path);
        }

        return distinct;
    }
}
