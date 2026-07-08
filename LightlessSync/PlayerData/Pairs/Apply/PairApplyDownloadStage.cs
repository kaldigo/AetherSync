using LightlessSync.API.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> download orchestration stage used before apply dispatch </summary>
internal sealed class PairApplyDownloadStage(
    ILogger logger,
    LightlessMediator mediator,
    FileDownloadManager downloadManager,
    PairApplyDownloadStage.Runtime runtime)
{
    private enum DownloadFlowState
    {
        ResolvePending,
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
        Func<bool> ShouldSkipDownscale,
        Func<bool> ShouldSkipDecimation,
        Func<Guid, PairModApplyState, PairAssetResolutionSession> CreateResolutionSession,
        Func<PairAssetResolutionSession, CancellationToken, PairAssetResolutionResult> RealizePendingAssets,
        Action<IEnumerable<DownloadFileTransfer>> PersistDownloadRawSizes,
        Func<CharacterData, bool> CheckHeightThresholds,
        Func<PairModApplyState, List<DownloadFileTransfer>, bool> CheckVramThresholds,
        Func<PairModApplyState, Task<bool>> CheckPerformanceThresholds,
        Action<string, string> RecordFailure,
        Action<bool, string?, string?> CacheApplyState,
        Action<bool> RestoreApplyIntent,
        Func<GameObjectHandler?> GetCharaHandler,
        Action ClearDownload,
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
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];

        if (!runtime.CheckHeightThresholds(realization.DesiredData))
        {
            runtime.RecordFailure("Auto pause triggered by height threshold", "HeightThreshold");
            runtime.RestoreApplyIntent(consumedForceApplyMods);
            return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
        }

        if (!changeSet.RequiresModdedPathUpdate)
        {
            return new PairApplyDownloadStageResult(true, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
        }

        if (modApplyState is null)
        {
            logger.LogWarning("[BASE-{appBase}] Missing mod apply state for {handler} while mod update is required",
                applicationBase,
                runtime.GetLogIdentifier());
            runtime.CacheApplyState(consumedForceApplyMods, "Mod apply state missing for download stage", "ModApplyStateMissing");
            return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
        }

        var skipDownscaleForPair = runtime.ShouldSkipDownscale();
        var skipDecimationForPair = runtime.ShouldSkipDecimation();
        var ownerKey = runtime.GetDownloadOwnerKey();
        var user = runtime.GetPrimaryUserData();
        var flowSession = new PairDownloadRealizationSession(ownerKey, runtime.CreateResolutionSession(applicationBase, modApplyState));
        var flowState = DownloadFlowState.ResolvePending;

        while (!downloadToken.IsCancellationRequested)
        {
            switch (flowState)
            {
                case DownloadFlowState.ResolvePending:
                {
                    using (OperationTimingProfile.MeasureCurrent("download.resolve"))
                    {
                        var resolution = runtime.RealizePendingAssets(flowSession.ResolutionSession, downloadToken);
                        flowSession.PendingReplacements = resolution.MissingFiles;
                        flowSession.ModdedPaths = resolution.ModdedDictionary;
                        moddedPaths = resolution.ModdedDictionary;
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

                    flowState = DownloadFlowState.PrepareDownload;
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
                                return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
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
                        skipDownscaleForPair,
                        skipDecimationForPair,
                        ownerUid: ownerKey);

                    using (OperationTimingProfile.MeasureCurrent("download.execute"))
                    {
                        await nextDownloadTask.ConfigureAwait(false);
                    }

                    if (downloadToken.IsCancellationRequested)
                    {
                        logger.LogTrace("[BASE-{appBase}] Detected cancellation", applicationBase);
                        runtime.CacheApplyState(consumedForceApplyMods, null, null);
                        return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
                    }

                    TrackDownloadedOptimizationHashes(
                        flowSession.PendingReplacements,
                        skipDownscaleForPair,
                        skipDecimationForPair,
                        flowSession.DownloadedTextureHashes,
                        flowSession.DownloadedModelHashes);

                    if (flowSession.DownloadedTextureHashes.Count > 0
                        && runtime.ShouldOptimizeTexturesBeforeApply())
                    {
                        logger.LogDebug(
                            "[BASE-{appBase}] Optimizing {count} downloaded textures before apply for {handler}",
                            applicationBase,
                            flowSession.DownloadedTextureHashes.Count,
                            runtime.GetLogIdentifier());

                        var realizeTimer = OperationTimingProfile.StartStopwatch();
                        using (OperationTimingProfile.MeasureCurrent("download.wait_texture_jobs"))
                        {
                            await runtime.WaitForTextureJobs(flowSession.DownloadedTextureHashes, downloadToken).ConfigureAwait(false);
                        }
                        runtime.InvalidateEffectiveTextureSizes(flowSession.DownloadedTextureHashes);

                        logger.LogDebug(
                            "[BASE-{appBase}] Optimized {count} downloaded textures for {handler} in {elapsedMs}ms",
                            applicationBase,
                            flowSession.DownloadedTextureHashes.Count,
                            runtime.GetLogIdentifier(),
                            realizeTimer.ElapsedMilliseconds);
                    }

                    flowSession.RecordProgress();
                    flowState = DownloadFlowState.ResolvePending;
                    break;
                }
                case DownloadFlowState.Complete:
                    moddedPaths = flowSession.ModdedPaths;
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
                        return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
                    }

                    return new PairApplyDownloadStageResult(
                        true,
                        moddedPaths,
                        flowSession.DownloadedTextureHashes.ToArray(),
                        flowSession.DownloadedModelHashes.ToArray());
                case DownloadFlowState.Fail:
                    runtime.CacheApplyState(consumedForceApplyMods, flowSession.FailureReason, flowSession.FailureCondition);
                    return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
                default:
                    throw new InvalidOperationException($"Unsupported download flow state: {flowState}");
            }
        }

        runtime.CacheApplyState(consumedForceApplyMods, null, null);
        return new PairApplyDownloadStageResult(false, moddedPaths, Array.Empty<string>(), Array.Empty<string>());
    }

    private static void TrackDownloadedOptimizationHashes(
        IEnumerable<FileReplacementData> replacements,
        bool skipDownscaleForPair,
        bool skipDecimationForPair,
        HashSet<string> downloadedTextureHashes,
        HashSet<string> downloadedModelHashes)
    {
        foreach (var replacement in replacements)
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash))
            {
                continue;
            }

            if (!skipDownscaleForPair && replacement.GamePaths.Any(AssetPathClassifier.IsTexturePath))
            {
                downloadedTextureHashes.Add(replacement.Hash);
            }

            if (!skipDecimationForPair && replacement.GamePaths.Any(AssetPathClassifier.IsModelPath))
            {
                downloadedModelHashes.Add(replacement.Hash);
            }
        }
    }
}
