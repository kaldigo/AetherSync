using LightlessSync.Objects.Utils;
using Penumbra.String.Classes;
using System.Collections.Immutable;

namespace LightlessSync.Objects.Resources;

internal enum ObjectLocalFileKind
{
    DirectRead,
    Model,
    Texture,
    Sound,
}

internal readonly record struct ObjectLocalFileInfo(string NormalizedPath, ObjectLocalFileKind Kind, ulong Crc64)
{
    public bool HasCrc
        => Kind != ObjectLocalFileKind.DirectRead;

    public static ObjectLocalFileInfo FromPath(string normalizedLocalFilePath, ObjectLocalFileKind kind)
        => new(
            normalizedLocalFilePath,
            kind,
            kind == ObjectLocalFileKind.DirectRead ? 0 : new FullPath(normalizedLocalFilePath).Crc64);
}

internal sealed class ObjectLocalFileTracker : IDisposable
{
    private readonly record struct CollectionLocalFileSnapshot(
        long Revision,
        IReadOnlyDictionary<ulong, ObjectLocalFileKind> Crc,
        IReadOnlySet<string> Paths);

    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly Func<string, ObjectLocalFileInfo?> _tryCreateLocalFileInfo;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, CollectionLocalFileSnapshot> _localFilesByCollection = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObjectDisposalState _disposeState = new();
    private ImmutableDictionary<ulong, ObjectLocalFileKind> _activeCrc = ImmutableDictionary<ulong, ObjectLocalFileKind>.Empty;
    private ImmutableHashSet<string> _activePaths = ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase);

    public ObjectLocalFileTracker(
        IObjectResolvedCollectionStore collectionStore,
        Func<string, ObjectLocalFileInfo?> tryCreateLocalFileInfo)
    {
        _collectionStore = collectionStore;
        _tryCreateLocalFileInfo = tryCreateLocalFileInfo;

        _collectionStore.CollectionChanged += HandleCollectionChanged;
        Refresh();
    }

    public bool TryGet(ulong crc64, out ObjectLocalFileKind kind)
        => Volatile.Read(ref _activeCrc).TryGetValue(crc64, out kind);

    public bool ContainsLocalFilePath(string normalizedLocalFilePath)
    {
        ObjectLocalFileInfo? localFileInfo = _tryCreateLocalFileInfo(normalizedLocalFilePath);
        return localFileInfo is { } info
            && Volatile.Read(ref _activePaths).Contains(info.NormalizedPath);
    }

    public void Refresh()
    {
        if (_disposeState.IsDisposing)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposeState.IsDisposing)
            {
                return;
            }

            _localFilesByCollection.Clear();
            foreach (ObjectCollectionResolveData collection in _collectionStore.GetCollections())
            {
                SetCollectionLocked(collection, BuildCollectionLocalFiles(collection));
            }

            PublishLocked();
        }
    }

    public void Dispose()
    {
        if (!_disposeState.TryBeginDispose())
        {
            return;
        }

        _collectionStore.CollectionChanged -= HandleCollectionChanged;
        Clear();
    }

    private void HandleCollectionChanged(ObjectResolvedCollectionChangedInfo info)
    {
        if (_disposeState.IsDisposing)
        {
            return;
        }

        if (info.Removed)
        {
            if (_collectionStore.TryGetCollection(info.CollectionId, out ObjectCollectionResolveData currentSnapshot)
             && currentSnapshot.Revision > info.Revision)
            {
                Update(currentSnapshot);
                return;
            }

            Remove(info.CollectionId, info.Revision);
            return;
        }

        if (!_collectionStore.TryGetCollection(info.CollectionId, out ObjectCollectionResolveData snapshot))
        {
            Remove(info.CollectionId, info.Revision);
            return;
        }

        Update(snapshot);
    }

    private void Update(ObjectCollectionResolveData collection)
    {
        if (!IsCurrentCollection(collection))
        {
            return;
        }

        CollectionLocalFileSnapshot collectionLocalFiles = BuildCollectionLocalFiles(collection);
        lock (_stateLock)
        {
            if (_disposeState.IsDisposing || !IsCurrentCollection(collection))
            {
                return;
            }

            SetCollectionLocked(collection, collectionLocalFiles);
            PublishLocked();
        }
    }

    private void Remove(string collectionId, long revision)
    {
        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(collectionId);
        if (normalizedCollectionId.Length == 0)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_disposeState.IsDisposing)
            {
                return;
            }

            if (!_localFilesByCollection.TryGetValue(normalizedCollectionId, out CollectionLocalFileSnapshot snapshot)
             || (revision > 0 && snapshot.Revision > revision))
            {
                return;
            }

            _localFilesByCollection.Remove(normalizedCollectionId);
            PublishLocked();
        }
    }

    private void Clear()
    {
        lock (_stateLock)
        {
            _localFilesByCollection.Clear();
            Volatile.Write(ref _activeCrc, ImmutableDictionary<ulong, ObjectLocalFileKind>.Empty);
            Volatile.Write(ref _activePaths, ImmutableHashSet.Create<string>(StringComparer.OrdinalIgnoreCase));
        }
    }

    private void PublishLocked()
    {
        ImmutableDictionary<ulong, ObjectLocalFileKind>.Builder builder = ImmutableDictionary.CreateBuilder<ulong, ObjectLocalFileKind>();
        ImmutableHashSet<string>.Builder paths = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CollectionLocalFileSnapshot snapshot in _localFilesByCollection.Values)
        {
            foreach ((ulong crc64, ObjectLocalFileKind kind) in snapshot.Crc)
            {
                builder[crc64] = kind;
            }

            paths.UnionWith(snapshot.Paths);
        }

        Volatile.Write(ref _activeCrc, builder.ToImmutable());
        Volatile.Write(ref _activePaths, paths.ToImmutable());
    }

    private void SetCollectionLocked(ObjectCollectionResolveData collection, CollectionLocalFileSnapshot collectionLocalFiles)
    {
        if (_localFilesByCollection.TryGetValue(collection.CollectionId, out CollectionLocalFileSnapshot existing)
         && existing.Revision > collection.Revision)
        {
            return;
        }

        _localFilesByCollection[collection.CollectionId] = collectionLocalFiles;
    }

    private bool IsCurrentCollection(ObjectCollectionResolveData collection)
        => _collectionStore.TryGetCollection(collection.CollectionId, out ObjectCollectionResolveData snapshot)
            && snapshot.Revision == collection.Revision;

    private CollectionLocalFileSnapshot BuildCollectionLocalFiles(ObjectCollectionResolveData collection)
    {
        Dictionary<ulong, ObjectLocalFileKind> collectionCrc = [];
        HashSet<string> collectionPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (ObjectResolvedPath resolvedPath in collection.Redirects.Values)
        {
            if (!resolvedPath.IsLocalFile)
            {
                continue;
            }

            ObjectLocalFileInfo? localFileInfo = _tryCreateLocalFileInfo(resolvedPath.Path);
            if (localFileInfo is not { } info)
            {
                continue;
            }

            AddLocalFileInfo(collection, collectionCrc, collectionPaths, info);
        }

        return new CollectionLocalFileSnapshot(collection.Revision, collectionCrc, collectionPaths);
    }

    private static void AddLocalFileInfo(
        ObjectCollectionResolveData collection,
        IDictionary<ulong, ObjectLocalFileKind> collectionCrc,
        ISet<string> collectionPaths,
        ObjectLocalFileInfo info)
    {
        collectionPaths.Add(info.NormalizedPath);
        if (!info.HasCrc)
        {
            return;
        }

        collectionCrc[info.Crc64] = info.Kind;
        string scopedPath = ObjectScopedResourcePathUtility.Create(collection.ResourceScopeId, info.NormalizedPath);
        if (scopedPath.Length > 0)
        {
            collectionCrc[new FullPath(scopedPath).Crc64] = info.Kind;
        }
    }
}
