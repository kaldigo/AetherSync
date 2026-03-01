using System.Collections.Concurrent;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private const int DefaultTargetMaxDimension = 2048;
    private const int MaxSupportedTargetDimension = 8192;
    private const int BlockMultiple = 4;

    private readonly ILogger<TextureDownscaleService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly TextureCompressionService _textureCompressionService;
    private readonly TextureProcessingQueue _processingQueue;
    private readonly AssetReadinessService _assetReadinessService;

    private readonly TaskRegistry<string> _downscaleDeduplicator = new();
    private readonly ProcessedAssetPathTracker _downscaledPaths = new("downscaled");
    private readonly ConcurrentDictionary<string, byte> _suppressedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _downscaleSemaphore;
    private readonly SemaphoreSlim _compressionSemaphore;

    public TextureDownscaleService(
        ILogger<TextureDownscaleService> logger,
        LightlessConfigService configService,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        FileCacheManager fileCacheManager,
        TextureCompressionService textureCompressionService,
        TextureProcessingQueue processingQueue,
        AssetReadinessService assetReadinessService,
        OptimizationQueueThresholdService optimizationQueueThresholdService)
    {
        _logger = logger;
        _configService = configService;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _fileCacheManager = fileCacheManager;
        _textureCompressionService = textureCompressionService;
        _processingQueue = processingQueue;
        _assetReadinessService = assetReadinessService;

        var thresholds = optimizationQueueThresholdService.Current;
        _downscaleSemaphore = new SemaphoreSlim(thresholds.TextureDownscaleConcurrency, thresholds.TextureDownscaleConcurrency);
        _compressionSemaphore = new SemaphoreSlim(thresholds.TextureCompressionConcurrency, thresholds.TextureCompressionConcurrency);
    }

    public void ScheduleDownscale(
        string hash,
        string filePath,
        TextureMapKind mapKind,
        CancellationToken cancellationToken = default)
        => ScheduleDownscale(
            hash,
            filePath,
            () => mapKind,
            preserveOriginal: _playerPerformanceConfigService.Current.KeepOriginalTextureFiles,
            cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        Func<TextureMapKind> mapKindFactory,
        CancellationToken cancellationToken = default)
        => ScheduleDownscale(
            hash,
            filePath,
            mapKindFactory,
            preserveOriginal: _playerPerformanceConfigService.Current.KeepOriginalTextureFiles,
            cancellationToken);

    public void ScheduleDownscale(
        string hash,
        string filePath,
        Func<TextureMapKind> mapKindFactory,
        bool preserveOriginal,
        CancellationToken cancellationToken = default)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "tex"))
        {
            _logger.LogDebug("Skipping downscale for {Hash}; source path is outside cache folder: {Path}", hash, filePath);
            return;
        }

        if (_suppressedHashes.ContainsKey(hash) || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (_downscaleDeduplicator.TryGetExisting(hash, out _))
        {
            return;
        }

        _downscaleDeduplicator.GetOrStart(hash, () => _processingQueue.Enqueue(async token =>
        {
            token.ThrowIfCancellationRequested();

            TextureMapKind mapKind;
            try
            {
                mapKind = mapKindFactory();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to determine texture map kind for {Hash}; skipping downscale", hash);
                return;
            }

            await DownscaleInternalAsync(hash, filePath, mapKind, preserveOriginal, token).ConfigureAwait(false);
        }, cancellationToken, $"Downscale {hash}"));
    }

    public bool ShouldScheduleDownscale(string filePath)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "tex"))
        {
            return false;
        }

        var performanceConfig = _playerPerformanceConfigService.Current;
        return performanceConfig.EnableNonIndexTextureMipTrim
            || performanceConfig.EnableIndexTextureDownscale
            || performanceConfig.EnableUncompressedTextureCompression;
    }

    private bool TryResolveLiveSourcePath(string hash, string sourcePath, out string resolvedPath)
    {
        resolvedPath = sourcePath;

        var sourceLooksDownscaled = IsManagedDownscaledPath(sourcePath);
        if (!string.IsNullOrWhiteSpace(hash)
            && (sourceLooksDownscaled || string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            && TryResolveActualTextureSourcePath(hash, out var actualSourcePath))
        {
            resolvedPath = actualSourcePath;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(hash)
            && _downscaledPaths.TryGetLiveTrackedPath(hash, out var trackedPath))
        {
            resolvedPath = trackedPath;
            return true;
        }

        if (!string.IsNullOrWhiteSpace(hash))
        {
            var existingDownscaled = GetExistingDownscaledPath(hash);
            if (!string.IsNullOrEmpty(existingDownscaled))
            {
                _downscaledPaths.Track(hash, existingDownscaled);
                resolvedPath = existingDownscaled;
                return true;
            }
        }

        var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (cacheEntry is null
            || !cacheEntry.IsCacheEntry
            || string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath)
            || !CachePathUtils.IsCacheManagedPath(cacheEntry.ResolvedFilepath, _configService.Current.CacheFolder)
            || !File.Exists(cacheEntry.ResolvedFilepath))
        {
            resolvedPath = sourcePath;
            return false;
        }

        resolvedPath = cacheEntry.ResolvedFilepath;
        return true;
    }

    private bool TryResolveActualTextureSourcePath(string hash, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var actualPath = _fileCacheManager.GetCacheFilePath(hash, "tex");
        if (!string.IsNullOrWhiteSpace(actualPath)
            && File.Exists(actualPath)
            && !actualPath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            path = actualPath;
            return true;
        }

        foreach (var cacheEntry in _fileCacheManager.GetAllFileCachesByHash(hash))
        {
            var candidatePath = cacheEntry.ResolvedFilepath;
            if (string.IsNullOrWhiteSpace(candidatePath)
                || !cacheEntry.IsCacheEntry
                || !File.Exists(candidatePath))
            {
                continue;
            }

            if (!candidatePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                || candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase)
                || IsManagedDownscaledPath(candidatePath))
            {
                continue;
            }

            path = candidatePath;
            return true;
        }

        return false;
    }

    private static bool IsManagedDownscaledPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.Contains($"{Path.DirectorySeparatorChar}downscaled{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);
    }

    public void SetDownscaleSuppressed(IEnumerable<string> hashes, bool suppressed)
    {
        if (hashes is null)
        {
            return;
        }

        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash))
            {
                continue;
            }

            if (suppressed)
            {
                _suppressedHashes[hash] = 1;
            }
            else
            {
                _suppressedHashes.TryRemove(hash, out _);
            }
        }
    }

    public string GetPreferredPath(string hash, string originalPath)
    {
        // force original path when pair requested original assets
        if (_suppressedHashes.ContainsKey(hash))
        {
            return originalPath;
        }

        return _downscaledPaths.GetPreferredPath(hash, originalPath, () => GetExistingDownscaledPath(hash));
    }

    public bool TryClearDownscaledTexture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _downscaledPaths.TryClear(hash, deleteFile, TryDelete, () => GetExistingDownscaledPath(hash));
    }

    public Task WaitForPendingJobsAsync(IEnumerable<string>? hashes, CancellationToken token)
    {
        if (hashes is null)
        {
            return Task.CompletedTask;
        }

        var pending = new List<Task>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hash in hashes)
        {
            if (string.IsNullOrEmpty(hash) || !seen.Add(hash))
            {
                continue;
            }

            if (_downscaleDeduplicator.TryGetExisting(hash, out var job))
            {
                pending.Add(job);
            }
        }

        if (pending.Count == 0)
        {
            return Task.CompletedTask;
        }

        return Task.WhenAll(pending).WaitAsync(token);
    }
}
