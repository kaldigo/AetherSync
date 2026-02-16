using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace LightlessSync.Services;

public sealed class PairOptimizationService : IDisposable
{
    private static readonly TimeSpan OptimizationWaitTimeout = TimeSpan.FromMinutes(2);
    private const int OptimizationQueueCapacity = 256;
    private const int OptimizationWorkerCount = 2;

    private readonly ILogger<PairOptimizationService> _logger;
    private readonly FileCacheManager _fileCacheManager;
    private readonly PlayerPerformanceConfigService _performanceConfigService;
    private readonly LightlessConfigService _configService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly TextureMetadataHelper _textureMetadataHelper;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairLedger _pairLedger;
    private readonly Channel<PairUniqueIdentifier> _optimizationQueue;
    private readonly ConcurrentDictionary<PairUniqueIdentifier, PairOptimizationAccumulator> _pendingOptimizationWork = new();
    private readonly CancellationTokenSource _optimizationQueueCts = new();
    private readonly Task[] _optimizationWorkers;
    private int _disposeState;

    public PairOptimizationService(
        ILogger<PairOptimizationService> logger,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService performanceConfigService,
        LightlessConfigService configService,
        TextureDownscaleService textureDownscaleService,
        TextureMetadataHelper textureMetadataHelper,
        ModelDecimationService modelDecimationService,
        PairLedger pairLedger)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        _performanceConfigService = performanceConfigService;
        _configService = configService;
        _textureDownscaleService = textureDownscaleService;
        _textureMetadataHelper = textureMetadataHelper;
        _modelDecimationService = modelDecimationService;
        _pairLedger = pairLedger;

        _optimizationQueue = Channel.CreateBounded<PairUniqueIdentifier>(new BoundedChannelOptions(OptimizationQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _optimizationWorkers = new Task[OptimizationWorkerCount];
        for (var i = 0; i < _optimizationWorkers.Length; i++)
        {
            _optimizationWorkers[i] = Task.Run(() => ProcessOptimizationQueueAsync(_optimizationQueueCts.Token));
        }
    }

    public static bool IsTextureOptimizationEnabled(PlayerPerformanceConfig config)
        => config.EnableIndexTextureDownscale
           || config.EnableNonIndexTextureMipTrim
           || config.EnableUncompressedTextureCompression;

    public void StartPairAssetReprocess(
        PairUniqueIdentifier pairIdent,
        CharacterData data,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        if (data is null)
        {
            return;
        }

        var textureTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modelTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectPairAssetTargets(data, textureTargets, modelTargets);

        var performanceConfig = _performanceConfigService.Current;
        var scheduledTextureHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scheduledModelHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (textureOptimizationsEnabled)
        {
            _textureDownscaleService.SetDownscaleSuppressed(textureTargets.Keys, suppressed: false);
            foreach (var (hash, gamePath) in textureTargets)
            {
                if (!TryGetCachedFilePath(hash, out var sourcePath))
                {
                    continue;
                }

                if (performanceConfig.KeepOriginalTextureFiles && HasOriginalCacheFile(hash, "tex"))
                {
                    _textureDownscaleService.TryClearDownscaledTexture(hash, deleteFile: true);
                }

                if (!_textureDownscaleService.ShouldScheduleDownscale(sourcePath))
                {
                    continue;
                }

                var mapKind = _textureMetadataHelper.DetermineMapKind(gamePath, sourcePath);
                _textureDownscaleService.ScheduleDownscale(
                    hash,
                    sourcePath,
                    () => mapKind,
                    preserveOriginal: true,
                    cancellationToken: _optimizationQueueCts.Token);
                scheduledTextureHashes.Add(hash);
            }
        }

        if (modelOptimizationsEnabled)
        {
            _modelDecimationService.SetDecimationSuppressed(modelTargets.Keys, suppressed: false);
            foreach (var (hash, gamePath) in modelTargets)
            {
                if (!TryGetCachedFilePath(hash, out var sourcePath))
                {
                    continue;
                }

                if (performanceConfig.KeepOriginalModelFiles && HasOriginalCacheFile(hash, "mdl"))
                {
                    _modelDecimationService.TryClearDecimatedModel(hash, deleteFile: true);
                }

                _modelDecimationService.ScheduleDecimationPreserveOriginal(hash, sourcePath, gamePath, _optimizationQueueCts.Token);
                scheduledModelHashes.Add(hash);
            }
        }

        if (scheduledTextureHashes.Count == 0 && scheduledModelHashes.Count == 0)
        {
            return;
        }

        EnqueueOptimizationWork(new PairOptimizationWorkItem(
            pairIdent,
            scheduledTextureHashes.ToList(),
            scheduledModelHashes.ToList()));
    }

    private void EnqueueOptimizationWork(PairOptimizationWorkItem workItem)
    {
        if (Volatile.Read(ref _disposeState) != 0)
        {
            return;
        }

        var accumulator = _pendingOptimizationWork.GetOrAdd(workItem.PairIdent, _ => new PairOptimizationAccumulator());
        bool shouldQueue;
        lock (accumulator.SyncRoot)
        {
            accumulator.TextureHashes.UnionWith(workItem.TextureHashes);
            accumulator.ModelHashes.UnionWith(workItem.ModelHashes);

            shouldQueue = !accumulator.IsQueued && !accumulator.IsProcessing;
            if (shouldQueue)
            {
                accumulator.IsQueued = true;
            }
        }

        if (!shouldQueue)
        {
            return;
        }

        if (_optimizationQueue.Writer.TryWrite(workItem.PairIdent))
        {
            return;
        }

        _ = EnqueueOptimizationWorkAsync(workItem.PairIdent);
    }

    private async Task EnqueueOptimizationWorkAsync(PairUniqueIdentifier pairIdent)
    {
        try
        {
            await _optimizationQueue.Writer.WriteAsync(pairIdent, _optimizationQueueCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // queue is shutting down
        }
        catch (ChannelClosedException)
        {
            // queue is shutting down
        }
    }

    private async Task ProcessOptimizationQueueAsync(CancellationToken queueToken)
    {
        try
        {
            while (await _optimizationQueue.Reader.WaitToReadAsync(queueToken).ConfigureAwait(false))
            {
                while (_optimizationQueue.Reader.TryRead(out var pairIdent))
                {
                    await ProcessOptimizationWorkAsync(pairIdent, queueToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (queueToken.IsCancellationRequested)
        {
            // shutting down
        }
        catch (ChannelClosedException)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Pair optimization worker terminated unexpectedly.");
        }
    }

    private async Task ProcessOptimizationWorkAsync(PairUniqueIdentifier pairIdent, CancellationToken queueToken)
    {
        if (!_pendingOptimizationWork.TryGetValue(pairIdent, out var accumulator))
        {
            return;
        }

        while (true)
        {
            List<string> textureHashes;
            List<string> modelHashes;
            lock (accumulator.SyncRoot)
            {
                accumulator.IsQueued = false;
                accumulator.IsProcessing = true;
                textureHashes = [.. accumulator.TextureHashes];
                modelHashes = [.. accumulator.ModelHashes];
                accumulator.TextureHashes.Clear();
                accumulator.ModelHashes.Clear();
            }

            if (textureHashes.Count == 0 && modelHashes.Count == 0)
            {
                lock (accumulator.SyncRoot)
                {
                    if (accumulator.TextureHashes.Count == 0 && accumulator.ModelHashes.Count == 0)
                    {
                        accumulator.IsProcessing = false;
                        return;
                    }
                }

                continue;
            }

            using var optimizationCts = CancellationTokenSource.CreateLinkedTokenSource(queueToken);
            optimizationCts.CancelAfter(OptimizationWaitTimeout);
            var optimizationToken = optimizationCts.Token;

            try
            {
                if (textureHashes.Count > 0)
                {
                    await _textureDownscaleService.WaitForPendingJobsAsync(textureHashes, optimizationToken).ConfigureAwait(false);
                }

                if (modelHashes.Count > 0)
                {
                    await _modelDecimationService.WaitForPendingJobsAsync(modelHashes, optimizationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (optimizationToken.IsCancellationRequested && !queueToken.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Timed out waiting for pair optimization jobs after {TimeoutMs}ms for {PairIdent}. Proceeding with reapply.",
                    OptimizationWaitTimeout.TotalMilliseconds,
                    pairIdent);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Pair optimization wait failed for {PairIdent}. Proceeding with reapply.", pairIdent);
            }
            finally
            {
                _pairLedger.ReapplyPair(pairIdent, forced: true);
            }

            lock (accumulator.SyncRoot)
            {
                if (accumulator.TextureHashes.Count == 0 && accumulator.ModelHashes.Count == 0)
                {
                    accumulator.IsProcessing = false;
                    return;
                }
            }
        }
    }

    public void RestorePairOriginalAssets(
        PairUniqueIdentifier pairIdent,
        CharacterData data,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        if (data is null)
        {
            return;
        }

        var textureTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modelTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        CollectPairAssetTargets(data, textureTargets, modelTargets);

        var performanceConfig = _performanceConfigService.Current;
        if (performanceConfig.KeepOriginalTextureFiles)
        {
            foreach (var hash in textureTargets.Keys)
            {
                if (HasOriginalCacheFile(hash, "tex"))
                {
                    _textureDownscaleService.TryClearDownscaledTexture(hash, deleteFile: true);
                }
            }
        }

        if (performanceConfig.KeepOriginalModelFiles)
        {
            foreach (var hash in modelTargets.Keys)
            {
                if (HasOriginalCacheFile(hash, "mdl"))
                {
                    _modelDecimationService.TryClearDecimatedModel(hash, deleteFile: true);
                }
            }
        }

        if (textureOptimizationsEnabled)
        {
            _textureDownscaleService.SetDownscaleSuppressed(textureTargets.Keys, suppressed: true);
        }

        if (modelOptimizationsEnabled)
        {
            _modelDecimationService.SetDecimationSuppressed(modelTargets.Keys, suppressed: true);
        }

        _pairLedger.ReapplyPair(pairIdent, forced: true);
    }

    private static void CollectPairAssetTargets(
        CharacterData data,
        Dictionary<string, string> textureTargets,
        Dictionary<string, string> modelTargets)
    {
        foreach (var replacements in data.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (string.IsNullOrWhiteSpace(replacement.Hash))
                {
                    continue;
                }

                foreach (var gamePath in replacement.GamePaths)
                {
                    if (gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
                    {
                        textureTargets.TryAdd(replacement.Hash, gamePath);
                    }
                    else if (gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                    {
                        modelTargets.TryAdd(replacement.Hash, gamePath);
                    }
                }
            }
        }
    }

    private bool TryGetCachedFilePath(string hash, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (cacheEntry is null || string.IsNullOrWhiteSpace(cacheEntry.ResolvedFilepath))
        {
            return false;
        }

        if (!File.Exists(cacheEntry.ResolvedFilepath))
        {
            return false;
        }

        path = cacheEntry.ResolvedFilepath;
        return true;
    }

    private bool HasOriginalCacheFile(string hash, string extension)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return false;
        }

        var expectedPath = _fileCacheManager.GetCacheFilePath(hash, extension);
        return File.Exists(expectedPath);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        _optimizationQueue.Writer.TryComplete();
        _optimizationQueueCts.Cancel();

        try
        {
            Task.WaitAll(_optimizationWorkers, TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
            // ignore worker failures on shutdown
        }
        catch (OperationCanceledException)
        {
            // ignore
        }

        _optimizationQueueCts.Dispose();
    }

    private readonly record struct PairOptimizationWorkItem(
        PairUniqueIdentifier PairIdent,
        IReadOnlyList<string> TextureHashes,
        IReadOnlyList<string> ModelHashes);

    private sealed class PairOptimizationAccumulator
    {
        public object SyncRoot { get; } = new();
        public HashSet<string> TextureHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ModelHashes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool IsQueued { get; set; }
        public bool IsProcessing { get; set; }
    }
}
