using LightlessSync.API.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> download orchestration stage used before apply dispatch </summary>
internal sealed class PairApplyDownloadStage(
    ILogger logger,
    LightlessMediator mediator,
    FileDownloadManager downloadManager,
    PairProcessingLimiter pairProcessingLimiter,
    PairApplyDownloadStage.Runtime runtime)
{
    private enum DownloadFlowState
    {
        ResolvePending,
        AcquireDownload,
        PrepareDownload,
        WaitForStateChange,
        ExecuteDownload,
        Complete,
        Fail,
    }

    internal sealed record Runtime(
        Func<string> GetLogIdentifier,
        Func<string?> GetPlayerName,
        Func<UserData> GetPrimaryUserData,
        Func<string?> GetDownloadOwnerKey,
        Func<DownloadPriority> GetDownloadPriority,
        Func<bool> ShouldSkipDownscale,
        Func<bool> ShouldSkipDecimation,
        Func<Guid, PairModApplyState, PairAssetResolutionSession> CreateResolutionSession,
        Func<PairAssetResolutionSession, CancellationToken, Task<PairAssetResolutionResult>> RealizePendingAssets,
        Action<IEnumerable<DownloadFileTransfer>> PersistDownloadRawSizes,
        Func<PairModApplyState, List<DownloadFileTransfer>, bool> CheckVramThresholds,
        Func<PairModApplyState, Task<bool>> CheckPerformanceThresholds,
        Action<string, string> RecordFailure,
        Action<bool, string?, string?> CacheApplyState,
        Action<bool> RestoreApplyIntent,
        Func<GameObjectHandler?> GetCharaHandler,
        Action ClearDownload,
        Func<CharacterData, bool, bool, CancellationToken, PairAssetOptimizationScheduleResult> ScheduleAssetOptimization,
        Func<bool> ShouldOptimizeTexturesBeforeApply,
        Func<IEnumerable<string>, CancellationToken, Task> WaitForTextureJobs,
        Action<IEnumerable<string>> InvalidateEffectiveTextureSizes);

    public async Task<PairApplyDownloadStageResult> ExecuteAsync(PairApplyDownloadStageRequest request)
    {
        var realization = request.Realization;
        var applicationBase = realization.ApplicationBase;
        var modApplyState = realization.DesiredModState;
        var changeSet = realization.ChangeSet;
        var downloadToken = request.DownloadToken;
        var consumedForceApplyMods = realization.ConsumedForceApplyMods;
        IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths = new Dictionary<(string, string?), string>();

        if (!changeSet.RequiresModdedPathUpdate)
        {
            return new PairApplyDownloadStageResult(true, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
        }

        if (modApplyState is null)
        {
            logger.LogWarning("[BASE-{appBase}] Missing mod apply state for {handler} while mod update is required",
                applicationBase,
                runtime.GetLogIdentifier());
            runtime.CacheApplyState(consumedForceApplyMods, "Mod apply state missing for download stage", "ModApplyStateMissing");
            return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
        }

        var optimizeTextures = !runtime.ShouldSkipDownscale();
        var optimizeModels = !runtime.ShouldSkipDecimation();
        var ownerKey = runtime.GetDownloadOwnerKey();
        var user = runtime.GetPrimaryUserData();
        var flowSession = new PairDownloadRealizationSession(ownerKey, runtime.CreateResolutionSession(applicationBase, modApplyState));
        var flowState = DownloadFlowState.ResolvePending;
        IAsyncDisposable? downloadLease = null;

        try
        {
            while (!downloadToken.IsCancellationRequested)
            {
                switch (flowState)
                {
                    case DownloadFlowState.ResolvePending:
                    {
                        using (OperationTimingProfile.MeasureCurrent("download.resolve"))
                        {
                            var resolution = await runtime.RealizePendingAssets(flowSession.ResolutionSession, downloadToken).ConfigureAwait(false);
                            flowSession.PendingReplacements = resolution.MissingFiles;
                        }

                        if (flowSession.PendingReplacements.Count == 0)
                        {
                            flowState = DownloadFlowState.Complete;
                            break;
                        }

                        if (flowSession.ResolveAttempts++ >= 10)
                        {
                            flowState = DownloadFlowState.Complete;
                            break;
                        }

                        flowState = downloadLease is null
                            ? DownloadFlowState.AcquireDownload
                            : DownloadFlowState.PrepareDownload;
                        break;
                    }
                    case DownloadFlowState.AcquireDownload:
                    {
                        using (OperationTimingProfile.MeasureCurrent("download.wait_pair_slot"))
                        {
                            downloadLease = await pairProcessingLimiter
                                .AcquireDownloadAsync(downloadToken)
                                .ConfigureAwait(false);
                        }

                        downloadToken.ThrowIfCancellationRequested();
                        flowState = DownloadFlowState.ResolvePending;
                        break;
                    }
                    case DownloadFlowState.PrepareDownload:
                    {
                        if (!downloadManager.IsReady)
                        {
                            logger.LogDebug("[BASE-{appBase}] File transfer not initialized for {handler}, returning",
                                applicationBase,
                                runtime.GetLogIdentifier());
                            flowSession.FailureReason = "File transfer not initialized";
                            flowSession.FailureCondition = "FileTransferNotInitialized";
                            flowState = DownloadFlowState.Fail;
                            break;
                        }

                        logger.LogDebug("[BASE-{appBase}] Downloading missing files for player {name}, {changes}",
                            applicationBase,
                            runtime.GetPlayerName(),
                            changeSet.UpdatedData);

                        var handlerForDownload = runtime.GetCharaHandler();
                        if (handlerForDownload is null || handlerForDownload.Address == nint.Zero)
                        {
                            logger.LogDebug("[BASE-{appBase}] Download handler unavailable for {handler}, caching data for later application",
                                applicationBase,
                                runtime.GetLogIdentifier());
                            flowSession.FailureReason = "Handler not available for download";
                            flowSession.FailureCondition = "HandlerUnavailable";
                            flowState = DownloadFlowState.Fail;
                            break;
                        }

                        DownloadPreparationResult preparation;
                        using (OperationTimingProfile.MeasureCurrent("download.prepare"))
                        {
                            preparation = await downloadManager
                                .PrepareDownloadsAsync(handlerForDownload, flowSession.PendingReplacements, flowSession.CachedTransfersByHash, downloadToken, ownerKey)
                                .ConfigureAwait(false);
                        }
                        flowSession.CacheTransfers(preparation.DiscoveredTransfers);

                        switch (preparation.Disposition)
                        {
                            case DownloadPreparationDisposition.ExecuteTransfers:
                                flowSession.RecordProgress();
                                flowSession.PendingTransfers = [.. preparation.Transfers];
                                mediator.Publish(new EventMessage(new Event(runtime.GetPlayerName(), user, nameof(PairHandler), EventSeverity.Informational,
                                    $"Starting download for {flowSession.PendingTransfers.Count} files")));
                                runtime.PersistDownloadRawSizes(flowSession.PendingTransfers);

                                if (!runtime.CheckVramThresholds(modApplyState, flowSession.PendingTransfers))
                                {
                                    runtime.RecordFailure("Auto pause triggered by VRAM usage thresholds", "VRAMThreshold");
                                    runtime.ClearDownload();
                                    runtime.RestoreApplyIntent(consumedForceApplyMods);
                                    return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
                                }

                                flowState = DownloadFlowState.ExecuteDownload;
                                break;
                            case DownloadPreparationDisposition.ResolvePending:
                                flowSession.RecordProgress();
                                flowState = DownloadFlowState.ResolvePending;
                                break;
                            case DownloadPreparationDisposition.WaitForStateChange:
                                flowSession.RecordWait(preparation.WaitReason, preparation.ObservedStateVersion);
                                flowState = DownloadFlowState.WaitForStateChange;
                                break;
                            default:
                                throw new InvalidOperationException($"Unsupported download preparation disposition: {preparation.Disposition}");
                        }

                        break;
                    }
                    case DownloadFlowState.WaitForStateChange:
                    {
                        var timeout = flowSession.GetWaitTimeout();
                        using (OperationTimingProfile.MeasureCurrent("download.wait_state"))
                        {
                            await downloadManager.WaitForDownloadStateChangeAsync(flowSession.ObservedDownloadStateVersion, timeout, downloadToken).ConfigureAwait(false);
                        }
                        flowState = DownloadFlowState.ResolvePending;
                        break;
                    }
                    case DownloadFlowState.ExecuteDownload:
                    {
                        var handlerForDownload = runtime.GetCharaHandler();
                        if (handlerForDownload is null || handlerForDownload.Address == nint.Zero)
                        {
                            flowSession.FailureReason = "Handler not available for download";
                            flowSession.FailureCondition = "HandlerUnavailable";
                            flowState = DownloadFlowState.Fail;
                            break;
                        }

                        var nextDownloadTask = downloadManager.DownloadFiles(
                            handlerForDownload,
                            flowSession.PendingReplacements,
                            flowSession.PendingTransfers,
                            downloadToken,
                            skipDownscale: true,
                            skipDecimation: true,
                            ownerUid: ownerKey,
                            priority: runtime.GetDownloadPriority());

                        using (OperationTimingProfile.MeasureCurrent("download.execute"))
                        {
                            await nextDownloadTask.ConfigureAwait(false);
                        }

                        if (downloadToken.IsCancellationRequested)
                        {
                            logger.LogTrace("[BASE-{appBase}] Detected cancellation", applicationBase);
                            runtime.CacheApplyState(consumedForceApplyMods, null, null);
                            return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
                        }

                        flowSession.RecordProgress();
                        flowState = DownloadFlowState.ResolvePending;
                        break;
                    }
                    case DownloadFlowState.Complete:
                    {
                        if (downloadLease is not null)
                        {
                            await downloadLease.DisposeAsync().ConfigureAwait(false);
                            downloadLease = null;
                        }

                        moddedPaths = flowSession.ResolutionSession.ResolvedModdedPaths;
                        var scheduled = realization.Intent.IsOptimizationReplay
                            ? PairAssetOptimizationScheduleResult.Empty
                            : runtime.ScheduleAssetOptimization(
                                realization.DesiredData,
                                optimizeTextures,
                                optimizeModels,
                                downloadToken);
                        if (scheduled.TextureHashes.Count > 0
                            && runtime.ShouldOptimizeTexturesBeforeApply())
                        {
                            logger.LogDebug(
                                "[BASE-{appBase}] Optimizing {count} pair textures before apply for {handler}",
                                applicationBase,
                                scheduled.TextureHashes.Count,
                                runtime.GetLogIdentifier());

                            var realizeTimer = OperationTimingProfile.StartStopwatch();
                            using (OperationTimingProfile.MeasureCurrent("download.wait_texture_jobs"))
                            {
                                await runtime.WaitForTextureJobs(scheduled.TextureHashes, downloadToken).ConfigureAwait(false);
                            }
                            runtime.InvalidateEffectiveTextureSizes(scheduled.TextureHashes);

                            logger.LogDebug(
                                "[BASE-{appBase}] Optimized {count} pair textures for {handler} in {elapsedMs}ms",
                                applicationBase,
                                scheduled.TextureHashes.Count,
                                runtime.GetLogIdentifier(),
                                realizeTimer.ElapsedMilliseconds);
                        }

                        if (flowSession.PendingReplacements.Count > 0)
                        {
                            logger.LogDebug(
                                "[BASE-{appBase}] Continuing apply for {handler} with {missing} unresolved replacement hashes after retries",
                                applicationBase,
                                runtime.GetLogIdentifier(),
                                flowSession.PendingReplacements.Count);
                        }

                        bool thresholdsOk;
                        using (OperationTimingProfile.MeasureCurrent("download.thresholds"))
                        {
                            thresholdsOk = await runtime.CheckPerformanceThresholds(modApplyState).ConfigureAwait(false);
                        }
                        if (!thresholdsOk)
                        {
                            runtime.RecordFailure("Auto pause triggered by performance thresholds", "PerformanceThreshold");
                            runtime.RestoreApplyIntent(consumedForceApplyMods);
                            return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
                        }

                        return new PairApplyDownloadStageResult(
                            true,
                            moddedPaths,
                            scheduled,
                            PerformanceMetricsReady: true);
                    }
                    case DownloadFlowState.Fail:
                        runtime.CacheApplyState(consumedForceApplyMods, flowSession.FailureReason, flowSession.FailureCondition);
                        return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
                    default:
                        throw new InvalidOperationException($"Unsupported download flow state: {flowState}");
                }
            }
        }
        finally
        {
            if (downloadLease is not null)
                await downloadLease.DisposeAsync().ConfigureAwait(false);
        }

        runtime.CacheApplyState(consumedForceApplyMods, null, null);
        return new PairApplyDownloadStageResult(false, moddedPaths, PairAssetOptimizationScheduleResult.Empty);
    }

}
