using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;

namespace LightlessSync.FileCache;

public sealed partial class CacheMonitor
{
    private void RequestReconciliation(ReconciliationTarget target, ReconciliationReason reason)
    {
        lock (_scanLock)
        {
            if (_disposeState != 0)
            {
                return;
            }

            _reconciliationRequests.Add(target, reason);
            StartReconciliationWorkerLocked();
        }
    }

    private void StartReconciliationWorkerLocked()
    {
        if (_scanWorkerRunning
            || !_fileCacheManager.IsInitialized
            || !_reconciliationRequests.HasPending)
        {
            return;
        }

        _scanWorkerRunning = true;
        var generation = ++_scanGeneration;
        _scanCancellationTokenSource = _scanCancellationTokenSource.CancelRecreate();
        var cancellationToken = _scanCancellationTokenSource.Token;
        _scanTask = Task.Factory.StartNew(
            () => RunReconciliationWorker(generation, cancellationToken),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void RunReconciliationWorker(long generation, CancellationToken cancellationToken)
    {
        var previousPriority = Thread.CurrentThread.Priority;
        var restartPendingWork = false;
        Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReconciliationRequest request;
                lock (_scanLock)
                {
                    if (!_reconciliationRequests.TryBegin(
                            NormalizeWatcherPath(_ipcManager.Penumbra.ModDirectory),
                            out request))
                    {
                        break;
                    }
                }

                try
                {
                    WaitForScanResume(cancellationToken);
                    if (RunReconciliation(request, cancellationToken))
                    {
                        StartWatchersIfReady();
                    }
                }
                finally
                {
                    lock (_scanLock)
                    {
                        _reconciliationRequests.Complete();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // stopping cache reconciliation
        }
        catch (Exception exception)
        {
            Logger.LogError(exception, "File cache reconciliation failed");
        }
        finally
        {
            Thread.CurrentThread.Priority = previousPriority;
            lock (_scanLock)
            {
                if (_scanGeneration == generation)
                {
                    _scanWorkerRunning = false;
                    _scanTask = null;
                    Interlocked.Exchange(ref _totalFiles, 0);
                    Interlocked.Exchange(ref _totalFilesStorage, 0);
                    Interlocked.Exchange(ref _currentFileProgress, 0);
                    restartPendingWork = _disposeState == 0
                        && _fileCacheManager.IsInitialized
                        && _reconciliationRequests.HasPending;
                }
            }
        }

        if (restartPendingWork)
        {
            lock (_scanLock)
            {
                StartReconciliationWorkerLocked();
            }
        }
    }

    private bool RunReconciliation(ReconciliationRequest request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        Logger.LogDebug(
            "Starting file cache reconciliation for {Target} ({Reasons})",
            request.Target,
            request.Reasons);
        Interlocked.Exchange(ref _totalFiles, 0);
        Interlocked.Exchange(ref _totalFilesStorage, _fileCacheManager.FileCacheEntryCount);
        Interlocked.Exchange(ref _currentFileProgress, 0);

        ReconciliationRunResult result = ReconciliationRunResult.Empty;
        if (request.Target.HasFlag(ReconciliationTarget.Penumbra))
        {
            result = result.Combine(ReconcilePenumbra(cancellationToken));
        }

        if (request.Target.HasFlag(ReconciliationTarget.Cache))
        {
            result = result.Combine(ReconcileCache(cancellationToken));
        }

        var initialScanCompleted = result.Completed
            && request.Target == ReconciliationTarget.All
            && !_configService.Current.InitialScanComplete;
        if (initialScanCompleted)
        {
            _configService.Current.InitialScanComplete = true;
            _configService.Save();
            lock (_scanLock)
            {
                _startupAuditPath = NormalizeWatcherPath(_ipcManager.Penumbra.ModDirectory);
            }
        }

        LogReconciliationSummary(
            "File cache reconciliation",
            request.Target.ToString(),
            request.Reasons.ToString(),
            started,
            result);
        return initialScanCompleted;
    }

    private ReconciliationRunResult ReconcilePenumbra(CancellationToken cancellationToken)
    {
        var root = _ipcManager.Penumbra.ModDirectory;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            Logger.LogWarning("Penumbra directory is not set or does not exist");
            QueuePenumbraReconciliationRetry();
            return ReconciliationRunResult.Failed;
        }

        string[] diskScopes;
        try
        {
            diskScopes = [.. Directory.EnumerateDirectories(root)];
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Could not enumerate Penumbra mod directories from {Path}", root);
            QueuePenumbraReconciliationRetry();
            return ReconciliationRunResult.Failed;
        }

        var plan = PenumbraScopeReconciliationPlan.Create(diskScopes, _fileCacheManager.GetIndexedPenumbraScopePaths());
        Logger.LogDebug(
            "Reconciling {ScopeCount} Penumbra mod directories: {RemovedCount} removed, {AddedCount} added, {ExistingCount} existing",
            plan.Count,
            plan.RemovedScopes.Count,
            plan.AddedScopes.Count,
            plan.ExistingScopes.Count);

        return ReconcilePenumbraScopes(
            [.. plan.RemovedScopes, .. plan.AddedScopes, .. plan.ExistingScopes],
            cancellationToken);
    }

    private ReconciliationRunResult ReconcilePenumbraScopes(
        IReadOnlyList<string> scopes,
        CancellationToken cancellationToken)
    {
        if (scopes.Count == 0)
        {
            return ReconciliationRunResult.Empty;
        }

        PenumbraScopeReconciliation[] results = new PenumbraScopeReconciliation[scopes.Count];
        var nextScope = -1;
        var workerCount = Math.Min(PenumbraReconciliationWorkerCount, scopes.Count);

        void ReconcileScopes()
        {
            var previousPriority = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
            try
            {
                int index;
                while ((index = Interlocked.Increment(ref nextScope)) < scopes.Count)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    WaitForScanResume(cancellationToken);
                    results[index] = ReconcilePenumbraScope(scopes[index], cancellationToken);
                    Interlocked.Add(ref _totalFiles, results[index].Result.FileCount);
                    Interlocked.Add(ref _currentFileProgress, results[index].Result.FileCount);
                }
            }
            finally
            {
                Thread.CurrentThread.Priority = previousPriority;
            }
        }

        Task[] workers = new Task[workerCount];
        for (var index = 0; index < workers.Length; index++)
        {
            workers[index] = Task.Factory.StartNew(
                ReconcileScopes,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        Task.WhenAll(workers).GetAwaiter().GetResult();

        ReconciliationRunResult summary = ReconciliationRunResult.Empty;
        var retry = false;
        for (var index = 0; index < results.Length; index++)
        {
            summary = summary.Combine(results[index].Result);
            if (!results[index].Retry)
            {
                continue;
            }

            _penumbraChanges.AddScope(scopes[index]);
            retry = true;
        }

        if (retry)
        {
            ScheduleWatcherProcessing(
                _penumbraWatcherTimer,
                PenumbraRetryDelay,
                ref _penumbraWatcherProcessingScheduled);
        }

        return summary;
    }

    private PenumbraScopeReconciliation ReconcilePenumbraScope(
        string scope,
        CancellationToken cancellationToken)
    {
        var policy = FileInventoryPolicy.ForPenumbra(
            scope,
            _configService.Current.BlockCharacterLegacyShpk);
        var inventory = FileInventoryScanner.Scan(policy, cancellationToken);
        if (!inventory.Completed)
        {
            Logger.LogWarning(inventory.Error, "Could not enumerate Penumbra mod directory {Path}", scope);
            return new(ReconciliationRunResult.Failed, true);
        }

        FileInventoryReconciliationResult result;
        lock (_monitoringLock)
        {
            result = _fileCacheManager.ReconcilePenumbraScope(
                policy,
                inventory.Entries,
                cancellationToken: cancellationToken);
        }

        return new(
            ReconciliationRunResult.Empty.AddScope(inventory.Entries.Count, result),
            result.HasDeferredFiles);
    }

    private ReconciliationRunResult ReconcileCache(CancellationToken cancellationToken)
    {
        var policy = FileInventoryPolicy.ForCache(_configService.Current.CacheFolder);
        lock (_monitoringLock)
        {
            var inventory = FileInventoryScanner.Scan(policy, cancellationToken);
            if (!inventory.Completed)
            {
                Logger.LogWarning(inventory.Error, "Could not enumerate Lightless cache directory {Path}", policy.RootPath);
                return ReconciliationRunResult.Failed;
            }

            Interlocked.Add(ref _totalFiles, inventory.Entries.Count);
            var result = _fileCacheManager.ReconcileCacheDirectory(policy, inventory.Entries, cancellationToken);
            Interlocked.Add(ref _currentFileProgress, inventory.Entries.Count);
            return ReconciliationRunResult.Empty.AddScope(inventory.Entries.Count, result);
        }
    }

    private void LogReconciliationSummary(
        string operation,
        string target,
        string reason,
        long started,
        ReconciliationRunResult result)
        => Logger.LogDebug(
            "{Operation} {Status} for {Target} ({Reason}) in {ElapsedMilliseconds:F0} ms: {ScopeCount} scopes, {FileCount} files, {AddedCount} added, {RefreshedCount} refreshed, {RemovedCount} removed, {DeferredCount} deferred",
            operation,
            result.Completed ? "completed" : "incomplete",
            target,
            reason,
            Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            result.ScopeCount,
            result.FileCount,
            result.Changes.Added,
            result.Changes.Refreshed,
            result.Changes.Removed,
            result.Changes.Deferred);

    private void WaitForScanResume(CancellationToken cancellationToken)
    {
        while (HasActiveScanHalt())
        {
            cancellationToken.ThrowIfCancellationRequested();
            cancellationToken.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(250));
        }
    }

    [Flags]
    internal enum ReconciliationTarget
    {
        None = 0,
        Penumbra = 1 << 0,
        Cache = 1 << 1,
        All = Penumbra | Cache,
    }

    [Flags]
    internal enum ReconciliationReason
    {
        None = 0,
        InitialIndex = 1 << 0,
        StartupAudit = 1 << 1,
        DirectoryChange = 1 << 2,
        WatcherRecovery = 1 << 3,
        Manual = 1 << 4,
    }

    internal readonly record struct ReconciliationRequest(
        ReconciliationTarget Target,
        ReconciliationReason Reasons)
    {
        public bool IsEmpty => Target == ReconciliationTarget.None;

        public ReconciliationRequest Merge(ReconciliationTarget target, ReconciliationReason reason)
            => new(Target | target, Reasons | reason);
    }

    internal sealed class ReconciliationRequestState
    {
        private ReconciliationRequest _active;
        private ReconciliationRequest _pending;
        private string? _activePenumbraPath;

        public bool HasPending => !_pending.IsEmpty;

        public void Add(ReconciliationTarget target, ReconciliationReason reason)
            => _pending = _pending.Merge(target, reason);

        public void Clear()
        {
            _active = default;
            _pending = default;
            _activePenumbraPath = null;
        }

        public void Complete()
        {
            _active = default;
            _activePenumbraPath = null;
        }

        public bool IsPenumbraCovered(string path)
            => _pending.Target.HasFlag(ReconciliationTarget.Penumbra)
                || (_active.Target.HasFlag(ReconciliationTarget.Penumbra)
                    && string.Equals(_activePenumbraPath, path, StringComparison.OrdinalIgnoreCase));

        public bool TryBegin(string? penumbraPath, out ReconciliationRequest request)
        {
            request = _pending;
            if (request.IsEmpty)
            {
                return false;
            }

            _pending = default;
            _active = request;
            _activePenumbraPath = request.Target.HasFlag(ReconciliationTarget.Penumbra)
                ? penumbraPath
                : null;
            return true;
        }
    }

    private readonly record struct ReconciliationRunResult(
        bool Completed,
        int ScopeCount,
        long FileCount,
        FileInventoryReconciliationResult Changes)
    {
        public static ReconciliationRunResult Empty => new(true, 0, 0, default);
        public static ReconciliationRunResult Failed => new(false, 1, 0, default);

        public ReconciliationRunResult AddFailure()
            => new(false, ScopeCount + 1, FileCount, Changes);

        public ReconciliationRunResult AddScope(int fileCount, FileInventoryReconciliationResult changes)
            => new(
                Completed && !changes.HasDeferredFiles,
                ScopeCount + 1,
                FileCount + fileCount,
                Changes.Combine(changes));

        public ReconciliationRunResult Combine(ReconciliationRunResult other)
            => new(
                Completed && other.Completed,
                ScopeCount + other.ScopeCount,
                FileCount + other.FileCount,
                Changes.Combine(other.Changes));
    }

    private readonly record struct PenumbraScopeReconciliation(
        ReconciliationRunResult Result,
        bool Retry);
}
