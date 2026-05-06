using LightlessSync.Objects.Utils;
using Penumbra.String.Classes;
using System.Collections.Immutable;

namespace LightlessSync.Objects.Resources;

internal enum ObjectLocalFileKind
{
    Unknown,
    Model,
    Texture,
    Sound,
}

internal readonly record struct ObjectLocalFileCrc(ulong Crc64, ObjectLocalFileKind Kind)
{
    public static ObjectLocalFileCrc FromPath(string normalizedLocalFilePath, ObjectLocalFileKind kind)
        => new(new FullPath(normalizedLocalFilePath).Crc64, kind);
}

internal sealed class ObjectLocalFileCrcTracker : IDisposable
{
    private readonly record struct CollectionCrcSnapshot(
        long Revision,
        IReadOnlyDictionary<ulong, ObjectLocalFileKind> Crc);

    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly Func<string, ObjectLocalFileCrc?> _tryCreateLocalFileCrc;
    private readonly Lock _stateLock = new();
    private readonly Dictionary<string, CollectionCrcSnapshot> _crcByCollection = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObjectDisposalState _disposeState = new();
    private ImmutableDictionary<ulong, ObjectLocalFileKind> _activeCrc = ImmutableDictionary<ulong, ObjectLocalFileKind>.Empty;

    public ObjectLocalFileCrcTracker(
        IObjectResolvedCollectionStore collectionStore,
        Func<string, ObjectLocalFileCrc?> tryCreateLocalFileCrc)
    {
        _collectionStore = collectionStore;
        _tryCreateLocalFileCrc = tryCreateLocalFileCrc;

        _collectionStore.CollectionChanged += HandleCollectionChanged;
        Refresh();
    }

    public bool TryGet(ulong crc64, out ObjectLocalFileKind kind)
        => Volatile.Read(ref _activeCrc).TryGetValue(crc64, out kind);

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

            _crcByCollection.Clear();
            foreach (ObjectCollectionResolveData collection in _collectionStore.GetCollections())
            {
                SetCollectionLocked(collection, BuildCollectionCrc(collection));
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

        IReadOnlyDictionary<ulong, ObjectLocalFileKind> collectionCrc = BuildCollectionCrc(collection);
        lock (_stateLock)
        {
            if (_disposeState.IsDisposing || !IsCurrentCollection(collection))
            {
                return;
            }

            SetCollectionLocked(collection, collectionCrc);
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

            if (!_crcByCollection.TryGetValue(normalizedCollectionId, out CollectionCrcSnapshot snapshot)
             || (revision > 0 && snapshot.Revision > revision))
            {
                return;
            }

            _crcByCollection.Remove(normalizedCollectionId);
            PublishLocked();
        }
    }

    private void Clear()
    {
        lock (_stateLock)
        {
            _crcByCollection.Clear();
            Volatile.Write(ref _activeCrc, ImmutableDictionary<ulong, ObjectLocalFileKind>.Empty);
        }
    }

    private void PublishLocked()
    {
        ImmutableDictionary<ulong, ObjectLocalFileKind>.Builder builder = ImmutableDictionary.CreateBuilder<ulong, ObjectLocalFileKind>();
        foreach (CollectionCrcSnapshot snapshot in _crcByCollection.Values)
        {
            foreach ((ulong crc64, ObjectLocalFileKind kind) in snapshot.Crc)
            {
                builder[crc64] = kind;
            }
        }

        Volatile.Write(ref _activeCrc, builder.ToImmutable());
    }

    private void SetCollectionLocked(ObjectCollectionResolveData collection, IReadOnlyDictionary<ulong, ObjectLocalFileKind> collectionCrc)
    {
        if (_crcByCollection.TryGetValue(collection.CollectionId, out CollectionCrcSnapshot existing)
         && existing.Revision > collection.Revision)
        {
            return;
        }

        _crcByCollection[collection.CollectionId] = new CollectionCrcSnapshot(collection.Revision, collectionCrc);
    }

    private bool IsCurrentCollection(ObjectCollectionResolveData collection)
        => _collectionStore.TryGetCollection(collection.CollectionId, out ObjectCollectionResolveData snapshot)
            && snapshot.Revision == collection.Revision;

    private IReadOnlyDictionary<ulong, ObjectLocalFileKind> BuildCollectionCrc(ObjectCollectionResolveData collection)
    {
        Dictionary<ulong, ObjectLocalFileKind> collectionCrc = [];
        foreach (ObjectResolvedPath resolvedPath in collection.Redirects.Values)
        {
            if (!resolvedPath.IsLocalFile)
            {
                continue;
            }

            ObjectLocalFileCrc? localFileCrc = _tryCreateLocalFileCrc(resolvedPath.Path);
            if (localFileCrc is not { } crc)
            {
                continue;
            }

            collectionCrc[crc.Crc64] = crc.Kind;
        }

        return collectionCrc;
    }
}
