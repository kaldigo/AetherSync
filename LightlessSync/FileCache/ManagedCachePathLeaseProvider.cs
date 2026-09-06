using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.FileCache;

internal readonly record struct ManagedCachePathIdentity(
    string PrefixedPath,
    string Path,
    string LookupHash,
    string ContentHash);

/// <summary>
/// Looks up and checks files already stored in the managed cache.
/// </summary>
internal interface IManagedCachePathIdentitySource
{
    bool TrySnapshotManagedCachePaths(
        IReadOnlyCollection<string> paths,
        out ImmutableArray<ManagedCachePathIdentity> identities);

    bool ValidateStableManagedCachePaths(ImmutableArray<ManagedCachePathIdentity> identities);

    void TouchManagedCachePaths(ImmutableArray<ManagedCachePathIdentity> identities);
}

/// <summary>
/// Keeps existing managed-cache files from being evicted by leasing both their lookup and content hashes.
/// </summary>
internal sealed class ManagedCachePathLease(CacheLeaseRegistry.CacheLease lease) : IDisposable
{
    private CacheLeaseRegistry.CacheLease? _lease = lease;

    public void Dispose()
        => Interlocked.Exchange(ref _lease, null)?.Dispose();
}

internal interface IManagedCachePathLeaseProvider
{
    /// <summary>
    /// Acquires and validates every path without waiting for an eviction already in progress.
    /// Empty path sets succeed without producing a lease.
    /// </summary>
    bool TryAcquireVerified(
        IReadOnlyCollection<string> paths,
        out ManagedCachePathLease? lease);
}

/// <summary>
/// Pins files still in use after a plugin reload. Read the cache index, lease all hashes,
/// check the files, then re-read the index to confirm nothing changed.
/// This avoids taking the cache lock and eviction locks in opposite orders.
/// </summary>
internal sealed class ManagedCachePathLeaseProvider(
    ILogger<ManagedCachePathLeaseProvider> logger,
    IManagedCachePathIdentitySource identities,
    CacheLeaseRegistry leases) : IManagedCachePathLeaseProvider
{
    public bool TryAcquireVerified(
        IReadOnlyCollection<string> paths,
        out ManagedCachePathLease? lease)
    {
        lease = null;
        if (paths.Count == 0)
        {
            return true;
        }

        CacheLeaseRegistry.CacheLease? cacheLease = null;
        try
        {
            if (!identities.TrySnapshotManagedCachePaths(paths, out var before))
            {
                logger.LogDebug("Could not map surviving consumer paths to managed-cache identities");
                return false;
            }

            cacheLease = leases.TryAcquire(before.SelectMany(static identity =>
                new[] { identity.LookupHash, identity.ContentHash }));
            if (cacheLease is null)
            {
                logger.LogDebug("Could not pin surviving consumer paths because cache eviction is in progress");
                return false;
            }

            if (!identities.ValidateStableManagedCachePaths(before)
                || !identities.TrySnapshotManagedCachePaths(paths, out var after)
                || !IdentitySetsEqual(before, after))
            {
                logger.LogDebug("Could not validate surviving consumer paths while their cache identities were pinned");
                cacheLease.Dispose();
                return false;
            }

            identities.TouchManagedCachePaths(after);
            lease = new ManagedCachePathLease(cacheLease);
            cacheLease = null;
            return true;
        }
        catch (Exception exception)
        {
            cacheLease?.Dispose();
            logger.LogWarning(exception, "Could not recover ownership of surviving managed-cache paths");
            return false;
        }
    }

    private static bool IdentitySetsEqual(
        ImmutableArray<ManagedCachePathIdentity> left,
        ImmutableArray<ManagedCachePathIdentity> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        var rightByPath = right.ToDictionary(
            static identity => identity.PrefixedPath,
            StringComparer.OrdinalIgnoreCase);
        foreach (var identity in left)
        {
            if (!rightByPath.TryGetValue(identity.PrefixedPath, out var other)
                || !string.Equals(identity.Path, other.Path, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(identity.LookupHash, other.LookupHash, StringComparison.Ordinal)
                || !string.Equals(identity.ContentHash, other.ContentHash, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
