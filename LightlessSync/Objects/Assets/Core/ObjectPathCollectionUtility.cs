namespace LightlessSync.Objects.Assets;

internal static class ObjectPathCollectionUtility
{
    public static bool AddGamePath(ICollection<string> paths, ISet<string> seenPaths, string path)
    {
        string normalizedPath = ObjectPathRules.NormalizeGamePath(path);
        if (normalizedPath.Length == 0 || !seenPaths.Add(normalizedPath))
        {
            return false;
        }

        paths.Add(normalizedPath);
        return true;
    }

    public static IReadOnlyList<string> MergeGamePaths(params IEnumerable<string>[] pathGroups)
    {
        List<string> paths = [];
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (IEnumerable<string> pathGroup in pathGroups)
        {
            foreach (string path in pathGroup)
            {
                _ = AddGamePath(paths, seenPaths, path);
            }
        }

        return paths;
    }
}
