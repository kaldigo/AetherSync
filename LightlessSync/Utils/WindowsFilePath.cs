namespace LightlessSync.Utils;

internal static class WindowsFilePath
{
    /// <summary> Adds a Windows extended prefix when a full path needs one for native file APIs. </summary>
    internal static string EnsureExtendedPrefix(string fullPath)
    {
        if ((fullPath.Length < 260 && !fullPath.EndsWith(' ') && !fullPath.EndsWith('.'))
            || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal)
            || fullPath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + fullPath[2..]
            : @"\\?\" + fullPath;
    }
}
