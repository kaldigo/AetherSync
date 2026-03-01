using System.Collections.Concurrent;

namespace LightlessSync.Services;

/// <summary> tracks processed asset output paths and keeps stale entries cleaned </summary>
internal sealed class ProcessedAssetPathTracker
{
    private readonly ConcurrentDictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _managedFolderMarker;

    public ProcessedAssetPathTracker(string managedFolderName)
    {
        _managedFolderMarker = string.IsNullOrWhiteSpace(managedFolderName)
            ? string.Empty
            : $"{Path.DirectorySeparatorChar}{managedFolderName}{Path.DirectorySeparatorChar}";
    }

    public void Track(string hash, string path)
    {
        if (string.IsNullOrWhiteSpace(hash) || !TryNormalizeManagedPath(path, requireFileExists: false, out var normalized))
        {
            return;
        }

        _paths[hash] = normalized;
    }

    public bool Contains(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _paths.ContainsKey(hash);
    }

    public void Remove(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        _paths.TryRemove(hash, out _);
    }

    public bool TryGetLiveTrackedPath(string hash, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_paths.TryGetValue(hash, out var trackedPath)
            || !TryNormalizeManagedPath(trackedPath, requireFileExists: true, out var normalized))
        {
            _paths.TryRemove(hash, out _);
            return false;
        }

        path = normalized;
        return true;
    }

    public string GetPreferredPath(string hash, string originalPath, Func<string?> discoverPath)
    {
        if (TryGetLiveTrackedPath(hash, out var tracked))
        {
            return tracked;
        }

        var discovered = discoverPath();
        if (!TryNormalizeManagedPath(discovered, requireFileExists: true, out var normalizedDiscovered))
        {
            return originalPath;
        }

        if (!string.IsNullOrWhiteSpace(hash))
        {
            _paths[hash] = normalizedDiscovered;
        }

        return normalizedDiscovered;
    }

    public bool TryClear(string hash, bool deleteFile, Action<string> deletePath, Func<string?> discoverPath)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var hadTrackedPath = _paths.TryRemove(hash, out var trackedPath);
        var candidatePath = hadTrackedPath ? trackedPath : discoverPath();
        if (!TryNormalizeManagedPath(candidatePath, requireFileExists: false, out var normalized))
        {
            return false;
        }

        if (deleteFile)
        {
            deletePath(normalized);
        }

        return true;
    }

    private bool TryNormalizeManagedPath(string? path, bool requireFileExists, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(_managedFolderMarker))
        {
            return false;
        }

        var normalizedPath = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (!normalizedPath.Contains(_managedFolderMarker, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (requireFileExists && !File.Exists(normalizedPath))
        {
            return false;
        }

        normalized = normalizedPath;
        return true;
    }
}
