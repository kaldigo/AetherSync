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

        var candidates = BuildCandidates(fileCacheManager, hash, path, normalizedExtension, allowPenumbraMutation);
        if (candidates.Count == 0)
        {
            return null;
        }

        var retryDelays = retryDelaysMs ?? DefaultPathRetryDelaysMs;
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (fileCacheManager.CanMutateManagedFilePath(candidate, allowPenumbraMutation))
                {
                    return candidate;
                }
            }

            if (attempt >= retryDelays.Count)
            {
                continue;
            }

            await Task.Delay(retryDelays[attempt], cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static List<string> BuildCandidates(
        FileCacheManager fileCacheManager,
        string hash,
        string? path,
        string normalizedExtension,
        bool allowPenumbraMutation)
    {
        var candidates = new List<string>(8);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddCandidate(candidates, seen, path, normalizedExtension);

        if (string.IsNullOrWhiteSpace(hash))
        {
            return candidates;
        }

        AddCandidate(
            candidates,
            seen,
            fileCacheManager.GetCacheFilePath(hash, normalizedExtension.TrimStart('.')),
            normalizedExtension);

        foreach (var cacheEntry in fileCacheManager.GetAllFileCachesByHash(hash, validate: false))
        {
            if (!allowPenumbraMutation && !cacheEntry.IsCacheEntry)
            {
                continue;
            }

            AddCandidate(candidates, seen, cacheEntry.ResolvedFilepath, normalizedExtension);
        }

        return candidates;
    }

    private static void AddCandidate(List<string> candidates, HashSet<string> seen, string? path, string extension)
    {
        if (!HasExtension(path, extension))
        {
            return;
        }

        if (seen.Add(path!))
        {
            candidates.Add(path);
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
