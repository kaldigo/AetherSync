using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.Objects.Resources;

/// <summary> immutable object owned resource collection snapshot </summary>
internal sealed record ObjectCollectionResolveData
{
    public string CollectionId { get; init; } = string.Empty;
    public long Revision { get; init; }
    public IReadOnlyDictionary<string, ObjectResolvedPath> Redirects { get; init; }
        = ImmutableDictionary<string, ObjectResolvedPath>.Empty;

    public bool TryResolvePath(string requestedPath, out ObjectResolvedPath resolvedPath)
    {
        string normalizedRequestedPath = ObjectResourcePathUtility.NormalizeGamePath(requestedPath);
        if (normalizedRequestedPath.Length > 0
         && Redirects.TryGetValue(normalizedRequestedPath, out ObjectResolvedPath resolvedSource))
        {
            resolvedPath = resolvedSource;
            return true;
        }

        resolvedPath = default;
        return false;
    }
}

/// <summary> describes one runtime object resource collection change </summary>
internal readonly record struct ObjectResolvedCollectionChangedInfo(
    string CollectionId,
    long Revision,
    bool Removed);

/// <summary>
/// Stores immutable object owned resource collection snapshots.
/// </summary>
internal interface IObjectResolvedCollectionStore
{
    /// <summary>
    /// Raised when one registered runtime object resource collection changes.
    /// </summary>
    event Action<ObjectResolvedCollectionChangedInfo> CollectionChanged;

    /// <summary>
    /// Registers or replaces one object owned resource collection snapshot.
    /// </summary>
    /// <param name="collectionId">the collection id</param>
    /// <param name="redirects">the object resource redirect rules for this collection</param>
    /// <param name="forceRefresh">when true, registers a new runtime revision even when redirects did not change</param>
    /// <returns>the normalized registered snapshot</returns>
    ObjectCollectionResolveData RegisterCollection(string collectionId, IEnumerable<ObjectPathRedirection> redirects, bool forceRefresh = false);

    /// <summary>
    /// Gets the current registered object resource collection snapshots.
    /// </summary>
    /// <returns>the current registered snapshots</returns>
    IReadOnlyList<ObjectCollectionResolveData> GetCollections();

    /// <summary>
    /// Tries to resolve one registered object resource collection.
    /// </summary>
    /// <param name="collectionId">the collection id to resolve</param>
    /// <param name="snapshot">the current registered snapshot when found</param>
    /// <returns>true when the collection exists</returns>
    bool TryGetCollection(string collectionId, out ObjectCollectionResolveData snapshot);

    /// <summary>
    /// Gets the current revision for one registered runtime object resource collection.
    /// </summary>
    /// <param name="collectionId">the collection id to inspect</param>
    /// <returns>the current registered revision, or 0 when that collection is not registered</returns>
    long GetCollectionRevision(string collectionId);

    /// <summary>
    /// Removes one registered object resource collection.
    /// </summary>
    /// <param name="collectionId">the collection id to remove</param>
    /// <returns>true when a collection was removed</returns>
    bool RemoveCollection(string collectionId);
}

internal sealed class ObjectResolvedCollectionStore : IObjectResolvedCollectionStore
{
    private readonly ILogger<ObjectResolvedCollectionStore> _logger;
    private ImmutableDictionary<string, ObjectCollectionResolveData> _collections
        = ImmutableDictionary.Create<string, ObjectCollectionResolveData>(StringComparer.OrdinalIgnoreCase);
    private long _nextRuntimeRevision;

    public event Action<ObjectResolvedCollectionChangedInfo>? CollectionChanged;

    public ObjectResolvedCollectionStore(ILogger<ObjectResolvedCollectionStore> logger)
    {
        _logger = logger;
    }

    public ObjectCollectionResolveData RegisterCollection(string collectionId, IEnumerable<ObjectPathRedirection> redirects, bool forceRefresh = false)
    {
        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(collectionId);
        if (normalizedCollectionId.Length == 0)
        {
            throw new ArgumentException("collection id must not be empty", nameof(collectionId));
        }

        ImmutableDictionary<string, ObjectCollectionResolveData> currentCollections = Volatile.Read(ref _collections);
        ImmutableDictionary<string, ObjectResolvedPath>.Builder redirectBuilder
            = ImmutableDictionary.CreateBuilder<string, ObjectResolvedPath>(StringComparer.OrdinalIgnoreCase);
        foreach (ObjectPathRedirection redirect in redirects)
        {
            if (!ObjectResourcePathUtility.IsSupportedRedirection(redirect.RequestedPath, redirect.ResolvedPath))
            {
                continue;
            }

            redirectBuilder[redirect.RequestedPath] = redirect.ResolvedPath;
        }

        ImmutableDictionary<string, ObjectResolvedPath> redirectsSnapshot = redirectBuilder.ToImmutable();
        if (!forceRefresh
         && currentCollections.TryGetValue(normalizedCollectionId, out ObjectCollectionResolveData? existingSnapshot)
         && existingSnapshot.Redirects.Count == redirectsSnapshot.Count
         && existingSnapshot.Redirects.All(pair =>
                redirectsSnapshot.TryGetValue(pair.Key, out ObjectResolvedPath resolvedPath)
             && resolvedPath == pair.Value))
        {
            return existingSnapshot;
        }

        ObjectCollectionResolveData snapshot = new()
        {
            CollectionId = normalizedCollectionId,
            Revision = Interlocked.Increment(ref _nextRuntimeRevision),
            Redirects = redirectsSnapshot,
        };

        ImmutableInterlocked.AddOrUpdate(
            ref _collections,
            normalizedCollectionId,
            snapshot,
            (_, _) => snapshot);

        RaiseCollectionChanged(new ObjectResolvedCollectionChangedInfo(snapshot.CollectionId, snapshot.Revision, Removed: false));
        return snapshot;
    }

    public IReadOnlyList<ObjectCollectionResolveData> GetCollections()
        => Volatile.Read(ref _collections).Values.ToList();

    public bool TryGetCollection(string collectionId, out ObjectCollectionResolveData snapshot)
    {
        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(collectionId);
        if (normalizedCollectionId.Length == 0)
        {
            snapshot = null!;
            return false;
        }

        if (Volatile.Read(ref _collections).TryGetValue(normalizedCollectionId, out ObjectCollectionResolveData? resolvedSnapshot))
        {
            snapshot = resolvedSnapshot;
            return true;
        }

        snapshot = null!;
        return false;
    }

    public long GetCollectionRevision(string collectionId)
    {
        return TryGetCollection(collectionId, out ObjectCollectionResolveData snapshot)
            ? snapshot.Revision
            : 0;
    }

    public bool RemoveCollection(string collectionId)
    {
        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(collectionId);
        if (!ImmutableInterlocked.TryRemove(ref _collections, normalizedCollectionId, out ObjectCollectionResolveData? removedSnapshot)
            || removedSnapshot == null)
        {
            return false;
        }

        RaiseCollectionChanged(new ObjectResolvedCollectionChangedInfo(normalizedCollectionId, removedSnapshot.Revision, Removed: true));
        return true;
    }

    private void RaiseCollectionChanged(ObjectResolvedCollectionChangedInfo info)
    {
        try
        {
            CollectionChanged?.Invoke(info);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "object resource collection changed handler failed for {CollectionId}", info.CollectionId);
        }
    }
}
