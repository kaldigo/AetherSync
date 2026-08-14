namespace LightlessSync.FileCache;

internal static class PenumbraScopePath
{
    public static bool TryGet(string root, string path, out string scopePath)
    {
        scopePath = string.Empty;
        if (!FileInventoryPath.TryGetRelative(root, path, out var fullRoot, out var relative))
        {
            return false;
        }

        var separator = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var directory = separator < 0 ? relative.AsSpan() : relative.AsSpan(0, separator);
        if (directory.IsEmpty)
        {
            return false;
        }

        scopePath = Path.Combine(fullRoot, directory.ToString());
        return true;
    }

    public static bool IsRoot(string root, string scopePath, string path)
        => FileInventoryPath.TryResolve(scopePath, out var fullScope)
            && FileInventoryPath.TryGetRelative(root, path, out var fullRoot, out var relative)
            && string.Equals(fullScope, Path.Combine(fullRoot, relative), StringComparison.OrdinalIgnoreCase);
}
