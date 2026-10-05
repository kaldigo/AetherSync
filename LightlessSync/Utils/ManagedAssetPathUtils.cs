using LightlessSync.FileCache;

namespace LightlessSync.Utils;

public static class ManagedAssetPathUtils
{
    private const int DefaultPathCheckAttempts = 3;
    private static readonly int[] DefaultPathRetryDelaysMs = [25, 50];

    public static bool IsCacheManagedAssetPath(string? path, string? cacheFolder, string extension)
    {
        if (!HasExtension(path, extension))
        {
            return false;
        }

        return CachePathUtils.IsCacheManagedPath(path, cacheFolder);
    }

    public static async Task<string?> ResolveMutableManagedPathAsync(
        FileCacheManager fileCacheManager,
        string hash,
        string? path,
        string extension,
        CancellationToken cancellationToken,
        bool allowPenumbraMutation = false,
        int attempts = DefaultPathCheckAttempts,
        IReadOnlyList<int>? retryDelaysMs = null)
    {
        if (fileCacheManager is null)
        {
            return null;
        }

        if (attempts <= 0)
        {
            return null;
        }

        if (!TryNormalizeExtension(extension, out var normalizedExtension))
        {
            return null;
        }

        var retryDelays = retryDelaysMs ?? DefaultPathRetryDelaysMs;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var resolvedPath = fileCacheManager.ResolveMutableManagedPath(
                hash,
                path,
                normalizedExtension,
                allowPenumbraMutation);
            if (!string.IsNullOrWhiteSpace(resolvedPath))
            {
                return resolvedPath;
            }

            if (attempt + 1 >= attempts || attempt >= retryDelays.Count)
            {
                continue;
            }

            await Task.Delay(retryDelays[attempt], cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    internal static IEnumerable<string> EnumerateTextureCachePaths(string directory, string hash, string variantPrefix)
    {
        yield return Path.Combine(directory, hash + ".tex");
        if (!Directory.Exists(directory))
            yield break;

        foreach (string path in Directory.EnumerateFiles(directory, variantPrefix + "*.tex", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(path).StartsWith(variantPrefix, StringComparison.OrdinalIgnoreCase))
                yield return path;
        }
    }

    private static bool TryNormalizeExtension(string extension, out string normalizedExtension)
    {
        normalizedExtension = string.Empty;
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        normalizedExtension = extension.StartsWith('.')
            ? extension
            : "." + extension;
        return normalizedExtension.Length > 1;
    }

    private static bool HasExtension(string? path, string extension)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!TryNormalizeExtension(extension, out var normalizedExtension))
        {
            return false;
        }

        return path.EndsWith(normalizedExtension, StringComparison.OrdinalIgnoreCase);
    }
}
