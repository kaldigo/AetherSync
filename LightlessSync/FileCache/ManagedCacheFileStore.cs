namespace LightlessSync.FileCache;

internal interface IManagedCacheFileStore
{
    string? ResolveVerifiedPath(string hash);

    string GetCachePath(string hash, string extension);

    string GetPrivateStagingPath(string hash);

    IDisposable BeginManagedWrite(string path);

    string? RegisterVerifiedFile(string path, string hash);

    void Touch(string path);
}

internal sealed class ManagedCacheFileStore(FileCacheManager cache) : IManagedCacheFileStore
{
    public string? ResolveVerifiedPath(string hash)
        => cache.ResolveUsableManagedCachePathByHash(hash);

    public string GetCachePath(string hash, string extension)
        => cache.GetCacheFilePath(hash, extension);

    public string GetPrivateStagingPath(string hash)
        => cache.GetDownloadArtifactPath($"{hash}-ingest-{Guid.NewGuid():N}", "tmp");

    public IDisposable BeginManagedWrite(string path)
        => cache.BeginManagedCacheWrite(path)
            ?? throw new InvalidOperationException("The cache destination is not beneath the managed cache root.");

    public string? RegisterVerifiedFile(string path, string hash)
    {
        var entry = cache.CreateCacheEntryWithKnownHash(path, hash, hash);
        return entry is not null && string.Equals(entry.Hash, hash, StringComparison.OrdinalIgnoreCase)
            ? entry.ResolvedFilepath
            : null;
    }

    public void Touch(string path)
        => cache.TouchManagedCachePath(path);
}