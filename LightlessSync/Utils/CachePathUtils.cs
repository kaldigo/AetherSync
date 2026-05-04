using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Utils;

public static class CachePathUtils
{
    public static bool IsCacheManagedPath(string? path, string? cacheFolder)
        => IsPathUnder(path, cacheFolder);

    public static bool IsCacheMutationAllowed(
        string? path,
        string? cacheFolder,
        string? disallowedRoot)
    {
        if (!TryResolveMutationPath(path, cacheFolder, out var resolvedPath, out var resolvedCacheFolder))
        {
            // not inside lightless cache directory
            return false;
        }

        if (string.IsNullOrWhiteSpace(disallowedRoot))
        {
            // no penumbra dir configured
            return true;
        }

        var disallowedForCheck = TryResolvePath(disallowedRoot, out var resolvedDisallowedRoot)
            ? resolvedDisallowedRoot
            : disallowedRoot;

        if (IsPathUnder(resolvedPath, disallowedForCheck))
        {
            // path is inside penumbra dir...
            // so it's only okay if it's *also* inside our cache dir
            // (this means the cache dir is inside the penumbra dir)
            return IsPathUnder(resolvedPath, resolvedCacheFolder);
        }

        // path is in the lightless cache dir (first check)
        // and not in the penumbra dir, so it's okay
        return true;
    }

    public static bool TryResolveMutationPath(
        string? path,
        string? cacheFolder,
        out string resolvedPath,
        out string resolvedCacheFolder)
    {
        resolvedPath = string.Empty;
        resolvedCacheFolder = string.Empty;

        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(cacheFolder))
        {
            return false;
        }

        var normalizedPath = NormalizePath(path);
        var normalizedCacheFolder = NormalizePath(cacheFolder);
        if (!IsPathUnderCore(normalizedPath, normalizedCacheFolder))
        {
            return false;
        }

        if (HasReparsePointUnderRoot(normalizedPath, normalizedCacheFolder))
        {
            return false;
        }

        if (!TryGetResolvedPath(normalizedPath, out resolvedPath))
        {
            return false;
        }

        if (!TryGetResolvedPath(normalizedCacheFolder, out resolvedCacheFolder))
        {
            return false;
        }

        return IsPathUnderCore(resolvedPath, resolvedCacheFolder);
    }

    public static bool TryResolvePath(string? path, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return TryGetResolvedPath(NormalizePath(path), out resolvedPath);
    }

    public static bool IsPathUnder(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            var fullPath = NormalizePath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullDirectory = NormalizePath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return IsPathUnderCore(fullPath, fullDirectory);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
        => Path.GetFullPath(path)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

    private static bool IsPathUnderCore(string fullPath, string fullDirectory)
    {
        if (string.Equals(fullPath, fullDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return fullPath.StartsWith(fullDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasReparsePointUnderRoot(string fullPath, string fullRoot)
    {
        if (!IsPathUnderCore(fullPath, fullRoot))
        {
            return true;
        }

        var relativePath = Path.GetRelativePath(fullRoot, fullPath);
        if (string.Equals(relativePath, ".", StringComparison.Ordinal))
        {
            return false;
        }

        var segments = relativePath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return false;
        }

        var current = fullRoot;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current))
            {
                break;
            }

            if (IsReparsePoint(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    private static bool TryGetResolvedPath(string fullPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (TryGetFinalPath(fullPath, out resolvedPath))
        {
            return true;
        }

        return TryResolveFromNearestExistingAncestor(fullPath, out resolvedPath);
    }

    private static bool TryResolveFromNearestExistingAncestor(string fullPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        var current = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }

        var pendingSegments = new Stack<string>();
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (TryGetFinalPath(current, out var resolvedAncestor))
            {
                var combinedPath = resolvedAncestor;
                while (pendingSegments.Count > 0)
                {
                    combinedPath = Path.Combine(combinedPath, pendingSegments.Pop());
                }

                resolvedPath = NormalizePath(combinedPath);
                return true;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }

            var leaf = Path.GetFileName(current);
            if (!string.IsNullOrWhiteSpace(leaf))
            {
                pendingSegments.Push(leaf);
            }

            current = parent;
        }

        return false;
    }

    private static bool TryGetFinalPath(string fullPath, out string finalPath)
    {
        finalPath = string.Empty;
        using var handle = CreateFileW(
            fullPath,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            nint.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            nint.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        var builder = new StringBuilder(512);
        var result = GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
        if (result == 0)
        {
            return false;
        }

        if (result >= builder.Capacity)
        {
            builder.EnsureCapacity((int)result + 1);
            result = GetFinalPathNameByHandleW(handle, builder, (uint)builder.Capacity, 0);
            if (result == 0)
            {
                return false;
            }
        }

        var rawFinalPath = builder.ToString();
        if (rawFinalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            rawFinalPath = @"\\" + rawFinalPath[8..];
        }
        else if (rawFinalPath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            rawFinalPath = rawFinalPath[4..];
        }

        finalPath = NormalizePath(rawFinalPath);
        return true;
    }

    private const uint FileReadAttributes = 0x0080;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        nint securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        nint templateFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        SafeFileHandle fileHandle,
        StringBuilder filePath,
        uint filePathSize,
        uint flags);
}
