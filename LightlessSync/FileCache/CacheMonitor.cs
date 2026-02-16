using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;

namespace LightlessSync.FileCache;

public sealed class CacheMonitor : DisposableMediatorSubscriberBase
{
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCompactor _fileCompactor;
    private readonly FileCacheManager _fileDbManager;
    private readonly IpcManager _ipcManager;
    private readonly PerformanceCollectorService _performanceCollector;
    private long _currentFileProgress = 0;
    private CancellationTokenSource _scanCancellationTokenSource = new();
    private readonly CancellationTokenSource _periodicCalculationTokenSource = new();
    public static readonly IImmutableList<string> AllowedFileExtensions = [".mdl", ".tex", ".mtrl", ".tmb", ".pap", ".avfx", ".atex", ".sklb", ".eid", ".phyb", ".pbd", ".scd", ".skp", ".shpk", ".kdb"];
    private static readonly HashSet<string> AllowedFileExtensionSet = new(AllowedFileExtensions, StringComparer.OrdinalIgnoreCase);

    public CacheMonitor(ILogger<CacheMonitor> logger, IpcManager ipcManager, LightlessConfigService configService,
        FileCacheManager fileDbManager, LightlessMediator mediator, PerformanceCollectorService performanceCollector, DalamudUtilService dalamudUtil,
        FileCompactor fileCompactor) : base(logger, mediator)
    {
        _ipcManager = ipcManager;
        _configService = configService;
        _fileDbManager = fileDbManager;
        _performanceCollector = performanceCollector;
        _dalamudUtil = dalamudUtil;
        _fileCompactor = fileCompactor;
        Mediator.Subscribe<PenumbraInitializedMessage>(this, (_) =>
        {
            StartPenumbraWatcher(_ipcManager.Penumbra.ModDirectory);
            StartLightlessWatcher(configService.Current.CacheFolder);
            InvokeScan();
        });
        Mediator.Subscribe<HaltScanMessage>(this, (msg) => HaltScan(msg.Source));
        Mediator.Subscribe<ResumeScanMessage>(this, (msg) => ResumeScan(msg.Source));
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            StartLightlessWatcher(configService.Current.CacheFolder);
            StartPenumbraWatcher(_ipcManager.Penumbra.ModDirectory);
            InvokeScan();
        });
        Mediator.Subscribe<PenumbraDirectoryChangedMessage>(this, (msg) =>
        {
            StartPenumbraWatcher(msg.ModDirectory);
            InvokeScan();
        });
        if (_ipcManager.Penumbra.APIAvailable && !string.IsNullOrEmpty(_ipcManager.Penumbra.ModDirectory))
        {
            StartPenumbraWatcher(_ipcManager.Penumbra.ModDirectory);
        }
        if (configService.Current.HasValidSetup())
        {
            StartLightlessWatcher(configService.Current.CacheFolder);
            InvokeScan();
        }

        var token = _periodicCalculationTokenSource.Token;
        _ = Task.Run(async () =>
        {
            Logger.LogInformation("Starting Periodic Storage Directory Calculation Task");
            var token = _periodicCalculationTokenSource.Token;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    while (_dalamudUtil.IsOnFrameworkThread && !token.IsCancellationRequested)
                    {
                        await Task.Delay(1, token).ConfigureAwait(false);
                    }

                    RecalculateFileCacheSize(token);
                }
                catch
                {
                    // ignore
                }
                await Task.Delay(TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
            }
        }, token);
    }

    public long CurrentFileProgress => _currentFileProgress;
    public long FileCacheSize { get; set; }
    public long FileCacheDriveFree { get; set; }
    public ConcurrentDictionary<string, int> HaltScanLocks { get; set; } = new(StringComparer.Ordinal);
    public bool IsScanRunning => CurrentFileProgress > 0 || TotalFiles > 0;
    public long TotalFiles { get; private set; }
    public long TotalFilesStorage { get; private set; }

    public void HaltScan(string source)
    {
        if (!HaltScanLocks.ContainsKey(source)) HaltScanLocks[source] = 0;
        HaltScanLocks[source]++;
    }

    record WatcherChange(WatcherChangeTypes ChangeType, string? OldPath = null, bool IsDirectory = false);  
    private readonly record struct CacheEvictionCandidate(string FullPath, long Size, DateTime LastAccessTime);
    private readonly Dictionary<string, WatcherChange> _watcherChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WatcherChange> _lightlessChanges = new(StringComparer.OrdinalIgnoreCase);

    public void StopMonitoring()
    {
        Logger.LogInformation("Stopping monitoring of Penumbra and Lightless storage folders");
        LightlessWatcher?.Dispose();
        PenumbraWatcher?.Dispose();
        LightlessWatcher = null;
        PenumbraWatcher = null;
    }

    public bool StorageisNTFS { get; private set; } = false;

    public bool StorageIsBtrfs { get ; private set; } = false;

    public void StartLightlessWatcher(string? lightlessPath)
    {
        LightlessWatcher?.Dispose();
        if (string.IsNullOrEmpty(lightlessPath) || !Directory.Exists(lightlessPath))
        {
            LightlessWatcher = null;
            Logger.LogWarning("Lightless file path is not set, cannot start the FSW for Lightless.");
            return;
        }
        var fsType = FileSystemHelper.GetFilesystemType(_configService.Current.CacheFolder, _dalamudUtil.IsWine);

        if (fsType == FileSystemHelper.FilesystemType.NTFS && !_dalamudUtil.IsWine)
        {
            StorageisNTFS = true;
            Logger.LogInformation("Lightless Storage is on NTFS drive: {isNtfs}", StorageisNTFS);
        }

        if (fsType == FileSystemHelper.FilesystemType.Btrfs)
        {
            StorageIsBtrfs = true;
            Logger.LogInformation("Lightless Storage is on BTRFS drive: {isBtrfs}", StorageIsBtrfs);
        }

        Logger.LogDebug("Initializing Lightless FSW on {path}", lightlessPath);
        LightlessWatcher = new()
        {
            Path = lightlessPath,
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
    }

    private void LightlessWatcher_FileChanged(object sender, FileSystemEventArgs e)
    {
        if (!HasAllowedExtension(e.FullPath)) return;

        lock (_watcherChanges)
        {
            _lightlessChanges[e.FullPath] = new(e.ChangeType);
        }

        _ = LightlessWatcherExecution();
    }

    public void StartPenumbraWatcher(string? penumbraPath)
    {
        PenumbraWatcher?.Dispose();
        if (string.IsNullOrEmpty(penumbraPath))
        {
            PenumbraWatcher = null;
            Logger.LogWarning("Penumbra is not connected or the path is not set, cannot start FSW for Penumbra.");
            return;
        }

        Logger.LogDebug("Initializing Penumbra FSW on {path}", penumbraPath);
        PenumbraWatcher = new()
        {
            Path = penumbraPath,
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
        lock (_fileDbManager)
        {
            var deletedEntries = changes
                .Where(c => c.Value.ChangeType == WatcherChangeTypes.Deleted)
                .Select(c => c.Key);

            var dirRenames = changes
                .Where(c => c.Value.ChangeType == WatcherChangeTypes.Renamed && c.Value.IsDirectory);

            var fileRenames = changes
                .Where(c => c.Value.ChangeType == WatcherChangeTypes.Renamed && !c.Value.IsDirectory);

            var remainingEntries = changes
                .Where(c => c.Value.ChangeType != WatcherChangeTypes.Deleted)
                .Where(c => !(c.Value.ChangeType == WatcherChangeTypes.Renamed && c.Value.IsDirectory))
                .Select(c => c.Key);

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

            var fileLevelPaths = deletedEntries
                .Concat(fileRenames.Select(c => c.Value.OldPath!).Where(p => !string.IsNullOrEmpty(p)))
                .Concat(fileRenames.Select(c => c.Key))
                .Concat(remainingEntries)
                .ToArray();

            if (fileLevelPaths.Length > 0)
            {
                _ = _fileDbManager.GetFileCachesByPaths(fileLevelPaths);
                anyCsvChange = true;
            }

            if (anyCsvChange)
                _fileDbManager.WriteOutFullCsv();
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
            var keysToRemove = _watcherChanges.Keys
                .Where(k => IsUnderPrefix(k, oldDirPrefix) || IsUnderPrefix(k, newDirPrefix))
                .ToList();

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

        var all = _fileDbManager.GetAllFileCaches().ToList();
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
            _fileDbManager.UpdateHashedFile(entity);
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
        TotalFiles = 0;
        _currentFileProgress = 0;
        _scanCancellationTokenSource = _scanCancellationTokenSource?.CancelRecreate() ?? new CancellationTokenSource();
        var token = _scanCancellationTokenSource.Token;
        _ = Task.Run(async () =>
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
        }, token);
    }

    public void RecalculateFileCacheSize(CancellationToken token)
    {
        if (string.IsNullOrEmpty(_configService.Current.CacheFolder) ||
            !Directory.Exists(_configService.Current.CacheFolder))
        {
            FileCacheSize = 0;
            return;
        }

        FileCacheSize = -1;
        bool isWine = _dalamudUtil?.IsWine ?? false;

        try
        {
            var drive = DriveInfo.GetDrives()
                .FirstOrDefault(d => _configService.Current.CacheFolder
                    .StartsWith(d.Name, StringComparison.OrdinalIgnoreCase));

            if (drive != null)
                FileCacheDriveFree = drive.AvailableFreeSpace;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not determine drive size for storage folder {folder}", _configService.Current.CacheFolder);
        }

        var cacheFolder = _configService.Current.CacheFolder;
        var candidates = new List<CacheEvictionCandidate>();
        long totalSize = 0;
        totalSize += AddFolderCandidates(cacheFolder, candidates, token, isWine);
        totalSize += AddFolderCandidates(Path.Combine(cacheFolder, "downscaled"), candidates, token, isWine);
        totalSize += AddFolderCandidates(Path.Combine(cacheFolder, "decimated"), candidates, token, isWine);

        FileCacheSize = totalSize;

        var maxCacheInBytes = (long)(_configService.Current.MaxLocalCacheInGiB * 1024d * 1024d * 1024d);
        if (FileCacheSize < maxCacheInBytes)
            return;

        var maxCacheBuffer = maxCacheInBytes * 0.05d;

        candidates.Sort(static (a, b) => a.LastAccessTime.CompareTo(b.LastAccessTime));

        var evictionTarget = maxCacheInBytes - (long)maxCacheBuffer;
        var index = 0;
        while (FileCacheSize > evictionTarget && index < candidates.Count)
        {
            var oldestFile = candidates[index];

            try
            {
                EvictCacheCandidate(oldestFile, cacheFolder);
                FileCacheSize -= oldestFile.Size;
            }
            catch (Exception ex)
            {
                Logger.LogTrace(ex, "Failed to delete old file {file}", oldestFile.FullPath);
            }

            index++;
        }
    }

    public void ResetLocks()
    {
        HaltScanLocks.Clear();
    }

    private long AddFolderCandidates(string directory, List<CacheEvictionCandidate> candidates, CancellationToken token, bool isWine)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        long totalSize = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            token.ThrowIfCancellationRequested();

            try
            {
                var file = new FileInfo(path);
                var size = GetFileSizeOnDisk(file, isWine);
                totalSize += size;
                candidates.Add(new CacheEvictionCandidate(file.FullName, size, file.LastAccessTime));
            }
            catch (Exception ex)
            {
                Logger.LogTrace(ex, "Error getting size for {file}", path);
            }
        }

        return totalSize;
    }

    private long GetFileSizeOnDisk(FileInfo file, bool isWine)
    {
        if (isWine)
        {
            return file.Length;
        }

        try
        {
            return _fileCompactor.GetFileSizeOnDisk(file);
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "GetFileSizeOnDisk failed for {file}, using fallback length", file.FullName);
            return file.Length;
        }
    }

    private void EvictCacheCandidate(CacheEvictionCandidate candidate, string cacheFolder)
    {
        if (TryGetCacheHashAndPrefixedPath(candidate.FullPath, cacheFolder, out var hash, out var prefixedPath))
        {
            _fileDbManager.RemoveHashedFile(hash, prefixedPath);
        }

        try
        {
            if (File.Exists(candidate.FullPath))
            {
                File.Delete(candidate.FullPath);
            }
        }
        catch (Exception ex)
        {
            Logger.LogTrace(ex, "Failed to delete old file {file}", candidate.FullPath);
        }
    }

    private static bool TryGetCacheHashAndPrefixedPath(string filePath, string cacheFolder, out string hash, out string prefixedPath)
    {
        hash = string.Empty;
        prefixedPath = string.Empty;

        if (string.IsNullOrEmpty(cacheFolder))
        {
            return false;
        }

        var fileName = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrEmpty(fileName) || !IsSha1Hash(fileName))
        {
            return false;
        }

        var relative = Path.GetRelativePath(cacheFolder, filePath)
            .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var sanitizedRelative = relative.TrimStart(Path.DirectorySeparatorChar);
        prefixedPath = Path.Combine(FileCacheManager.CachePrefix, sanitizedRelative);
        hash = fileName;
        return true;
    }

    private static bool IsSha1Hash(string value)
    {
        if (value.Length != 40)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    public void ResumeScan(string source)
    {
        if (!HaltScanLocks.ContainsKey(source)) HaltScanLocks[source] = 0;

        HaltScanLocks[source]--;
        if (HaltScanLocks[source] < 0) HaltScanLocks[source] = 0;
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
        _periodicCalculationTokenSource?.CancelDispose();
        _periodicCalculationTokenSource?.Dispose();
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
                    .. Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories)
                                            .AsParallel()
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

        var allCacheFiles = Directory.GetFiles(_configService.Current.CacheFolder, "*.*", SearchOption.TopDirectoryOnly)
                                .AsParallel()
                                .Where(f =>
                                {
                                    var val = f.Split('\\')[^1];
                                    return val.Length == 40 || (val.Split('.').FirstOrDefault()?.Length ?? 0) == 40;
                                });

        if (ct.IsCancellationRequested) return;

        var allScannedFiles = (penumbraFiles.SelectMany(k => k.Value))
            .Concat(allCacheFiles)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(t => t.ToLowerInvariant(), t => false, StringComparer.OrdinalIgnoreCase);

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
                _fileDbManager.UpdateHashedFile(entity);
            }

            foreach (var entity in entitiesToRemove)
            {
                _fileDbManager.RemoveHashedFile(entity.Hash, entity.PrefixedFilePath);
            }

            _fileDbManager.WriteOutFullCsv();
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