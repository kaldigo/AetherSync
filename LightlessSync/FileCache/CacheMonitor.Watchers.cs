using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace LightlessSync.FileCache;

public sealed partial class CacheMonitor
{
    private void StartLightlessWatcherCore(string? lightlessPath)
    {
        var normalizedPath = NormalizeWatcherPath(lightlessPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            LightlessWatcher?.Dispose();
            LightlessWatcher = null;
            _lightlessWatcherPath = null;
            ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);
            Logger.LogWarning("Lightless file path is not set, cannot start its file watcher");
            return;
        }

        if (LightlessWatcher is not null
            && string.Equals(_lightlessWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            LightlessWatcher.EnableRaisingEvents = true;
            return;
        }

        LightlessWatcher?.Dispose();
        LightlessWatcher = null;
        _lightlessWatcherPath = null;
        ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);

        var fileSystem = FileSystemHelper.GetFilesystemType(normalizedPath, _dalamudUtil.IsWine);
        StorageIsNTFS = fileSystem == FileSystemHelper.FilesystemType.NTFS && !_dalamudUtil.IsWine;
        StorageIsBtrfs = fileSystem == FileSystemHelper.FilesystemType.Btrfs;
        if (StorageIsNTFS)
        {
            Logger.LogInformation("Lightless storage is on an NTFS drive");
        }

        if (StorageIsBtrfs)
        {
            Logger.LogInformation("Lightless storage is on a BTRFS drive");
            _btrfsCompressionManager.Initialize(normalizedPath);
        }

        Logger.LogDebug("Initializing Lightless file watcher on {Path}", normalizedPath);
        LightlessWatcher = CreateWatcher(normalizedPath, includeSubdirectories: false);
        LightlessWatcher.Deleted += LightlessWatcherChanged;
        LightlessWatcher.Created += LightlessWatcherChanged;
        LightlessWatcher.Changed += LightlessWatcherChanged;
        LightlessWatcher.Renamed += LightlessWatcherRenamed;
        LightlessWatcher.Error += WatcherError;
        _lightlessWatcherPath = normalizedPath;
        Volatile.Write(ref _monitoringState, 1);
        LightlessWatcher.EnableRaisingEvents = true;
    }

    private void StartPenumbraWatcherCore(string? penumbraPath)
    {
        var normalizedPath = NormalizeWatcherPath(penumbraPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            PenumbraWatcher?.Dispose();
            PenumbraWatcher = null;
            _penumbraWatcherPath = null;
            lock (_scanLock)
            {
                _startupAuditPath = null;
            }
            ResetWatcherProcessing(_penumbraWatcherTimer, _penumbraChanges, ref _penumbraWatcherProcessingScheduled);
            Logger.LogWarning("Penumbra is not connected or its path is not set, cannot start its file watcher");
            return;
        }

        if (PenumbraWatcher is not null
            && string.Equals(_penumbraWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            PenumbraWatcher.EnableRaisingEvents = true;
            return;
        }

        PenumbraWatcher?.Dispose();
        PenumbraWatcher = null;
        _penumbraWatcherPath = null;
        ResetWatcherProcessing(_penumbraWatcherTimer, _penumbraChanges, ref _penumbraWatcherProcessingScheduled);
        Logger.LogDebug("Initializing Penumbra file watcher on {Path}", normalizedPath);
        PenumbraWatcher = CreateWatcher(normalizedPath, includeSubdirectories: true);
        PenumbraWatcher.Deleted += PenumbraWatcherChanged;
        PenumbraWatcher.Created += PenumbraWatcherChanged;
        PenumbraWatcher.Changed += PenumbraWatcherChanged;
        PenumbraWatcher.Renamed += PenumbraWatcherRenamed;
        PenumbraWatcher.Error += WatcherError;
        _penumbraWatcherPath = normalizedPath;
        Volatile.Write(ref _monitoringState, 1);
        PenumbraWatcher.EnableRaisingEvents = true;
    }

    private void LightlessWatcherChanged(object sender, FileSystemEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, LightlessWatcher)
                || !IsCacheFilePath(eventArgs.FullPath)
                || _fileCacheManager.ShouldSuppressManagedCacheWatcherChange(eventArgs.FullPath, eventArgs.ChangeType))
            {
                return;
            }

            _fileCacheManager.InvalidateFileCachePath(eventArgs.FullPath);
            _lightlessChanges.Set(eventArgs.FullPath, new(eventArgs.ChangeType));
            ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
        }
    }

    private void LightlessWatcherRenamed(object sender, RenamedEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, LightlessWatcher)
                || _fileCacheManager.ShouldSuppressManagedCacheWatcherRename(eventArgs.FullPath))
            {
                return;
            }

            if (QueueCacheRename(eventArgs.OldFullPath, eventArgs.FullPath))
            {
                ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
            }
        }
    }

    private void PenumbraWatcherChanged(object sender, FileSystemEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, PenumbraWatcher))
            {
                return;
            }

            var isDirectory = Directory.Exists(eventArgs.FullPath);
            var isAllowedFile = !isDirectory && IsAllowedPenumbraFilePath(eventArgs.FullPath);
            if (!isAllowedFile && !isDirectory && eventArgs.ChangeType != WatcherChangeTypes.Deleted)
            {
                return;
            }

            if (isAllowedFile)
            {
                _fileCacheManager.InvalidateFileCachePath(eventArgs.FullPath);
            }

            QueuePenumbraScope(
                eventArgs.FullPath,
                forceRefresh: isAllowedFile && eventArgs.ChangeType != WatcherChangeTypes.Deleted);
        }
    }

    private void PenumbraWatcherRenamed(object sender, RenamedEventArgs eventArgs)
    {
        lock (_watcherLock)
        {
            if (!ReferenceEquals(sender, PenumbraWatcher))
            {
                return;
            }

            if (IsAllowedPenumbraFilePath(eventArgs.OldFullPath))
            {
                _fileCacheManager.InvalidateFileCachePath(eventArgs.OldFullPath);
            }

            if (IsAllowedPenumbraFilePath(eventArgs.FullPath))
            {
                _fileCacheManager.InvalidateFileCachePath(eventArgs.FullPath);
            }

            if (Directory.Exists(eventArgs.FullPath))
            {
                QueuePenumbraMove(eventArgs.OldFullPath, eventArgs.FullPath);
                return;
            }

            QueuePenumbraScope(eventArgs.OldFullPath);
            QueuePenumbraScope(eventArgs.FullPath, forceRefresh: true);
        }
    }

    private bool IsAllowedPenumbraFilePath(string path)
    {
        var root = _penumbraWatcherPath ?? _ipcManager.Penumbra.ModDirectory;
        return PenumbraScopePath.TryGet(root ?? string.Empty, path, out var scope)
            && FileInventoryPolicy.ForPenumbra(
                    scope,
                    _configService.Current.BlockCharacterLegacyShpk)
                .IncludesPath(path);
    }

    private bool IsCacheFilePath(string path)
        => FileInventoryPolicy.ForCache(_lightlessWatcherPath ?? _configService.Current.CacheFolder).IncludesPath(path);

    private void QueuePenumbraMove(string previousPath, string currentPath)
    {
        var root = _penumbraWatcherPath ?? _ipcManager.Penumbra.ModDirectory;
        if (!PenumbraScopePath.TryGet(root ?? string.Empty, previousPath, out var previousScope)
            || !PenumbraScopePath.TryGet(root ?? string.Empty, currentPath, out var currentScope))
        {
            return;
        }

        if (!string.Equals(previousScope, currentScope, StringComparison.OrdinalIgnoreCase)
            && PenumbraScopePath.IsRoot(root!, previousScope, previousPath)
            && PenumbraScopePath.IsRoot(root!, currentScope, currentPath))
        {
            _penumbraChanges.EnqueueMove(previousScope, currentScope);
        }

        _penumbraChanges.AddScope(previousScope);
        _penumbraChanges.AddScope(currentScope);
        ScheduleWatcherProcessing(_penumbraWatcherTimer, PenumbraWatcherDelay, ref _penumbraWatcherProcessingScheduled);
    }

    private void QueuePenumbraScope(string path, bool forceRefresh = false)
    {
        var root = _penumbraWatcherPath ?? _ipcManager.Penumbra.ModDirectory;
        if (!PenumbraScopePath.TryGet(root ?? string.Empty, path, out var scope))
        {
            return;
        }

        _penumbraChanges.AddScope(scope);
        if (forceRefresh)
        {
            _penumbraChanges.AddRefreshPath(path);
        }

        ScheduleWatcherProcessing(_penumbraWatcherTimer, PenumbraWatcherDelay, ref _penumbraWatcherProcessingScheduled);
    }

    private void QueuePenumbraReconciliationRetry()
    {
        _penumbraChanges.RequestReconciliation();
        ScheduleWatcherProcessing(
            _penumbraWatcherTimer,
            PenumbraReconciliationRetryDelay,
            ref _penumbraWatcherProcessingScheduled);
    }

    private bool QueueCacheRename(string oldPath, string newPath)
    {
        var queued = false;
        if (IsCacheFilePath(oldPath))
        {
            _fileCacheManager.InvalidateFileCachePath(oldPath);
            _lightlessChanges.Set(oldPath, new(WatcherChangeTypes.Deleted));
            queued = true;
        }

        if (IsCacheFilePath(newPath))
        {
            _fileCacheManager.InvalidateFileCachePath(newPath);
            _lightlessChanges.Set(newPath, new(WatcherChangeTypes.Changed));
            queued = true;
        }

        return queued;
    }

    private void WatcherError(object sender, ErrorEventArgs eventArgs)
    {
        if (Volatile.Read(ref _disposeState) != 0 || Volatile.Read(ref _monitoringState) == 0)
        {
            return;
        }

        var isPenumbra = ReferenceEquals(sender, PenumbraWatcher);
        var isLightless = ReferenceEquals(sender, LightlessWatcher);
        if (!isPenumbra && !isLightless)
        {
            return;
        }

        var watcherName = isPenumbra ? "Penumbra" : "Lightless";
        var requestReconciliation = false;
        if (isLightless && IsScanHaltedBy(nameof(FileCacheManager.ClearLocalCacheStorageAsync)))
        {
            Logger.LogDebug("Lightless file watcher overflowed during the planned storage clear; rebuilding its state afterward");
        }
        else
        {
            Logger.LogWarning(eventArgs.GetException(), "{Watcher} file watcher lost filesystem events; rebuilding its state", watcherName);
        }

        try
        {
            lock (_monitoringLock)
            {
                lock (_watcherLock)
                {
                    if (isPenumbra && ReferenceEquals(sender, PenumbraWatcher))
                    {
                        var path = _penumbraWatcherPath;
                        PenumbraWatcher.Dispose();
                        PenumbraWatcher = null;
                        _penumbraWatcherPath = null;
                        ResetWatcherProcessing(_penumbraWatcherTimer, _penumbraChanges, ref _penumbraWatcherProcessingScheduled);
                        StartPenumbraWatcherCore(path);
                        requestReconciliation = true;
                    }
                    else if (isLightless && ReferenceEquals(sender, LightlessWatcher))
                    {
                        var path = _lightlessWatcherPath;
                        LightlessWatcher.Dispose();
                        LightlessWatcher = null;
                        _lightlessWatcherPath = null;
                        ResetWatcherProcessing(_lightlessWatcherTimer, _lightlessChanges, ref _lightlessWatcherProcessingScheduled);
                        StartLightlessWatcherCore(path);
                        requestReconciliation = true;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Could not restart the {Watcher} file watcher", watcherName);
        }

        if (requestReconciliation)
        {
            RequestReconciliation(
                isPenumbra ? ReconciliationTarget.Penumbra : ReconciliationTarget.Cache,
                ReconciliationReason.WatcherRecovery);
        }
    }

    private void ProcessLightlessWatcherChanges(object? state)
    {
        _ = state;
        Volatile.Write(ref _lightlessWatcherProcessingScheduled, 0);
        lock (_monitoringLock)
        {
            if (!CanProcessWatcherChanges())
            {
                ScheduleWatcherProcessing(_lightlessWatcherTimer, LightlessWatcherDelay, ref _lightlessWatcherProcessingScheduled);
                return;
            }

            var changes = _lightlessChanges.Drain();
            if (changes.Count == 0)
            {
                return;
            }

            try
            {
                var started = Stopwatch.GetTimestamp();
                List<string> deleted = [];
                List<string> changed = [];
                foreach (var change in changes)
                {
                    (change.Value.ChangeType == WatcherChangeTypes.Deleted ? deleted : changed).Add(change.Key);
                }

                if (deleted.Count > 0)
                {
                    _ = _fileCacheManager.SyncFileCachesByPaths([.. deleted]);
                }

                if (changed.Count > 0)
                {
                    _ = _fileCacheManager.RefreshFileCachesByPaths([.. changed]);
                }

                _fileCacheManager.RequestCheckpoint();
                Logger.LogDebug(
                    "Lightless watcher reconciliation completed in {ElapsedMilliseconds:F0} ms: {ChangedCount} changed, {DeletedCount} deleted",
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    changed.Count,
                    deleted.Count);
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Failed processing Lightless filesystem changes; requesting cache reconciliation");
                RequestReconciliation(ReconciliationTarget.Cache, ReconciliationReason.WatcherRecovery);
            }
        }
    }

    private void ProcessPenumbraWatcherChanges(object? state)
    {
        _ = state;
        Volatile.Write(ref _penumbraWatcherProcessingScheduled, 0);
        lock (_monitoringLock)
        {
            if (!CanProcessWatcherChanges())
            {
                ScheduleWatcherProcessing(_penumbraWatcherTimer, PenumbraWatcherDelay, ref _penumbraWatcherProcessingScheduled);
                return;
            }

            var changes = _penumbraChanges.Drain();
            if (changes.IsEmpty)
            {
                return;
            }

            if (changes.RequiresReconciliation)
            {
                RequestReconciliation(ReconciliationTarget.Penumbra, ReconciliationReason.WatcherRecovery);
                return;
            }

            var retry = false;
            var started = Stopwatch.GetTimestamp();
            ReconciliationRunResult summary = ReconciliationRunResult.Empty;
            try
            {
                foreach (var move in changes.Moves)
                {
                    _ = _fileCacheManager.MovePenumbraScope(move.PreviousPath, move.CurrentPath);
                }

                foreach (var scope in changes.Scopes)
                {
                    var policy = FileInventoryPolicy.ForPenumbra(
                        scope,
                        _configService.Current.BlockCharacterLegacyShpk);
                    var inventory = FileInventoryScanner.Scan(policy);
                    if (!inventory.Completed)
                    {
                        Logger.LogDebug(inventory.Error, "Could not reconcile Penumbra mod directory {Path}", scope);
                        _penumbraChanges.AddScope(scope);
                        summary = summary.AddFailure();
                        retry = true;
                        continue;
                    }

                    var result = _fileCacheManager.ReconcilePenumbraScope(
                        policy,
                        inventory.Entries,
                        changes.RefreshPaths);
                    summary = summary.AddScope(inventory.Entries.Count, result);
                    if (result.HasDeferredFiles)
                    {
                        _penumbraChanges.AddScope(scope);
                        retry = true;
                    }
                }
            }
            catch (Exception exception)
            {
                Logger.LogWarning(exception, "Failed reconciling Penumbra filesystem changes; requesting Penumbra reconciliation");
                RequestReconciliation(ReconciliationTarget.Penumbra, ReconciliationReason.WatcherRecovery);
                return;
            }

            LogReconciliationSummary(
                "Penumbra watcher reconciliation",
                "Penumbra",
                "FilesystemEvents",
                started,
                summary);

            if (retry || !_penumbraChanges.IsEmpty)
            {
                if (retry)
                {
                    foreach (var path in changes.RefreshPaths)
                    {
                        _penumbraChanges.AddRefreshPath(path);
                    }
                }

                ScheduleWatcherProcessing(
                    _penumbraWatcherTimer,
                    retry ? PenumbraRetryDelay : PenumbraWatcherDelay,
                    ref _penumbraWatcherProcessingScheduled);
            }
        }
    }

    private bool CanProcessWatcherChanges()
        => Volatile.Read(ref _disposeState) == 0
            && Volatile.Read(ref _monitoringState) != 0
            && !HasActiveScanHalt();

    private void ScheduleWatcherProcessing(Timer timer, TimeSpan delay, ref int scheduled)
    {
        if (Volatile.Read(ref _disposeState) != 0
            || Volatile.Read(ref _monitoringState) == 0
            || Interlocked.CompareExchange(ref scheduled, 1, 0) != 0)
        {
            return;
        }

        try
        {
            timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposeState) != 0)
        {
            Volatile.Write(ref scheduled, 0);
        }
    }

    private static void ResetWatcherProcessing(Timer timer, WatcherChangeQueue queue, ref int scheduled)
    {
        Volatile.Write(ref scheduled, 0);
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        queue.Clear();
    }

    private static void ResetWatcherProcessing(Timer timer, PenumbraChangeQueue queue, ref int scheduled)
    {
        Volatile.Write(ref scheduled, 0);
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        queue.Clear();
    }

    internal readonly record struct WatcherChange(WatcherChangeTypes ChangeType);

    internal sealed class WatcherChangeQueue
    {
        private readonly Lock _lock = new();
        private Dictionary<string, WatcherChange> _changes = new(StringComparer.OrdinalIgnoreCase);

        public void Set(string path, WatcherChange change)
        {
            lock (_lock)
            {
                _changes[path] = change;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _changes.Clear();
            }
        }

        public Dictionary<string, WatcherChange> Drain()
        {
            lock (_lock)
            {
                var changes = _changes;
                _changes = new(StringComparer.OrdinalIgnoreCase);
                return changes;
            }
        }
    }

    private readonly record struct PenumbraScopeMove(string PreviousPath, string CurrentPath);

    private readonly record struct PenumbraChanges(
        string[] Scopes,
        HashSet<string> RefreshPaths,
        PenumbraScopeMove[] Moves,
        bool RequiresReconciliation)
    {
        public bool IsEmpty => Scopes.Length == 0
            && RefreshPaths.Count == 0
            && Moves.Length == 0
            && !RequiresReconciliation;
    }

    private sealed class PenumbraChangeQueue
    {
        private readonly Lock _lock = new();
        private HashSet<string> _scopes = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _refreshPaths = new(StringComparer.OrdinalIgnoreCase);
        private List<PenumbraScopeMove> _moves = [];
        private bool _requiresReconciliation;

        public bool IsEmpty
        {
            get
            {
                lock (_lock)
                {
                    return _scopes.Count == 0
                        && _refreshPaths.Count == 0
                        && _moves.Count == 0
                        && !_requiresReconciliation;
                }
            }
        }

        public void AddScope(string path)
        {
            lock (_lock)
            {
                _scopes.Add(path);
            }
        }

        public void EnqueueMove(string previousPath, string currentPath)
        {
            lock (_lock)
            {
                _moves.Add(new(previousPath, currentPath));
            }
        }

        public void AddRefreshPath(string path)
        {
            lock (_lock)
            {
                _refreshPaths.Add(path);
            }
        }

        public void RequestReconciliation()
        {
            lock (_lock)
            {
                _requiresReconciliation = true;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _scopes.Clear();
                _refreshPaths.Clear();
                _moves.Clear();
                _requiresReconciliation = false;
            }
        }

        public PenumbraChanges Drain()
        {
            lock (_lock)
            {
                var changes = new PenumbraChanges(
                    [.. _scopes],
                    _refreshPaths,
                    [.. _moves],
                    _requiresReconciliation);
                _scopes = new(StringComparer.OrdinalIgnoreCase);
                _refreshPaths = new(StringComparer.OrdinalIgnoreCase);
                _moves = [];
                _requiresReconciliation = false;
                return changes;
            }
        }
    }
}
