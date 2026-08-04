namespace LightlessSync.FileCache;

/// <summary> coordinates mutation of cache assets </summary>
public interface IAssetMutationLeaseCoordinator
{
    /// <summary> acquires mutation access for one cache asset </summary>
    ValueTask<IAsyncDisposable?> AcquireMutationLeaseAsync(string hash, string extension, CancellationToken token);
}

/// <summary> provides the storage state required by the file compactor </summary>
public interface ICompactorContext
{
    /// <summary> gets the directory containing the plugin and compactor worker </summary>
    string InstallationDirectory { get; }

    /// <summary> indicates whether file compaction is enabled </summary>
    bool UseCompactor { get; }

    /// <summary> gets the active cache folder </summary>
    string CacheFolder { get; }

    /// <summary> indicates whether the plugin is running under Wine </summary>
    bool IsWine { get; }

    /// <summary> gets the cache mutation coordinator when available </summary>
    IAssetMutationLeaseCoordinator? MutationLeaseCoordinator { get; }
}

/// <summary> executes file compaction outside the plugin process when available </summary>
public interface ICompactionExecutor
{
    /// <summary> compacts one file or returns an unavailable result so the caller can use its local engine </summary>
    FileCompactionResult Compact(string filePath, CancellationToken token);
}

/// <summary> disables external compaction while preserving the local fallback </summary>
public sealed class NoopCompactionExecutor : ICompactionExecutor
{
    /// <inheritdoc/>
    public FileCompactionResult Compact(string filePath, CancellationToken token) => FileCompactionResult.Unavailable;
}
