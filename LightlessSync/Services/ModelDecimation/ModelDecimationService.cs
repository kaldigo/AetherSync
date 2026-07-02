using LightlessSync.FileCache;
using LightlessSync.Services.GpuProcessing;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.Diagnostics;

namespace LightlessSync.Services.ModelDecimation;

public sealed class ModelDecimationService : IDisposable
{
    private const double MinTargetRatio = 0.01;
    private const double MaxTargetRatio = 0.99;

    private readonly ILogger<ModelDecimationService>   _logger;
    private readonly LightlessConfigService            _configService;
    private readonly FileCacheManager                  _fileCacheManager;
    private readonly PlayerPerformanceConfigService    _performanceConfigService;
    private readonly XivDataStorageService             _xivDataStorageService;
    private readonly XivDataAnalyzer                   _xivDataAnalyzer;
    private readonly LightlessMediator                 _mediator;
    private readonly GpuProcessingService              _gpuProcessingService;
    private readonly ModelProcessingQueue              _processingQueue;
    private readonly AssetReadinessService             _assetReadinessService;
    private readonly OptimizationQueueThresholdService _optimizationQueueThresholdService;
    private readonly AdjustableConcurrencyLimiter      _decimationLimiter;

    private readonly TaskRegistry<string> _decimationDeduplicator = new();
    private readonly ProcessedAssetPathTracker _decimatedPaths = new("decimated");
    private readonly ConcurrentDictionary<string, byte> _failedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _suppressedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _decimationRoundTripSupportByHash = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _unsafeOutputCleanupHashes = new(StringComparer.OrdinalIgnoreCase);

    public ModelDecimationService(
        ILogger<ModelDecimationService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService performanceConfigService,
        XivDataStorageService xivDataStorageService,
        XivDataAnalyzer xivDataAnalyzer,
        LightlessMediator mediator,
        GpuProcessingService gpuProcessingService,
        ModelProcessingQueue processingQueue,
        AssetReadinessService assetReadinessService,
        OptimizationQueueThresholdService optimizationQueueThresholdService)
    {
        _logger                            = logger;
        _configService                     = configService;
        _fileCacheManager                  = fileCacheManager;
        _performanceConfigService          = performanceConfigService;
        _xivDataStorageService             = xivDataStorageService;
        _xivDataAnalyzer                   = xivDataAnalyzer;
        _mediator                          = mediator;
        _gpuProcessingService              = gpuProcessingService;
        _processingQueue                   = processingQueue;
        _assetReadinessService             = assetReadinessService;
        _optimizationQueueThresholdService = optimizationQueueThresholdService;

        var thresholds = optimizationQueueThresholdService.Current;
        _decimationLimiter = new AdjustableConcurrencyLimiter(_logger, "ModelDecimation", thresholds.ModelDecimationConcurrency);
        _optimizationQueueThresholdService.ThresholdsChanged += HandleThresholdsChanged;
    }

    public void Dispose()
    {
        _optimizationQueueThresholdService.ThresholdsChanged -= HandleThresholdsChanged;
        _decimationLimiter.Dispose();
    }

    public void ScheduleDecimation(
        string hash,
        string filePath,
        string? gamePath = null,
        CancellationToken cancellationToken = default)
        => ScheduleDecimationInternal(
            hash,
            filePath,
            gamePath,
            preserveOriginal: _performanceConfigService.Current.KeepOriginalModelFiles,
            cancellationToken);

    public void ScheduleDecimationPreserveOriginal(
        string hash,
        string filePath,
        string? gamePath = null,
        CancellationToken cancellationToken = default)
        => ScheduleDecimationInternal(hash, filePath, gamePath, preserveOriginal: true, cancellationToken);

    private void ScheduleDecimationInternal(
        string hash,
        string filePath,
        string? gamePath,
        bool preserveOriginal,
        CancellationToken cancellationToken)
    {
        if (!ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "mdl"))
        {
            _logger.LogDebug("Skipping model decimation for {Hash}, source path is outside cache folder: {Path}", hash, filePath);
            return;
        }

        if (!ShouldScheduleDecimation(hash, filePath, gamePath))
        {
            return;
        }

        _decimatedPaths.TryGetLiveTrackedPath(hash, out _);

        if (_suppressedHashes.ContainsKey(hash))
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (_decimatedPaths.Contains(hash) || _failedHashes.ContainsKey(hash) || _decimationDeduplicator.TryGetExisting(hash, out _))
        {
            return;
        }

        _logger.LogDebug("Queued model decimation for {Hash}", hash);

        _decimationDeduplicator.GetOrStart(hash, () => StartScheduledDecimationAsync(
            hash,
            "Model decimation",
            "Model decimation failed for {Hash}",
            ct => DecimateInternalAsync(hash, filePath, preserveOriginal: preserveOriginal, cancellationToken: ct),
            cancellationToken,
            $"Decimate {hash}"));
    }

    public void ScheduleBatchDecimation(
        string hash,
        string filePath,
        ModelDecimationSettings settings,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldScheduleBatchDecimation(hash, filePath, settings, allowPenumbraMutation))
        {
            return;
        }

        if (_decimationDeduplicator.TryGetExisting(hash, out _))
        {
            return;
        }

        _failedHashes.TryRemove(hash, out _);
        _decimatedPaths.Remove(hash);

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        _logger.LogInformation("Queued batch model decimation for {Hash}", hash);

        _decimationDeduplicator.GetOrStart(hash, () => StartScheduledDecimationAsync(
            hash,
            "Batch model decimation",
            "Batch model decimation failed for {Hash}",
            ct => DecimateInternalAsync(
                hash,
                filePath,
                settings,
                allowExisting: false,
                preserveOriginal: false,
                destinationOverride: filePath,
                registerDecimatedPath: false,
                allowPenumbraMutation: allowPenumbraMutation,
                cancellationToken: ct),
            cancellationToken,
            $"BatchDecimate {hash}"));
    }

    private async Task StartScheduledDecimationAsync(
        string hash,
        string waitLabel,
        string failureMessage,
        Func<CancellationToken, Task> work,
        CancellationToken token,
        string queueLabel)
    {
        token.ThrowIfCancellationRequested();
        var readinessResult = await _assetReadinessService.WaitForReadyAsync(hash, "mdl", token).ConfigureAwait(false);
        if (!readinessResult)
        {
            _logger.LogDebug("{WaitLabel} readiness completed with failed ownership for {Hash}; continuing with current file state.", waitLabel, hash);
        }

        await _processingQueue.Enqueue(
            queuedToken => ExecuteScheduledDecimationAsync(hash, waitLabel, failureMessage, work, queuedToken),
            token,
            queueLabel).ConfigureAwait(false);
    }

    private async Task ExecuteScheduledDecimationAsync(
        string hash,
        string waitLabel,
        string failureMessage,
        Func<CancellationToken, Task> work,
        CancellationToken token)
    {
        _logger.LogDebug("{WaitLabel} semaphore wait START for {Hash}", waitLabel, hash);
        var waitStopwatch = Stopwatch.StartNew();
        await using var decimationLease = await _decimationLimiter.AcquireAsync(token).ConfigureAwait(false);
        waitStopwatch.Stop();
        _logger.LogDebug(
            "{WaitLabel} semaphore wait END for {Hash} after {WaitMs:0.###}ms",
            waitLabel,
            hash,
            waitStopwatch.Elapsed.TotalMilliseconds);
        try
        {
            token.ThrowIfCancellationRequested();
            await using var mutationLease = await _assetReadinessService
                .AcquireMutationLeaseAsync(hash, "mdl", token)
                .ConfigureAwait(false);
            await work(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _failedHashes[hash] = 1;
            _logger.LogWarning(ex, failureMessage, hash);
        }
    }

    public bool ShouldScheduleDecimation(string hash, string filePath, string? gamePath = null)
    {
        var threshold = Math.Max(0, _performanceConfigService.Current.ModelDecimationTriangleThreshold);
        return IsDecimationEnabled()
            && ManagedAssetPathUtils.IsCacheManagedAssetPath(filePath, _configService.Current.CacheFolder, "mdl")
            && IsDecimationAllowed(gamePath)
            && CanUseDecimationSource(hash, filePath)
            && !ShouldSkipByTriangleCache(hash, threshold);
    }

    public void SetDecimationSuppressed(IEnumerable<string> hashes, bool suppressed)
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

        if (!IsDecimationEnabled())
        {
            return originalPath;
        }

        if (!CanUseDecimationSource(hash, originalPath))
        {
            ClearUnsafeDecimatedModel(hash);
            return originalPath;
        }

        return _decimatedPaths.GetPreferredPath(hash, originalPath, () => GetExistingDecimatedPath(hash));
    }

    public string GetPreferredPath(string hash, string originalPath, string? gamePath)
    {
        if (!IsDecimationAllowed(gamePath))
        {
            return originalPath;
        }

        return GetPreferredPath(hash, originalPath);
    }

    public bool IsDecimationAllowedForPath(string? gamePath)
        => IsDecimationAllowed(gamePath);

    public bool TryClearDecimatedModel(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        _failedHashes.TryRemove(hash, out _);
        return _decimatedPaths.TryClear(hash, deleteFile, TryDelete, () => GetExistingDecimatedPath(hash));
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

            if (_decimationDeduplicator.TryGetExisting(hash, out var job))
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

    public bool HasFailed(string hash)
        => !string.IsNullOrWhiteSpace(hash) && _failedHashes.ContainsKey(hash);

    private bool CanUseDecimationSource(string hash, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return MdlDecimator.SupportsDecimationRoundTrip(sourcePath, _logger);
        }

        if (_decimationRoundTripSupportByHash.TryGetValue(hash, out var supported))
        {
            return supported;
        }

        supported = MdlDecimator.SupportsDecimationRoundTrip(sourcePath, _logger);
        _decimationRoundTripSupportByHash[hash] = supported;
        if (!supported)
        {
            _logger.LogDebug("Skipping model decimation for {Hash}; source model uses neck morph data not preserved by the current writer.", hash);
        }

        return supported;
    }

    private void ClearUnsafeDecimatedModel(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || !_unsafeOutputCleanupHashes.TryAdd(hash, 1))
        {
            return;
        }

        TryClearDecimatedModel(hash);
    }

    private void HandleThresholdsChanged(OptimizationQueueThresholds thresholds)
        => _decimationLimiter.UpdateLimit(thresholds.ModelDecimationConcurrency);

    private async Task DecimateInternalAsync(
        string hash,
        string sourcePath,
        bool preserveOriginal,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!TryGetDecimationSettings(out var settings))
        {
            _logger.LogDebug("Model decimation disabled or invalid settings for {Hash}", hash);
            return;
        }

        await DecimateInternalAsync(
                hash,
                sourcePath,
                settings,
                allowExisting: true,
                preserveOriginal: preserveOriginal,
                allowPenumbraMutation: allowPenumbraMutation,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task DecimateInternalAsync(
        string hash,
        string sourcePath,
        ModelDecimationSettings settings,
        bool allowExisting,
        bool preserveOriginal,
        string? destinationOverride = null,
        bool registerDecimatedPath = true,
        bool allowPenumbraMutation = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mutableSourcePath = await ManagedAssetPathUtils.ResolveMutableManagedPathAsync(
                _fileCacheManager,
                hash,
                sourcePath,
                "mdl",
                cancellationToken,
                allowPenumbraMutation: allowPenumbraMutation,
                attempts: 1)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(mutableSourcePath))
        {
            if (!File.Exists(sourcePath))
            {
                _failedHashes[hash] = 1;
                _logger.LogWarning("Cannot decimate model {Hash}; source path missing: {Path}", hash, sourcePath);
                return;
            }

            _logger.LogDebug("Skipping model decimation for {Hash}; no mutable cache path resolved from: {Path}", hash, sourcePath);
            return;
        }

        sourcePath = mutableSourcePath;

        if (!File.Exists(sourcePath))
        {
            _failedHashes[hash] = 1;
            _logger.LogWarning("Cannot decimate model {Hash}; source path missing: {Path}", hash, sourcePath);
            return;
        }

        if (!TryNormalizeSettings(settings, out var normalized))
        {
            _logger.LogDebug("Model decimation skipped for {Hash}; invalid settings.", hash);
            return;
        }

        _logger.LogDebug(
            "Starting model decimation for {Hash} (threshold {Threshold}, ratio {Ratio:0.##}, avoid body intersection {AvoidBodyIntersection})",
            hash,
            normalized.TriangleThreshold,
            normalized.TargetRatio,
            normalized.AvoidBodyIntersection);

        var destination = destinationOverride ?? Path.Combine(GetDecimatedDirectory(), $"{hash}.mdl");
        var inPlace = string.Equals(destination, sourcePath, StringComparison.OrdinalIgnoreCase);
        if (!inPlace && File.Exists(destination))
        {
            if (allowExisting)
            {
                if (registerDecimatedPath)
                {
                    RegisterDecimatedModel(hash, sourcePath, destination, preserveOriginal);
                }
                return;
            }

            TryDelete(destination);
        }

        cancellationToken.ThrowIfCancellationRequested();

        var performanceConfig = _performanceConfigService.Current;
        var enableGpuAssist = performanceConfig.EnableGpuModelProcessing;
        if (!await MdlDecimator.TryDecimateAsync(
                sourcePath,
                destination,
                normalized,
                _logger,
                _gpuProcessingService,
                enableGpuAssist,
                cancellationToken).ConfigureAwait(false))
        {
            _failedHashes[hash] = 1;
            _logger.LogDebug("Model decimation skipped for {Hash}", hash);
            return;
        }

        if (registerDecimatedPath)
        {
            RegisterDecimatedModel(hash, sourcePath, destination, preserveOriginal);
        }
        _logger.LogDebug("Decimated model {Hash} -> {Path}", hash, destination);
        _mediator.Publish(new ModelDecimationCompletedMessage(hash, sourcePath));
        return;
    }

    private void RegisterDecimatedModel(string hash, string sourcePath, string destination, bool preserveOriginal)
    {
        _decimatedPaths.Track(hash, destination);
        _fileCacheManager.ReportCachePathAddedOrUpdated(destination);
        CaptureOriginalTriangleCount(hash, sourcePath);

        if (preserveOriginal)
        {
            return;
        }

        var performanceConfig = _performanceConfigService.Current;
        if (performanceConfig.KeepOriginalModelFiles)
        {
            return;
        }

        if (string.Equals(sourcePath, destination, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!TryReplaceCacheEntryWithDecimated(hash, sourcePath, destination))
        {
            return;
        }

        TryDelete(sourcePath);
    }

    private bool TryReplaceCacheEntryWithDecimated(string hash, string sourcePath, string destination)
    {
        try
        {
            var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
            if (cacheEntry is null || !cacheEntry.IsCacheEntry)
            {
                return File.Exists(sourcePath) ? false : true;
            }

            var cacheFolder = _configService.Current.CacheFolder;
            if (string.IsNullOrEmpty(cacheFolder))
            {
                return false;
            }

            if (!destination.StartsWith(cacheFolder, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var info = new FileInfo(destination);
            if (!info.Exists)
            {
                return false;
            }

            var originalSize = cacheEntry.Size.GetValueOrDefault();
            if (originalSize <= 0 && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                originalSize = new FileInfo(sourcePath).Length;
            }

            if (originalSize <= 0)
            {
                originalSize = info.Length;
            }

            var relative = Path.GetRelativePath(cacheFolder, destination)
                .Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            var sanitizedRelative = relative.TrimStart(Path.DirectorySeparatorChar);
            var prefixed = Path.Combine(FileCacheManager.CachePrefix, sanitizedRelative);

            var replacement = new FileCacheEntity(
                hash,
                prefixed,
                info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                originalSize,
                cacheEntry.CompressedSize,
                contentHash: Crypto.ComputeFileHash(destination, Crypto.DetectAlgo(hash)));
            replacement.SetResolvedFilePath(destination);

            if (!string.Equals(cacheEntry.PrefixedFilePath, prefixed, StringComparison.OrdinalIgnoreCase))
            {
                _fileCacheManager.RemoveHashedFile(cacheEntry.Hash, cacheEntry.PrefixedFilePath, removeDerivedFiles: false);
            }

            _fileCacheManager.RefreshFileMetadata(replacement, computeProperties: false);
            _fileCacheManager.UpdateSizeInfo(hash, original: originalSize);
            _fileCacheManager.RequestCsvCheckpoint();

            _logger.LogTrace("Replaced cache entry for model {Hash} to decimated path {Path}", hash, destination);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to replace cache entry for model {Hash}", hash);
            _fileCacheManager.ReportCacheInventoryDirty();
            return false;
        }
    }

    private bool IsDecimationEnabled()
        => _performanceConfigService.Current.EnableModelDecimation;

    private void CaptureOriginalTriangleCount(string hash, string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(hash)
            || string.IsNullOrWhiteSpace(sourcePath)
            || !sourcePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(sourcePath))
        {
            return;
        }

        try
        {
            _xivDataAnalyzer.RefreshTrianglesForPath(hash, sourcePath);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to capture original triangle count for {Hash}", hash);
        }
    }

    private bool ShouldSkipByTriangleCache(string hash, int triangleThreshold)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return false;
        }

        if (!_xivDataStorageService.Current.TriangleDictionary.TryGetValue(hash, out var cachedTris) || cachedTris <= 0)
        {
            return false;
        }

        var threshold = Math.Max(0, triangleThreshold);
        return threshold > 0 && cachedTris < threshold;
    }

    private bool IsDecimationAllowed(string? gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
        {
            return true;
        }

        var normalized = ModelDecimationFilters.NormalizePath(gamePath);
        if (ModelDecimationFilters.IsHairPath(normalized))
        {
            return false;
        }

        if (ModelDecimationFilters.IsClothingPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowClothing;
        }

        if (ModelDecimationFilters.IsAccessoryPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowAccessories;
        }

        if (ModelDecimationFilters.IsBodyPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowBody;
        }

        if (ModelDecimationFilters.IsFaceHeadPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowFaceHead;
        }

        if (ModelDecimationFilters.IsTailOrEarPath(normalized))
        {
            return _performanceConfigService.Current.ModelDecimationAllowTail;
        }

        return true;
    }

    private bool TryGetDecimationSettings(out ModelDecimationSettings settings)
    {
        settings = new ModelDecimationSettings(
            ModelDecimationDefaults.TriangleThreshold,
            ModelDecimationDefaults.TargetRatio,
            ModelDecimationDefaults.AvoidBodyIntersection,
            new ModelDecimationAdvancedSettings());

        var config = _performanceConfigService.Current;
        if (!config.EnableModelDecimation)
        {
            return false;
        }

        var advanced = NormalizeAdvancedSettings(config.ModelDecimationAdvanced);
        settings = new ModelDecimationSettings(
            Math.Max(0, config.ModelDecimationTriangleThreshold),
            config.ModelDecimationTargetRatio,
            config.ModelDecimationAvoidBodyIntersection,
            advanced);

        return TryNormalizeSettings(settings, out settings);
    }

    private static bool TryNormalizeSettings(ModelDecimationSettings settings, out ModelDecimationSettings normalized)
    {
        var ratio = settings.TargetRatio;
        if (double.IsNaN(ratio) || double.IsInfinity(ratio))
        {
            normalized = default;
            return false;
        }

        ratio = Math.Clamp(ratio, MinTargetRatio, MaxTargetRatio);
        var advanced = NormalizeAdvancedSettings(settings.Advanced);
        normalized = new ModelDecimationSettings(
            Math.Max(0, settings.TriangleThreshold),
            ratio,
            settings.AvoidBodyIntersection,
            advanced);
        return true;
    }

    private static ModelDecimationAdvancedSettings NormalizeAdvancedSettings(ModelDecimationAdvancedSettings? settings)
    {
        var source = settings ?? new ModelDecimationAdvancedSettings();
        return new ModelDecimationAdvancedSettings
        {
            MinComponentTriangles = Math.Clamp(source.MinComponentTriangles, 0, 1000),
            MaxCollapseEdgeLengthFactor = ClampFloat(source.MaxCollapseEdgeLengthFactor, 0.1f, 10f, ModelDecimationAdvancedSettings.DefaultMaxCollapseEdgeLengthFactor),
            NormalSimilarityThresholdDegrees = ClampFloat(source.NormalSimilarityThresholdDegrees, 0f, 180f, ModelDecimationAdvancedSettings.DefaultNormalSimilarityThresholdDegrees),
            BoneWeightSimilarityThreshold = ClampFloat(source.BoneWeightSimilarityThreshold, 0f, 1f, ModelDecimationAdvancedSettings.DefaultBoneWeightSimilarityThreshold),
            UvSimilarityThreshold = ClampFloat(source.UvSimilarityThreshold, 0f, 1f, ModelDecimationAdvancedSettings.DefaultUvSimilarityThreshold),
            UvSeamAngleCos = ClampFloat(source.UvSeamAngleCos, -1f, 1f, ModelDecimationAdvancedSettings.DefaultUvSeamAngleCos),
            BlockUvSeamVertices = source.BlockUvSeamVertices,
            AllowBoundaryCollapses = source.AllowBoundaryCollapses,
            BodyCollisionDistanceFactor = ClampFloat(source.BodyCollisionDistanceFactor, 0f, 10f, ModelDecimationAdvancedSettings.DefaultBodyCollisionDistanceFactor),
            BodyCollisionNoOpDistanceFactor = ClampFloat(source.BodyCollisionNoOpDistanceFactor, 0f, 10f, ModelDecimationAdvancedSettings.DefaultBodyCollisionNoOpDistanceFactor),
            BodyCollisionAdaptiveRelaxFactor = ClampFloat(source.BodyCollisionAdaptiveRelaxFactor, 0f, 10f, ModelDecimationAdvancedSettings.DefaultBodyCollisionAdaptiveRelaxFactor),
            BodyCollisionAdaptiveNearRatio = ClampFloat(source.BodyCollisionAdaptiveNearRatio, 0f, 1f, ModelDecimationAdvancedSettings.DefaultBodyCollisionAdaptiveNearRatio),
            BodyCollisionAdaptiveUvThreshold = ClampFloat(source.BodyCollisionAdaptiveUvThreshold, 0f, 1f, ModelDecimationAdvancedSettings.DefaultBodyCollisionAdaptiveUvThreshold),
            BodyCollisionNoOpUvSeamAngleCos = ClampFloat(source.BodyCollisionNoOpUvSeamAngleCos, -1f, 1f, ModelDecimationAdvancedSettings.DefaultBodyCollisionNoOpUvSeamAngleCos),
            BodyCollisionProtectionFactor = ClampFloat(source.BodyCollisionProtectionFactor, 0f, 10f, ModelDecimationAdvancedSettings.DefaultBodyCollisionProtectionFactor),
            BodyProxyTargetRatioMin = ClampFloat(source.BodyProxyTargetRatioMin, 0f, 1f, ModelDecimationAdvancedSettings.DefaultBodyProxyTargetRatioMin),
            BodyCollisionProxyInflate = ClampFloat(source.BodyCollisionProxyInflate, 0f, 0.1f, ModelDecimationAdvancedSettings.DefaultBodyCollisionProxyInflate),
            BodyCollisionPenetrationFactor = ClampFloat(source.BodyCollisionPenetrationFactor, 0f, 1f, ModelDecimationAdvancedSettings.DefaultBodyCollisionPenetrationFactor),
            MinBodyCollisionDistance = ClampFloat(source.MinBodyCollisionDistance, 1e-6f, 1f, ModelDecimationAdvancedSettings.DefaultMinBodyCollisionDistance),
            MinBodyCollisionCellSize = ClampFloat(source.MinBodyCollisionCellSize, 1e-6f, 1f, ModelDecimationAdvancedSettings.DefaultMinBodyCollisionCellSize),
            EnableOutputOptimization = source.EnableOutputOptimization,
        };
    }

    private static float ClampFloat(float value, float min, float max, float fallback)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            return fallback;
        }

        return Math.Clamp(value, min, max);
    }

    private bool ShouldScheduleBatchDecimation(string hash, string filePath, ModelDecimationSettings settings, bool allowPenumbraMutation)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !filePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!_fileCacheManager.CanMutateManagedFilePath(filePath, allowPenumbraMutation))
        {
            return false;
        }

        return CanUseDecimationSource(hash, filePath)
            && TryNormalizeSettings(settings, out _);
    }

    private string? GetExistingDecimatedPath(string hash)
    {
        var candidate = Path.Combine(GetDecimatedDirectory(), $"{hash}.mdl");
        return File.Exists(candidate) ? candidate : null;
    }

    private string GetDecimatedDirectory()
    {
        var directory = Path.Combine(_configService.Current.CacheFolder, "decimated");
        if (!Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to create decimated directory {Directory}", directory);
            }
        }

        return directory;
    }

    private void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        if (!_fileCacheManager.CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete model file outside managed cache roots: {Path}", path);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                _fileCacheManager.ReportCachePathRemoved(path);
            }
        }
        catch
        {
            _fileCacheManager.ReportCacheInventoryDirty();
        }
    }
}
