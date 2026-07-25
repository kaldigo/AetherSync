using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Threading.Channels;

namespace LightlessSync.Services;

public sealed class PairOptimizationService : IDisposable
{
    private static readonly TimeSpan OptimizationWaitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan OptimizationWorkerRestartDelay = TimeSpan.FromMilliseconds(500);
    private const int OptimizationQueueCapacity = 512;
    private const int OptimizationWorkerCount = 2;

    private readonly ILogger<PairOptimizationService> _logger;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly PairAssetOptimizationScheduler _assetOptimizationScheduler;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairManager _pairManager;
    private readonly RuntimeCompatibilityService _runtimeCompatibility;
    private readonly Channel<PairUniqueIdentifier> _optimizationQueue;
    private readonly ConcurrentDictionary<PairUniqueIdentifier, PairOptimizationAccumulator> _pendingOptimizationWork = new();
    private readonly ConcurrentDictionary<PairUniqueIdentifier, ManualReprocessState> _manualReprocessStates = new();
    private readonly CancellationTokenSource _optimizationQueueCts = new();
    private readonly Task[] _optimizationWorkers;
    private int _disposeState;

    public PairOptimizationService(
        ILogger<PairOptimizationService> logger,
        PlayerPerformanceService playerPerformanceService,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairManager pairManager,
        RuntimeCompatibilityService runtimeCompatibility)
    {
        _logger = logger;
        _playerPerformanceService = playerPerformanceService;
        _assetOptimizationScheduler = assetOptimizationScheduler;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _pairManager = pairManager;
        _runtimeCompatibility = runtimeCompatibility;

        _optimizationQueue = Channel.CreateBounded<PairUniqueIdentifier>(new BoundedChannelOptions(OptimizationQueueCapacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _optimizationWorkers = new Task[OptimizationWorkerCount];
        for (var i = 0; i < _optimizationWorkers.Length; i++)
        {
            var workerIndex = i + 1;
            _optimizationWorkers[i] = RunOptimizationWorkerAsync(workerIndex, _optimizationQueueCts.Token);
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
        QueuePairOptimizationOperation(
            pairIdent,
            "Manual pair reprocess setup",
            () =>
            {
                if (!TryCollectPairAssetTargets(
                        pairIdent,
                        data,
                        "Manual pair reprocess",
                        textureOptimizationsEnabled,
                        modelOptimizationsEnabled,
                        out var targets))
                {
                    return;
                }

                if (!TryBeginManualReprocess(pairIdent, targets.Textures.Count, targets.Models.Count))
                {
                    return;
                }

                StartPairAssetReprocessCore(
                    pairIdent,
                    targets,
                    textureOptimizationsEnabled,
                    modelOptimizationsEnabled);
            });
    }

    private void StartPairAssetReprocessCore(
        PairUniqueIdentifier pairIdent,
        PairAssetOptimizationTargets targets,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        var manualWorkQueued = false;
        var completionStatus = "completed";
        if (!CanProcessPair(pairIdent))
        {
            CompleteManualReprocess(pairIdent, "canceled");
            return;
        }

        try
        {
            SetPairOptimizationOverrideState(
                pairIdent,
                targets,
                textureOptimizationsEnabled,
                modelOptimizationsEnabled,
                useOriginal: false);

            if (textureOptimizationsEnabled)
                _textureDownscaleService.SetDownscaleSuppressed(targets.Textures.Select(static target => target.Hash), suppressed: false);

            if (modelOptimizationsEnabled)
                _modelDecimationService.SetDecimationSuppressed(targets.Models.Select(static target => target.Hash), suppressed: false);

            var scheduled = _assetOptimizationScheduler.Schedule(
                targets,
                textureOptimizationsEnabled,
                modelOptimizationsEnabled,
                forceRebuild: true,
                skipTexture: null,
                skipModel: null,
                priority: AssetProcessingPriority.Background,
                cancellationToken: _optimizationQueueCts.Token);

            if (scheduled.TextureHashes.Count == 0 && scheduled.ModelHashes.Count == 0)
            {
                if (scheduled.MissingTextureSources > 0 || scheduled.MissingModelSources > 0)
                {
                    _logger.LogDebug(
                        "Manual pair reprocess for {PairIdent} found missing local sources (textures: {MissingTextures}, models: {MissingModels}); requesting reapply to redownload originals.",
                        pairIdent,
                        scheduled.MissingTextureSources > 0,
                        scheduled.MissingModelSources > 0);
                    ReapplyPair(pairIdent);
                    completionStatus = "completed (reapply only)";
                }
                else
                {
                    completionStatus = "completed (nothing to schedule)";
                }

                return;
            }

            manualWorkQueued = EnqueueOptimizationWork(new PairOptimizationWorkItem(
                pairIdent,
                scheduled.TextureHashes.ToList(),
                scheduled.ModelHashes.ToList()));
            if (!manualWorkQueued)
            {
                completionStatus = "canceled";
            }
        }
        catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
        {
            // shutting down
            completionStatus = "canceled";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to start pair asset reprocess for {PairIdent}", pairIdent);
            completionStatus = "failed";
        }
        finally
        {
            if (!manualWorkQueued)
            {
                CompleteManualReprocess(pairIdent, completionStatus);
            }
        }
    }

    private bool EnqueueOptimizationWork(PairOptimizationWorkItem workItem)
    {
        if (!CanProcessPair(workItem.PairIdent))
        {
            return false;
        }

        while (true)
        {
            var accumulator = _pendingOptimizationWork.GetOrAdd(workItem.PairIdent, _ => new PairOptimizationAccumulator());
            var retryWithNewAccumulator = false;
            bool shouldQueue;
            lock (accumulator.SyncRoot)
            {
                if (accumulator.IsRetired)
                {
                    shouldQueue = false;
                    retryWithNewAccumulator = true;
                }
                else
                {
                    accumulator.TextureHashes.UnionWith(workItem.TextureHashes);
                    accumulator.ModelHashes.UnionWith(workItem.ModelHashes);

                    shouldQueue = !accumulator.IsQueued && !accumulator.IsProcessing;
                    if (shouldQueue)
                    {
                        accumulator.IsQueued = true;
                    }
                }
            }

            if (retryWithNewAccumulator)
            {
                TryRemoveAccumulatorEntry(workItem.PairIdent, accumulator);
                continue;
            }

            if (!shouldQueue)
            {
                return true;
            }

            if (_optimizationQueue.Writer.TryWrite(workItem.PairIdent))
            {
                return true;
            }

            _ = EnqueueOptimizationWorkAsync(workItem.PairIdent);
            return true;
        }
    }

    private async Task EnqueueOptimizationWorkAsync(PairUniqueIdentifier pairIdent)
    {
        try
        {
            if (!CanProcessPair(pairIdent))
            {
                CancelPendingOptimizationWork(pairIdent);
                return;
            }

            await _optimizationQueue.Writer.WriteAsync(pairIdent, _optimizationQueueCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CancelPendingOptimizationWork(pairIdent);
        }
        catch (ChannelClosedException)
        {
            CancelPendingOptimizationWork(pairIdent);
        }
    }

    private async Task RunOptimizationWorkerAsync(int workerIndex, CancellationToken queueToken)
    {
        await QueueWorkerSupervisor.RunSupervisedWorkerAsync(
                _logger,
                "Pair optimization",
                workerIndex,
                OptimizationWorkerRestartDelay,
                queueToken,
                (_, token) => ProcessOptimizationQueueAsync(token),
                ShouldStopOptimizationWorkers)
            .ConfigureAwait(false);
    }

    private bool ShouldStopOptimizationWorkers()
        => _optimizationQueueCts.IsCancellationRequested || Volatile.Read(ref _disposeState) != 0;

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
    }

    private async Task ProcessOptimizationWorkAsync(PairUniqueIdentifier pairIdent, CancellationToken queueToken)
    {
        if (!_pendingOptimizationWork.TryGetValue(pairIdent, out var accumulator))
        {
            CompleteManualReprocess(pairIdent, "failed (missing accumulator)");
            return;
        }

        if (!CanProcessPair(pairIdent))
        {
            RetireOptimizationWork(pairIdent, accumulator, "canceled");
            return;
        }

        try
        {
            while (true)
            {
                if (!CanProcessPair(pairIdent))
                {
                    RetireOptimizationWork(pairIdent, accumulator, "canceled");
                    return;
                }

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
                            TryRetireAccumulator(pairIdent, accumulator);
                            CompleteManualReprocess(pairIdent, "completed");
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
                    if (textureHashes.Count > 0)
                    {
                        _playerPerformanceService.InvalidateEffectiveTextureSizes(textureHashes);
                    }

                    if (modelHashes.Count > 0)
                    {
                        _playerPerformanceService.InvalidateEffectiveModelMetrics(modelHashes);
                    }

                    ReapplyPair(pairIdent);
                }

                if (!CanProcessPair(pairIdent))
                {
                    RetireOptimizationWork(pairIdent, accumulator, "canceled");
                    return;
                }

                lock (accumulator.SyncRoot)
                {
                    if (accumulator.TextureHashes.Count == 0 && accumulator.ModelHashes.Count == 0)
                    {
                        accumulator.IsProcessing = false;
                        TryRetireAccumulator(pairIdent, accumulator);
                        CompleteManualReprocess(pairIdent, "completed");
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (queueToken.IsCancellationRequested)
        {
            lock (accumulator.SyncRoot)
            {
                accumulator.IsQueued = false;
                accumulator.IsProcessing = false;
            }

            TryRetireAccumulator(pairIdent, accumulator);
            CompleteManualReprocess(pairIdent, "canceled");
            throw;
        }
        catch
        {
            lock (accumulator.SyncRoot)
            {
                accumulator.IsQueued = false;
                accumulator.IsProcessing = false;
            }

            TryRetireAccumulator(pairIdent, accumulator);
            CompleteManualReprocess(pairIdent, "failed");
            throw;
        }
    }

    private void TryRetireAccumulator(PairUniqueIdentifier pairIdent, PairOptimizationAccumulator accumulator)
    {
        var canRetire = false;
        lock (accumulator.SyncRoot)
        {
            if (!accumulator.IsQueued
                && !accumulator.IsProcessing
                && accumulator.TextureHashes.Count == 0
                && accumulator.ModelHashes.Count == 0)
            {
                accumulator.IsRetired = true;
                canRetire = true;
            }
        }

        if (!canRetire)
        {
            return;
        }

        TryRemoveAccumulatorEntry(pairIdent, accumulator);
    }

    private void CancelPendingOptimizationWork(PairUniqueIdentifier pairIdent)
    {
        if (_pendingOptimizationWork.TryGetValue(pairIdent, out var accumulator))
        {
            RetireOptimizationWork(pairIdent, accumulator, "canceled");
        }
    }

    private void RetireOptimizationWork(
        PairUniqueIdentifier pairIdent,
        PairOptimizationAccumulator accumulator,
        string status)
    {
        lock (accumulator.SyncRoot)
        {
            accumulator.TextureHashes.Clear();
            accumulator.ModelHashes.Clear();
            accumulator.IsQueued = false;
            accumulator.IsProcessing = false;
            accumulator.IsRetired = true;
        }

        TryRemoveAccumulatorEntry(pairIdent, accumulator);
        CompleteManualReprocess(pairIdent, status);
    }

    private void TryRemoveAccumulatorEntry(PairUniqueIdentifier pairIdent, PairOptimizationAccumulator accumulator)
    {
        if (!_pendingOptimizationWork.TryGetValue(pairIdent, out var existingAccumulator)
            || !ReferenceEquals(existingAccumulator, accumulator))
        {
            return;
        }

        _pendingOptimizationWork.TryRemove(pairIdent, out _);
    }

    public void RestorePairOriginalAssets(
        PairUniqueIdentifier pairIdent,
        CharacterData data,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        QueuePairOptimizationOperation(
            pairIdent,
            "Restore original pair assets setup",
            () =>
            {
                if (!TryCollectPairAssetTargets(
                        pairIdent,
                        data,
                        "Restore original pair assets",
                        textureOptimizationsEnabled,
                        modelOptimizationsEnabled,
                        out var targets))
                {
                    return;
                }

                RestorePairOriginalAssetsCore(
                    pairIdent,
                    targets,
                    textureOptimizationsEnabled,
                    modelOptimizationsEnabled);
            });
    }

    private void RestorePairOriginalAssetsCore(
        PairUniqueIdentifier pairIdent,
        PairAssetOptimizationTargets targets,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled)
    {
        if (!CanProcessPair(pairIdent))
        {
            return;
        }

        try
        {
            SetPairOptimizationOverrideState(
                pairIdent,
                targets,
                textureOptimizationsEnabled,
                modelOptimizationsEnabled,
                useOriginal: true);

            if (textureOptimizationsEnabled)
            {
                foreach (var hash in targets.Textures.Select(static target => target.Hash))
                {
                    if (!CanDeleteProcessedTextureForPair(pairIdent, hash))
                    {
                        _logger.LogDebug(
                            "Skipping processed texture deletion for {Hash} while restoring originals for {PairIdent}; another pair still references processed assets for this hash.",
                            hash,
                            pairIdent);
                        continue;
                    }

                    _textureDownscaleService.TryClearDownscaledTexture(hash, deleteFile: true);
                }
            }

            if (modelOptimizationsEnabled)
            {
                foreach (var hash in targets.Models.Select(static target => target.Hash))
                {
                    if (!CanDeleteProcessedModelForPair(pairIdent, hash))
                    {
                        _logger.LogDebug(
                            "Skipping processed model deletion for {Hash} while restoring originals for {PairIdent}; another pair still references processed assets for this hash.",
                            hash,
                            pairIdent);
                        continue;
                    }

                    _modelDecimationService.TryClearDecimatedModel(hash, deleteFile: true);
                }
            }

            ReapplyPair(pairIdent);
        }
        catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to restore pair original assets for {PairIdent}", pairIdent);
        }
    }

    private void ReapplyPair(PairUniqueIdentifier pairIdent)
    {
        if (!CanProcessPair(pairIdent))
        {
            return;
        }

        var pair = _pairManager.GetPairByUID(pairIdent.UserId);
        if (pair is null)
        {
            return;
        }

        var lastReceivedData = pair.LastReceivedCharacterData;
        if (lastReceivedData is null)
        {
            pair.ApplyLastReceivedData(forced: true);
            return;
        }

        pair.LoadCachedCharacterData(lastReceivedData.DeepClone());
        pair.ApplyLastReceivedData(forced: true);
    }

    private bool TryCollectPairAssetTargets(
        PairUniqueIdentifier pairIdent,
        CharacterData? data,
        string operationLabel,
        bool includeTextures,
        bool includeModels,
        out PairAssetOptimizationTargets targets)
    {
        targets = new PairAssetOptimizationTargets([], []);
        if (data is null)
        {
            return false;
        }

        targets = _assetOptimizationScheduler.CollectTargets(data, includeTextures, includeModels);
        if (targets.Textures.Count > 0 || targets.Models.Count > 0)
        {
            return true;
        }

        var fallbackData = _pairManager.GetPairByUID(pairIdent.UserId)?.LastReceivedCharacterData;
        if (fallbackData is not null && !ReferenceEquals(fallbackData, data))
        {
            targets = _assetOptimizationScheduler.CollectTargets(fallbackData, includeTextures, includeModels);
            if (targets.Textures.Count > 0 || targets.Models.Count > 0)
            {
                _logger.LogDebug(
                    "Manual pair optimization for {PairIdent} used handler fallback data because primary pair snapshot had no hash based .tex/.mdl targets.",
                    pairIdent);
                return true;
            }
        }

        _logger.LogDebug(
            "{OperationLabel} skipped for {PairIdent}; no hash based .tex/.mdl targets were found in current pair data.",
            operationLabel,
            pairIdent);
        return false;
    }

    private void QueuePairOptimizationOperation(PairUniqueIdentifier pairIdent, string operationName, Action operation)
    {
        if (!CanProcessPair(pairIdent))
        {
            return;
        }

        _ = Task.Run(
            () =>
            {
                try
                {
                    if (CanProcessPair(pairIdent))
                    {
                        operation();
                    }
                }
                catch (OperationCanceledException) when (_optimizationQueueCts.IsCancellationRequested)
                {
                    // shutting down
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "{OperationName} failed.", operationName);
                }
            },
            _optimizationQueueCts.Token);
    }

    private bool CanProcessPair(PairUniqueIdentifier pairIdent)
        => Volatile.Read(ref _disposeState) == 0
            && !_optimizationQueueCts.IsCancellationRequested
            && _runtimeCompatibility.CanSync(pairIdent.UserId);

    private void SetPairOptimizationOverrideState(
        PairUniqueIdentifier pairIdent,
        PairAssetOptimizationTargets targets,
        bool textureOptimizationsEnabled,
        bool modelOptimizationsEnabled,
        bool useOriginal)
    {
        if (!CanProcessPair(pairIdent))
        {
            return;
        }

        if (textureOptimizationsEnabled)
        {
            _textureDownscaleService.SetDownscaleSuppressed(targets.Textures.Select(static target => target.Hash), suppressed: false);
        }

        if (modelOptimizationsEnabled)
        {
            _modelDecimationService.SetDecimationSuppressed(targets.Models.Select(static target => target.Hash), suppressed: false);
        }

        var pair = _pairManager.GetPairByUID(pairIdent.UserId);
        if (pair is null)
        {
            return;
        }

        if (textureOptimizationsEnabled)
        {
            pair.SetUseOriginalTextureOverrides(targets.Textures.Select(static target => target.Hash), useOriginal);
        }

        if (modelOptimizationsEnabled)
        {
            pair.SetUseOriginalModelOverrides(targets.Models.Select(static target => target.Hash), useOriginal);
        }
    }

    private bool CanDeleteProcessedTextureForPair(PairUniqueIdentifier pairIdent, string hash)
        => !IsProcessedAssetReferencedByOtherPair(pairIdent, hash, isTextureAsset: true);

    private bool CanDeleteProcessedModelForPair(PairUniqueIdentifier pairIdent, string hash)
        => !IsProcessedAssetReferencedByOtherPair(pairIdent, hash, isTextureAsset: false);

    private bool IsProcessedAssetReferencedByOtherPair(PairUniqueIdentifier currentPairIdent, string hash, bool isTextureAsset)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        foreach (var pair in _pairManager.EnumeratePairs())
        {
            if (string.Equals(pair.UserData.UID, currentPairIdent.UserId, StringComparison.Ordinal))
            {
                continue;
            }

            var pairData = pair.LastReceivedCharacterData;
            if (!PairReferencesAssetHash(pairData, hash, isTextureAsset))
            {
                continue;
            }

            var usesOriginal = isTextureAsset
                ? pair.ShouldUseOriginalTexture(hash)
                : pair.ShouldUseOriginalModel(hash);
            if (usesOriginal)
            {
                continue;
            }

            return true;
        }

        return false;
    }

    private static bool PairReferencesAssetHash(CharacterData? data, string hash, bool isTextureAsset)
    {
        if (data is null || string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        foreach (var replacements in data.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (!string.Equals(replacement.Hash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var referencesAssetType = replacement.GamePaths.Any(
                    gamePath => isTextureAsset
                        ? gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                        : gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase));
                if (referencesAssetType)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool TryBeginManualReprocess(PairUniqueIdentifier pairIdent, int textureTargets, int modelTargets)
    {
        var state = new ManualReprocessState(textureTargets, modelTargets, DateTimeOffset.UtcNow);
        if (!_manualReprocessStates.TryAdd(pairIdent, state))
        {
            _logger.LogInformation("Manual pair reprocess already in progress for {PairIdent}, ignoring duplicate request.", pairIdent);
            return false;
        }

        _logger.LogInformation(
            "Manual pair reprocess started for {PairIdent}: texture targets {TextureCount}, model targets {ModelCount}.",
            pairIdent,
            textureTargets,
            modelTargets);

        return true;
    }

    private void CompleteManualReprocess(PairUniqueIdentifier pairIdent, string status)
    {
        if (!_manualReprocessStates.TryRemove(pairIdent, out var state))
        {
            return;
        }

        var elapsedMs = (DateTimeOffset.UtcNow - state.StartedAtUtc).TotalMilliseconds;
        _logger.LogInformation(
            "Manual pair reprocess {Status} for {PairIdent} after {ElapsedMs:0}ms (texture targets {TextureCount}, model targets {ModelCount}).",
            status,
            pairIdent,
            elapsedMs,
            state.TextureTargets,
            state.ModelTargets);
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
        public bool IsRetired { get; set; }
    }

    private readonly record struct ManualReprocessState(
        int TextureTargets,
        int ModelTargets,
        DateTimeOffset StartedAtUtc);
}
