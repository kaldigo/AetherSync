namespace LightlessSync.FileCache;

internal static class FileInventoryPath
{
    public static bool TryGetRelative(string root, string path, out string relativePath)
        => TryGetRelative(root, path, out _, out relativePath);

    public static bool TryGetRelative(
        string root,
        string path,
        out string fullRoot,
        out string relativePath)
    {
        relativePath = string.Empty;
        if (!TryResolve(root, out fullRoot)
            || !TryResolve(path, out var fullPath, fullRoot))
        {
            return false;
        }

        relativePath = Path.GetRelativePath(fullRoot, fullPath);
        return !IsOutsideRoot(relativePath);
    }

    public static bool TryResolve(string path, out string fullPath, string? relativeTo = null)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var candidate = relativeTo is not null && !Path.IsPathRooted(path)
                ? Path.Combine(relativeTo, path)
                : path;
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsOutsideRoot(string relativePath)
        => relativePath.Equals(".", StringComparison.Ordinal)
            || relativePath.Equals("..", StringComparison.Ordinal)
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            || Path.IsPathRooted(relativePath);
}
