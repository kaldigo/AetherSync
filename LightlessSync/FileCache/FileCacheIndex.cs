using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.FileCache;

internal sealed class FileCacheIndex : IDisposable
{
    private Dictionary<string, FileCacheIds> _idsByHash = new(StringComparer.Ordinal);
    private Dictionary<string, int> _idByPath = new(StringComparer.OrdinalIgnoreCase);
    private FileCacheEntity?[] _entries = [];
    private Stack<int>? _freeIds;
    private readonly ReaderWriterLockSlim _lock = new(LockRecursionPolicy.NoRecursion);
    private int _count;
    private int _nextId;

    public int Count
    {
        get
        {
            _lock.EnterReadLock();
            try
            {
                return _count;
            }
            finally
            {
                _lock.ExitReadLock();
            }
        }
    }

    public bool IsEmpty => Count == 0;

    public bool ContainsHash(string hash)
    {
        _lock.EnterReadLock();
        try
        {
            return _idsByHash.ContainsKey(hash);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool ContainsPath(string path)
    {
        _lock.EnterReadLock();
        try
        {
            return _idByPath.ContainsKey(path);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetByHash(string hash, out FileCacheEntries entries)
    {
        _lock.EnterReadLock();
        try
        {
            if (!_idsByHash.TryGetValue(hash, out var ids))
            {
                entries = default;
                return false;
            }

            entries = CreateEntries(ids);
            return true;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetByPath(string path, [NotNullWhen(true)] out FileCacheEntity? entry)
    {
        _lock.EnterReadLock();
        try
        {
            if (_idByPath.TryGetValue(path, out var id) && _entries[id] is { } found)
            {
                entry = found;
                return true;
            }

            entry = null;
            return false;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public bool TryGetSizes(string hash, out long original, out long compressed)
    {
        _lock.EnterReadLock();
        try
        {
            original = 0;
            compressed = 0;
            if (!_idsByHash.TryGetValue(hash, out var ids))
            {
                return false;
            }

            for (var index = 0; index < ids.Count; index++)
            {
                var entry = _entries[ids[index]]!;
                if (original <= 0 && entry.Size > 0)
                {
                    original = entry.Size.Value;
                }

                if (compressed <= 0 && entry.CompressedSize > 0)
                {
                    compressed = entry.CompressedSize.Value;
                }

                if (original > 0 && compressed > 0)
                {
                    break;
                }
            }

            return original > 0 || compressed > 0;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public FileCacheEntity[] GetEntriesSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            var snapshot = new FileCacheEntity[_count];
            var index = 0;
            foreach (var id in _idByPath.Values)
            {
                snapshot[index++] = _entries[id]!;
            }

            return snapshot;
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public HashSet<string> GetHashesSnapshot()
    {
        _lock.EnterReadLock();
        try
        {
            return new HashSet<string>(_idsByHash.Keys, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    public void PrepareForLoad(int expectedEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedEntries);

        _lock.EnterWriteLock();
        try
        {
            _idsByHash = new Dictionary<string, FileCacheIds>(expectedEntries, StringComparer.Ordinal);
            _idByPath = new Dictionary<string, int>(expectedEntries, StringComparer.OrdinalIgnoreCase);
            _entries = expectedEntries == 0 ? [] : new FileCacheEntity[expectedEntries];
            _freeIds = null;
            _count = 0;
            _nextId = 0;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Upsert(FileCacheEntity entry)
    {
        _lock.EnterWriteLock();
        try
        {
            var hash = entry.Hash;
            var path = entry.PrefixedFilePath;
            if (_idByPath.TryGetValue(path, out var existingId))
            {
                var existing = _entries[existingId]!;
                if (!string.Equals(existing.Hash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("A file cache path must be removed from its previous hash before replacement.");
                }

                ShareHash(entry, existing.Hash);
                _entries[existingId] = entry;
                return;
            }

            var id = _freeIds is { Count: > 0 } ? _freeIds.Pop() : _nextId++;
            EnsureEntryCapacity(id + 1);
            _entries[id] = entry;
            _idByPath.Add(path, id);
            if (_idsByHash.TryGetValue(hash, out var ids))
            {
                ShareHash(entry, _entries[ids[0]]!.Hash);

                _idsByHash[hash] = ids.Add(id);
            }
            else
            {
                _idsByHash.Add(hash, FileCacheIds.FromSingle(id));
            }

            _count++;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public bool Remove(string path, out FileCacheEntity? entry, out bool hashRemoved)
    {
        _lock.EnterWriteLock();
        try
        {
            entry = null;
            hashRemoved = false;
            if (!_idByPath.TryGetValue(path, out var id)
                || _entries[id] is not { } found
                || !_idsByHash.TryGetValue(found.Hash, out var ids))
            {
                return false;
            }

            var index = ids.IndexOf(id);
            if (index < 0)
            {
                return false;
            }

            entry = found;
            if (ids.Count == 1)
            {
                hashRemoved = _idsByHash.Remove(found.Hash);
            }
            else
            {
                _idsByHash[found.Hash] = ids.RemoveAt(index);
            }

            _idByPath.Remove(path);
            _entries[id] = null;
            (_freeIds ??= new Stack<int>()).Push(id);
            _count--;
            return true;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public bool ReplacePath(string oldPath, FileCacheEntity replacement)
    {
        _lock.EnterWriteLock();
        try
        {
            if (!_idByPath.TryGetValue(oldPath, out var id)
                || _entries[id] is not { } existing
                || !string.Equals(existing.Hash, replacement.Hash, StringComparison.OrdinalIgnoreCase)
                || _idByPath.ContainsKey(replacement.PrefixedFilePath))
            {
                return false;
            }

            ShareHash(replacement, existing.Hash);
            _idByPath.Remove(oldPath);
            _idByPath.Add(replacement.PrefixedFilePath, id);
            _entries[id] = replacement;
            return true;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public void Clear()
        => PrepareForLoad(0);

    public void Dispose()
        => _lock.Dispose();

    private FileCacheEntries CreateEntries(FileCacheIds ids)
    {
        if (ids.Count == 1)
        {
            return FileCacheEntries.FromSingle(_entries[ids[0]]!);
        }

        var entries = new FileCacheEntity[ids.Count];
        for (var index = 0; index < ids.Count; index++)
        {
            entries[index] = _entries[ids[index]]!;
        }

        return FileCacheEntries.FromMultiple(entries);
    }

    private static void ShareHash(FileCacheEntity entry, string canonicalHash)
    {
        if (ReferenceEquals(entry.Hash, canonicalHash))
        {
            return;
        }

        var contentMatchesSource = string.Equals(entry.EffectiveContentHash, entry.Hash, StringComparison.Ordinal);
        entry.Hash = canonicalHash;
        if (contentMatchesSource)
        {
            entry.ContentHash = canonicalHash;
        }
    }

    private void EnsureEntryCapacity(int capacity)
    {
        if (_entries.Length >= capacity)
        {
            return;
        }

        var newCapacity = Math.Max(capacity, _entries.Length == 0 ? 16 : _entries.Length * 2);
        Array.Resize(ref _entries, newCapacity);
    }
}