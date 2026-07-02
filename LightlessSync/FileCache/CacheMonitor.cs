using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace LightlessSync.FileCache;

public sealed class CacheMonitor : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly BtrfsCompressionManager _btrfsCompressionManager;
    private readonly FileCacheManager _fileDbManager;
    private readonly CacheSizeTracker _cacheSizeTracker;
    private readonly IpcManager _ipcManager;
    private readonly PerformanceCollectorService _performanceCollector;
    private long _currentFileProgress = 0;
    private CancellationTokenSource _scanCancellationTokenSource = new();
    private readonly Lock _scanGate = new();
    private bool _scanWorkerRunning;
    private bool _scanRerunPending;
    private bool _scanRequestedBeforeCacheReady;
    private DateTime _scanStartedUtc = DateTime.MinValue;
    private DateTime _startupDuplicateSuppressUntilUtc = DateTime.MinValue;
    private string? _lightlessWatcherPath;
    private string? _penumbraWatcherPath;
    private bool _startupInitialized;
    private static readonly TimeSpan ScanDuplicateSuppressWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupDuplicateSuppressDuration = TimeSpan.FromSeconds(10);
    public static readonly IImmutableList<string> AllowedFileExtensions = [".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"];
    private static readonly HashSet<string> AllowedFileExtensionSet = new(AllowedFileExtensions, StringComparer.OrdinalIgnoreCase);

    public CacheMonitor(ILogger<CacheMonitor> logger, IpcManager ipcManager, LightlessConfigService configService,
        FileCacheManager fileDbManager, CacheSizeTracker cacheSizeTracker, LightlessMediator mediator, PerformanceCollectorService performanceCollector,
        DalamudUtilService dalamudUtil, BtrfsCompressionManager btrfsCompressionManager) : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _configService = configService;
        _fileDbManager = fileDbManager;
        _cacheSizeTracker = cacheSizeTracker;
        _performanceCollector = performanceCollector;
        _dalamudUtil = dalamudUtil;
        _btrfsCompressionManager = btrfsCompressionManager;
        Mediator.Subscribe<FileCacheInitializedMessage>(this, (_) => HandleFileCacheInitialized());
        Mediator.Subscribe<PenumbraInitializedMessage>(this, (_) =>
        {
            StartWatchersIfReady();
        });
        Mediator.Subscribe<HaltScanMessage>(this, (msg) => HaltScan(msg.Source));
        Mediator.Subscribe<ResumeScanMessage>(this, (msg) => ResumeScan(msg.Source));
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            StartWatchersIfReady();
        });
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) =>
        {
            StopMonitoring();
        });
        Mediator.Subscribe<PenumbraDirectoryChangedMessage>(this, msg => HandlePenumbraDirectoryChanged(msg.ModDirectory));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_startupInitialized)
        {
            return Task.CompletedTask;
        }

        _startupInitialized = true;
        _startupDuplicateSuppressUntilUtc = DateTime.UtcNow + StartupDuplicateSuppressDuration;

        StartWatchersIfReady();

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopMonitoring();
        return Task.CompletedTask;
    }

    public long CurrentFileProgress => _currentFileProgress;
    public long FileCacheSize => _cacheSizeTracker.FileCacheSize;
    public long FileCacheDriveFree => _cacheSizeTracker.FileCacheDriveFree;
    public ConcurrentDictionary<string, int> HaltScanLocks { get; set; } = new(StringComparer.Ordinal);
    public bool IsScanRunning => CurrentFileProgress > 0 || TotalFiles > 0;
    public long TotalFiles { get; private set; }
    public long TotalFilesStorage { get; private set; }

    private void HandleFileCacheInitialized()
    {
        StartWatchersIfReady();

        bool runPendingScan;
        lock (_scanGate)
        {
            runPendingScan = _scanRequestedBeforeCacheReady;
            _scanRequestedBeforeCacheReady = false;
        }

        if (runPendingScan)
        {
            InvokeScan();
        }
    }

    private void HandlePenumbraDirectoryChanged(string? modDirectory)
    {
        var previousWatcherPath = _penumbraWatcherPath;
        StartWatchersIfReady(modDirectory);

        if (string.IsNullOrEmpty(previousWatcherPath)
            || string.IsNullOrEmpty(_penumbraWatcherPath)
            || string.Equals(previousWatcherPath, _penumbraWatcherPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        InvokeScan();
    }

    private void StartWatchersIfReady(string? penumbraPath = null)
    {
        if (!_fileDbManager.IsInitialized || !_configService.Current.HasValidSetup())
        {
            return;
        }

        StartLightlessWatcher(_configService.Current.CacheFolder);

        var resolvedPenumbraPath = penumbraPath ?? _ipcManager.Penumbra.ModDirectory;
        if (_ipcManager.Penumbra.APIAvailable && !string.IsNullOrEmpty(resolvedPenumbraPath))
        {
            StartPenumbraWatcher(resolvedPenumbraPath);
        }
    }

    private void HaltScan(string source)
    {
        HaltScanLocks.AddOrUpdate(source, 1, static (_, v) => v + 1);
    }

    private void ResumeScan(string source)
    {
        HaltScanLocks.AddOrUpdate(source, 0, static (_, v) => Math.Max(0, v - 1));
    }

    record WatcherChange(WatcherChangeTypes ChangeType, string? OldPath = null, bool IsDirectory = false);  
    private readonly Dictionary<string, WatcherChange> _watcherChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WatcherChange> _lightlessChanges = new(StringComparer.OrdinalIgnoreCase);

    public void StopMonitoring()
    {
        Logger.LogInformation("Stopping monitoring of Penumbra and Lightless storage folders");
        LightlessWatcher?.Dispose();
        PenumbraWatcher?.Dispose();
        LightlessWatcher = null;
        PenumbraWatcher = null;
        _lightlessWatcherPath = null;
        _penumbraWatcherPath = null;
    }

    public bool StorageisNTFS { get; private set; } = false;

    public bool StorageIsBtrfs { get ; private set; } = false;

    private static string? NormalizeWatcherPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }

    public void StartLightlessWatcher(string? lightlessPath)
    {
        var normalizedPath = NormalizeWatcherPath(lightlessPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            LightlessWatcher?.Dispose();
            LightlessWatcher = null;
            _lightlessWatcherPath = null;
            Logger.LogWarning("Lightless file path is not set, cannot start the FSW for Lightless.");
            return;
        }

        if (LightlessWatcher != null
            && string.Equals(_lightlessWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!LightlessWatcher.EnableRaisingEvents)
            {
                LightlessWatcher.EnableRaisingEvents = true;
            }

            return;
        }

        LightlessWatcher?.Dispose();
        var fsType = FileSystemHelper.GetFilesystemType(_configService.Current.CacheFolder, _dalamudUtil.IsWine);

        StorageisNTFS = fsType == FileSystemHelper.FilesystemType.NTFS && !_dalamudUtil.IsWine;
        StorageIsBtrfs = fsType == FileSystemHelper.FilesystemType.Btrfs;

        if (StorageisNTFS)
            Logger.LogInformation("Lightless Storage is on NTFS drive");

        if (StorageIsBtrfs)
        {
            Logger.LogInformation("Lightless Storage is on BTRFS drive");
            _btrfsCompressionManager.Initialize(normalizedPath);
        }

        Logger.LogDebug("Initializing Lightless FSW on {path}", normalizedPath);
        LightlessWatcher = new()
        {
            Path = normalizedPath,
            InternalBufferSize = 8388608,
            NotifyFilter = NotifyFilters.CreationTime
                | NotifyFilters.LastWrite
                | NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.Size,
            Filter = "*.*",
            IncludeSubdirectories = false,
        };

        LightlessWatcher.Deleted += LightlessWatcher_FileChanged;
        LightlessWatcher.Created += LightlessWatcher_FileChanged;
        LightlessWatcher.EnableRaisingEvents = true;
        _lightlessWatcherPath = normalizedPath;
    }

    private void LightlessWatcher_FileChanged(object sender, FileSystemEventArgs e)
    {
        if (!HasAllowedExtension(e.FullPath)) return;

        if (_fileDbManager.ShouldSuppressExpectedCacheWatcherChange(e.FullPath, e.ChangeType))
        {
            //Logger.LogTrace("Ignoring expected lightless cache watcher change {changeType} for {path}", e.ChangeType, e.FullPath);
            return;
        }

        lock (_watcherChanges)
        {
            _lightlessChanges[e.FullPath] = new(e.ChangeType);
        }

        _ = LightlessWatcherExecution();
    }

    public void StartPenumbraWatcher(string? penumbraPath)
    {
        var normalizedPath = NormalizeWatcherPath(penumbraPath);
        if (string.IsNullOrEmpty(normalizedPath) || !Directory.Exists(normalizedPath))
        {
            PenumbraWatcher?.Dispose();
            PenumbraWatcher = null;
            _penumbraWatcherPath = null;
            Logger.LogWarning("Penumbra is not connected or the path is not set, cannot start FSW for Penumbra.");
            return;
        }

        if (PenumbraWatcher != null
            && string.Equals(_penumbraWatcherPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!PenumbraWatcher.EnableRaisingEvents)
            {
                PenumbraWatcher.EnableRaisingEvents = true;
            }

            return;
        }

        PenumbraWatcher?.Dispose();
        Logger.LogDebug("Initializing Penumbra FSW on {path}", normalizedPath);
        PenumbraWatcher = new()
        {
            Path = normalizedPath,
            InternalBufferSize = 8388608,
            NotifyFilter = NotifyFilters.CreationTime
                | NotifyFilters.LastWrite
                | NotifyFilters.FileName
                | NotifyFilters.DirectoryName
                | NotifyFilters.Size,
            Filter = "*.*",
            IncludeSubdirectories = true
        };

        PenumbraWatcher.Deleted += Fs_Changed;
        PenumbraWatcher.Created += Fs_Changed;
        PenumbraWatcher.Changed += Fs_Changed;
        PenumbraWatcher.Renamed += Fs_Renamed;
        PenumbraWatcher.EnableRaisingEvents = true;
        _penumbraWatcherPath = normalizedPath;
    }

    private void Fs_Changed(object sender, FileSystemEventArgs e)
    {
        if (Directory.Exists(e.FullPath)) return;
        if (!HasAllowedExtension(e.FullPath)) return;

        if (e.ChangeType is not (WatcherChangeTypes.Changed or WatcherChangeTypes.Deleted or WatcherChangeTypes.Created))
            return;

        lock (_watcherChanges)
        {
            _watcherChanges[e.FullPath] = new(e.ChangeType);
        }


        _ = PenumbraWatcherExecution();
    }

    private void Fs_Renamed(object sender, RenamedEventArgs e)
    {
        try
        {
            var isDir = Directory.Exists(e.FullPath);

            if (isDir)
            {
                var oldPrefix = NormalizeDirPrefix(e.OldFullPath);
                var newPrefix = NormalizeDirPrefix(e.FullPath);

                RemovePendingChangesUnderPrefixes(oldPrefix, newPrefix);

                lock (_watcherChanges)
                {
                    _watcherChanges[e.FullPath] = new(WatcherChangeTypes.Renamed, e.OldFullPath, IsDirectory: true);
                }

                Logger.LogTrace("FSW Directory Renamed (bulk): {old} -> {new}", e.OldFullPath, e.FullPath);
            }
            else
            {
                if (!HasAllowedExtension(e.FullPath)) return;

                lock (_watcherChanges)
                {
                    _watcherChanges.Remove(e.OldFullPath);
                    _watcherChanges[e.FullPath] = new(WatcherChangeTypes.Renamed, e.OldFullPath, IsDirectory: false);
                }

                Logger.LogTrace("FSW File Renamed: {old} -> {new}", e.OldFullPath, e.FullPath);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "FSW Renamed handler failed for {old} -> {new}", e.OldFullPath, e.FullPath);
        }

        _ = PenumbraWatcherExecution();
    }

    private CancellationTokenSource _penumbraFswCts = new();
    private CancellationTokenSource _lightlessFswCts = new();

    public FileSystemWatcher? PenumbraWatcher { get; private set; }
    public FileSystemWatcher? LightlessWatcher { get; private set; }

    private bool HasAllowedExtension(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        var fileName = Path.GetFileName(path);
        if (_configService.Current.BlockCharacterLegacyShpk && 
            fileName.Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogDebug("Blocking file {file} due to BlockCharacterLegacyShpk setting", fileName);
            return false;
        }

        var extension = Path.GetExtension(path);
        return !string.IsNullOrEmpty(extension) && AllowedFileExtensionSet.Contains(extension);
    }

    private async Task LightlessWatcherExecution()
    {
        _lightlessFswCts = _lightlessFswCts.CancelRecreate();
        var token = _lightlessFswCts.Token;
        var delay = TimeSpan.FromSeconds(5);
        Dictionary<string, WatcherChange> changes;
        lock (_lightlessChanges)
            changes = _lightlessChanges.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
        try
        {
            do
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            } while (HaltScanLocks.Any(f => f.Value > 0));
        }
        catch (TaskCanceledException)
        {
            return;
        }

        lock (_lightlessChanges)
        {
            foreach (var key in changes.Keys)
            {
                _lightlessChanges.Remove(key);
            }
        }

        HandleChanges(changes);
    }

    private void HandleChanges(Dictionary<string, WatcherChange> changes)
    {
        if (!_fileDbManager.IsInitialized)
        {
            InvokeScan();
            return;
        }

        lock (_fileDbManager)
        {
            List<string> deletedEntries = [];
            List<KeyValuePair<string, WatcherChange>> dirRenames = [];
            List<KeyValuePair<string, WatcherChange>> fileRenames = [];
            List<string> remainingEntries = [];

            foreach (var change in changes)
            {
                switch (change.Value.ChangeType)
                {
                    case WatcherChangeTypes.Deleted:
                        deletedEntries.Add(change.Key);
                        break;
                    case WatcherChangeTypes.Renamed when change.Value.IsDirectory:
                        dirRenames.Add(change);
                        break;
                    case WatcherChangeTypes.Renamed:
                        fileRenames.Add(change);
                        remainingEntries.Add(change.Key);
                        break;
                    default:
                        remainingEntries.Add(change.Key);
                        break;
                }
            }

            foreach (var entry in deletedEntries)
                Logger.LogDebug("FSW Change: Deletion - {val}", entry);

            foreach (var entry in dirRenames)
                Logger.LogDebug("FSW Change: Directory Renamed - {oldVal} => {val}", entry.Value.OldPath, entry.Key);

            foreach (var entry in fileRenames)
                Logger.LogDebug("FSW Change: File Renamed - {oldVal} => {val}", entry.Value.OldPath, entry.Key);

            foreach (var entry in remainingEntries)
                Logger.LogDebug("FSW Change: Creation or Change - {val}", entry);

            var anyCsvChange = false;

            foreach (var dr in dirRenames)
            {
                var oldDir = dr.Value.OldPath;
                var newDir = dr.Key;
                if (!string.IsNullOrEmpty(oldDir) && !string.IsNullOrEmpty(newDir))
                {
                    var updated = ApplyDirectoryRenameToCsv(oldDir, newDir);
                    if (updated > 0) anyCsvChange = true;
                }
            }

            List<string> fileLevelPaths = new(deletedEntries.Count + fileRenames.Count * 2 + remainingEntries.Count);
            fileLevelPaths.AddRange(deletedEntries);
            foreach (var fileRename in fileRenames)
            {
                if (!string.IsNullOrEmpty(fileRename.Value.OldPath))
                {
                    fileLevelPaths.Add(fileRename.Value.OldPath);
                }

                fileLevelPaths.Add(fileRename.Key);
            }

            fileLevelPaths.AddRange(remainingEntries);

            if (fileLevelPaths.Count > 0)
            {
                _ = _fileDbManager.SyncFileCachesByPaths([.. fileLevelPaths]);
                anyCsvChange = true;
            }

            if (anyCsvChange)
                _fileDbManager.RequestCsvCheckpoint();
        }
    }

    private static string NormalizeDirPrefix(string path)
    {
        var full = Path.GetFullPath(path);

        full = full.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

        if (!full.EndsWith(Path.DirectorySeparatorChar))
            full += Path.DirectorySeparatorChar;

        return full;
    }

    private static bool IsUnderPrefix(string path, string dirPrefix)
    {
        if (string.IsNullOrEmpty(path)) return false;
        return path.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private void RemovePendingChangesUnderPrefixes(string oldDirPrefix, string newDirPrefix)
    {
        lock (_watcherChanges)
        {
            List<string> keysToRemove = [];
            foreach (var key in _watcherChanges.Keys)
            {
                if (IsUnderPrefix(key, oldDirPrefix) || IsUnderPrefix(key, newDirPrefix))
                {
                    keysToRemove.Add(key);
                }
            }

            foreach (var k in keysToRemove)
                _watcherChanges.Remove(k);
        }
    }

    private int ApplyDirectoryRenameToCsv(string oldDir, string newDir)
    {
        if (string.IsNullOrEmpty(oldDir) || string.IsNullOrEmpty(newDir))
            return 0;

        var oldPrefix = NormalizeDirPrefix(oldDir);
        var newPrefix = NormalizeDirPrefix(newDir);

        var all = _fileDbManager.GetAllFileCaches();
        var updated = 0;

        foreach (var entity in all)
        {
            var p = entity.ResolvedFilepath;
            if (string.IsNullOrEmpty(p))
                continue;

            var normalized = p.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

            if (!normalized.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var rest = normalized.Substring(oldPrefix.Length);
            var rewritten = newPrefix + rest;

            if (rewritten.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                continue;

            entity.ResolvedFilepath = rewritten;
            _fileDbManager.RefreshFileMetadata(entity);
            updated++;
        }

        Logger.LogDebug("FSW Change: Directory rename DB rewrite updated {count} entries: {old} -> {new}",
            updated, oldPrefix, newPrefix);

        return updated;
    }

    private async Task PenumbraWatcherExecution()
    {
        _penumbraFswCts = _penumbraFswCts.CancelRecreate();
        var token = _penumbraFswCts.Token;
        Dictionary<string, WatcherChange> changes;
        lock (_watcherChanges)
            changes = _watcherChanges.ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal);
        var delay = TimeSpan.FromSeconds(10);
        try
        {
            do
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            } while (HaltScanLocks.Any(f => f.Value > 0));
        }
        catch (TaskCanceledException)
        {
            return;
        }

        lock (_watcherChanges)
        {
            foreach (var key in changes.Keys)
            {
                _watcherChanges.Remove(key);
            }
        }

        HandleChanges(changes);
    }

    public void InvokeScan()
    {
        if (!_fileDbManager.IsInitialized)
        {
            lock (_scanGate)
            {
                _scanRequestedBeforeCacheReady = true;
            }

            return;
        }

        lock (_scanGate)
        {
            var now = DateTime.UtcNow;
            if (_scanWorkerRunning)
            {
                if (now <= _startupDuplicateSuppressUntilUtc
                    && now - _scanStartedUtc < ScanDuplicateSuppressWindow)
                {
                    Logger.LogTrace("Ignoring duplicate full scan request inside startup suppress window");
                }
                else
                {
                    _scanRerunPending = true;
                }

                return;
            }

            _scanWorkerRunning = true;
            _scanRerunPending = false;
            _scanStartedUtc = now;
        }

        _ = Task.Run(RunQueuedScansAsync);
    }

    private async Task RunQueuedScansAsync()
    {
        try
        {
            while (true)
            {
                _scanCancellationTokenSource = _scanCancellationTokenSource?.CancelRecreate() ?? new CancellationTokenSource();
                await RunSingleFullScanAsync(_scanCancellationTokenSource.Token).ConfigureAwait(false);

                lock (_scanGate)
                {
                    if (!_scanRerunPending)
                    {
                        _scanWorkerRunning = false;
                        return;
                    }

                    _scanRerunPending = false;
                    _scanStartedUtc = DateTime.UtcNow;
                    Logger.LogDebug("Running queued full scan request");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignore cancellation during dispose
        }
        finally
        {
            lock (_scanGate)
            {
                _scanWorkerRunning = false;
                _scanRerunPending = false;
            }
        }
    }

    private async Task RunSingleFullScanAsync(CancellationToken token)
    {
        Logger.LogDebug("Starting Full File Scan");
        TotalFiles = 0;
        _currentFileProgress = 0;

        while (_dalamudUtil.IsOnFrameworkThread)
        {
            Logger.LogWarning("Scanner is on framework, waiting for leaving thread before continuing");
            await Task.Delay(250, token).ConfigureAwait(false);
        }

        Thread scanThread = new(() =>
        {
            try
            {
                _performanceCollector.LogPerformance(this, $"FullFileScan", () => FullFileScan(token));
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Error during Full File Scan");
            }
        })
        {
            Priority = ThreadPriority.Lowest,
            IsBackground = true
        };
        scanThread.Start();
        while (scanThread.IsAlive)
        {
            await Task.Delay(250, token).ConfigureAwait(false);
        }

        TotalFiles = 0;
        _currentFileProgress = 0;
    }

    public void RecalculateFileCacheSize(CancellationToken token)
        => _cacheSizeTracker.RecalculateFileCacheSize(token);

    public void ResetLocks()
    {
        HaltScanLocks.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        // Disposing of file system watchers
        PenumbraWatcher?.Dispose();
        LightlessWatcher?.Dispose();

        // Disposing of cancellation token sources
        _scanCancellationTokenSource?.CancelDispose();
        _scanCancellationTokenSource?.Dispose();
        _penumbraFswCts?.CancelDispose();
        _penumbraFswCts?.Dispose();
        _lightlessFswCts?.CancelDispose();
        _lightlessFswCts?.Dispose();
    }

    private void FullFileScan(CancellationToken ct)
    {
        TotalFiles = 1;
        var penumbraDir = _ipcManager.Penumbra.ModDirectory;
        bool penDirExists = true;
        bool cacheDirExists = true;
        if (string.IsNullOrEmpty(penumbraDir) || !Directory.Exists(penumbraDir))
        {
            penDirExists = false;
            Logger.LogWarning("Penumbra directory is not set or does not exist.");
        }
        if (string.IsNullOrEmpty(_configService.Current.CacheFolder) || !Directory.Exists(_configService.Current.CacheFolder))
        {
            cacheDirExists = false;
            Logger.LogWarning("Lightless Cache directory is not set or does not exist.");
        }
        if (!penDirExists || !cacheDirExists)
        {
            return;
        }

        var previousThreadPriority = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.Lowest;
        Logger.LogDebug("Getting files from {penumbra} and {storage}", penumbraDir, _configService.Current.CacheFolder);

        Dictionary<string, string[]> penumbraFiles = new(StringComparer.Ordinal);
        foreach (var folder in Directory.EnumerateDirectories(penumbraDir!))
        {
            try
            {
                penumbraFiles[folder] =
                [
                    .. Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                        .Where(f => HasAllowedExtension(f)
                            && !f.Contains(@"\bg\", StringComparison.OrdinalIgnoreCase)
                            && !f.Contains(@"\bgcommon\", StringComparison.OrdinalIgnoreCase)
                            && !f.Contains(@"\ui\", StringComparison.OrdinalIgnoreCase)),
                ];
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not enumerate path {path}", folder);
            }
            Thread.Sleep(50);
            if (ct.IsCancellationRequested) return;
        }

        var allCacheFiles = Directory.EnumerateFiles(_configService.Current.CacheFolder, "*.*", SearchOption.TopDirectoryOnly)
            .Where(f =>
            {
                var extension = Path.GetExtension(f);
                if (extension.Equals(".etag", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    var baseName = Path.GetFileNameWithoutExtension(f);
                    var isHashNamedBin = !string.IsNullOrWhiteSpace(baseName)
                        && (baseName.Length == 40 || baseName.Length == 64);
                    if (isHashNamedBin && File.Exists(f + ".etag"))
                    {
                        return false;
                    }
                }

                var val = Path.GetFileName(f);
                var fileBaseName = Path.GetFileNameWithoutExtension(val);
                return val.Length is 40 or 64 || fileBaseName.Length is 40 or 64;
            });

        if (ct.IsCancellationRequested) return;

        var allScannedFiles = (penumbraFiles.SelectMany(k => k.Value))
            .Concat(allCacheFiles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(t => t, t => false, StringComparer.OrdinalIgnoreCase);

        TotalFiles = allScannedFiles.Count;
        Thread.CurrentThread.Priority = previousThreadPriority;

        Thread.Sleep(TimeSpan.FromSeconds(2));

        if (ct.IsCancellationRequested) return;

        // scan files from database
        var threadCount = Math.Clamp((int)(Environment.ProcessorCount / 2.0f), 2, 8);

        List<FileCacheEntity> entitiesToRemove = [];
        List<FileCacheEntity> entitiesToUpdate = [];
        Lock sync = new();
        Thread[] workerThreads = new Thread[threadCount];

        ConcurrentQueue<FileCacheEntity> fileCaches = new(_fileDbManager.GetAllFileCaches());

        TotalFilesStorage = fileCaches.Count;

        for (int i = 0; i < threadCount; i++)
        {
            Logger.LogTrace("Creating Thread {i}", i);
            workerThreads[i] = new((tcounter) =>
            {
                var threadNr = (int)tcounter!;
                Logger.LogTrace("Spawning Worker Thread {i}", threadNr);
                while (!ct.IsCancellationRequested && fileCaches.TryDequeue(out var workload))
                {
                    try
                    {
                        if (ct.IsCancellationRequested) return;

                        if (!_ipcManager.Penumbra.APIAvailable)
                        {
                            Logger.LogWarning("Penumbra not available");
                            return;
                        }

                        var validatedCacheResult = _fileDbManager.ValidateFileCacheEntity(workload);
                        if (validatedCacheResult.State != FileState.RequireDeletion)
                        {
                            lock (sync) { allScannedFiles[validatedCacheResult.FileCache.ResolvedFilepath] = true; }
                        }
                        if (validatedCacheResult.State == FileState.RequireUpdate)
                        {
                            Logger.LogTrace("To update: {path}", validatedCacheResult.FileCache.ResolvedFilepath);
                            lock (sync) { entitiesToUpdate.Add(validatedCacheResult.FileCache); }
                        }
                        else if (validatedCacheResult.State == FileState.RequireDeletion)
                        {
                            Logger.LogTrace("To delete: {path}", validatedCacheResult.FileCache.ResolvedFilepath);
                            lock (sync) { entitiesToRemove.Add(validatedCacheResult.FileCache); }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (workload != null)
                        {
                            Logger.LogWarning(ex, "Failed validating {path}", workload.ResolvedFilepath);
                        }
                        else
                        {
                            Logger.LogWarning(ex, "Failed validating unknown workload");
                        }
                    }
                    Interlocked.Increment(ref _currentFileProgress);
                }

                Logger.LogTrace("Ending Worker Thread {i}", threadNr);
            })
            {
                Priority = ThreadPriority.Lowest,
                IsBackground = true
            };
            workerThreads[i].Start(i);
        }

        while (!ct.IsCancellationRequested && workerThreads.Any(u => u.IsAlive))
        {
            Thread.Sleep(1000);
        }

        if (ct.IsCancellationRequested) return;

        Logger.LogTrace("Threads exited");

        if (!_ipcManager.Penumbra.APIAvailable)
        {
            Logger.LogWarning("Penumbra not available");
            return;
        }

        if (entitiesToUpdate.Count != 0 || entitiesToRemove.Count != 0)
        {
            foreach (var entity in entitiesToUpdate)
            {
                _fileDbManager.RefreshFileMetadata(entity);
            }

            foreach (var entity in entitiesToRemove)
            {
                _fileDbManager.RemoveHashedFile(entity.Hash, entity.PrefixedFilePath);
            }

            _fileDbManager.RequestCsvCheckpoint();
        }

        Logger.LogTrace("Scanner validated existing db files");

        if (!_ipcManager.Penumbra.APIAvailable)
        {
            Logger.LogWarning("Penumbra not available");
            return;
        }

        if (ct.IsCancellationRequested) return;

        var newFiles = allScannedFiles.Where(c => !c.Value).Select(c => c.Key).ToList();
        foreach (var cachePath in newFiles)
        {
            if (ct.IsCancellationRequested) break;
            ProcessOne(cachePath);
            Interlocked.Increment(ref _currentFileProgress);
        }

        Logger.LogTrace("Scanner added {count} new files to db", newFiles.Count);

        void ProcessOne(string? cachePath)
        {
            if (_fileDbManager == null || _ipcManager?.Penumbra == null || cachePath == null)
            {
                Logger.LogTrace("Potential null in db: {isDbNull} penumbra: {isPenumbraNull} cachepath: {isPathNull}",
                    _fileDbManager == null, _ipcManager?.Penumbra == null, cachePath == null);
                return;
            }

            if (!_ipcManager.Penumbra.APIAvailable)
            {
                Logger.LogWarning("Penumbra not available");
                return;
            }

            try
            {
                var entry = _fileDbManager.CreateFileEntry(cachePath);
                if (entry == null) _ = _fileDbManager.CreateCacheEntry(cachePath);
            }
            catch (IOException ioex)
            {
                Logger.LogDebug(ioex, "File busy or locked: {file}", cachePath);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed adding {file}", cachePath);
            }
        }

        Logger.LogDebug("Scan complete");
        TotalFiles = 0;
        _currentFileProgress = 0;
        entitiesToRemove.Clear();
        allScannedFiles.Clear();

        if (!_configService.Current.InitialScanComplete)
        {
            _configService.Current.InitialScanComplete = true;
            _configService.Save();
            StartLightlessWatcher(_configService.Current.CacheFolder);
            StartPenumbraWatcher(penumbraDir);
        }
    }
}