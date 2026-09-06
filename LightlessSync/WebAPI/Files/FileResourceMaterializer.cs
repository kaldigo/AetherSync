using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.WebAPI.Files.Models;
using System.Collections.ObjectModel;

namespace LightlessSync.WebAPI.Files;

internal enum FileResourceMaterializationStatus
{
    Ready,
    Missing,
    Forbidden,
}

internal interface IFileResourceDownloader
{
    Task<DownloadExecutionResult> DownloadHashesAsync(IReadOnlyList<string> hashes, string? ownerUid, DownloadPriority priority,
        CancellationToken cancellationToken);

    bool IsForbidden(string hash);
}

internal sealed class FileResourceDownloader(FileDownloadManager downloads) : IFileResourceDownloader
{
    public Task<DownloadExecutionResult> DownloadHashesAsync(IReadOnlyList<string> hashes, string? ownerUid, DownloadPriority priority,
        CancellationToken cancellationToken)
    {
        if (hashes.Count == 0)
        {
            return Task.FromResult(DownloadExecutionResult.Completed);
        }

        var replacements = hashes.Select(static hash => new FileReplacementData { Hash = hash, GamePaths = [], }).ToList();
        return downloads.DownloadFiles(null, replacements, cancellationToken, skipDownscale: true, skipDecimation: true,
            ownerUid: ownerUid, priority: priority);
    }

    public bool IsForbidden(string hash) => downloads.IsForbiddenHash(hash);
}

/// <summary>
/// Local file paths and download results. Keeps the files from being evicted until disposed.
/// </summary>
internal sealed class FileResourceMaterialization : IDisposable, IAsyncDisposable
{
    private CacheLeaseRegistry.CacheLease? _lease;

    internal FileResourceMaterialization(Dictionary<string, string> pathsByHash,
        Dictionary<string, FileResourceMaterializationStatus> statusByHash, CacheLeaseRegistry.CacheLease lease,
        DownloadExecutionFailureKind failureKind = DownloadExecutionFailureKind.None)
    {
        PathsByHash = new ReadOnlyDictionary<string, string>(pathsByHash);
        StatusByHash = new ReadOnlyDictionary<string, FileResourceMaterializationStatus>(statusByHash);
        FailureKind = failureKind;
        _lease = lease;
    }

    public IReadOnlyDictionary<string, string> PathsByHash { get; }
    public IReadOnlyDictionary<string, FileResourceMaterializationStatus> StatusByHash { get; }
    public DownloadExecutionFailureKind FailureKind { get; }
    public bool IsComplete => StatusByHash.Values.All(static status => status == FileResourceMaterializationStatus.Ready);

    public void Dispose()
    {
        Interlocked.Exchange(ref _lease, null)?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Finds cached files or downloads them by hash, without needing a character or game paths.
/// Callers must check access before supplying hashes: the file service can retrieve a file
/// by hash alone. Layout catalogs therefore leave out hashes; authorized snapshot reads supply them.
/// </summary>
internal sealed class FileResourceMaterializer(
    IManagedCacheFileStore cache,
    IFileResourceDownloader downloader,
    CacheLeaseRegistry cacheLeases)
{
    public async Task<FileResourceMaterialization> MaterializeAsync(IEnumerable<string> hashes, string? ownerUid,
        DownloadPriority priority, CancellationToken cancellationToken)
    {
        var normalizedHashes = NormalizeHashes(hashes);
        var operationLease = await cacheLeases.AcquireAsync(normalizedHashes, cancellationToken).ConfigureAwait(false);

        try
        {
            var missingHashes = normalizedHashes
                .Where(hash => cache.ResolveVerifiedPath(hash) is null && !downloader.IsForbidden(hash))
                .ToList();

            var downloadResult = DownloadExecutionResult.Completed;
            if (missingHashes.Count > 0)
            {
                downloadResult = await downloader.DownloadHashesAsync(missingHashes, ownerUid, priority, cancellationToken)
                    .ConfigureAwait(false);
            }

            var pathsByHash = new Dictionary<string, string>(StringComparer.Ordinal);
            var statusByHash =
                new Dictionary<string, FileResourceMaterializationStatus>(normalizedHashes.Length, StringComparer.Ordinal);
            foreach (var hash in normalizedHashes)
            {
                if (TryResolve(hash, pathsByHash))
                {
                    statusByHash.Add(hash, FileResourceMaterializationStatus.Ready);
                }
                else if (downloader.IsForbidden(hash))
                {
                    statusByHash.Add(hash, FileResourceMaterializationStatus.Forbidden);
                }
                else
                {
                    statusByHash.Add(hash, FileResourceMaterializationStatus.Missing);
                }
            }

            var retainedLease = await cacheLeases.AcquireAsync(pathsByHash.Keys, cancellationToken).ConfigureAwait(false);
            await operationLease.DisposeAsync();
            return new FileResourceMaterialization(pathsByHash, statusByHash, retainedLease, downloadResult.FailureKind);
        }
        catch
        {
            await operationLease.DisposeAsync();
            throw;
        }
    }

    private bool TryResolve(string hash, Dictionary<string, string> pathsByHash)
    {
        var path = cache.ResolveVerifiedPath(hash);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        cache.Touch(path);
        pathsByHash.Add(hash, path);
        return true;
    }

    private static string[] NormalizeHashes(IEnumerable<string> hashes)
    {
        HashSet<string> normalized = new(StringComparer.Ordinal);
        foreach (var hash in hashes)
        {
            if (!FileCacheKey.TryNormalizeHash(hash, out var normalizedHash))
            {
                throw new ArgumentException("Resource hashes must contain 40 or 64 hexadecimal characters.", nameof(hashes));
            }

            normalized.Add(normalizedHash);
        }

        return [.. normalized.Order(StringComparer.Ordinal)];
    }
}
