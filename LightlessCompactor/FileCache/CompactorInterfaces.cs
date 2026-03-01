namespace LightlessSync.FileCache;

public interface IAssetMutationLeaseCoordinator
{
    ValueTask<IAsyncDisposable?> AcquireMutationLeaseAsync(string hash, string extension, CancellationToken token);
}

public interface ICompactorContext
{
    bool UseCompactor { get; }
    string CacheFolder { get; }
    bool IsWine { get; }
    IAssetMutationLeaseCoordinator? MutationLeaseCoordinator { get; }
}

public interface ICompactionExecutor
{
    bool TryCompact(string filePath);
}

public sealed class NoopCompactionExecutor : ICompactionExecutor
{
    public bool TryCompact(string filePath) => false;
}
