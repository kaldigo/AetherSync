namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager
{
    internal FileInventoryReconciliationResult ReconcilePenumbraScope(
        FileInventoryPolicy policy,
        IReadOnlyList<FileInventoryEntry> inventory,
        IReadOnlySet<string>? forceRefreshPaths = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetPenumbraScopeKey(policy.RootPath, out var scope))
        {
            return default;
        }

        var indexed = _fileCacheIndex.GetPenumbraScopeSnapshot(scope);
        return ReconcileInventory(
            FileInventoryComparer.Compare(inventory, indexed, forceRefreshPaths),
            policy,
            CreateFileEntry,
            cancellationToken);
    }

    internal FileInventoryReconciliationResult ReconcileCacheDirectory(
        FileInventoryPolicy policy,
        IReadOnlyList<FileInventoryEntry> inventory,
        CancellationToken cancellationToken = default)
    {
        var indexed = _fileCacheIndex.GetCacheSnapshot();
        var result = ReconcileInventory(
            FileInventoryComparer.Compare(inventory, indexed),
            policy,
            CreateCacheEntry,
            cancellationToken);
        return result.Combine(ValidateIndexedEntries(_fileCacheIndex.GetCacheSnapshot(), cancellationToken));
    }

    internal int MovePenumbraScope(string previousScopePath, string currentScopePath)
    {
        if (!TryGetPenumbraScopeKey(previousScopePath, out var previousScope)
            || !TryGetPenumbraScopeKey(currentScopePath, out var currentScope)
            || string.Equals(previousScope, currentScope, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var moved = 0;
        foreach (var entry in _fileCacheIndex.GetPenumbraScopeSnapshot(previousScope))
        {
            var relativePath = Path.GetRelativePath(previousScopePath, entry.ResolvedFilepath);
            if (Path.IsPathRooted(relativePath)
                || relativePath.Equals("..", StringComparison.Ordinal)
                || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            if (MoveFileCachePath(entry, Path.Combine(currentScopePath, relativePath)))
            {
                moved++;
            }
        }

        return moved;
    }

    internal string[] GetIndexedPenumbraScopePaths()
    {
        var root = _ipcManager.Penumbra.ModDirectory;
        if (string.IsNullOrEmpty(root))
        {
            return [];
        }

        var scopes = _fileCacheIndex.GetPenumbraScopesSnapshot();
        for (var index = 0; index < scopes.Length; index++)
        {
            scopes[index] = Path.Combine(root, scopes[index][PenumbraPrefix.Length..].TrimStart('\\', '/'));
        }

        return scopes;
    }

    internal bool TryGetPenumbraScopeKey(string scopePath, out string scope)
    {
        var prefixed = NormalizeToPrefixedPath(scopePath);
        return FileCacheKey.TryGetPenumbraScope(prefixed, out scope);
    }

    private FileInventoryReconciliationResult ReconcileInventory(
        FileInventoryChangeSet changes,
        FileInventoryPolicy policy,
        Func<string, FileCacheEntity?> create,
        CancellationToken cancellationToken)
    {
        if (changes.IsEmpty)
        {
            return default;
        }

        var refreshed = 0;
        var deferred = 0;
        var removed = 0;
        foreach (var update in changes.UpdatedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryApplyInventoryUpdate(update, out var current))
            {
                deferred++;
                continue;
            }

            if (!update.RequiresMetadataRefresh)
            {
                refreshed++;
                continue;
            }

            try
            {
                _ = RefreshFileMetadata(current);
            }
            catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
            {
                RecordUnavailableInventoryEntry(current, ref removed, ref deferred);
                continue;
            }

            if (_fileCacheIndex.ContainsPath(current.PrefixedFilePath))
            {
                refreshed++;
            }
            else
            {
                deferred++;
            }
        }

        var added = 0;
        foreach (var path in changes.AddedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (CreateInventoryEntry(path, create))
            {
                case InventoryEntryCreation.Added:
                    added++;
                    break;
                case InventoryEntryCreation.Deferred:
                    deferred++;
                    break;
            }
        }

        foreach (var entry in changes.RemovedEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryRemoveInventoryEntry(entry, requireMissingSource: policy.IncludesPath(entry.ResolvedFilepath)))
            {
                removed++;
            }
            else
            {
                deferred++;
            }
        }

        FileInventoryReconciliationResult result = new(added, refreshed, removed, deferred);
        if (result.HasChanges)
        {
            RequestCheckpoint();
        }

        return result;
    }

    private bool TryApplyInventoryUpdate(FileInventoryUpdate update, out FileCacheEntity current)
    {
        current = update.IndexedEntry;
        if (string.Equals(current.ResolvedFilepath, update.CurrentPath, StringComparison.Ordinal))
        {
            return true;
        }

        var prefixedPath = NormalizeToPrefixedPath(update.CurrentPath);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return false;
        }

        _ = MoveFileCachePath(current, update.CurrentPath);
        if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var moved)
            || !string.Equals(moved.PrefixedFilePath, prefixedPath, StringComparison.Ordinal))
        {
            return false;
        }

        current = moved;
        return true;
    }

    private InventoryEntryCreation CreateInventoryEntry(string path, Func<string, FileCacheEntity?> create)
    {
        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return InventoryEntryCreation.Deferred;
        }

        lock (GetKeyStripe(_pathLocks, prefixedPath))
        {
            if (_fileCacheIndex.ContainsPath(prefixedPath))
            {
                return InventoryEntryCreation.Unchanged;
            }

            try
            {
                if (create(path) is not null)
                {
                    return InventoryEntryCreation.Added;
                }

                return File.Exists(path)
                    ? InventoryEntryCreation.Deferred
                    : InventoryEntryCreation.Unchanged;
            }
            catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
            {
                return File.Exists(path)
                    ? InventoryEntryCreation.Deferred
                    : InventoryEntryCreation.Unchanged;
            }
        }
    }

    private bool TryRemoveInventoryEntry(FileCacheEntity entry, bool requireMissingSource)
    {
        lock (GetKeyStripe(_pathLocks, entry.PrefixedFilePath))
        {
            if (requireMissingSource && File.Exists(entry.ResolvedFilepath))
            {
                return false;
            }

            lock (_mutationSync)
            {
                if (!_fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var current)
                    || !ReferenceEquals(current, entry))
                {
                    return false;
                }

                RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: true, persistMutation: true);
                return true;
            }
        }
    }

    private FileInventoryReconciliationResult ValidateIndexedEntries(
        IReadOnlyList<FileCacheEntity> entries,
        CancellationToken cancellationToken)
    {
        var refreshed = 0;
        var removed = 0;
        var deferred = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (FileState State, FileCacheEntity FileCache) validation;
            try
            {
                validation = ValidateFileCacheEntity(entry);
            }
            catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
            {
                RecordUnavailableInventoryEntry(entry, ref removed, ref deferred);
                continue;
            }

            if (validation.State == FileState.RequireUpdate)
            {
                try
                {
                    _ = RefreshFileMetadata(validation.FileCache);
                }
                catch (Exception exception) when (IsUnavailableInventoryFileException(exception))
                {
                    RecordUnavailableInventoryEntry(validation.FileCache, ref removed, ref deferred);
                    continue;
                }

                if (_fileCacheIndex.ContainsPath(validation.FileCache.PrefixedFilePath))
                {
                    refreshed++;
                }
                else
                {
                    deferred++;
                }
            }
            else if (validation.State == FileState.RequireDeletion
                     && TryRemoveInventoryEntry(validation.FileCache, requireMissingSource: true))
            {
                removed++;
            }
        }

        return new(0, refreshed, removed, deferred);
    }

    private void RecordUnavailableInventoryEntry(FileCacheEntity entry, ref int removed, ref int deferred)
    {
        if (TryRemoveInventoryEntry(entry, requireMissingSource: true))
        {
            removed++;
        }
        else
        {
            deferred++;
        }
    }

    private static bool IsUnavailableInventoryFileException(Exception exception)
        => exception is IOException or UnauthorizedAccessException;

    private enum InventoryEntryCreation
    {
        Unchanged,
        Added,
        Deferred,
    }
}

internal readonly record struct FileInventoryReconciliationResult(
    int Added,
    int Refreshed,
    int Removed,
    int Deferred)
{
    public bool HasChanges => Added > 0 || Refreshed > 0 || Removed > 0;
    public bool HasDeferredFiles => Deferred > 0;

    public FileInventoryReconciliationResult Combine(FileInventoryReconciliationResult other)
        => new(Added + other.Added, Refreshed + other.Refreshed, Removed + other.Removed, Deferred + other.Deferred);
}
