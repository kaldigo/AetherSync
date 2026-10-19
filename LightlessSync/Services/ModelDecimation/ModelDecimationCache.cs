namespace LightlessSync.Services.ModelDecimation;

internal static class ModelDecimationCache
{
    public const string FolderName = "decimated";
    private static readonly string FolderMarker = $"{Path.DirectorySeparatorChar}{FolderName}{Path.DirectorySeparatorChar}";

    public static string GetPath(string cacheFolder, string hash)
        => Path.Combine(cacheFolder, FolderName, $"{hash}.mdl")
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    public static bool IsDerivedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.Contains(FolderMarker, StringComparison.OrdinalIgnoreCase);
    }
}
