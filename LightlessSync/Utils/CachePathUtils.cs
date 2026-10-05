using LightlessSync.Platform;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.Utils;

public static class CachePathUtils
{
    internal static string ResolveDirectory(string path, IPlatformPaths paths, IUnixCommandRunner commands)
    {
        if (!paths.SupportsUnix)
        {
            if (!TryResolvePath(path, out string canonical))
                throw new IOException("Could not resolve directory path");
            return canonical;
        }

        UnixCommandResult result = commands.Run("realpath", ["-e", "-z", "--", paths.ToUnixPath(path)],
            timeout: TimeSpan.FromSeconds(5));
        result.EnsureSuccess();
        string resolved = result.StandardOutput;
        if (resolved.Length < 2 || resolved[0] != '/' || resolved[^1] != '\0'
            || resolved.AsSpan(0, resolved.Length - 1).Contains('\0'))
            throw new IOException("Invalid canonical directory path");
        return resolved[..^1];
    }

    internal static bool AreCanonicalPathsOverlapping(string first, string second, bool unix)
    {
        StringComparison comparison = unix ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        char separator = unix ? '/' : Path.DirectorySeparatorChar;
        return IsPathUnderCore(first, second, comparison, separator)
            || IsPathUnderCore(second, first, comparison, separator);
    }

    internal static bool IsDirectoryWritable(string path)
    {
        try
        {
            using FileStream probe = new(Path.Combine(path, Path.GetRandomFileName()),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsCacheManagedPath(string? path, string? cacheFolder)
        => IsPathUnder(path, cacheFolder);

    public static bool IsCacheMutationAllowed(
        string? path,
        string? cacheFolder,
        string? disallowedRoot)
    {
        if (!TryResolveMutationPath(path, cacheFolder, out _, out var resolvedCacheFolder))
        {
            // not inside lightless cache directory
            return false;
        }

        if (string.IsNullOrWhiteSpace(disallowedRoot))
        {
            // no penumbra dir configured
            return true;
        }

        if (!TryResolvePath(disallowedRoot, out string resolvedDisallowedRoot))
            return false;

        return !IsPathUnder(resolvedCacheFolder, resolvedDisallowedRoot)
            && !IsPathUnder(resolvedDisallowedRoot, resolvedCacheFolder);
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

        try
        {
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

            if (!TryGetResolvedPath(normalizedPath, out string candidatePath))
            {
                return false;
            }

            if (!TryGetResolvedPath(normalizedCacheFolder, out string candidateRoot))
            {
                return false;
            }

            if (!IsPathUnderCore(candidatePath, candidateRoot)) return false;
            resolvedPath = candidatePath;
            resolvedCacheFolder = candidateRoot;
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool TryResolvePath(string? path, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return TryGetResolvedPath(NormalizePath(path), out resolvedPath);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    public static bool IsPathUnder(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(NormalizePath(path));
            string fullDirectory = Path.TrimEndingDirectorySeparator(NormalizePath(directory));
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
        => IsPathUnderCore(fullPath, fullDirectory, StringComparison.OrdinalIgnoreCase, Path.DirectorySeparatorChar);

    private static bool IsPathUnderCore(string fullPath, string fullDirectory, StringComparison comparison, char separator)
    {
        string path = fullPath.TrimEnd(separator);
        string directory = fullDirectory.TrimEnd(separator);
        return string.Equals(path, directory, comparison)
            || path.StartsWith(directory + separator, comparison);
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
        string current = Path.TrimEndingDirectorySeparator(fullPath);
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
