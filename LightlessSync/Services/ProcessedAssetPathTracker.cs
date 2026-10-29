using System.Collections.Concurrent;

namespace LightlessSync.Services;

/// <summary> tracks processed asset output paths and keeps stale entries cleaned </summary>
internal sealed class ProcessedAssetPathTracker
{
    private static readonly Func<string, bool> DefaultPathExists = File.Exists;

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
        if (string.IsNullOrWhiteSpace(hash) || !TryNormalizeManagedPath(path, out var normalized))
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

    public void Clear()
        => _paths.Clear();

    public bool RemoveByKeyPrefix(string prefix)
    {
        var removed = false;
        foreach (var entry in _paths)
        {
            if (entry.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                removed |= _paths.TryRemove(entry);
        }

        return removed;
    }

    public bool TryGetLiveTrackedPath(string hash, out string path, Func<string, bool>? pathExists = null)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_paths.TryGetValue(hash, out var trackedPath))
        {
            return false;
        }

        if (!TryNormalizeManagedPath(trackedPath, out var normalized)
            || !(pathExists ?? DefaultPathExists)(normalized))
        {
            _paths.TryRemove(new KeyValuePair<string, string>(hash, trackedPath));
            return false;
        }

        path = normalized;
        return true;
    }

    public string GetPreferredPath(
        string hash,
        string originalPath,
        Func<string?> discoverPath,
        Func<string, bool>? pathExists = null)
    {
        pathExists ??= DefaultPathExists;
        if (TryGetLiveTrackedPath(hash, out var tracked, pathExists))
        {
            return tracked;
        }

        var discovered = discoverPath();
        if (!TryNormalizeManagedPath(discovered, out var normalizedDiscovered)
            || !pathExists(normalizedDiscovered))
        {
            return originalPath;
        }

        if (string.IsNullOrWhiteSpace(hash))
        {
            return normalizedDiscovered;
        }

        while (!_paths.TryAdd(hash, normalizedDiscovered))
        {
            if (TryGetLiveTrackedPath(hash, out var concurrentPath, pathExists))
            {
                return concurrentPath;
            }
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
        if (!TryNormalizeManagedPath(candidatePath, out var normalized))
        {
            return false;
        }

        if (deleteFile)
        {
            deletePath(normalized);
        }

        return true;
    }

    private bool TryNormalizeManagedPath(string? path, out string normalized)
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

        normalized = normalizedPath;
        return true;
    }
}
