namespace LightlessSync.FileCache;

/// <summary> Owns the usage metadata layout shared by persistence and cache selection. </summary>
internal static class CacheUsagePaths
{
    internal const string DirectoryName = ".lightless";
    private const string FileName = "usage.bin";

    internal static string GetPath(string root) => Path.Combine(root, DirectoryName, FileName);

    internal static bool HasOnlyUsageFiles(string folder)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
        {
            if ((File.GetAttributes(entry) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            string name = Path.GetFileName(entry);
            if (!name.Equals(FileName, StringComparison.OrdinalIgnoreCase)
                && !name.Equals(FileName + ".tmp", StringComparison.OrdinalIgnoreCase)
                && !name.Equals(FileName + ".corrupt", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
