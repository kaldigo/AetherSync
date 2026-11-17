namespace LightlessSync.Services.ModelDecimation;

internal static class ModelDecimationCache
{
    public const string FolderName = "decimated";

    public static string GetPath(string cacheFolder, string hash)
        => Path.Combine(cacheFolder, FolderName, $"{hash}.mdl")
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    public static bool IsDerivedPath(string path)
    {
        ReadOnlySpan<char> value = path.AsSpan();
        int index;
        while ((index = value.IndexOf(FolderName, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            int end = index + FolderName.Length;
            if (index > 0 && end < value.Length
                && value[index - 1] is '/' or '\\' && value[end] is '/' or '\\')
            {
                return true;
            }
            value = value[end..];
        }
        return false;
    }
}
