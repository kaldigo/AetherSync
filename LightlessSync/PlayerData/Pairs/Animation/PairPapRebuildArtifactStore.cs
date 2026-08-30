using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>
    /// Stores rebuilt PAP files for one <c>PairHandler</c> in its own directory.
    /// Expiring or clearing a cache entry leaves the file on disk because
    /// Penumbra may still use its path. The <c>PairHandler</c> disposes this
    /// store after cleaning up the temporary collection; disposal then attempts
    /// to delete the directory.
    /// </summary>
    internal sealed class PairPapRebuildArtifactStore : IDisposable
    {
        private readonly ConcurrentDictionary<string, CacheEntry> _lookups = new(StringComparer.Ordinal);
        private readonly Func<DateTime> _getUtcNow;
        private readonly Func<string, bool> _pathExists;
        private readonly TimeSpan _lookupTtl;
        private readonly ILogger? _logger;
        private readonly string _ownedDirectory;
        private int _disposed;

        private readonly record struct CacheEntry(string Path, DateTime CreatedUtc);

        public PairPapRebuildArtifactStore(string rootDirectory, string ownerScope, TimeSpan lookupTtl,
            ILogger? logger = null, Func<DateTime>? getUtcNow = null, Func<string, bool>? pathExists = null)
        {
            _ownedDirectory = Path.Combine(rootDirectory, $"{ownerScope}-{Guid.NewGuid():N}");
            _lookupTtl = lookupTtl;
            _logger = logger;
            _getUtcNow = getUtcNow ?? (static () => DateTime.UtcNow);
            _pathExists = pathExists ?? File.Exists;
        }

        public bool TryGet(string cacheKey, out string rebuiltPapPath)
        {
            rebuiltPapPath = string.Empty;
            if (Volatile.Read(ref _disposed) != 0 || !_lookups.TryGetValue(cacheKey, out var cached))
            {
                return false;
            }

            if (_getUtcNow() - cached.CreatedUtc > _lookupTtl || !_pathExists(cached.Path))
            {
                _lookups.TryRemove(new KeyValuePair<string, CacheEntry>(cacheKey, cached));
                return false;
            }

            rebuiltPapPath = cached.Path;
            return true;
        }

        public string AllocatePath(string cacheKey)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            Directory.CreateDirectory(_ownedDirectory);
            return Path.Combine(_ownedDirectory, $"{cacheKey}-{Guid.NewGuid():N}.pap");
        }

        public void Store(string cacheKey, string rebuiltPapPath)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            var ownedDirectory = Path.GetFullPath(_ownedDirectory);
            var artifactDirectory = Path.GetDirectoryName(Path.GetFullPath(rebuiltPapPath));
            if (!string.Equals(ownedDirectory, artifactDirectory, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A rebuilt PAP artifact must belong to its pair-handler directory.");
            }

            _lookups[cacheKey] = new CacheEntry(rebuiltPapPath, _getUtcNow());
        }

        public void ClearLookups()
        {
            _lookups.Clear();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _lookups.Clear();
            TryDeleteDirectory(_ownedDirectory, true);
        }

        private void TryDeleteDirectory(string path, bool recursive)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, recursive);
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Failed deleting rebuilt PAP temp directory {path}", path);
            }
        }
    }
}
