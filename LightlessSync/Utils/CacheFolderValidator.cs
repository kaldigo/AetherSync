using LightlessSync.Platform;
using LightlessSync.FileCache;
using LightlessSync.Services.TextureCompression;
using System.ComponentModel;

namespace LightlessSync.Utils
{
    /// <summary> validates cache directory selection for setup and storage settings </summary>
    public sealed class CacheFolderValidator(IPlatformPaths paths, IUnixCommandRunner commands)
    {
        internal string? Validate(string folder, string penumbra, string game, bool requireEmpty = true)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                    return "Choose an absolute folder path.";
                if (folder.Any(char.IsControl))
                    return "Choose a folder path without control characters.";
                if (!Directory.Exists(folder)) return "Choose an existing folder.";
                string resolved = CachePathUtils.ResolveDirectory(folder, paths, commands);
                if (Conflicts(resolved, penumbra))
                    return "Keep the cache and Penumbra mod folders separate. Neither can be inside the other.";
                if (Conflicts(resolved, game))
                    return "Choose a folder outside your game installation.";
                if (IsCloudPath(folder) || IsCloudPath(resolved))
                    return "Choose a folder outside OneDrive.";
                if (requireEmpty && Directory.EnumerateFileSystemEntries(folder).Any())
                    return "Choose a new, empty folder for the cache.";
                if (!requireEmpty && !HasOnlyCacheFiles(folder))
                    return "Choose an empty folder or an existing Lightless cache. This folder contains other files or linked directories.";
                return CachePathUtils.IsDirectoryWritable(folder) ? null : "Lightless cannot write to this folder. Choose another location.";
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or Win32Exception or TimeoutException or DllNotFoundException or EntryPointNotFoundException)
            {
                return "Lightless could not resolve or access this folder. Check its permissions and drive mapping, or choose another location.";
            }
        }

        private static bool HasOnlyCacheFiles(string folder, bool includeDirectories = true)
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
                string name = Path.GetFileName(entry);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (!IsCacheFile(entry)) return false;
                }
                else if (!includeDirectories) return false;
                else if (name.Equals(DownloadArtifactPaths.DirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!DownloadArtifactPaths.HasOnlyArtifacts(entry)) return false;
                }
                else if (name.Equals(CacheUsagePaths.DirectoryName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!CacheUsagePaths.HasOnlyUsageFiles(entry)) return false;
                }
                else if (!(name.Equals(TextureDerivedCacheService.Xubc7FolderName, StringComparison.OrdinalIgnoreCase)
                    || name.Equals("downscaled", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("decimated", StringComparison.OrdinalIgnoreCase))
                    || !HasOnlyCacheFiles(entry, includeDirectories: false)) return false;
            }
            return true;
        }

        private static bool IsCacheFile(string path)
        {
            string name = Path.GetFileName(path);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                || FileCacheKey.TryNormalizeHash(Path.GetFileNameWithoutExtension(name), out _)) return true;
            int separator = name.IndexOf('.');
            return separator > 0 && FileCacheKey.TryNormalizeHash(name.AsSpan(0, separator), out string hash)
                && (TextureDerivedCacheService.TryGetOutputPolicy(hash, path, out _)
                    || TextureDownscaleService.IsXubc7DownscaledCachePath(hash, path));
        }

        private static bool IsCloudPath(string path)
            => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(part => part.Equals("OneDrive", StringComparison.OrdinalIgnoreCase)
                    || part.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase));

        private bool Conflicts(string resolved, string other)
        {
            if (string.IsNullOrWhiteSpace(other)) return false;
            string target = CachePathUtils.ResolveDirectory(other, paths, commands);
            return CachePathUtils.AreCanonicalPathsOverlapping(resolved, target, paths.SupportsUnix);
        }
    }
}
