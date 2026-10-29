using ASCF;
using ASCF.Lz4;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.FileCache;

public sealed partial class FileCacheManager :
    IHostedService,
    IMediatorSubscriber,
    IManagedCachePathIdentitySource
{
    public readonly record struct ClearLocalCacheResult(
        int RemovedEntries,
        int DeletedFiles,
        int DeletedDirectories,
        int SkippedProtectedHashes);

    public const string CachePrefix = "{cache}";
    public const string PenumbraPrefix = "{penumbra}";
    private const int KeyLockStripeCount = 512;
    private const int MinimumParallelHashPathCount = 8;
    private readonly SemaphoreSlim _fileWriteSemaphore = new(1, 1);
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator _lightlessMediator;
    private readonly string _legacyCsvPath;
    private readonly string _snapshotPath;
    private readonly FileCacheIndex _fileCacheIndex = new();
    private readonly ConcurrentDictionary<string, string> _preferredCacheEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _preferredGeneralEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ValidatedLookupCacheEntry> _validatedCacheEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ValidatedLookupCacheEntry> _validatedGeneralEntriesByHash = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _preferredMutableManagedPathsByHash = new(StringComparer.Ordinal);
    private readonly Lock[] _pathLocks = CreateLockStripes();
    private readonly SemaphoreSlim _evictSemaphore = new(1, 1);
    private readonly Lock _mutationSync = new();
    private readonly Func<string?> _getModDirectory;
    private readonly FileCacheHashService _hashService;
    private readonly CacheLeaseRegistry _cacheLeaseRegistry;
    private readonly FileCacheMutationService _mutationPersistenceService;
    private readonly FileTransferOrchestrator _fileTransferOrchestrator;
    private readonly ILogger<FileCacheManager> _logger;
    private readonly SemaphoreSlim _checkpointSemaphore = new(1, 1);
    private readonly CancellationTokenSource _startupCts = new();
    private readonly CancellationTokenSource _maintenanceCts = new();
    private readonly TaskCompletionSource _initializationCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _initializationTask;
    private Task? _maintenanceTask;
    private long _mutationCountSinceCheckpoint;
    private long _mutationVersion;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastCheckpointAttemptUtc = DateTime.MinValue;
    private volatile bool _checkpointDirty;
    private volatile bool _legacyImportPending;

    private const int MinimumCheckpointMutationThreshold = 4096;
    private const int CheckpointMutationEntryDivisor = 20;
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckpointAttemptInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckpointStaleness = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CheckpointDownloadIdleDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ValidatedLookupCacheLifetime = TimeSpan.FromSeconds(4);

    public string CacheFolder => _configService.Current.CacheFolder;

    private const string _compressedCacheExtension = ".llz4";
    private const string _ascfUploadExtension = ".ascf";
    private const string _temporaryUploadDirectoryName = "LightlessSyncUploads";
    private const int UploadReadBufferSize = 81920;
    private const int MaxValidationDecompressionParallelism = 2;
    private const long AscfMagicAsWrappedLz4RawSize = AscfFileFormat.Magic;

    private Crypto.HashAlgo PrimaryFileHashAlgorithm
        => _fileTransferOrchestrator.SupportsAscfUpload ? Crypto.HashAlgo.Blake3 : Crypto.HashAlgo.Sha1;

    private static bool IsCompressedCacheEntry(FileCacheEntity entity)
        => entity.ResolvedFilepath?.EndsWith(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase) ?? false;

    private readonly SemaphoreSlim[] _compressionLocks = CreateSemaphoreStripes();
    private readonly ConcurrentDictionary<string, SizeInfo> _sizeCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ManagedCacheWriteTracker _managedCacheWrites = new();
    private readonly ConcurrentDictionary<string, byte> _activeCheckpointDeferredDownloads =
        new(StringComparer.Ordinal);
    private long _lastDownloadActivityUtcTicks = DateTime.UtcNow.Ticks;
    private sealed record FileWatchPaths(string? Cache, string? Penumbra);
    private FileWatchPaths _fileWatchPaths = new(null, null);

    internal void SetFileWatchPaths(string? cache, string? penumbra)
    {
        FileWatchPaths paths = new(cache, penumbra);
        if (paths == Volatile.Read(ref _fileWatchPaths))
            return;
        Volatile.Write(ref _fileWatchPaths, paths);
        NotifyCacheInventoryDirty();
    }

    internal bool CanCacheFileSizes(string sourcePath, string cacheFolder)
    {
        FileWatchPaths paths = Volatile.Read(ref _fileWatchPaths);
        return Contains(paths.Cache, cacheFolder) && (Contains(paths.Cache, sourcePath) || Contains(paths.Penumbra, sourcePath));

        static bool Contains(string? root, string path)
            => !string.IsNullOrEmpty(root) && path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && (path.Length == root.Length || Path.EndsInDirectorySeparator(root)
                    || path[root.Length] is '/' or '\\');
    }

    public event Action<string>? HashRemoved;
    public event Action<string>? CachePathAddedOrUpdated;
    internal event Action<string>? CachePathUsed;
    public event Action<string>? CachePathRemoved;
    internal event Action<string>? FileCachePathInvalidated;
    public event Action? CacheInventoryReset;
    public event Action? CacheInventoryDirty;
    public LightlessMediator Mediator => _lightlessMediator;
    public bool IsInitialized => _initializationCompleted.Task.IsCompletedSuccessfully;
    public Task WaitForInitializationAsync(CancellationToken cancellationToken = default)
        => cancellationToken.CanBeCanceled
            ? _initializationCompleted.Task.WaitAsync(cancellationToken)
            : _initializationCompleted.Task;

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct SizeInfo(long Original, long Compressed);

    private readonly record struct UploadSource(string Hash, FileCacheEntity Entity, string FilePath);

    internal sealed class PreparedUpload(
        FileCacheManager owner,
        string hash,
        string filePath,
        long length,
        bool deleteOnDispose) : IDisposable
    {
        private FileCacheManager? _deleteOwner = deleteOnDispose ? owner : null;

        public string Hash { get; } = hash;
        public long Length { get; } = length;

        public FileStream OpenRead(long offset = 0)
        {
            var stream = OpenUploadReadStream(filePath);
            stream.Position = offset;
            return stream;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _deleteOwner, null)?.TryDeleteTemporaryUploadFile(filePath);
        }
    }

    private readonly record struct ValidatedLookupCacheEntry(string PrefixedPath, bool HasEntry, long ExpiresAtUtcTicks);

    private enum CacheInventoryBatchCompletion
    {
        None,
        Dirty,
        Reset,
    }

    private sealed class CacheInventoryNotificationBatch : IDisposable
    {
        private readonly FileCacheManager _owner;
        private CacheInventoryBatchCompletion _completion;
        private bool _disposed;

        public CacheInventoryNotificationBatch(FileCacheManager owner, CacheInventoryBatchCompletion completion)
        {
            _owner = owner;
            _completion = completion;
        }

        public void CompleteWithDirty()
            => CompleteWith(CacheInventoryBatchCompletion.Dirty);

        private void CompleteWith(CacheInventoryBatchCompletion completion)
        {
            if (_disposed)
            {
                return;
            }

            _completion = MergeCacheInventoryBatchCompletion(_completion, completion);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _owner.NotifyCacheInventoryBatchCompletion(_completion);
        }
    }

    private sealed class FileScanPause : IDisposable
    {
        private readonly string _source;
        private FileCacheManager? _owner;

        public FileScanPause(FileCacheManager owner, string source)
        {
            _owner = owner;
            _source = source;
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?._lightlessMediator.Publish(new ResumeScanMessage(_source));
        }
    }

    [Flags]
    private enum FileCachePathResolveMode
    {
        None = 0,
        ValidateExisting = 1 << 0,
        CreateMissing = 1 << 1,
        RefreshExisting = 1 << 2,
    }

    public readonly record struct ValidationFailure(FileCacheEntity Entity, ValidationFailure.Reason FailureReason)
    {
        public enum Reason { Missing, HashMismatch, Error }
    }

    public FileCacheManager(
        ILogger<FileCacheManager> logger,
        IpcManager ipcManager,
        LightlessConfigService configService,
        LightlessMediator lightlessMediator,
        FileCacheHashService hashService,
        CacheLeaseRegistry cacheLeaseRegistry,
        FileCacheMutationService mutationPersistenceService,
        FileTransferOrchestrator fileTransferOrchestrator)
        : this(logger, configService, lightlessMediator, hashService, cacheLeaseRegistry,
            mutationPersistenceService, fileTransferOrchestrator, () => ipcManager.Penumbra.ModDirectory)
    {
    }

    internal FileCacheManager(
        ILogger<FileCacheManager> logger,
        LightlessConfigService configService,
        LightlessMediator lightlessMediator,
        FileCacheHashService hashService,
        CacheLeaseRegistry cacheLeaseRegistry,
        FileCacheMutationService mutationPersistenceService,
        FileTransferOrchestrator fileTransferOrchestrator,
        Func<string?> getModDirectory)
    {
        _logger = logger;
        _getModDirectory = getModDirectory;
        _configService = configService;
        _lightlessMediator = lightlessMediator;
        _hashService = hashService;
        _cacheLeaseRegistry = cacheLeaseRegistry;
        _mutationPersistenceService = mutationPersistenceService;
        _fileTransferOrchestrator = fileTransferOrchestrator;
        _legacyCsvPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.csv");
        _snapshotPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.db");
        _lightlessMediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        _lightlessMediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        _lightlessMediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
    }

    private async Task RunMaintenanceAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(MaintenanceInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await TryCheckpointAsync(cancellationToken, force: false).ConfigureAwait(false);
                CheckpointCacheUsage(cancellationToken, force: false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    private void MarkMutation(bool journaled)
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Increment(ref _mutationCountSinceCheckpoint);
        _checkpointDirty = true;
        if (!journaled)
        {
            Interlocked.Exchange(
                ref _mutationCountSinceCheckpoint,
                GetCheckpointMutationThreshold(_fileCacheIndex.Count));
        }
    }

    private void NotifyCachePathAddedOrUpdated(string path)
    {
        try
        {
            CachePathAddedOrUpdated?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path add/update for {path}", path);
        }
    }

    private void NotifyCachePathUsed(string path)
    {
        try
        {
            CachePathUsed?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path use for {path}", path);
        }
    }

    private void NotifyCachePathRemoved(string path)
    {
        try
        {
            CachePathRemoved?.Invoke(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache path removal for {path}", path);
        }
    }

    private void NotifyCacheInventoryReset()
    {
        try
        {
            CacheInventoryReset?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache inventory reset");
        }
    }

    private void NotifyCacheInventoryDirty()
    {
        try
        {
            CacheInventoryDirty?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying cache inventory dirty state");
        }
    }

    private CacheInventoryNotificationBatch BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion completion = CacheInventoryBatchCompletion.None)
        => new(this, completion);

    private void NotifyCacheInventoryBatchCompletion(CacheInventoryBatchCompletion completion)
    {
        switch (completion)
        {
            case CacheInventoryBatchCompletion.Reset:
                NotifyCacheInventoryReset();
                break;
            case CacheInventoryBatchCompletion.Dirty:
                NotifyCacheInventoryDirty();
                break;
        }
    }

    private static CacheInventoryBatchCompletion MergeCacheInventoryBatchCompletion(
        CacheInventoryBatchCompletion current,
        CacheInventoryBatchCompletion next)
    {
        if (current == CacheInventoryBatchCompletion.Reset || next == CacheInventoryBatchCompletion.Reset)
        {
            return CacheInventoryBatchCompletion.Reset;
        }

        if (current == CacheInventoryBatchCompletion.Dirty || next == CacheInventoryBatchCompletion.Dirty)
        {
            return CacheInventoryBatchCompletion.Dirty;
        }

        return CacheInventoryBatchCompletion.None;
    }

    internal void ReportCachePathAddedOrUpdated(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathAddedOrUpdated(path);
    }

    internal void ReportCachePathRemoved(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathRemoved(path);
    }

    private void ReportCachePathRemoved(string? path, CacheInventoryNotificationBatch? notificationBatch)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (notificationBatch is not null)
        {
            notificationBatch.CompleteWithDirty();
            return;
        }

        if (!CanMutateCacheFilePath(path))
        {
            return;
        }

        NotifyCachePathRemoved(path);
    }

    internal void ReportCacheInventoryDirty()
        => NotifyCacheInventoryDirty();

    internal void TryDeleteCacheFile(string? path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            if (!CanMutateCacheFilePath(path))
            {
                _logger.LogWarning("Refusing to delete file outside managed cache roots: {Path}", path);
                return;
            }

            File.Delete(path);
            NotifyCachePathRemoved(path);
        }
        catch
        {
            NotifyCacheInventoryDirty();
        }
    }

    private void ReportCacheInventoryDirty(CacheInventoryNotificationBatch? notificationBatch)
    {
        if (notificationBatch is not null)
        {
            notificationBatch.CompleteWithDirty();
            return;
        }

        NotifyCacheInventoryDirty();
    }

    private string SnapshotBackupPath => _snapshotPath + ".bak";
    private string SnapshotTempPath => _snapshotPath + ".tmp";

    private static string NormalizeSeparators(string path)
        => FileCacheKey.NormalizePath(path);

    private static Lock[] CreateLockStripes()
        => Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new Lock()).ToArray();

    private static SemaphoreSlim[] CreateSemaphoreStripes()
        => Enumerable.Range(0, KeyLockStripeCount).Select(static _ => new SemaphoreSlim(1, 1)).ToArray();

    private static T GetKeyStripe<T>(T[] stripes, string key)
        => stripes[GetKeyStripeIndex(key, stripes.Length)];

    private static int GetKeyStripeIndex(string key, int stripeCount)
        => (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % stripeCount);

    private T WithPathLocks<T>(string firstPath, string secondPath, Func<T> action)
    {
        var firstIndex = GetKeyStripeIndex(firstPath, _pathLocks.Length);
        var secondIndex = GetKeyStripeIndex(secondPath, _pathLocks.Length);
        if (firstIndex > secondIndex)
        {
            (firstIndex, secondIndex) = (secondIndex, firstIndex);
        }

        lock (_pathLocks[firstIndex])
        {
            if (firstIndex == secondIndex)
            {
                return action();
            }

            lock (_pathLocks[secondIndex])
            {
                return action();
            }
        }
    }

    public void SetSizeInfo(string hash, long original, long compressed)
        => _sizeCache[NormalizeHash(hash)] = new SizeInfo(original, compressed);

    public bool TryGetSizeInfo(string hash, out SizeInfo info)
    {
        hash = NormalizeHash(hash);
        _sizeCache.TryGetValue(hash, out info);
        if (info.Original > 0 && info.Compressed > 0)
        {
            return true;
        }

        var original = info.Original;
        var compressed = info.Compressed;
        if ((original <= 0 || compressed <= 0)
            && _fileCacheIndex.TryGetSizes(hash, out var persistedOriginal, out var persistedCompressed))
        {
            original = original > 0 ? original : persistedOriginal;
            compressed = compressed > 0 ? compressed : persistedCompressed;
        }

        if (original <= 0 && compressed <= 0)
        {
            info = default;
            return false;
        }

        info = _sizeCache.AddOrUpdate(
            hash,
            new SizeInfo(original, compressed),
            (_, current) => new SizeInfo(
                current.Original > 0 ? current.Original : original,
                current.Compressed > 0 ? current.Compressed : compressed));
        return true;
    }

    internal IDisposable? BeginManagedCacheWrite(string? path)
        => CachePathUtils.IsCacheManagedPath(path, CacheFolder)
            ? _managedCacheWrites.Begin(path!)
            : null;

    internal bool IsManagedCacheWriteActive(string path)
        => _managedCacheWrites.IsActive(path);

    internal bool ShouldSuppressManagedCacheWatcherChange(string path, WatcherChangeTypes changeType)
    {
        if (changeType is not (WatcherChangeTypes.Created or WatcherChangeTypes.Changed))
        {
            return false;
        }

        if (_managedCacheWrites.IsActive(path))
        {
            return true;
        }

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath)
            || !_fileCacheIndex.TryGetByPath(prefixedPath, out var entry)
            || !entry.IsCacheEntry)
        {
            return false;
        }

        try
        {
            var fileInfo = new FileInfo(path);
            return fileInfo.Exists && !HasFileMetadataChanged(entry, fileInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal bool ShouldSuppressManagedCacheWatcherRename(string destinationPath)
        => ShouldSuppressManagedCacheWatcherChange(destinationPath, WatcherChangeTypes.Changed);

    private string GetCompressedCachePath(string hash)
    => Path.Combine(CacheFolder, hash + _compressedCacheExtension);

    private static string NormalizePrefixedPathKey(string prefixedPath)
    {
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return string.Empty;
        }

        return NormalizeSeparators(prefixedPath);
    }

    private static bool TryBuildPrefixedPath(string path, string? baseDirectory, string prefix, out string prefixedPath, out int matchedLength)
    {
        prefixedPath = string.Empty;
        matchedLength = 0;

        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(baseDirectory))
        {
            return false;
        }

        var normalizedPath = NormalizeSeparators(path);
        var normalizedBase = NormalizeSeparators(baseDirectory).TrimEnd('\\');

        if (!normalizedPath.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (normalizedPath.Length > normalizedBase.Length)
        {
            if (normalizedPath[normalizedBase.Length] != '\\')
            {
                return false;
            }

            prefixedPath = prefix + normalizedPath.Substring(normalizedBase.Length);
        }
        else
        {
            prefixedPath = prefix;
        }

        prefixedPath = prefixedPath.Replace("\\\\", "\\", StringComparison.Ordinal);
        matchedLength = normalizedBase.Length;
        return true;
    }

    private static bool TryGetHashFromFileName(FileInfo fileInfo, out string hash)
    {
        return FileCacheKey.TryNormalizeHash(Path.GetFileNameWithoutExtension(fileInfo.Name), out hash);
    }

    private static bool IsSupportedHashLength(string hash)
        => hash.Length is 40 or 64;

    private static string NormalizeHash(string hash)
        => FileCacheKey.NormalizeHash(hash);

    private bool ShouldRefreshToPrimaryIdentity(FileCacheEntity fileCache)
        => !fileCache.PreservesLookupHashOnContentChange
            && IsSupportedHashLength(fileCache.Hash)
            && Crypto.DetectAlgo(fileCache.Hash) != PrimaryFileHashAlgorithm;

    private static bool IsDerivedCachePath(string prefixedPath)
    {
        if (string.IsNullOrWhiteSpace(prefixedPath))
        {
            return false;
        }

        var normalized = NormalizeSeparators(prefixedPath);
        if (!normalized.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalized.Contains("\\xubc7\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\downscaled\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains($"\\{ModelDecimationCache.FolderName}\\", StringComparison.OrdinalIgnoreCase);
    }

    public void UpdateSizeInfo(string hash, long? original = null, long? compressed = null)
    {
        hash = NormalizeHash(hash);
        _sizeCache.AddOrUpdate(
            hash,
            _ => new SizeInfo(original ?? 0, compressed ?? 0),
            (_, old) => new SizeInfo(original ?? old.Original, compressed ?? old.Compressed));
    }

    private void UpdateEntitiesSizes(string hash, long original, long compressed)
    {
        hash = NormalizeHash(hash);
        if (_fileCacheIndex.TryGetByHash(hash, out var entries))
        {
            foreach (var entry in entries)
            {
                entry.Size = original;
                entry.CompressedSize = compressed;
            }
        }
    }

    public static void ApplySizesToEntries(IEnumerable<FileCacheEntity?> entries, long original, long compressed)
    {
        foreach (var e in entries)
        {
            if (e == null) continue;
            e.Size = original;
            e.CompressedSize = compressed > 0 ? compressed : null;
        }
    }

    public async Task<long> GetCompressedSizeAsync(string hash, CancellationToken token)
    {
        hash = NormalizeHash(hash);

        if (TryGetSizeInfo(hash, out var info) && info.Compressed > 0)
            return info.Compressed;

        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var path = GetCompressedCachePath(hash);
            if (File.Exists(path))
            {
                var existingLength = new FileInfo(path).Length;
                UpdateSizeInfo(hash, compressed: existingLength);
                return existingLength;
            }

            path = await EnsureCompressedCacheFileAsync(hash, token).ConfigureAwait(false);
            var generatedLength = new FileInfo(path).Length;
            UpdateSizeInfo(hash, compressed: generatedLength);
            return generatedLength;
        }

        using var fallback = await PrepareCompressedUploadAsync(hash, token).ConfigureAwait(false);
        return fallback.Length;
    }

    private async Task<string> EnsureCompressedCacheFileAsync(string hash, CancellationToken token)
    {
        hash = NormalizeHash(hash);

        if (string.IsNullOrWhiteSpace(CacheFolder))
            throw new InvalidOperationException("CacheFolder is not set; cannot persist compressed cache.");

        Directory.CreateDirectory(CacheFolder);

        var compressedPath = GetCompressedCachePath(hash);

        var existingPath = await TryGetExistingCompressedCachePathAsync(hash, compressedPath, token).ConfigureAwait(false);
        if (existingPath != null)
            return existingPath;

        var sem = GetKeyStripe(_compressionLocks, hash);
        await sem.WaitAsync(token).ConfigureAwait(false);
        try
        {
            existingPath = await TryGetExistingCompressedCachePathAsync(hash, compressedPath, token).ConfigureAwait(false);
            if (existingPath != null)
                return existingPath;

            var entity = GetFileCacheByHash(hash);
            if (entity == null || string.IsNullOrWhiteSpace(entity.ResolvedFilepath))
                throw new InvalidOperationException($"No local file cache found for hash {hash}.");

            var sourcePath = entity.ResolvedFilepath;
            var (originalSize, compressedSize) = await WriteCompressedUploadFileAsync(hash, entity, sourcePath, compressedPath, notifyCacheInventory: true, token).ConfigureAwait(false);
            SetSizeInfo(hash, originalSize, compressedSize);
            UpdateEntitiesSizes(hash, originalSize, compressedSize);

            var maxBytes = GiBToBytes(_configService.Current.MaxLocalCacheInGiB);
            await EnforceCacheLimitAsync(maxBytes, token).ConfigureAwait(false);

            return compressedPath;
        }
        finally
        {
            sem.Release();
        }
    }

    private async Task<string?> TryGetExistingCompressedCachePathAsync(string hash, string compressedPath, CancellationToken token)
    {
        if (!File.Exists(compressedPath))
            return null;

        return await TryValidateExistingCompressedCacheAsync(hash, compressedPath, token).ConfigureAwait(false)
            ? compressedPath
            : null;
    }

    private async Task<bool> TryValidateExistingCompressedCacheAsync(string hash, string compressedPath, CancellationToken token)
    {
        var result = await _hashService.TryValidateWrappedLz4FileAsync(hash, compressedPath, token).ConfigureAwait(false);
        if (result.IsValid)
        {
            return true;
        }

        _logger.LogWarning(result.Error,
            "Compressed upload cache for {hash} decoded to {computedHash}; deleting stale compressed cache",
            hash,
            string.IsNullOrWhiteSpace(result.ComputedHash) ? "(unreadable)" : result.ComputedHash);
        TryDeleteCompressedUploadCache(compressedPath);
        return false;
    }

    private async Task<(long OriginalSize, long CompressedSize)> WriteCompressedUploadFileAsync(
        string hash,
        FileCacheEntity entity,
        string sourcePath,
        string compressedPath,
        bool notifyCacheInventory,
        CancellationToken token)
    {
        var tmpPath = compressedPath + ".tmp";

        try
        {
            var result = await WrappedLz4FileFormat
                .WriteFromRawFileWithHashAsync(sourcePath, tmpPath, ClientAscfOptions.GetRawHashAlgorithm(hash), ClientAscfOptions.Lz4, token)
                .ConfigureAwait(false);
            var computedHash = NormalizeHash(ClientAscfOptions.GetExpectedRawHash(result.Hashes, hash));
            if (!string.Equals(computedHash, hash, StringComparison.OrdinalIgnoreCase))
            {
                HandleStaleUploadSource(new UploadSource(hash, entity, sourcePath), computedHash);
            }

            File.Move(tmpPath, compressedPath, overwrite: true);
            if (notifyCacheInventory)
            {
                ReportCachePathRemoved(tmpPath);
                ReportCachePathAddedOrUpdated(compressedPath);
            }

            return (result.OriginalSize, result.CompressedSize);
        }
        finally
        {
            TryDeleteUploadTempFile(tmpPath, notifyCacheInventory);
        }
    }

    private void TryDeleteCompressedUploadCache(string path)
    {
        TryDeleteManagedCacheArtifact(path, "stale compressed upload cache");
    }

    private void TryDeleteTemporaryUploadFile(string path)
        => TryDeleteUploadTempFile(path, notifyCacheInventory: false);

    private void TryDeleteUploadTempFile(string path, bool notifyCacheInventory)
    {
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            File.Delete(path);
            if (notifyCacheInventory)
            {
                ReportCachePathRemoved(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting temporary compressed upload file {path}", path);
            if (notifyCacheInventory)
            {
                NotifyCacheInventoryDirty();
            }
        }
    }

    private string NormalizeToPrefixedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        var normalized = NormalizeSeparators(path);

        if (normalized.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizePrefixedPathKey(normalized);
        }

        string? chosenPrefixed = null;
        var chosenLength = -1;

        if (TryBuildPrefixedPath(normalized, _getModDirectory(), PenumbraPrefix, out var penumbraPrefixed, out var penumbraMatch))
        {
            chosenPrefixed = penumbraPrefixed;
            chosenLength = penumbraMatch;
        }

        if (TryBuildPrefixedPath(normalized, _configService.Current.CacheFolder, CachePrefix, out var cachePrefixed, out var cacheMatch) && cacheMatch > chosenLength)
        {
            chosenPrefixed = cachePrefixed;
        }

        return NormalizePrefixedPathKey(chosenPrefixed ?? normalized);
    }

    public FileCacheEntity? CreateCacheEntry(string path)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;

        if (!TryBuildPrefixedPath(fi.FullName, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        if (TryGetHashFromFileName(fi, out var sourceHash))
        {
            if (IsDerivedCachePath(prefixedPath))
            {
                var contentAlgo = Crypto.DetectAlgo(sourceHash);
                var contentHash = NormalizeHash(Crypto.ComputeFileHash(fi.FullName, contentAlgo));
                return CreateFileCacheEntity(fi, prefixedPath, sourceHash, contentHash);
            }

            if (fi.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            {
                var contentAlgo = Crypto.DetectAlgo(sourceHash);
                var contentHash = NormalizeHash(Crypto.ComputeFileHash(fi.FullName, contentAlgo));
                if (!string.Equals(contentHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return CreateFileCacheEntity(fi, prefixedPath, sourceHash, contentHash);
            }

            if (fi.Extension.Equals(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase))
            {
                return CreateFileCacheEntity(fi, prefixedPath, sourceHash, sourceHash);
            }
        }

        return CreateFileCacheEntity(fi, prefixedPath);
    }

    public FileCacheEntity? CreateCacheEntryWithKnownHash(string path, string hash, string? contentHash = null)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return CreateCacheEntry(path);
        }

        hash = NormalizeHash(hash);
        if (!IsSupportedHashLength(hash))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return CreateCacheEntry(path);
        }

        contentHash = NormalizeHash(contentHash);
        if (!IsSupportedHashLength(contentHash))
        {
            return null;
        }

        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;
        if (!TryBuildPrefixedPath(fi.FullName, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        return CreateFileCacheEntity(fi, prefixedPath, hash, contentHash);
    }

    internal FileCacheEntity? RecoverCacheEntry(string path, string expectedHash)
    {
        expectedHash = NormalizeHash(expectedHash);
        var cacheFolder = _configService.Current.CacheFolder;
        if (!IsSupportedHashLength(expectedHash)
            || string.IsNullOrEmpty(cacheFolder)
            || !TryBuildPrefixedPath(path, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        var pathLock = GetKeyStripe(_pathLocks, prefixedPath);
        lock (pathLock)
        {
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                if (!FileCacheHashService.TryValidateStableRawFileHash(path, expectedHash, out var snapshot, out var matches))
                {
                    _logger.LogDebug("Deferring cache recovery while file is changing: {Path}", path);
                    return null;
                }

                if (!matches)
                {
                    _logger.LogWarning(
                        "Discarding cache file {Path} because its content does not match hash {Hash}",
                        path,
                        expectedHash);
                    TryDeleteManagedCacheArtifact(
                        path,
                        "cache file with an invalid content hash",
                        contentHash: expectedHash,
                        beforeDelete: () =>
                        {
                            if (_fileCacheIndex.TryGetByPath(prefixedPath, out var existing))
                            {
                                RemoveHashedFile(existing.Hash, existing.PrefixedFilePath, removeDerivedFiles: false);
                            }
                        });
                    return null;
                }

                return CreateCacheEntryWithKnownHash(path, expectedHash, snapshot.Hash);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not verify cache file {Path} for hash {Hash}", path, expectedHash);
                return null;
            }
        }
    }

    public FileCacheEntity? CreateFileEntry(string path)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        var modDirectory = _getModDirectory();
        if (string.IsNullOrEmpty(modDirectory)) return null;
        return CreateFileEntity(modDirectory, PenumbraPrefix, fi);
    }

    private FileCacheEntity? CreateFileEntity(string directory, string prefix, FileInfo fi)
    {
        if (!TryBuildPrefixedPath(fi.FullName, directory, prefix, out var prefixedPath, out _))
        {
            return null;
        }

        return CreateFileCacheEntity(fi, prefixedPath);
    }

    public int FileCacheEntryCount => _fileCacheIndex.Count;

    public FileCacheEntity[] GetAllFileCaches() => _fileCacheIndex.GetEntriesSnapshot();

    public bool ContainsFileHash(string hash)
        => _fileCacheIndex.ContainsHash(NormalizeHash(hash));

    public List<FileCacheEntity> GetAllFileCachesByHash(string hash, bool ignoreCacheEntries = false, bool validate = true)
    {
        hash = NormalizeHash(hash);
        var output = new List<FileCacheEntity>();

        if (string.IsNullOrWhiteSpace(hash))
            return output;

        if (!_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
            return output;

        output.Capacity = fileCacheEntities.Count;

        foreach (var fileCache in fileCacheEntities)
        {
            if (ignoreCacheEntries && fileCache.IsCacheEntry)
            {
                continue;
            }

            if (!validate)
            {
                output.Add(fileCache);
                continue;
            }

            var validated = GetValidatedFileCache(fileCache);
            if (validated != null)
                output.Add(validated);
        }

        return output;
    }

    public async Task<List<FileCacheEntity>> GetAllFileCachesByHashAsync(string hash, bool ignoreCacheEntries = false, bool validate = true, CancellationToken token = default)
    {
        hash = NormalizeHash(hash);
        var output = new List<FileCacheEntity>();

        if (string.IsNullOrWhiteSpace(hash))
            return output;

        if (!_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
            return output;

        output.Capacity = fileCacheEntities.Count;

        foreach (var fileCache in fileCacheEntities)
        {
            token.ThrowIfCancellationRequested();

            if (ignoreCacheEntries && fileCache.IsCacheEntry)
            {
                continue;
            }

            if (!validate)
            {
                output.Add(fileCache);
            }
            else
            {
                var validated = await GetValidatedFileCacheAsync(fileCache).ConfigureAwait(false);

                if (validated != null)
                    output.Add(validated);
            }
        }

        return output;
    }

    public async Task<List<ValidationFailure>> ValidateLocalIntegrity(IProgress<(int completed, int total, FileCacheEntity current)> progress, CancellationToken cancellationToken)
    {
        using var scanPause = PauseFileScanning(nameof(ValidateLocalIntegrity));
        _logger.LogInformation("Validating local storage");

        var cacheEntries = _fileCacheIndex.GetCacheSnapshot();

        int total = cacheEntries.Length;
        int processed = 0;
        var failures = new ConcurrentBag<ValidationFailure>();

        _logger.LogInformation("Checking {count} cache entries...", total);

        // keep this bounded so parallel validation does not spike memory usage
        var maxParallelDecompression = Math.Min(MaxValidationDecompressionParallelism, Math.Max(2, Environment.ProcessorCount / 4));
        using var decompressionSem = new SemaphoreSlim(maxParallelDecompression, maxParallelDecompression);

        await Parallel.ForEachAsync(cacheEntries, new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = cancellationToken
        },
        async (fileCache, token) =>
        {
            try
            {
                int current = Interlocked.Increment(ref processed);
                if (current % 10 == 0)
                    progress.Report((current, total, fileCache));

                if (!File.Exists(fileCache.ResolvedFilepath))
                {
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Missing));
                    return;
                }

                var expectedHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
                    ? fileCache.Hash
                    : fileCache.ContentHash;
                if (!IsSupportedHashLength(expectedHash))
                {
                    _logger.LogWarning("Unsupported hash length for {file}; source={sourceHash}, content={contentHash}",
                        fileCache.ResolvedFilepath, fileCache.Hash, fileCache.ContentHash);
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Missing));
                    return;
                }

                var algo = Crypto.DetectAlgo(expectedHash);
                string computedHash;
                try
                {
                    if (IsCompressedCacheEntry(fileCache))
                    {
                        await decompressionSem.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            computedHash = await FileCacheHashService.ComputeWrappedLz4FileHashAsync(fileCache.ResolvedFilepath, algo, token).ConfigureAwait(false);
                        }
                        finally
                        {
                            decompressionSem.Release();
                        }
                    }
                    else
                    {
                        computedHash = await Crypto.ComputeFileHashAsync(fileCache.ResolvedFilepath, algo, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error hashing {file}", fileCache.ResolvedFilepath);
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Error));
                    return;
                }

                if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "Hash mismatch: {file} (got {computedHash}, expected {expected}, source {sourceHash}, algo {algo})",
                        fileCache.ResolvedFilepath, computedHash, expectedHash, fileCache.Hash, algo);

                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.HashMismatch));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error validating {file}", fileCache.ResolvedFilepath);
                failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Error));
            }
        }).ConfigureAwait(false);

        foreach (var failure in failures)
        {
            TryDeleteManagedCacheArtifact(
                failure.Entity.ResolvedFilepath,
                "invalid cache file",
                contentHash: failure.Entity.EffectiveContentHash,
                beforeDelete: () => RemoveHashedFile(failure.Entity.Hash, failure.Entity.PrefixedFilePath),
                ignoreLeases: true);
        }

        _logger.LogInformation("Validation complete. Found {count} invalid entries.", failures.Count);

        return [.. failures];
    }

    public string GetCacheFilePath(string hash, string extension)
    {
        return Path.Combine(_configService.Current.CacheFolder, hash + "." + extension);
    }

    // Download tmp files are stored in the downloads dir, further sharded by the first two hex digits
    // of their filename, if they look to be hex. Why? Because Wine has this incredibly expensive
    // behavior for case-insensitive filesystem emulation: a simple File.Exists(f) first checks if f
    // exists exactly as written in Wine, then if that fails, it *lists all directory entries* for the
    // parent dir and does a *case-insensitive* name check. In a big cache dir, this is insanely expensive.
    // But we need to know if we have tmp files for downloads already. So instead of placing them flat in the
    // cache dir, place them in sharded subdirs. This speeds up Wine character loading by an enormous amount.
    public string GetDownloadArtifactPath(string identifier, string extension)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder))
            throw new InvalidOperationException("The Lightless cache folder is not configured.");

        return DownloadArtifactPaths.CreatePath(CacheFolder, identifier, extension);
    }

    private static FileStream OpenUploadReadStream(string filePath)
        => new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            UploadReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    internal async Task<PreparedUpload> PrepareAscfUploadAsync(string fileHash, CancellationToken uploadToken)
    {
        var source = ResolveUploadSource(fileHash);
        var tempPath = GetTemporaryAscfUploadPath(source.Hash);
        try
        {
            var result = await AscfFileWriter
                .WriteFileWithHashAsync(source.FilePath, tempPath, ClientAscfOptions.CreateUploadWriter(source.Hash), uploadToken)
                .ConfigureAwait(false);

            var computedHash = NormalizeHash(ClientAscfOptions.GetExpectedRawHash(result.Hashes, source.Hash));
            if (!string.Equals(computedHash, source.Hash, StringComparison.OrdinalIgnoreCase))
            {
                HandleStaleUploadSource(source, computedHash);
            }

            var blake3Hash = NormalizeHash(result.Hashes.RequireHash(AscfRawHashAlgorithms.Blake3));
            UpdateSizeInfo(source.Hash, original: result.RawSize, compressed: result.StoredSize);
            return new PreparedUpload(this, blake3Hash, tempPath, result.StoredSize, true);
        }
        catch
        {
            TryDeleteTemporaryUploadFile(tempPath);
            throw;
        }
    }

    private UploadSource ResolveUploadSource(string fileHash)
    {
        var hash = NormalizeHash(fileHash);
        var entity = GetFileCacheByHash(hash);
        if (entity == null || string.IsNullOrWhiteSpace(entity.ResolvedFilepath))
        {
            throw new InvalidOperationException($"No local file cache found for hash {hash}.");
        }

        var sourcePath = entity.ResolvedFilepath;
        if (!File.Exists(sourcePath))
        {
            RemoveHashedFile(hash, entity.PrefixedFilePath);
            throw new FileNotFoundException($"Local upload source for {hash} was not found.", sourcePath);
        }

        return new UploadSource(hash, entity, sourcePath);
    }

    private void HandleStaleUploadSource(UploadSource source, string computedHash)
    {
        _logger.LogWarning(
            "Local upload source for {hash} at {path} now hashes to {computedHash}, removing stale file cache entry",
            source.Hash,
            source.FilePath,
            computedHash);
        RemoveHashedFile(source.Hash, source.Entity.PrefixedFilePath);
        throw new InvalidDataException($"Local upload source for {source.Hash} no longer matches its cache hash.");
    }

    internal async Task<PreparedUpload> PrepareCompressedUploadAsync(string fileHash, CancellationToken uploadToken)
    {
        fileHash = NormalizeHash(fileHash);

        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var compressedPath = await EnsureCompressedCacheFileAsync(fileHash, uploadToken).ConfigureAwait(false);
            var cachedCompressedSize = new FileInfo(compressedPath).Length;
            UpdateSizeInfo(fileHash, compressed: cachedCompressedSize);
            return new PreparedUpload(this, fileHash, compressedPath, cachedCompressedSize, false);
        }

        var entity = GetFileCacheByHash(fileHash);
        if (entity == null || string.IsNullOrWhiteSpace(entity.ResolvedFilepath))
            throw new InvalidOperationException($"No local file cache found for hash {fileHash}.");

        var fileCache = entity.ResolvedFilepath;
        var tempPath = GetTemporaryUploadPath(fileHash);
        var (originalSize, compressedSize) = await WriteCompressedUploadFileAsync(fileHash, entity, fileCache, tempPath, notifyCacheInventory: false, uploadToken).ConfigureAwait(false);
        UpdateSizeInfo(fileHash, original: originalSize, compressed: compressedSize);
        return new PreparedUpload(this, fileHash, tempPath, compressedSize, true);
    }

    private static string GetTemporaryUploadPath(string hash)
        => GetTemporaryUploadPath(hash, _compressedCacheExtension);

    private static string GetTemporaryAscfUploadPath(string hash)
        => GetTemporaryUploadPath(hash, _ascfUploadExtension);

    private static string GetTemporaryUploadPath(string hash, string extension)
    {
        var directory = Path.Combine(Path.GetTempPath(), _temporaryUploadDirectoryName);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"{NormalizeHash(hash)}-{Guid.NewGuid():N}{extension}");
    }

    internal FileCacheEntity? GetFileCacheByHash(string hash)
        => GetPreferredFileCacheByHash(hash, cacheOnly: false);

    public bool HasUsableCacheEntryByHash(string hash)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return GetPreferredFileCacheByHash(hash, cacheOnly: true) != null;
    }

    internal string? ResolveUsableManagedCachePathByHash(string hash)
    {
        return GetPreferredFileCacheByHash(hash, true)?.ResolvedFilepath;
    }

    internal bool TouchManagedCachePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string root;
        lock (_usageRootLock)
        {
            if (_usageClosing)
                return false;
            if (CacheInventory.TryRecordKnownUse(path, DateTime.UtcNow))
                return true;
            root = _inventoryConfiguredRoot!;
        }
        if (!CanMutateCacheFilePath(path))
            return false;

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            path = Path.GetFullPath(path);
            var usedAtUtc = DateTime.UtcNow;
            lock (_usageRootLock)
            {
                if (_usageClosing || !string.Equals(root, _configService.Current.CacheFolder, StringComparison.Ordinal))
                    return false;
                CacheInventory.RecordUse(path, usedAtUtc);
            }
            NotifyCachePathUsed(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not record cache use for {Path}", path);
            return false;
        }
    }

    bool IManagedCachePathIdentitySource.TrySnapshotManagedCachePaths(
        IReadOnlyCollection<string> paths,
        out ImmutableArray<ManagedCachePathIdentity> identities)
        => TrySnapshotManagedCachePaths(paths, out identities);

    bool IManagedCachePathIdentitySource.ValidateStableManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
        => ValidateStableManagedCachePaths(identities);

    void IManagedCachePathIdentitySource.TouchManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
    {
        foreach (var identity in identities)
        {
            TouchManagedCachePath(identity.Path);
        }
    }

    private bool TrySnapshotManagedCachePaths(
        IReadOnlyCollection<string> paths,
        out ImmutableArray<ManagedCachePathIdentity> identities)
    {
        var byPrefixedPath = new Dictionary<string, ManagedCachePathIdentity>(
            paths.Count,
            StringComparer.OrdinalIgnoreCase);

        lock (_mutationSync)
        {
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path) || !CanMutateCacheFilePath(path))
                {
                    identities = default;
                    return false;
                }

                var prefixedPath = NormalizeToPrefixedPath(path);
                if (string.IsNullOrWhiteSpace(prefixedPath)
                    || !_fileCacheIndex.TryGetByPath(prefixedPath, out var entry)
                    || !entry.IsCacheEntry
                    || IsCompressedCacheEntry(entry)
                    || string.IsNullOrWhiteSpace(entry.ResolvedFilepath)
                    || !CanMutateCacheFilePath(entry.ResolvedFilepath)
                    || !File.Exists(entry.ResolvedFilepath)
                    || !FileCacheKey.TryNormalizeHash(entry.LookupHash, out var lookupHash)
                    || !FileCacheKey.TryNormalizeHash(entry.EffectiveContentHash, out var contentHash))
                {
                    identities = default;
                    return false;
                }

                byPrefixedPath[prefixedPath] = new ManagedCachePathIdentity(
                    prefixedPath,
                    entry.ResolvedFilepath,
                    lookupHash,
                    contentHash);
            }
        }

        identities =
        [
            .. byPrefixedPath.Values.OrderBy(
                static identity => identity.PrefixedPath,
                StringComparer.OrdinalIgnoreCase),
        ];
        return true;
    }

    /// <summary>
    /// Returns every content-addressed identity by which the current cache index refers to
    /// <paramref name="path"/>. A legacy cache entry can be named by its SHA-1 lookup hash
    /// while exposing its BLAKE3 content hash to a consumer; eviction must reserve both.
    /// </summary>
    internal ImmutableArray<string> GetManagedCacheHashesForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return [];
        }

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrWhiteSpace(prefixedPath)
            || !_fileCacheIndex.TryGetByPath(prefixedPath, out var entry)
            || !entry.IsCacheEntry)
        {
            return [];
        }

        HashSet<string> hashes = new(StringComparer.Ordinal);
        if (FileCacheKey.TryNormalizeHash(entry.LookupHash, out var lookupHash))
        {
            hashes.Add(lookupHash);
        }

        if (FileCacheKey.TryNormalizeHash(entry.EffectiveContentHash, out var contentHash))
        {
            hashes.Add(contentHash);
        }

        return [.. hashes.Order(StringComparer.Ordinal)];
    }

    private bool ValidateStableManagedCachePaths(
        ImmutableArray<ManagedCachePathIdentity> identities)
    {
        if (identities.IsDefault)
        {
            return false;
        }

        foreach (var identity in identities)
        {
            try
            {
                if (!FileCacheHashService.TryValidateStableRawFileHash(
                        identity.Path,
                        identity.ContentHash,
                        out _,
                        out var matches)
                    || !matches)
                {
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException)
            {
                _logger.LogDebug(
                    exception,
                    "Could not validate surviving managed-cache path {Path}",
                    identity.Path);
                return false;
            }
        }

        return true;
    }

    private FileCacheEntity? GetPreferredFileCacheByHash(string hash, bool cacheOnly)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        if (TryGetValidatedLookupHint(hash, cacheOnly, out var cachedEntry))
        {
            return cachedEntry;
        }

        if (!_fileCacheIndex.TryGetByHash(hash, out var entries))
        {
            InvalidatePreferredEntryHints(hash);
            SetValidatedLookupHint(hash, entry: null, cacheOnly);
            return null;
        }

        if (TryGetPreferredFileCacheHint(hash, entries, cacheOnly, out var hinted))
        {
            SetValidatedLookupHint(hash, hinted, cacheOnly);
            return hinted;
        }

        var preferred = FindPreferredFileCache(entries, cacheOnly);
        if (preferred != null)
        {
            SetPreferredFileCacheHint(hash, preferred, cacheOnly);
        }

        SetValidatedLookupHint(hash, preferred, cacheOnly);
        return preferred;
    }

    private bool TryGetValidatedLookupHint(string hash, bool cacheOnly, out FileCacheEntity? entry)
    {
        entry = null;

        var validatedEntries = GetValidatedLookupHintDictionary(cacheOnly);
        if (!validatedEntries.TryGetValue(hash, out var cached))
        {
            return false;
        }

        if (cached.ExpiresAtUtcTicks <= DateTime.UtcNow.Ticks)
        {
            validatedEntries.TryRemove(new KeyValuePair<string, ValidatedLookupCacheEntry>(hash, cached));
            return false;
        }

        if (!cached.HasEntry)
        {
            return true;
        }

        if (!_fileCacheIndex.TryGetByPath(cached.PrefixedPath, out var cachedEntry)
            || !string.Equals(cachedEntry.Hash, hash, StringComparison.OrdinalIgnoreCase)
            || !IsEligiblePreferredEntry(cachedEntry, cacheOnly))
        {
            validatedEntries.TryRemove(new KeyValuePair<string, ValidatedLookupCacheEntry>(hash, cached));
            return false;
        }

        entry = cachedEntry;
        return true;
    }

    private bool TryGetPreferredFileCacheHint(
        string hash,
        FileCacheEntries entries,
        bool cacheOnly,
        out FileCacheEntity? entry)
    {
        entry = null;

        var preferredEntries = GetPreferredEntryHintDictionary(cacheOnly);
        if (!preferredEntries.TryGetValue(hash, out var preferredPath))
        {
            return false;
        }

        var preferredEntry = FindEntryByPath(entries, preferredPath);
        if (preferredEntry == null
            || !IsEligiblePreferredEntry(preferredEntry, cacheOnly))
        {
            preferredEntries.TryRemove(new KeyValuePair<string, string>(hash, preferredPath));
            return false;
        }

        var validated = GetValidatedFileCache(preferredEntry);
        if (validated == null || !IsEligiblePreferredEntry(validated, cacheOnly))
        {
            preferredEntries.TryRemove(new KeyValuePair<string, string>(hash, preferredPath));
            return false;
        }

        entry = validated;
        return true;
    }

    private FileCacheEntity? FindPreferredFileCache(FileCacheEntries entries, bool cacheOnly)
    {
        if (cacheOnly)
        {
            return FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry => !IsDerivedCachePath(entry.PrefixedFilePath));
        }

        return FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry
                => entry.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal)
                   && !IsDerivedCachePath(entry.PrefixedFilePath))
            ?? FindFirstValidatedPreferredEntry(entries, cacheOnly, static entry
                => !entry.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal)
                   && !IsDerivedCachePath(entry.PrefixedFilePath));
    }

    private FileCacheEntity? FindFirstValidatedPreferredEntry(
        FileCacheEntries entries,
        bool cacheOnly,
        Func<FileCacheEntity, bool> predicate)
    {
        foreach (var candidate in entries)
        {
            if (!predicate(candidate) || !IsEligiblePreferredEntry(candidate, cacheOnly))
            {
                continue;
            }

            var validated = GetValidatedFileCache(candidate);
            if (validated != null && IsEligiblePreferredEntry(validated, cacheOnly))
            {
                return validated;
            }
        }

        return null;
    }

    private static FileCacheEntity? FindEntryByPath(FileCacheEntries entries, string path)
    {
        foreach (var entry in entries)
        {
            if (string.Equals(entry.PrefixedFilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private void SetPreferredFileCacheHint(string hash, FileCacheEntity entry, bool cacheOnly)
    {
        var preferredPath = NormalizePrefixedPathKey(entry.PrefixedFilePath);
        if (string.IsNullOrEmpty(preferredPath))
        {
            return;
        }

        GetPreferredEntryHintDictionary(cacheOnly)[hash] = preferredPath;
    }

    private void InvalidatePreferredEntryHints(string hash)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        _preferredGeneralEntriesByHash.TryRemove(hash, out _);
        _preferredCacheEntriesByHash.TryRemove(hash, out _);
        _validatedGeneralEntriesByHash.TryRemove(hash, out _);
        _validatedCacheEntriesByHash.TryRemove(hash, out _);
        _preferredMutableManagedPathsByHash.TryRemove(hash, out _);
    }

    internal void InvalidateFileCachePath(string? path, bool invalidateEntry = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        FileCachePathInvalidated?.Invoke(path);
        if (!invalidateEntry)
            return;

        var prefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return;
        }

        lock (GetKeyStripe(_pathLocks, prefixedPath))
        {
            if (!_fileCacheIndex.TryGetByPath(prefixedPath, out var entry))
            {
                return;
            }

            entry.ResetContentHashVerification();
            InvalidatePreferredEntryHints(entry.Hash);
        }
    }

    internal void InvalidateExternalFileCacheVerification()
    {
        foreach (var entry in GetAllFileCaches())
        {
            if (!entry.IsCacheEntry)
            {
                lock (GetKeyStripe(_pathLocks, entry.PrefixedFilePath))
                {
                    if (_fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var current))
                    {
                        current.ResetContentHashVerification();
                    }
                }
            }
        }

        _validatedGeneralEntriesByHash.Clear();
    }

    private ConcurrentDictionary<string, string> GetPreferredEntryHintDictionary(bool cacheOnly)
        => cacheOnly ? _preferredCacheEntriesByHash : _preferredGeneralEntriesByHash;

    private ConcurrentDictionary<string, ValidatedLookupCacheEntry> GetValidatedLookupHintDictionary(bool cacheOnly)
        => cacheOnly ? _validatedCacheEntriesByHash : _validatedGeneralEntriesByHash;

    private void SetValidatedLookupHint(string hash, FileCacheEntity? entry, bool cacheOnly)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var validatedEntries = GetValidatedLookupHintDictionary(cacheOnly);
        var expiresAtUtcTicks = DateTime.UtcNow.Add(ValidatedLookupCacheLifetime).Ticks;
        if (entry == null)
        {
            validatedEntries[hash] = new ValidatedLookupCacheEntry(string.Empty, HasEntry: false, expiresAtUtcTicks);
            return;
        }

        var normalizedPath = NormalizePrefixedPathKey(entry.PrefixedFilePath);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            validatedEntries.TryRemove(hash, out _);
            return;
        }

        validatedEntries[hash] = new ValidatedLookupCacheEntry(normalizedPath, HasEntry: true, expiresAtUtcTicks);
    }

    private static bool IsEligiblePreferredEntry(FileCacheEntity entry, bool cacheOnly)
    {
        if (IsCompressedCacheEntry(entry))
        {
            return false;
        }

        return !cacheOnly || entry.IsCacheEntry;
    }

    public Dictionary<string, FileCacheEntity?> LookupFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.None);

    public Dictionary<string, FileCacheEntity?> GetValidatedFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.ValidateExisting);

    public Dictionary<string, FileCacheEntity?> SyncFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.ValidateExisting | FileCachePathResolveMode.CreateMissing);

    public Dictionary<string, FileCacheEntity?> RefreshFileCachesByPaths(string[] paths)
        => ResolveFileCachesByPaths(paths, FileCachePathResolveMode.CreateMissing | FileCachePathResolveMode.RefreshExisting);

    private Dictionary<string, FileCacheEntity?> ResolveFileCachesByPaths(string[] paths, FileCachePathResolveMode mode)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathResolution);
        var result = new Dictionary<string, FileCacheEntity?>(StringComparer.OrdinalIgnoreCase);
        var seenNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var validateExisting = mode.HasFlag(FileCachePathResolveMode.ValidateExisting);
        var createMissing = mode.HasFlag(FileCachePathResolveMode.CreateMissing);
        var refreshExisting = mode.HasFlag(FileCachePathResolveMode.RefreshExisting);

        foreach (var originalPath in paths)
        {
            if (string.IsNullOrEmpty(originalPath))
            {
                result[originalPath] = null;
                continue;
            }

            var normalized = NormalizeToPrefixedPath(originalPath);
            if (string.IsNullOrEmpty(normalized))
            {
                result[originalPath] = null;
                continue;
            }

            if (!seenNormalized.Add(normalized) && !string.IsNullOrEmpty(normalized))
            {
                _logger.LogWarning("Duplicate normalized path detected: {cleaned}", normalized);
            }

            if (_fileCacheIndex.TryGetByPath(normalized, out var existing))
            {
                result[originalPath] = ResolveExistingFileCache(existing, validateExisting, refreshExisting);
                continue;
            }

            if (!createMissing)
            {
                result[originalPath] = null;
                continue;
            }

            var pathLock = GetKeyStripe(_pathLocks, normalized);
            lock (pathLock)
            {
                if (_fileCacheIndex.TryGetByPath(normalized, out existing))
                {
                    result[originalPath] = ResolveExistingFileCache(existing, validateExisting, refreshExisting);
                    continue;
                }

                FileCacheEntity? created;
                if (normalized.Contains(CachePrefix, StringComparison.Ordinal))
                {
                    created = CreateCacheEntry(originalPath);
                }
                else if (normalized.Contains(PenumbraPrefix, StringComparison.Ordinal))
                {
                    created = CreateFileEntry(originalPath);
                }
                else
                {
                    created = CreateFileEntry(originalPath) ?? CreateCacheEntry(originalPath);
                }

                result[originalPath] = created;
            }
        }

        return result;
    }

    private FileCacheEntity? ResolveExistingFileCache(FileCacheEntity existing, bool validate, bool refresh)
    {
        if (!refresh)
        {
            return validate ? GetValidatedFileCache(existing) : existing;
        }

        if (!File.Exists(existing.ResolvedFilepath))
        {
            RemoveHashedFile(existing.Hash, existing.PrefixedFilePath);
            return null;
        }

        RefreshFileMetadata(existing);
        return _fileCacheIndex.TryGetByPath(existing.PrefixedFilePath, out var refreshed)
            ? GetValidatedFileCache(refreshed)
            : null;
    }

    public string GetFileHashByPath(string path, CancellationToken cancellationToken = default)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathHashing);
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeToPrefixedPath(path);
        return string.IsNullOrEmpty(normalized)
            ? string.Empty
            : GetFileHashByPrefixedPath(path, normalized, cancellationToken);
    }

    public Dictionary<string, string> GetFileHashesByPaths(
        string[] paths,
        CancellationToken cancellationToken = default)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCachePathHashing);
        VerifyExistingExternalEntries(paths, cancellationToken);
        var result = new Dictionary<string, string>(paths.Length, StringComparer.OrdinalIgnoreCase);
        var hashesByNormalizedPath = new Dictionary<string, string>(paths.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var originalPath in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(originalPath))
            {
                result[originalPath] = string.Empty;
                continue;
            }

            var normalized = NormalizeToPrefixedPath(originalPath);
            if (string.IsNullOrEmpty(normalized))
            {
                result[originalPath] = string.Empty;
                continue;
            }

            if (hashesByNormalizedPath.TryGetValue(normalized, out var existingHash))
            {
                result[originalPath] = existingHash;
                continue;
            }

            var hash = GetFileHashByPrefixedPath(originalPath, normalized, cancellationToken);
            hashesByNormalizedPath[normalized] = hash;
            result[originalPath] = hash;
        }

        return result;
    }

    private string GetFileHashByPrefixedPath(string originalPath, string normalized, CancellationToken cancellationToken)
    {
        if (_fileCacheIndex.TryGetByPath(normalized, out var existing))
        {
            return GetCurrentIdentityHash(existing, originalPath, cancellationToken);
        }

        var pathLock = GetKeyStripe(_pathLocks, normalized);
        lock (pathLock)
        {
            if (_fileCacheIndex.TryGetByPath(normalized, out existing))
            {
                return GetCurrentIdentityHash(existing, originalPath, cancellationToken);
            }

            FileCacheEntity? created;
            if (normalized.Contains(CachePrefix, StringComparison.Ordinal))
            {
                created = CreateCacheEntry(originalPath);
            }
            else if (normalized.Contains(PenumbraPrefix, StringComparison.Ordinal))
            {
                created = CreateFileEntry(originalPath);
            }
            else
            {
                created = CreateFileEntry(originalPath) ?? CreateCacheEntry(originalPath);
            }

            return created?.Hash ?? string.Empty;
        }
    }

    private void VerifyExistingExternalEntries(string[] paths, CancellationToken cancellationToken)
    {
        if (paths.Length < MinimumParallelHashPathCount || FileCacheHashService.MaximumIdentityCheckConcurrency == 1)
        {
            return;
        }

        var entries = new Dictionary<string, (FileCacheEntity Entity, bool RefreshIdentity)>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            var normalized = NormalizeToPrefixedPath(path);
            if (string.IsNullOrEmpty(normalized)
                || !_fileCacheIndex.TryGetByPath(normalized, out var entry)
                || entry.IsCacheEntry)
            {
                continue;
            }

            var refreshIdentity = ShouldRefreshToPrimaryIdentity(entry);
            if (refreshIdentity || !entry.ContentHashVerified)
            {
                entries.TryAdd(normalized, (entry, refreshIdentity));
            }
        }

        if (entries.Count < MinimumParallelHashPathCount)
        {
            return;
        }

        Parallel.ForEach(
            entries.Values,
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = FileCacheHashService.MaximumIdentityCheckConcurrency,
            },
            item =>
            {
                try
                {
                    if (item.RefreshIdentity)
                    {
                        TryRefreshExternalFileIdentity(item.Entity, out _, cancellationToken);
                    }
                    else
                    {
                        _ = GetValidatedFileCache(item.Entity, cancellationToken);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogTrace(ex, "Could not verify external cache entry {Path} before result collection", item.Entity.ResolvedFilepath);
                }
            });
    }

    private string GetCurrentIdentityHash(
        FileCacheEntity existing,
        string originalPath,
        CancellationToken cancellationToken)
    {
        if (!existing.IsCacheEntry && ShouldRefreshToPrimaryIdentity(existing)
            && TryRefreshExternalFileIdentity(existing, out var refreshedHash, cancellationToken))
        {
            return refreshedHash;
        }

        var fileCache = _fileCacheIndex.TryGetByPath(existing.PrefixedFilePath, out var current)
            ? GetValidatedFileCache(current, cancellationToken)
            : null;
        if (fileCache == null)
        {
            fileCache = CreateFileEntry(originalPath) ?? CreateCacheEntry(originalPath);
        }

        if (fileCache == null)
        {
            return string.Empty;
        }

        if (!ShouldRefreshToPrimaryIdentity(fileCache))
        {
            return fileCache.Hash;
        }

        RefreshFileMetadata(fileCache);
        return fileCache.Hash;
    }

    private bool TryRefreshExternalFileIdentity(
        FileCacheEntity fileCache,
        out string hash,
        CancellationToken cancellationToken)
    {
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current))
            {
                hash = string.Empty;
                return false;
            }

            if (!ShouldRefreshToPrimaryIdentity(current))
            {
                hash = string.Empty;
                return false;
            }

            current = ReplacePathPrefixes(current);
            var resolvedPath = current.ResolvedFilepath;
            if (string.IsNullOrEmpty(resolvedPath))
            {
                hash = string.Empty;
                return false;
            }

            try
            {
                if (!FileCacheHashService.TryComputeStableRawFileHashes(resolvedPath, out var snapshot, cancellationToken))
                {
                    _logger.LogDebug(
                        "Deferring file cache identity refresh while Penumbra file is changing: {Path}",
                        resolvedPath);
                    RemoveHashedFile(current.Hash, current.PrefixedFilePath, removeDerivedFiles: false);
                    hash = string.Empty;
                    return false;
                }

                var expectedHash = snapshot.Hashes.Get(Crypto.DetectAlgo(current.EffectiveContentHash));
                if (!string.Equals(expectedHash, current.EffectiveContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning(
                        "Penumbra file {Path} no longer matches cached hash {Hash}; updating its file cache entry",
                        resolvedPath,
                        current.Hash);
                }

                var computedHash = snapshot.Hashes.Get(PrimaryFileHashAlgorithm);
                ApplyComputedFileMetadata(
                    current,
                    new FileCacheHashService.RawFileHashSnapshot(
                        computedHash,
                        snapshot.LastModifiedTicks,
                        snapshot.Length,
                        snapshot.Generation));
                hash = current.Hash;
                return true;
            }
            catch (FileNotFoundException)
            {
                _logger.LogDebug("Removing stale Penumbra file cache entry for missing file: {Path}", resolvedPath);
                RemoveHashedFile(current.Hash, current.PrefixedFilePath, removeDerivedFiles: false);
                hash = string.Empty;
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not refresh Penumbra file identity for {Path}", resolvedPath);
                RemoveHashedFile(current.Hash, current.PrefixedFilePath, removeDerivedFiles: false);
                hash = string.Empty;
                return false;
            }
        }
    }

    public void RemoveHashedFile(string hash, string prefixedFilePath, bool removeDerivedFiles = true)
    {
        lock (_mutationSync)
        {
            RemoveHashedFileInternal(hash, prefixedFilePath, removeDerivedFiles, persistMutation: true);
        }
    }

    internal bool MoveFileCachePath(FileCacheEntity entry, string newPath)
    {
        var newPrefixedPath = NormalizeToPrefixedPath(newPath);
        if (string.IsNullOrEmpty(newPrefixedPath)
            || string.Equals(entry.PrefixedFilePath, newPrefixedPath, StringComparison.Ordinal))
        {
            return false;
        }

        return WithPathLocks(entry.PrefixedFilePath, newPrefixedPath, () =>
        {
            lock (_mutationSync)
            {
                if (!_fileCacheIndex.TryGetByPath(entry.PrefixedFilePath, out var current)
                    || !ReferenceEquals(current, entry))
                {
                    return false;
                }

                var replacement = ReplacePathPrefixes(new FileCacheEntity(
                    current.Hash,
                    newPrefixedPath,
                    current.LastModifiedTicks,
                    current.Size,
                    current.CompressedSize,
                    current.ContentHash,
                    current.Generation));
                if (current.ContentHashVerified)
                {
                    replacement.MarkContentHashVerified();
                }

                if (_fileCacheIndex.TryGetByPath(newPrefixedPath, out var existing)
                    && !ReferenceEquals(existing, current))
                {
                    RemoveHashedFileInternal(
                        existing.Hash,
                        existing.PrefixedFilePath,
                        removeDerivedFiles: false,
                        persistMutation: true);
                }

                if (!_fileCacheIndex.ReplacePath(entry.PrefixedFilePath, replacement))
                {
                    return false;
                }

                InvalidatePreferredEntryHints(current.Hash);
                MarkMutation(_mutationPersistenceService.AppendDelete(current.Hash, current.PrefixedFilePath));
                MarkMutation(_mutationPersistenceService.AppendUpsert(replacement));
                return true;
            }
        });
    }

    private void RemoveHashedFileInternal(
        string hash,
        string prefixedFilePath,
        bool removeDerivedFiles,
        bool persistMutation,
        CacheInventoryNotificationBatch? notificationBatch = null)
    {
        hash = NormalizeHash(hash);
        var normalizedPath = NormalizePrefixedPathKey(prefixedFilePath);
        var removedHash = false;
        var removedEntry = false;
        FileCacheEntity? removedEntity = null;
        string? removedResolvedPath = null;

        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath))
        {
            hash = existingByPath.Hash;
            prefixedFilePath = existingByPath.PrefixedFilePath;
        }

        InvalidatePreferredEntryHints(hash);

        if (_fileCacheIndex.Remove(normalizedPath, out removedEntity, out removedHash))
        {
            removedEntry = true;
            if (removedEntity is { IsCacheEntry: true } && !string.IsNullOrWhiteSpace(removedEntity.ResolvedFilepath))
            {
                removedResolvedPath = removedEntity.ResolvedFilepath;
            }
            _logger.LogTrace("Removed entry from DB for hash {hash}", hash);
        }

        if (removedEntry && !string.IsNullOrWhiteSpace(removedResolvedPath))
        {
            if (notificationBatch is null)
            {
                NotifyCachePathRemoved(removedResolvedPath);
            }
            else
            {
                notificationBatch.CompleteWithDirty();
            }
        }

        if (removedEntry && persistMutation)
        {
            MarkMutation(_mutationPersistenceService.AppendDelete(hash, prefixedFilePath));
        }

        if (removeDerivedFiles && removedHash)
        {
            RemoveDerivedCacheFiles(hash, notificationBatch);
        }

        if (removedHash)
        {
            NotifyHashRemoved(hash);
        }
    }

    private void NotifyHashRemoved(string hash)
    {
        try
        {
            HashRemoved?.Invoke(hash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying hash removal for {hash}", hash);
        }
    }

    public FileCacheRefreshResult RefreshFileMetadata(FileCacheEntity fileCache, bool computeProperties = true)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheMetadataRefresh);
        if (!computeProperties)
        {
            PersistFileCacheMetadata(fileCache);
            return FileCacheRefreshResult.Unchanged;
        }

        if (!fileCache.IsCacheEntry)
        {
            lock (GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath))
            {
                if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current))
                {
                    return FileCacheRefreshResult.ContentChangedExternalEntry;
                }

                if (!FileCacheHashService.TryComputeStableRawFileHash(
                        current.ResolvedFilepath,
                        PrimaryFileHashAlgorithm,
                        out var snapshot))
                {
                    _logger.LogDebug("Deferring file cache refresh while Penumbra file is changing: {Path}", current.ResolvedFilepath);
                    RemoveHashedFile(current.LookupHash, current.PrefixedFilePath, removeDerivedFiles: false);
                    return FileCacheRefreshResult.ContentChangedExternalEntry;
                }

                return ApplyComputedFileMetadata(current, snapshot);
            }
        }

        var algorithm = Crypto.DetectAlgo(fileCache.EffectiveContentHash);
        var computedHash = Crypto.ComputeFileHash(fileCache.ResolvedFilepath, algorithm);
        var fileInfo = new FileInfo(fileCache.ResolvedFilepath);
        fileInfo.Refresh();
        return ApplyComputedFileMetadata(
            fileCache,
            new(computedHash, fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length));
    }

    private FileCacheRefreshResult ApplyComputedFileMetadata(
        FileCacheEntity fileCache,
        FileCacheHashService.RawFileHashSnapshot snapshot)
    {
        var oldHash = fileCache.LookupHash;
        var oldContentHash = fileCache.EffectiveContentHash;
        var computedHash = NormalizeHash(snapshot.Hash);
        var contentChanged = !string.Equals(oldContentHash, computedHash, StringComparison.OrdinalIgnoreCase);
        var refreshedHash = fileCache.PreservesLookupHashOnContentChange ? oldHash : computedHash;

        lock (_mutationSync)
        {
            if (contentChanged)
            {
                var removeDerivedFiles = !string.Equals(oldHash, refreshedHash, StringComparison.OrdinalIgnoreCase);
                RemoveHashedFileInternal(oldHash, fileCache.PrefixedFilePath, removeDerivedFiles, persistMutation: false);
            }

            fileCache.Hash = refreshedHash;
            fileCache.ContentHash = computedHash;
            fileCache.Size = snapshot.Length;
            fileCache.CompressedSize = null;
            fileCache.LastModifiedTicks = snapshot.LastModifiedTicks;
            fileCache.Generation = snapshot.Generation;
            if (contentChanged)
            {
                AddHashedFileInternal(fileCache, persistMutation: false);
            }
            else
            {
                _fileCacheIndex.Upsert(fileCache);
            }

            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }

        fileCache.MarkContentHashVerified();

        if (!contentChanged)
        {
            return FileCacheRefreshResult.Unchanged;
        }

        return fileCache.PreservesLookupHashOnContentChange
            ? FileCacheRefreshResult.ContentChangedManagedEntry
            : FileCacheRefreshResult.ContentChangedExternalEntry;
    }

    private void PersistFileCacheMetadata(FileCacheEntity fileCache)
    {
        lock (_mutationSync)
        {
            _fileCacheIndex.Upsert(fileCache);
            if (fileCache.IsCacheEntry)
            {
                ReportCachePathAddedOrUpdated(fileCache.ResolvedFilepath);
            }

            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }
    }

    public (FileState State, FileCacheEntity FileCache) ValidateFileCacheEntity(FileCacheEntity fileCache)
    {
        fileCache = ReplacePathPrefixes(fileCache);
        FileInfo fi = new(fileCache.ResolvedFilepath);

        if (!fi.Exists)
        {
            return (FileState.RequireDeletion, fileCache);
        }

        var modifiedOnDisk = HasFileMetadataChanged(fileCache, fi);

        // FileInfo.FullName preserves input case rather than reflecting on-disk case,
        // so we can't rely on it to detect case mismatches. Instead, check if the hash
        // portion of the filename matches the normalized (uppercase) hash. A mismatch
        // means the stored path has wrong case (e.g. lowercase from a previous bug),
        // which causes severe performance issues under Wine.
        var fileNameWithoutExt = Path.GetFileNameWithoutExtension(fileCache.ResolvedFilepath);
        bool nameCaseMismatch = fileCache.IsCacheEntry && IsSupportedHashLength(fileNameWithoutExt)
            && !string.Equals(fileNameWithoutExt, NormalizeHash(fileNameWithoutExt), StringComparison.Ordinal);

        if (modifiedOnDisk || nameCaseMismatch)
        {
            return (FileState.RequireUpdate, fileCache);
        }

        return (FileState.Valid, fileCache);
    }

    private async Task<bool> WriteCheckpointAsync(
        CancellationToken cancellationToken = default,
        bool allowLegacyReplacement = false)
    {
        if (_legacyImportPending && !allowLegacyReplacement)
        {
            return false;
        }

        await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var (entries, snapshotMutationVersion) = CaptureCheckpoint();
            try
            {
                await Task.Run(() => WriteSnapshot(entries, cancellationToken), cancellationToken).ConfigureAwait(false);
                TryFinalizeCheckpoint(snapshotMutationVersion);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write file cache checkpoint");
                return false;
            }
        }
        finally
        {
            _fileWriteSemaphore.Release();
        }
    }

    private (FileCacheSnapshotEntry[] Entries, long MutationVersion) CaptureCheckpoint()
    {
        lock (_mutationSync)
        {
            return (_fileCacheIndex.GetPersistenceSnapshot(), _mutationVersion);
        }
    }

    private void WriteSnapshot(FileCacheSnapshotEntry[] entries, CancellationToken cancellationToken)
    {
        try
        {
            using (var stream = new FileStream(
                       SnapshotTempPath,
                       FileMode.Create,
                       FileAccess.ReadWrite,
                       FileShare.Read,
                       64 * 1024,
                       FileOptions.SequentialScan))
            {
                FileCacheSnapshot.Write(stream, entries, cancellationToken);
            }

            if (File.Exists(_snapshotPath))
            {
                File.Replace(SnapshotTempPath, _snapshotPath, SnapshotBackupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(SnapshotTempPath, _snapshotPath);
            }

            DeleteCheckpointArtifact(SnapshotBackupPath);
        }
        finally
        {
            DeleteCheckpointArtifact(SnapshotTempPath);
        }
    }

    private void DeleteCheckpointArtifact(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove file cache checkpoint artifact {Path}", path);
        }
    }

    private void TryFinalizeCheckpoint(long snapshotMutationVersion)
    {
        lock (_mutationSync)
        {
            if (_mutationVersion != snapshotMutationVersion)
            {
                _checkpointDirty = true;
                return;
            }

            _mutationPersistenceService.Clear();
            Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
            _checkpointDirty = false;
            _lastCheckpointUtc = DateTime.UtcNow;
        }
    }

    private void OnDownloadStarted(DownloadStartedMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCheckpointDeferredDownloads[message.DownloadKey] = 0;
        }

        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
    }

    private void OnDownloadFinished(DownloadFinishedMessage message)
    {
        if (!string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCheckpointDeferredDownloads.TryRemove(message.DownloadKey, out _);
        }

        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
    }

    private void OnDownloadCleared(DownloadClearedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _activeCheckpointDeferredDownloads.Clear();
        }
        else
        {
            _activeCheckpointDeferredDownloads.TryRemove(message.DownloadKey, out _);
        }

        Volatile.Write(ref _lastDownloadActivityUtcTicks, DateTime.UtcNow.Ticks);
    }

    private bool ShouldDeferCheckpointForDownloads()
    {
        if (!_activeCheckpointDeferredDownloads.IsEmpty)
        {
            return true;
        }

        var lastActivityUtcTicks = Volatile.Read(ref _lastDownloadActivityUtcTicks);
        var lastActivityUtc = new DateTime(lastActivityUtcTicks, DateTimeKind.Utc);
        return DateTime.UtcNow - lastActivityUtc < CheckpointDownloadIdleDelay;
    }

    public void RequestCheckpoint()
        => _checkpointDirty = true;

    private void RequestCheckpointAfterReplay()
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Exchange(
            ref _mutationCountSinceCheckpoint,
            GetCheckpointMutationThreshold(_fileCacheIndex.Count));
        _checkpointDirty = true;
    }

    public Task ForceCheckpointAsync(CancellationToken cancellationToken = default)
        => TryCheckpointAsync(cancellationToken, force: true);

    private async Task TryCheckpointAsync(CancellationToken cancellationToken, bool force)
    {
        if (_legacyImportPending || !_checkpointDirty || (!force && !ShouldCheckpoint()))
        {
            return;
        }

        if (force)
        {
            await _checkpointSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await _checkpointSemaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (!_checkpointDirty || (!force && !ShouldCheckpoint()))
            {
                return;
            }

            if (!force && ShouldDeferCheckpointForDownloads())
            {
                return;
            }

            _lastCheckpointAttemptUtc = DateTime.UtcNow;
            await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to checkpoint file cache");
        }
        finally
        {
            _checkpointSemaphore.Release();
        }
    }

    private bool ShouldCheckpoint()
    {
        if (!_checkpointDirty)
        {
            return false;
        }

        var mutationCount = Interlocked.Read(ref _mutationCountSinceCheckpoint);
        if (mutationCount >= GetCheckpointMutationThreshold(_fileCacheIndex.Count))
        {
            return DateTime.UtcNow - _lastCheckpointAttemptUtc >= CheckpointAttemptInterval;
        }

        return DateTime.UtcNow - _lastCheckpointUtc >= CheckpointStaleness;
    }

    internal static int GetCheckpointMutationThreshold(int entryCount)
        => Math.Max(MinimumCheckpointMutationThreshold, entryCount / CheckpointMutationEntryDivisor);

    public readonly record struct CacheRebuildResult(
        bool Success,
        string? Error,
        long OldFileSize,
        int OldEntryCount);

    public async Task<CacheRebuildResult> RebuildFromCacheFolderAsync(
        IProgress<(int current, int total, string? currentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long oldFileSize = 0;
        int oldEntryCount = 0;

        try
        {
            await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            using (var notificationBatch = BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion.Reset))
            {
                try
                {
                    oldEntryCount = _fileCacheIndex.Count;
                    var persistedPath = File.Exists(_snapshotPath) ? _snapshotPath : _legacyCsvPath;
                    if (File.Exists(persistedPath))
                    {
                        try
                        {
                            var oldFileInfo = new FileInfo(persistedPath);
                            oldFileSize = oldFileInfo.Length;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to read old file cache stats before rebuild");
                        }
                    }

                    File.Delete(_snapshotPath);
                    File.Delete(SnapshotBackupPath);
                    File.Delete(SnapshotTempPath);
                    File.Delete(_legacyCsvPath);
                    File.Delete(_legacyCsvPath + ".bak");
                    File.Delete(_legacyCsvPath + ".tmp");

                    _fileCacheIndex.Clear();
                    _preferredGeneralEntriesByHash.Clear();
                    _preferredCacheEntriesByHash.Clear();
                    _validatedGeneralEntriesByHash.Clear();
                    _validatedCacheEntriesByHash.Clear();
                    _preferredMutableManagedPathsByHash.Clear();
                    _sizeCache.Clear();
                    _mutationPersistenceService.Clear();
                    Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
                    _checkpointDirty = false;
                    NotifyCacheInventoryReset();

                    if (!string.IsNullOrWhiteSpace(CacheFolder) && Directory.Exists(CacheFolder))
                    {
                        var compressedFiles = new DirectoryInfo(CacheFolder).EnumerateFiles("*" + _compressedCacheExtension, SearchOption.TopDirectoryOnly)
                            .ToList();

                        var total = compressedFiles.Count;
                        var current = 0;

                        foreach (var fi in compressedFiles)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            var filePath = fi.FullName;
                            current++;
                            progress?.Report((current, total, fi.Name));

                            try
                            {
                                if (!fi.Exists)
                                    continue;

                                if (!TryGetHashFromFileName(fi, out var hash))
                                {
                                    _logger.LogWarning("Skipping file with invalid hash name: {file}", filePath);
                                    continue;
                                }

                                var prefixedPath = CachePrefix + "\\" + fi.Name;
                                var entity = new FileCacheEntity(
                                    hash,
                                    prefixedPath,
                                    fi.LastWriteTimeUtc.Ticks,
                                    size: null,
                                    compressedSize: fi.Length,
                                    contentHash: hash);

                                entity.SetResolvedFilePath(filePath);
                                AddHashedFileInternal(entity, persistMutation: false, notificationBatch);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to process cache file during rebuild: {file}", filePath);
                            }
                        }
                    }
                }
                finally
                {
                    _fileWriteSemaphore.Release();
                }

                if (!await WriteCheckpointAsync(cancellationToken, allowLegacyReplacement: true).ConfigureAwait(false))
                {
                    throw new IOException("Failed to save the rebuilt file cache index.");
                }

                if (_legacyImportPending)
                {
                    _legacyImportPending = false;
                }
            }

            _logger.LogInformation(
                "Cache rebuild complete. Replaced old index: {oldSize} bytes/{oldCount} entries.",
                oldFileSize, oldEntryCount);

            return new CacheRebuildResult(
                Success: true,
                Error: null,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (OperationCanceledException)
        {
            return new CacheRebuildResult(
                Success: false,
                Error: "Operation was cancelled",
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rebuild file cache from folder");
            return new CacheRebuildResult(
                Success: false,
                Error: ex.Message,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
    }

    public async Task<ClearLocalCacheResult> ClearLocalCacheStorageAsync(CancellationToken cancellationToken = default)
    {
        using var scanPause = PauseFileScanning(nameof(ClearLocalCacheStorageAsync));
        // Ignore cache leases for the manual storage clear function, since it's mostly used for testing things
        using var deletionBatch = _cacheLeaseRegistry.BeginEvictionBatch(ignoreLeases: true);
        var removedEntries = 0;
        var deletedFiles = 0;
        var deletedDirectories = 0;
        var cacheFolder = CacheFolder;
        HashSet<string> protectedPaths = new(StringComparer.OrdinalIgnoreCase);

        using var notificationBatch = BeginCacheInventoryNotificationBatch();
        FileCacheEntity[] cacheEntries;
        lock (_mutationSync)
        {
            cacheEntries = _fileCacheIndex.GetCacheSnapshot();

            foreach (var entry in cacheEntries)
            {
                if (!deletionBatch.TryReserve(entry.Hash)
                    || !deletionBatch.TryReserve(entry.EffectiveContentHash))
                {
                    if (!string.IsNullOrWhiteSpace(entry.ResolvedFilepath))
                    {
                        protectedPaths.Add(NormalizeSeparators(entry.ResolvedFilepath));
                    }

                    continue;
                }

                RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                removedEntries++;
            }

            if (removedEntries > 0)
            {
                _sizeCache.Clear();
                Interlocked.Increment(ref _mutationVersion);
                Interlocked.Increment(ref _mutationCountSinceCheckpoint);
                _checkpointDirty = true;
                notificationBatch.CompleteWithDirty();
            }
        }

        if (!string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(cacheFolder, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate all files while clearing cache storage {directory}", cacheFolder);
                files = [];
            }

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (protectedPaths.Contains(NormalizeSeparators(file)))
                {
                    continue;
                }

                if (TryGetHashFromFileName(new FileInfo(file), out var hash)
                    && !deletionBatch.TryReserve(hash))
                {
                    protectedPaths.Add(NormalizeSeparators(file));
                    continue;
                }

                if (!CanMutateCacheFilePath(file))
                {
                    _logger.LogWarning("Refusing to delete file outside managed cache roots: {path}", file);
                    continue;
                }

                try
                {
                    File.Delete(file);
                    deletedFiles++;
                    notificationBatch.CompleteWithDirty();
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} because it is in use.", file);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} due to access restrictions.", file);
                }
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(cacheFolder, "*", SearchOption.AllDirectories)
                    .OrderByDescending(static directory => directory.Length)
                    .ToArray();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not enumerate all directories while clearing cache storage {directory}", cacheFolder);
                directories = [];
            }

            foreach (var directory in directories)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CanMutateCacheFilePath(directory))
                {
                    _logger.LogWarning("Refusing to delete directory outside managed cache roots: {path}", directory);
                    continue;
                }

                try
                {
                    if (Directory.EnumerateFileSystemEntries(directory).Any())
                    {
                        continue;
                    }

                    Directory.Delete(directory, recursive: false);
                    deletedDirectories++;
                    notificationBatch.CompleteWithDirty();
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} because it is in use.", directory);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} due to access restrictions.", directory);
                }
            }
        }

        var skippedProtectedHashes = deletionBatch.SkippedHashes.Count;
        if (skippedProtectedHashes > 0)
        {
            _logger.LogWarning(
                "Skipped {count} concurrently deleted cache hash(es) while clearing local storage",
                skippedProtectedHashes);
        }

        if (!await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new IOException("Failed to save the updated file cache index.");
        }

        if (!string.IsNullOrWhiteSpace(cacheFolder))
        {
            try
            {
                DownloadArtifactPaths.EnsureDirectory(CacheFolder);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not recreate the download artifact directory after clearing cache storage");
            }
        }

        return new ClearLocalCacheResult(
            removedEntries,
            deletedFiles,
            deletedDirectories,
            skippedProtectedHashes);
    }

    private FileScanPause PauseFileScanning(string source)
    {
        _lightlessMediator.Publish(new HaltScanMessage(source));
        return new FileScanPause(this, source);
    }

    private void BackupUnsupportedCache(string suffix)
    {
        var sanitizedSuffix = string.IsNullOrWhiteSpace(suffix) ? "unsupported" : $"{suffix}.unsupported";
        var backupPath = _legacyCsvPath + "." + sanitizedSuffix;

        try
        {
            File.Move(_legacyCsvPath, backupPath, overwrite: true);
            _logger.LogWarning("Backed up unsupported file cache to {path}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to back up unsupported file cache to {path}", backupPath);
        }
    }

    internal FileCacheEntity MigrateFileHashToExtension(FileCacheEntity fileCache, string ext)
    {
        try
        {
            if (!fileCache.IsCacheEntry || !CanMutateCacheFilePath(fileCache.ResolvedFilepath))
            {
                _logger.LogWarning("Skipping hash migration for unmanaged file path {path}", fileCache.ResolvedFilepath);
                return fileCache;
            }

            var extensionPath = fileCache.ResolvedFilepath.ToUpper(CultureInfo.InvariantCulture) + "." + ext;
            if (!CanMutateCacheFilePath(extensionPath))
            {
                _logger.LogWarning("Skipping hash migration for unmanaged destination path {path}", extensionPath);
                return fileCache;
            }

            lock (_mutationSync)
            {
                RemoveHashedFileInternal(fileCache.Hash, fileCache.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
                File.Move(fileCache.ResolvedFilepath, extensionPath, overwrite: true);
                var newHashedEntity = new FileCacheEntity(fileCache.Hash, fileCache.PrefixedFilePath + "." + ext, DateTime.UtcNow.Ticks, contentHash: fileCache.ContentHash);
                newHashedEntity.SetResolvedFilePath(extensionPath);
                AddHashedFileInternal(newHashedEntity, persistMutation: true);
                return newHashedEntity;
            }
        }
        catch (Exception ex)
        {
            lock (_mutationSync)
            {
                AddHashedFileInternal(fileCache, persistMutation: false);
            }
            _logger.LogWarning(ex, "Failed to migrate entity {entity}", fileCache.PrefixedFilePath);
            return fileCache;
        }
    }

    private void RemoveDerivedCacheFiles(string hash, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return;
        }

        try
        {
            foreach (var path in TextureDownscaleService.EnumerateDownscaledCachePaths(cacheFolder, hash).ToArray())
                TryDeleteDerivedCacheFile(path, notificationBatch);
            foreach (var path in TextureDerivedCacheService.EnumerateXubc7CachePaths(cacheFolder, hash).ToArray())
                TryDeleteDerivedCacheFile(path, notificationBatch);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to enumerate derived textures for {Hash}", hash);
            ReportCacheInventoryDirty(notificationBatch);
        }

        TryDeleteDerivedCacheFile(ModelDecimationCache.GetPath(cacheFolder, hash), notificationBatch);
    }

    private void TryDeleteDerivedCacheFile(string path, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        if (!CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete derived cache file outside managed cache roots: {path}", path);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                if (notificationBatch is null)
                {
                    NotifyCachePathRemoved(path);
                }
                else
                {
                    notificationBatch.CompleteWithDirty();
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to delete derived cache file {path}", path);
            ReportCacheInventoryDirty(notificationBatch);
        }
    }

    public bool CanMutateCacheFilePath(string? path)
        => CachePathUtils.IsCacheMutationAllowed(
            path,
            _configService.Current.CacheFolder,
            _getModDirectory());

    public bool CanMutateManagedFilePath(string? path, bool allowPenumbraMutations = false)
    {
        if (CanMutateCacheFilePath(path))
        {
            return true;
        }

        if (!allowPenumbraMutations)
        {
            return false;
        }

        return CachePathUtils.TryResolveMutationPath(
            path,
            _getModDirectory(),
            out _,
            out _);
    }

    public string? ResolveMutableManagedPath(
        string hash,
        string? preferredPath,
        string extension,
        bool allowPenumbraMutations = false)
    {
        hash = NormalizeHash(hash);
        if (!TryNormalizeManagedExtension(extension, out var normalizedExtension))
        {
            return null;
        }

        if (TryUseMutableManagedCandidate(preferredPath, normalizedExtension, allowPenumbraMutations, out var resolvedPath))
        {
            SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
            return resolvedPath;
        }

        if (!string.IsNullOrWhiteSpace(hash))
        {
            var directCachePath = GetCacheFilePath(hash, normalizedExtension.TrimStart('.'));
            if (TryUseMutableManagedCandidate(directCachePath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
            {
                SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
                return resolvedPath;
            }

            if (TryGetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, out resolvedPath))
            {
                return resolvedPath;
            }

            if (_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
            {
                foreach (var cacheEntry in fileCacheEntities)
                {
                    if (!allowPenumbraMutations && !cacheEntry.IsCacheEntry)
                    {
                        continue;
                    }

                    if (TryUseMutableManagedCandidate(cacheEntry.ResolvedFilepath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
                    {
                        SetMutableManagedPathHint(hash, normalizedExtension, allowPenumbraMutations, resolvedPath);
                        return resolvedPath;
                    }
                }
            }
        }

        return null;
    }

    public string? ResolveBestCachePathByHash(string hash, string extension, bool includeDerivedCacheEntries = true)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash)
            || !TryNormalizeManagedExtension(extension, out var normalizedExtension))
        {
            return null;
        }

        var directCachePath = GetCacheFilePath(hash, normalizedExtension.TrimStart('.'));
        if (TryUseCachePathCandidate(directCachePath, normalizedExtension))
        {
            return directCachePath;
        }

        if (!_fileCacheIndex.TryGetByHash(hash, out var fileCacheEntities))
        {
            return null;
        }

        if (TryGetPreferredFileCacheHint(hash, fileCacheEntities, cacheOnly: true, out var preferredEntry)
            && TryUseResolvedCacheCandidate(preferredEntry!, normalizedExtension, includeDerivedCacheEntries, out var preferredPath))
        {
            return preferredPath;
        }

        foreach (var cacheEntry in fileCacheEntities)
        {
            if (TryUseResolvedCacheCandidate(cacheEntry, normalizedExtension, includeDerivedCacheEntries, out var resolvedPath))
            {
                return resolvedPath;
            }
        }

        return null;
    }

    private bool TryUseMutableManagedCandidate(
        string? candidatePath,
        string normalizedExtension,
        bool allowPenumbraMutations,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!PathHasManagedExtension(candidatePath, normalizedExtension)
            || string.IsNullOrWhiteSpace(candidatePath)
            || !File.Exists(candidatePath)
            || !CanMutateManagedFilePath(candidatePath, allowPenumbraMutations))
        {
            return false;
        }

        resolvedPath = candidatePath;
        return true;
    }

    private bool TryUseResolvedCacheCandidate(
        FileCacheEntity cacheEntry,
        string normalizedExtension,
        bool includeDerivedCacheEntries,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (!cacheEntry.IsCacheEntry
            || (!includeDerivedCacheEntries && IsDerivedCachePath(cacheEntry.PrefixedFilePath)))
        {
            return false;
        }

        var candidatePath = string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath)
            ? cacheEntry.PrefixedFilePath
            : cacheEntry.ResolvedFilepath;
        if (!PathHasManagedExtension(candidatePath, normalizedExtension)
            || candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var validated = GetValidatedFileCache(cacheEntry);
        if (validated == null
            || !validated.IsCacheEntry
            || (!includeDerivedCacheEntries && IsDerivedCachePath(validated.PrefixedFilePath))
            || string.IsNullOrWhiteSpace(validated.ResolvedFilepath)
            || !PathHasManagedExtension(validated.ResolvedFilepath, normalizedExtension)
            || validated.ResolvedFilepath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        resolvedPath = validated.ResolvedFilepath;
        return true;
    }

    private static bool TryUseCachePathCandidate(string? candidatePath, string normalizedExtension)
        => !string.IsNullOrWhiteSpace(candidatePath)
           && PathHasManagedExtension(candidatePath, normalizedExtension)
           && !candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase)
           && File.Exists(candidatePath);

    private bool TryGetMutableManagedPathHint(
        string hash,
        string normalizedExtension,
        bool allowPenumbraMutations,
        out string resolvedPath)
    {
        resolvedPath = string.Empty;
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_preferredMutableManagedPathsByHash.TryGetValue(hash, out var hintsByKey))
        {
            return false;
        }

        var hintKey = GetMutableManagedPathHintKey(normalizedExtension, allowPenumbraMutations);
        if (!hintsByKey.TryGetValue(hintKey, out var hintedPath))
        {
            return false;
        }

        if (!TryUseMutableManagedCandidate(hintedPath, normalizedExtension, allowPenumbraMutations, out resolvedPath))
        {
            hintsByKey.TryRemove(new KeyValuePair<string, string>(hintKey, hintedPath));

            return false;
        }

        return true;
    }

    private void SetMutableManagedPathHint(
        string hash,
        string normalizedExtension,
        bool allowPenumbraMutations,
        string resolvedPath)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(resolvedPath))
        {
            return;
        }

        var hintsByKey = _preferredMutableManagedPathsByHash.GetOrAdd(
            hash,
            static _ => new ConcurrentDictionary<string, string>(StringComparer.Ordinal));
        hintsByKey[GetMutableManagedPathHintKey(normalizedExtension, allowPenumbraMutations)] = resolvedPath;
    }

    private static string GetMutableManagedPathHintKey(string normalizedExtension, bool allowPenumbraMutations)
        => normalizedExtension.ToLowerInvariant() + "|" + (allowPenumbraMutations ? "1" : "0");

    private static bool TryNormalizeManagedExtension(string extension, out string normalizedExtension)
    {
        normalizedExtension = string.Empty;
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        normalizedExtension = extension.StartsWith('.')
            ? extension
            : "." + extension;
        return normalizedExtension.Length > 1;
    }

    private static bool PathHasManagedExtension(string? path, string extension)
        => !string.IsNullOrWhiteSpace(path)
           && path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private void AddHashedFileInternal(
        FileCacheEntity fileCache,
        bool persistMutation,
        CacheInventoryNotificationBatch? notificationBatch = null,
        bool invalidateLookupHints = true)
    {
        fileCache.Hash = NormalizeHash(fileCache.Hash);
        var normalizedContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
            ? fileCache.Hash
            : NormalizeHash(fileCache.ContentHash);
        fileCache.ContentHash = string.Equals(normalizedContentHash, fileCache.Hash, StringComparison.Ordinal)
            ? fileCache.Hash
            : normalizedContentHash;

        if (invalidateLookupHints)
        {
            InvalidatePreferredEntryHints(fileCache.Hash);
        }

        var normalizedPath = NormalizePrefixedPathKey(fileCache.PrefixedFilePath);
        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath)
            && !string.Equals(existingByPath.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
        {
            RemoveHashedFileInternal(
                existingByPath.Hash,
                existingByPath.PrefixedFilePath,
                removeDerivedFiles: true,
                persistMutation: false,
                notificationBatch);
        }

        using (LightlessProfiler.Measure(ProfileZone.FileCacheIndexUpdate))
        {
            _fileCacheIndex.Upsert(fileCache);
        }

        if (fileCache.IsCacheEntry)
        {
            if (notificationBatch is not null)
            {
                notificationBatch.CompleteWithDirty();
            }
            else
            {
                ReportCachePathAddedOrUpdated(fileCache.ResolvedFilepath);
            }
        }

        if (persistMutation)
        {
            MarkMutation(_mutationPersistenceService.AppendUpsert(fileCache));
        }
    }

    private FileCacheEntity? CreateFileCacheEntity(FileInfo fileInfo, string prefixedPath, string? hash = null, string? contentHash = null)
    {
        FileGenerationIdentity? generation = null;
        long lastModifiedTicks;
        long length;
        if (string.IsNullOrWhiteSpace(hash)
            && prefixedPath.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            if (!FileCacheHashService.TryComputeStableRawFileHash(fileInfo.FullName, PrimaryFileHashAlgorithm, out var snapshot))
            {
                _logger.LogDebug("Deferring file cache entry while Penumbra file is changing: {Path}", fileInfo.FullName);
                return null;
            }

            hash = NormalizeHash(snapshot.Hash);
            lastModifiedTicks = snapshot.LastModifiedTicks;
            length = snapshot.Length;
            generation = snapshot.Generation;
        }
        else
        {
            hash = string.IsNullOrWhiteSpace(hash)
                ? Crypto.ComputeFileHash(fileInfo.FullName, PrimaryFileHashAlgorithm)
                : NormalizeHash(hash);
            fileInfo.Refresh();
            lastModifiedTicks = fileInfo.LastWriteTimeUtc.Ticks;
            length = fileInfo.Length;
        }

        contentHash = string.IsNullOrWhiteSpace(contentHash) ? hash : NormalizeHash(contentHash);
        var entity = new FileCacheEntity(
            hash,
            prefixedPath,
            lastModifiedTicks,
            length,
            contentHash: contentHash,
            generation: generation);
        entity.MarkContentHashVerified();
        entity = ReplacePathPrefixes(entity);
        lock (_mutationSync)
        {
            AddHashedFileInternal(entity, persistMutation: true);
        }

        return entity;
    }

    private FileCacheEntity? GetValidatedFileCache(
        FileCacheEntity fileCache,
        CancellationToken cancellationToken = default)
    {
        return Validate(ReplacePathPrefixes(fileCache), cancellationToken);
    }

    private Task<FileCacheEntity?> GetValidatedFileCacheAsync(FileCacheEntity fileCache)
    {
        return Task.FromResult(Validate(ReplacePathPrefixes(fileCache)));
    }

    private FileCacheEntity ReplacePathPrefixes(FileCacheEntity fileCache)
    {
        if (fileCache.PrefixedFilePath.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedPathRoot(_getModDirectory(), PenumbraPrefix.Length);
        }
        else if (fileCache.PrefixedFilePath.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedPathRoot(_configService.Current.CacheFolder, CachePrefix.Length);
        }

        return fileCache;
    }

    private FileCacheEntity? Validate(
        FileCacheEntity fileCache,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath))
        {
            return null;
        }

        if (!fileCache.IsCacheEntry
            && !fileCache.ContentHashVerified
            && TryVerifyExternalFileGeneration(fileCache, out var verified))
        {
            return verified;
        }

        var fileInfo = new FileInfo(fileCache.ResolvedFilepath);
        if (!fileInfo.Exists)
        {
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        if (TryRemoveAscfDecodedAsWrappedLz4CacheEntry(fileCache))
        {
            return null;
        }

        if (HasFileMetadataChanged(fileCache, fileInfo))
        {
            var refreshResult = RefreshFileMetadata(fileCache);
            if (refreshResult == FileCacheRefreshResult.ContentChangedExternalEntry)
                return null;
        }

        if (!fileCache.IsCacheEntry && !fileCache.ContentHashVerified)
        {
            return VerifyExternalFileCache(fileCache, cancellationToken);
        }

        return fileCache;
    }

    private bool TryVerifyExternalFileGeneration(FileCacheEntity fileCache, out FileCacheEntity? verified)
    {
        verified = null;
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current)
                || !string.Equals(current.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (current.ContentHashVerified)
            {
                verified = current;
                return true;
            }

            if (!FileCacheHashService.TryReadFileGeneration(current.ResolvedFilepath, out var snapshot))
            {
                if (current.Generation is null
                    && FileCacheHashService.TryReadFileMetadata(current.ResolvedFilepath, out snapshot)
                    && current.TryVerifyLegacyMetadata(snapshot))
                {
                    verified = current;
                    return true;
                }

                return false;
            }

            if (current.Generation is null)
            {
                // legacy entries can adopt a generation when their persisted metadata still matches
                if (!current.TryAdoptGeneration(snapshot))
                {
                    return false;
                }

                PersistFileCacheMetadata(current);
                verified = current;
                return true;
            }

            if (current.Generation != snapshot.Identity
                || current.Size != snapshot.Length
                || current.LastModifiedTicks != snapshot.LastModifiedTicks)
            {
                return false;
            }

            current.MarkContentHashVerified();
            verified = current;
            return true;
        }
    }

    private static bool HasFileMetadataChanged(FileCacheEntity fileCache, FileInfo fileInfo)
        => fileInfo.LastWriteTimeUtc.Ticks != fileCache.LastModifiedTicks
            || fileCache.Size is { } indexedSize && fileInfo.Length != indexedSize;

    private FileCacheEntity? VerifyExternalFileCache(
        FileCacheEntity fileCache,
        CancellationToken cancellationToken)
    {
        var pathLock = GetKeyStripe(_pathLocks, fileCache.PrefixedFilePath);
        lock (pathLock)
        {
            if (!_fileCacheIndex.TryGetByPath(fileCache.PrefixedFilePath, out var current)
                || !string.Equals(current.Hash, fileCache.Hash, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (current.ContentHashVerified)
            {
                return current;
            }

            try
            {
                var algorithm = Crypto.DetectAlgo(current.EffectiveContentHash);
                if (!FileCacheHashService.TryComputeStableRawFileHash(
                        current.ResolvedFilepath,
                        algorithm,
                        out var snapshot,
                        cancellationToken))
                {
                    _logger.LogDebug("Deferring file cache verification while Penumbra file is changing: {Path}", current.ResolvedFilepath);
                    RemoveHashedFile(current.Hash, current.PrefixedFilePath, removeDerivedFiles: false);
                    return null;
                }

                if (string.Equals(snapshot.Hash, current.EffectiveContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (current.LastModifiedTicks != snapshot.LastModifiedTicks
                        || current.Size != snapshot.Length
                        || current.Generation != snapshot.Generation)
                    {
                        ApplyComputedFileMetadata(current, snapshot);
                    }
                    else
                    {
                        current.MarkContentHashVerified();
                    }

                    return current;
                }

                _logger.LogWarning(
                    "Penumbra file {Path} no longer matches cached hash {Hash}; updating its file cache entry",
                    current.ResolvedFilepath,
                    current.Hash);
                ApplyComputedFileMetadata(current, snapshot);
                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not verify Penumbra file {Path}", current.ResolvedFilepath);
                return null;
            }
        }
    }

    private bool TryRemoveAscfDecodedAsWrappedLz4CacheEntry(FileCacheEntity fileCache)
    {
        if (!fileCache.IsCacheEntry)
        {
            return false;
        }

        long actualLength;
        try
        {
            actualLength = new FileInfo(fileCache.ResolvedFilepath).Length;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inspect cache file {file}", fileCache.ResolvedFilepath);
            return false;
        }

        if (actualLength != AscfMagicAsWrappedLz4RawSize
            && fileCache.Size.GetValueOrDefault(-1) != AscfMagicAsWrappedLz4RawSize)
        {
            return false;
        }

        _logger.LogWarning(
            "Cache file {file} for {hash} is invalid because its size matches the ASCF magic value",
            fileCache.ResolvedFilepath,
            fileCache.Hash);
        TryDeleteManagedCacheArtifact(
            fileCache.ResolvedFilepath,
            "cache file with an invalid ASCF-shaped payload",
            contentHash: fileCache.EffectiveContentHash,
            beforeDelete: () =>
            {
                RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
                _sizeCache.TryRemove(NormalizeHash(fileCache.Hash), out _);
            });

        return true;
    }

    private async Task EnforceCacheLimitAsync(long maxBytes, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || maxBytes <= 0) return;

        await _evictSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(CacheFolder);

            foreach (var tmp in Directory.EnumerateFiles(CacheFolder, "*" + _compressedCacheExtension + ".tmp"))
            {
                try
                {
                    File.Delete(tmp);
                    ReportCachePathRemoved(tmp);
                }
                catch
                {
                    NotifyCacheInventoryDirty();
                }
            }

            var files = new DirectoryInfo(CacheFolder).EnumerateFiles("*" + _compressedCacheExtension, SearchOption.TopDirectoryOnly)
                .Where(fi => fi.Exists)
                .ToList();

            long total = files.Sum(f => f.Length);
            if (total <= maxBytes) return;

            foreach (var fi in files.OrderBy(fi => fi.LastWriteTimeUtc))
            {
                token.ThrowIfCancellationRequested();
                if (total <= maxBytes) break;

                var hash = Path.GetFileNameWithoutExtension(fi.Name);

                try
                {
                    var len = fi.Length;
                    if (TryDeleteManagedCacheArtifact(fi.FullName, "compressed upload cache limit entry", contentHash: hash))
                    {
                        total -= len;
                        _sizeCache.TryRemove(hash, out _);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to inspect compressed cache file {file}", fi.FullName);
                }
            }
        }
        finally
        {
            _evictSemaphore.Release();
        }
    }

    private static long GiBToBytes(double gib)
    {
        if (double.IsNaN(gib) || double.IsInfinity(gib) || gib <= 0)
            return 0;

        var bytes = gib * 1024d * 1024d * 1024d;

        if (bytes >= long.MaxValue) return long.MaxValue;

        return (long)Math.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private void CleanupOrphanCompressedCache(IEnumerable<FileInfo> rootFiles, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        foreach (var file in rootFiles)
        {
            if (!file.Name.EndsWith(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var path = file.FullName;
            var hash = Path.GetFileNameWithoutExtension(file.Name);
            if (!_fileCacheIndex.ContainsHash(hash))
            {
                TryDeleteManagedCacheArtifact(
                    path,
                    "orphan compressed cache file",
                    notificationBatch,
                    contentHash: hash);
            }
        }
    }

    private void CleanupStaleDirectDownloadArtifacts(IReadOnlyCollection<FileInfo> rootFiles, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        var filesByPath = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in rootFiles)
        {
            filesByPath.TryAdd(file.FullName, file);
        }

        foreach (var file in rootFiles)
        {
            if (!file.Name.EndsWith(".etag", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var etagPath = file.FullName;
            if (!CanMutateCacheFilePath(etagPath))
            {
                _logger.LogWarning("Refusing to delete stale download metadata outside managed cache roots: {file}", etagPath);
                continue;
            }

            var binPath = etagPath[..^".etag".Length];
            if (!binPath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)
                || !filesByPath.TryGetValue(binPath, out var binFile))
            {
                TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata", notificationBatch);
                continue;
            }

            if (ShouldPreserveBinCacheFile(binFile))
            {
                TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata for preserved payload", notificationBatch);
                continue;
            }

            TryDeleteManagedCacheArtifact(binPath, "stale direct download payload", notificationBatch);
            TryDeleteManagedCacheArtifact(etagPath, "stale direct download metadata", notificationBatch);
        }

        foreach (var file in rootFiles)
        {
            if (!file.Name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var binPath = file.FullName;
            if (filesByPath.ContainsKey(binPath + ".etag"))
            {
                continue;
            }

            if (ShouldPreserveBinCacheFile(file))
            {
                continue;
            }

            TryDeleteManagedCacheArtifact(binPath, "stale direct download payload without metadata", notificationBatch);
        }
    }

    private void CleanupDownloadArtifactDirectory()
    {
        if (string.IsNullOrWhiteSpace(CacheFolder))
            return;

        var directory = DownloadArtifactPaths.GetDirectoryPath(CacheFolder);
        try
        {
            if (!CanMutateCacheFilePath(directory))
            {
                _logger.LogWarning("Refusing to delete download artifact directory outside managed cache roots: {directory}", directory);
                return;
            }

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
                _logger.LogDebug("Deleted stale download artifact directory: {directory}", directory);
            }

            DownloadArtifactPaths.EnsureDirectory(CacheFolder);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed resetting stale download artifact directory: {directory}", directory);
        }
    }

    private void CleanupZeroByteCacheArtifacts(IEnumerable<FileInfo> rootFiles, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || !Directory.Exists(CacheFolder))
            return;

        CleanupZeroByteArtifacts(rootFiles, notificationBatch);

        var derivedDirectories = new[]
        {
            Path.Combine(CacheFolder, TextureDerivedCacheService.Xubc7FolderName),
            Path.Combine(CacheFolder, "downscaled"),
            Path.Combine(CacheFolder, ModelDecimationCache.FolderName),
        };

        foreach (var directory in derivedDirectories)
        {
            CleanupZeroByteArtifacts(GetTopLevelCacheFiles(directory), notificationBatch);
        }
    }

    private void CleanupZeroByteArtifacts(IEnumerable<FileInfo> files, CacheInventoryNotificationBatch? notificationBatch)
    {
        foreach (var fileInfo in files)
        {
            try
            {
                if (fileInfo.Length != 0)
                    continue;

                TryDeleteManagedCacheArtifact(
                    fileInfo.FullName,
                    "zero byte cache artifact",
                    notificationBatch,
                    beforeDelete: () => RemoveTrackedCacheEntryForArtifact(fileInfo, notificationBatch));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed while checking zero byte cache artifact {file}", fileInfo.FullName);
            }
        }
    }

    private FileInfo[] GetStartupCacheRootFiles()
        => GetTopLevelCacheFiles(CacheFolder);

    private FileInfo[] GetTopLevelCacheFiles(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            return [];
        }

        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("*", SearchOption.TopDirectoryOnly).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not enumerate cache directory {Path}", directory);
            return [];
        }
    }

    private void RemoveTrackedCacheEntryForArtifact(FileInfo fileInfo, CacheInventoryNotificationBatch? notificationBatch = null)
    {
        var prefixedPath = NormalizeToPrefixedPath(fileInfo.FullName);
        if (_fileCacheIndex.TryGetByPath(prefixedPath, out var entry))
        {
            lock (_mutationSync)
            {
                RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: true, persistMutation: true, notificationBatch);
            }
            return;
        }

        if (!TryGetHashFromFileName(fileInfo, out var hash))
        {
            return;
        }

        foreach (var cacheEntry in GetAllFileCachesByHash(hash, validate: false).Where(static entry => entry.IsCacheEntry))
        {
            if (!string.Equals(cacheEntry.ResolvedFilepath, fileInfo.FullName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lock (_mutationSync)
            {
                RemoveHashedFileInternal(cacheEntry.Hash, cacheEntry.PrefixedFilePath, removeDerivedFiles: true, persistMutation: true, notificationBatch);
            }
            return;
        }
    }

    private bool ShouldPreserveBinCacheFile(FileInfo file)
    {
        var binPath = file.FullName;
        var prefixedPath = NormalizeToPrefixedPath(binPath);
        if (_fileCacheIndex.ContainsPath(prefixedPath))
        {
            return true;
        }

        if (!TryGetHashFromFileName(file, out var sourceHash))
        {
            return false;
        }

        try
        {
            var contentAlgo = Crypto.DetectAlgo(sourceHash);
            var contentHash = NormalizeHash(Crypto.ComputeFileHash(file.FullName, contentAlgo));
            return string.Equals(contentHash, sourceHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to validate direct download payload while checking stale cleanup for {file}", binPath);
            return false;
        }
    }

    private bool TryDeleteManagedCacheArtifact(
        string path,
        string reason,
        CacheInventoryNotificationBatch? notificationBatch = null,
        string? contentHash = null,
        Action? beforeDelete = null,
        bool ignoreLeases = false)
    {
        if (!CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete {reason} outside managed cache roots: {file}", reason, path);
            return false;
        }

        using var deletionBatch = _cacheLeaseRegistry.BeginEvictionBatch(ignoreLeases);
        var fileNameHash = TryGetHashFromFileName(new FileInfo(path), out var normalizedFileNameHash)
            ? normalizedFileNameHash
            : null;
        var canDelete = deletionBatch.TryReserve(contentHash)
            && deletionBatch.TryReserve(fileNameHash);
        foreach (var indexedHash in GetManagedCacheHashesForPath(path))
        {
            canDelete &= deletionBatch.TryReserve(indexedHash);
        }

        if (!canDelete)
        {
            _logger.LogWarning(
                "Deferring deletion of {reason} {file} for protected cache hash(es) {hashes}",
                reason,
                path,
                string.Join(", ", deletionBatch.SkippedHashes));
            return false;
        }

        try
        {
            beforeDelete?.Invoke();

            if (File.Exists(path))
            {
                File.Delete(path);
                ReportCachePathRemoved(path, notificationBatch);
                _logger.LogDebug("Deleted {reason}: {file}", reason, path);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed deleting {reason}: {file}", reason, path);
            ReportCacheInventoryDirty(notificationBatch);
            return false;
        }
    }

    private int ReplayMutationLog(CacheInventoryNotificationBatch notificationBatch)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheMutationReplay);
        List<FileCacheMutationOperation> operations;
        try
        {
            operations = _mutationPersistenceService.ReadAll();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read file cache mutation log");
            return 0;
        }

        if (operations.Count == 0)
        {
            return 0;
        }

        var applied = 0;
        foreach (var operation in operations)
        {
            switch (operation.Type)
            {
                case FileCacheMutationType.Upsert:
                    {
                        var entity = operation.Entity;
                        if (entity is null)
                        {
                            continue;
                        }

                        var normalizedPath = NormalizePrefixedPathKey(entity.PrefixedFilePath);
                        if (_fileCacheIndex.TryGetByPath(normalizedPath, out var existingByPath))
                        {
                            RemoveHashedFileInternal(existingByPath.Hash, existingByPath.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                        }

                        AddHashedFileInternal(ReplacePathPrefixes(entity), persistMutation: false, notificationBatch, invalidateLookupHints: false);
                        applied++;
                        notificationBatch.CompleteWithDirty();
                        break;
                    }
                case FileCacheMutationType.Delete:
                    RemoveHashedFileInternal(operation.Hash, operation.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false, notificationBatch);
                    applied++;
                    notificationBatch.CompleteWithDirty();
                    break;
            }
        }

        if (applied > 0)
        {
            _logger.LogInformation("Applied {Count} file cache mutation operations", applied);
        }

        return applied;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Queueing FileCacheManager startup");
        _initializationTask ??= Task.Run(() => InitializeAsync(_startupCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await InitializeCoreAsync(cancellationToken).ConfigureAwait(false);
            _maintenanceTask = RunMaintenanceAsync(_maintenanceCts.Token);
            _initializationCompleted.TrySetResult();
            _lightlessMediator.Publish(new FileCacheInitializedMessage());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("FileCacheManager startup canceled");
            _initializationCompleted.TrySetCanceled(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "FileCacheManager startup failed");
            _initializationCompleted.TrySetException(ex);
        }
    }

    private readonly record struct FileCacheLoadResult(
        bool HasIncompatibleVersion,
        int LoadedEntries,
        int DuplicateEntries);

    private readonly record struct FileCacheSnapshotLoadResult(int LoadedEntries, int DuplicateEntries);

    private readonly record struct FileCacheLineLoadResult(bool Loaded, bool Duplicate);

    private async Task<FileCacheSnapshotLoadResult?> LoadSnapshotAsync(
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Loading file cache from {Path}", _snapshotPath);
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    _snapshotPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    64 * 1024,
                    FileOptions.SequentialScan);

                var duplicateEntries = 0;
                FileCacheIndex.LoadSession? loadSession = null;
                int totalEntries;
                try
                {
                    totalEntries = FileCacheSnapshot.Read(
                        stream,
                        expectedEntries => loadSession = _fileCacheIndex.BeginLoad(expectedEntries),
                        AddEntry,
                        cancellationToken);
                    loadSession?.Commit();
                }
                finally
                {
                    loadSession?.Dispose();
                }

                return new FileCacheSnapshotLoadResult(totalEntries - duplicateEntries, duplicateEntries);

                void AddEntry(FileCacheEntity entity)
                {
                    entity = ReplacePathPrefixes(entity);
                    if (loadSession is null || !loadSession.TryAdd(entity))
                    {
                        duplicateEntries++;
                        return;
                    }

                    if (entity.IsCacheEntry)
                    {
                        notificationBatch.CompleteWithDirty();
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "File cache snapshot {Path} is invalid", _snapshotPath);
                return null;
            }
            catch (Exception ex)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "Could not load {Path}, trying again ({Attempt}/10)", _snapshotPath, attempt);
                if (attempt < 10)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private async Task<FileCacheLoadResult?> LoadFileCacheCsvAsync(
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 10; attempt++)
        {
            try
            {
                _logger.LogInformation("Importing legacy file cache from {Path}", _legacyCsvPath);
                using var stream = OpenFileCacheCsvStream();
                return ReadFileCacheCsv(stream, notificationBatch, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _fileCacheIndex.Clear();
                _sizeCache.Clear();
                _logger.LogWarning(ex, "Could not import {Path}, trying again ({Attempt}/10)", _legacyCsvPath, attempt);
                if (attempt < 10)
                {
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return null;
    }

    private FileStream OpenFileCacheCsvStream()
        => new(
            _legacyCsvPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);

    private unsafe FileCacheLoadResult ReadFileCacheCsv(
        FileStream stream,
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        if (stream.Length == 0)
        {
            return default;
        }

        if (stream.Length > int.MaxValue)
        {
            throw new InvalidDataException($"File cache CSV is too large to load: {stream.Length} bytes");
        }

        var length = (int)stream.Length;
        var buffer = (byte*)NativeMemory.Alloc((nuint)length);
        char* characters = null;

        try
        {
            var csv = new Span<byte>(buffer, length);
            stream.ReadExactly(csv);
            var characterCount = Encoding.UTF8.GetCharCount(csv);
            characters = (char*)NativeMemory.Alloc((nuint)characterCount, (nuint)sizeof(char));

            var decodedCsv = new Span<char>(characters, characterCount);
            Encoding.UTF8.GetChars(csv, decodedCsv);
            NativeMemory.Free(buffer);
            buffer = null;
            return ReadFileCacheCsv(decodedCsv, notificationBatch, cancellationToken);
        }
        finally
        {
            NativeMemory.Free(buffer);
            NativeMemory.Free(characters);
        }
    }

    private FileCacheLoadResult ReadFileCacheCsv(
        ReadOnlySpan<char> csv,
        CacheInventoryNotificationBatch notificationBatch,
        CancellationToken cancellationToken)
    {
        if (!csv.IsEmpty && csv[0] == '\uFEFF')
        {
            csv = csv[1..];
        }

        _fileCacheIndex.PrepareForLoad(CountFileCacheLines(csv));

        if (!TryReadFileCacheLine(ref csv, out var firstLine))
        {
            return default;
        }

        var processedEntries = 0;
        var loadedEntries = 0;
        var duplicateEntries = 0;
        var header = firstLine.ToString();

        if (FileCacheCsv.IsVersionHeader(header))
        {
            if (!FileCacheCsv.TryParseVersion(header, out var version))
            {
                _logger.LogWarning("Failed to parse file cache version header \"{Header}\". Backing up existing cache.", header);
                BackupUnsupportedCache("invalid-version");
                return new FileCacheLoadResult(true, 0, 0);
            }

            if (version != FileCacheCsv.Version)
            {
                _logger.LogWarning(
                    "Unsupported file cache version {Version} detected (expected {Expected}). Backing up existing cache.",
                    version,
                    FileCacheCsv.Version);
                BackupUnsupportedCache($"v{version}");
                return new FileCacheLoadResult(true, 0, 0);
            }
        }
        else
        {
            _logger.LogInformation("Importing legacy file cache without a version header");
            AccumulateLoadResult(LoadFileCacheLine(firstLine, notificationBatch));
        }

        while (TryReadFileCacheLine(ref csv, out var line))
        {
            if ((processedEntries & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            AccumulateLoadResult(LoadFileCacheLine(line, notificationBatch));
        }

        return new FileCacheLoadResult(false, loadedEntries, duplicateEntries);

        void AccumulateLoadResult(FileCacheLineLoadResult result)
        {
            processedEntries++;
            loadedEntries += result.Loaded ? 1 : 0;
            duplicateEntries += result.Duplicate ? 1 : 0;
        }
    }

    private static bool TryReadFileCacheLine(ref ReadOnlySpan<char> csv, out ReadOnlySpan<char> line)
    {
        if (csv.IsEmpty)
        {
            line = default;
            return false;
        }

        var newlineIndex = csv.IndexOf('\n');
        if (newlineIndex < 0)
        {
            line = csv;
            csv = [];
        }
        else
        {
            line = csv[..newlineIndex];
            csv = csv[(newlineIndex + 1)..];
        }

        if (!line.IsEmpty && line[^1] == '\r')
        {
            line = line[..^1];
        }

        return true;
    }

    private static int CountFileCacheLines(ReadOnlySpan<char> csv)
    {
        var count = csv.IsEmpty || csv[^1] == '\n' ? 0 : 1;
        foreach (var character in csv)
        {
            count += character == '\n' ? 1 : 0;
        }

        return count;
    }

    private FileCacheLineLoadResult LoadFileCacheLine(
        ReadOnlySpan<char> line,
        CacheInventoryNotificationBatch notificationBatch)
    {
        if (IsBlankFileCacheLine(line))
        {
            return new FileCacheLineLoadResult(false, false);
        }

        if (!FileCacheCsv.TryParseEntry(line, out var parsed, out var error))
        {
            _logger.LogWarning(
                "Failed to initialize file cache entry ({Error}), ignoring: {Entry}",
                error,
                line.ToString());
            return new FileCacheLineLoadResult(false, false);
        }

        var entity = parsed.Entity;
        if (_fileCacheIndex.ContainsPath(entity.PrefixedFilePath))
        {
            return new FileCacheLineLoadResult(false, true);
        }

        if (parsed.HasInvalidContentHash)
        {
            _logger.LogWarning(
                "Unsupported content hash length for {Path}, defaulting content hash to source hash",
                entity.PrefixedFilePath);
        }

        entity = ReplacePathPrefixes(NormalizeImportedCachePath(entity));
        if (!parsed.HasPersistedContentHash
            && IsDerivedCachePath(entity.PrefixedFilePath)
            && !string.IsNullOrWhiteSpace(entity.ResolvedFilepath)
            && File.Exists(entity.ResolvedFilepath))
        {
            try
            {
                var derivedAlgorithm = Crypto.DetectAlgo(entity.Hash);
                entity.ContentHash = NormalizeHash(Crypto.ComputeFileHash(entity.ResolvedFilepath, derivedAlgorithm));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fill content hash for {Path}; using source hash fallback", entity.ResolvedFilepath);
            }
        }

        AddHashedFileInternal(entity, persistMutation: false, notificationBatch, invalidateLookupHints: false);
        return new FileCacheLineLoadResult(true, false);
    }

    private static FileCacheEntity NormalizeImportedCachePath(FileCacheEntity entity)
    {
        if (!entity.IsCacheEntry)
        {
            return entity;
        }

        var correctedPath = CachePrefix + "\\" + entity.Hash + Path.GetExtension(entity.PrefixedFilePath);
        if (!string.Equals(entity.PrefixedFilePath, correctedPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entity.PrefixedFilePath, correctedPath, StringComparison.Ordinal))
        {
            return entity;
        }

        return new FileCacheEntity(
            entity.Hash,
            correctedPath,
            entity.LastModifiedTicks,
            entity.Size,
            entity.CompressedSize,
            entity.ContentHash);
    }

    private static bool IsBlankFileCacheLine(ReadOnlySpan<char> line)
    {
        foreach (var character in line)
        {
            if (!char.IsWhiteSpace(character))
            {
                return false;
            }
        }

        return true;
    }

    private async Task InitializeCoreAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting FileCacheManager");
        TryRestoreCheckpointBackup(_snapshotPath, SnapshotBackupPath);
        TryRestoreCheckpointBackup(_legacyCsvPath, _legacyCsvPath + ".bak");

        using var startupNotificationBatch = BeginCacheInventoryNotificationBatch(CacheInventoryBatchCompletion.Reset);
        var hasSnapshot = File.Exists(_snapshotPath);
        var hasLegacyCsv = File.Exists(_legacyCsvPath);

        var loadedPersistentIndex = false;
        var importedLegacyCsv = false;
        if (hasSnapshot)
        {
            var snapshotResult = await LoadSnapshotAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
            if (snapshotResult is null)
            {
                BackupUnreadableSnapshot();
                if (TryRestoreCheckpointBackup(_snapshotPath, SnapshotBackupPath))
                {
                    snapshotResult = await LoadSnapshotAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
                }
            }

            if (snapshotResult is { } loaded)
            {
                loadedPersistentIndex = true;
                _logger.LogInformation("Loaded {Count} file cache entries from {Path}", loaded.LoadedEntries, _snapshotPath);
                LogDuplicateEntries(loaded.DuplicateEntries);
                DeleteCheckpointArtifact(SnapshotBackupPath);
            }
            else if (File.Exists(_snapshotPath))
            {
                BackupUnreadableSnapshot();
            }
        }

        if (!loadedPersistentIndex && hasLegacyCsv)
        {
            var legacyResult = await LoadFileCacheCsvAsync(startupNotificationBatch, cancellationToken).ConfigureAwait(false);
            if (legacyResult is { HasIncompatibleVersion: false } loaded)
            {
                loadedPersistentIndex = true;
                importedLegacyCsv = true;
                _logger.LogInformation("Imported {Count} legacy file cache entries from {Path}", loaded.LoadedEntries, _legacyCsvPath);
                LogDuplicateEntries(loaded.DuplicateEntries);
            }
            else if (legacyResult is null)
            {
                _logger.LogWarning("Could not import file cache entries from {Path}", _legacyCsvPath);
            }
        }

        _legacyImportPending = HasUnresolvedLegacyCache(loadedPersistentIndex, hasLegacyCsv);
        if (_legacyImportPending)
        {
            _logger.LogWarning(
                "Deferring file cache mutation replay and checkpoints because the legacy cache could not be imported");
        }
        else
        {
            var replayedMutations = ReplayMutationLog(startupNotificationBatch);
            if (replayedMutations > 0)
            {
                RequestCheckpointAfterReplay();
            }

            var checkpointWritten = !importedLegacyCsv
                || await WriteCheckpointAsync(cancellationToken).ConfigureAwait(false);
            if (loadedPersistentIndex && hasLegacyCsv && checkpointWritten)
            {
                DeleteLegacyCacheFiles();
            }
        }

        var rootFiles = GetStartupCacheRootFiles();
        if (loadedPersistentIndex)
        {
            CleanupOrphanCompressedCache(rootFiles, startupNotificationBatch);
        }

        CleanupDownloadArtifactDirectory();
        CleanupStaleDirectDownloadArtifacts(rootFiles, startupNotificationBatch);
        CleanupZeroByteCacheArtifacts(rootFiles, startupNotificationBatch);

        _logger.LogInformation("Started FileCacheManager");
    }

    internal static bool HasUnresolvedLegacyCache(bool loadedPersistentIndex, bool legacyCsvExists)
        => !loadedPersistentIndex && legacyCsvExists;

    private bool TryRestoreCheckpointBackup(string path, string backupPath)
    {
        if (File.Exists(path) || !File.Exists(backupPath))
        {
            return false;
        }

        try
        {
            _logger.LogInformation("Restoring interrupted file cache checkpoint from {Path}", backupPath);
            File.Move(backupPath, path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not restore file cache checkpoint from {Path}", backupPath);
            return false;
        }
    }

    private void BackupUnreadableSnapshot()
    {
        if (!File.Exists(_snapshotPath))
        {
            return;
        }

        var backupPath = _snapshotPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(_snapshotPath, backupPath);
            _logger.LogWarning("Moved unreadable file cache snapshot to {Path}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not preserve unreadable file cache snapshot {Path}", _snapshotPath);
        }
    }

    private void DeleteLegacyCacheFiles()
    {
        foreach (var path in new[] { _legacyCsvPath, _legacyCsvPath + ".bak", _legacyCsvPath + ".tmp" })
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove imported legacy file cache {Path}", path);
            }
        }
    }

    private void LogDuplicateEntries(int duplicateEntries)
    {
        if (duplicateEntries > 0)
        {
            _logger.LogWarning("Ignored {Count} duplicate file cache entries", duplicateEntries);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await ShutdownSequence.RunAsync(
            () => ShutdownSequence.CancelAndDrainAsync(_startupCts, _initializationTask),
            () => ShutdownSequence.CancelAndDrainAsync(_maintenanceCts, _maintenanceTask),
            () =>
            {
                _lightlessMediator.UnsubscribeAll(this);
                return Task.CompletedTask;
            },
            () => IsInitialized ? TryCheckpointAsync(cancellationToken, force: true) : Task.CompletedTask,
            () => CloseCacheUsageAsync(cancellationToken),
            () =>
            {
                try
                {
                    _fileCacheIndex.Dispose();
                }
                finally
                {
                    _startupCts.Dispose();
                    _maintenanceCts.Dispose();
                }

                return Task.CompletedTask;
            }).ConfigureAwait(false);
    }
}