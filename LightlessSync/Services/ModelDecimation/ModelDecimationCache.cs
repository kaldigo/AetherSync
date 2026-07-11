namespace LightlessSync.Services.ModelDecimation;

internal static class ModelDecimationCache
{
    public const string FolderName = "decimated";

    public static string GetPath(string cacheFolder, string hash)
        => Path.Combine(cacheFolder, FolderName, $"{hash}.mdl");

    public static bool IsDerivedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return ContainsFolder(normalized, FolderName);
    }

    private static bool ContainsFolder(string path, string folder)
        => path.Contains($"{Path.DirectorySeparatorChar}{folder}{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
}
