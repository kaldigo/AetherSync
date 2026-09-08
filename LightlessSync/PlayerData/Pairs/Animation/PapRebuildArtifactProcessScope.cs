using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>
    /// Creates one rebuilt-PAP directory for this plugin instance and a
    /// separate child directory for each <c>PairHandler</c>. Disposing it
    /// attempts to delete every remaining rebuilt PAP from this instance.
    /// </summary>
    internal sealed class PapRebuildArtifactProcessScope : IDisposable
    {
        private static readonly string CommonRootDirectory = Path.Combine(
            Path.GetTempPath(), "lightlesssync", "pap-rebuild");

        private readonly string _commonRootDirectory;
        private readonly ILogger? _logger;
        private readonly string _ownedDirectory;
        private int _disposed;

        public PapRebuildArtifactProcessScope(ILogger<PapRebuildArtifactProcessScope> logger) : this(CommonRootDirectory,
            logger)
        {
        }

        internal PapRebuildArtifactProcessScope(string commonRootDirectory, ILogger? logger = null)
        {
            _commonRootDirectory = commonRootDirectory;
            _ownedDirectory = Path.Combine(commonRootDirectory, Guid.NewGuid().ToString("N"));
            _logger = logger;
        }

        public PairPapRebuildArtifactStore CreateStore(string ownerScope, TimeSpan lookupTtl, ILogger? logger = null)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            return new PairPapRebuildArtifactStore(_ownedDirectory, ownerScope, lookupTtl, logger);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            TryDeleteDirectory(_ownedDirectory);
            TryDeleteCommonRootIfEmpty();
        }

        private void TryDeleteDirectory(string path)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, true);
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Failed deleting this process's rebuilt PAP temp directory {path}", path);
            }
        }

        private void TryDeleteCommonRootIfEmpty()
        {
            if (!Directory.Exists(_commonRootDirectory))
            {
                return;
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(_commonRootDirectory).Any())
                {
                    Directory.Delete(_commonRootDirectory);
                }
            }
            catch (Exception exception)
            {
                _logger?.LogDebug(exception, "Failed deleting empty rebuilt PAP temp root directory {path}",
                    _commonRootDirectory);
            }
        }
    }
}
