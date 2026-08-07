using System.Collections.Concurrent;

namespace LightlessSync.FileCache;

internal sealed class ManagedCacheWriteTracker
{
    private readonly ConcurrentDictionary<string, int> _activeWrites = new(StringComparer.OrdinalIgnoreCase);

    public IDisposable Begin(string path)
    {
        var normalizedPath = NormalizePath(path);
        _activeWrites.AddOrUpdate(normalizedPath, 1, static (_, count) => count + 1);
        return new WriteLease(this, normalizedPath);
    }

    public bool IsActive(string path)
        => _activeWrites.ContainsKey(NormalizePath(path));

    private void Complete(string path)
    {
        while (_activeWrites.TryGetValue(path, out var count))
        {
            if (count == 1)
            {
                if (_activeWrites.TryRemove(new KeyValuePair<string, int>(path, count)))
                {
                    return;
                }
            }
            else if (_activeWrites.TryUpdate(path, count - 1, count))
            {
                return;
            }
        }
    }

    private static string NormalizePath(string path)
        => FileCacheKey.NormalizePath(Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path));

    private sealed class WriteLease : IDisposable
    {
        private ManagedCacheWriteTracker? _owner;
        private readonly string _path;

        public WriteLease(ManagedCacheWriteTracker owner, string path)
        {
            _owner = owner;
            _path = path;
        }

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.Complete(_path);
    }
}
