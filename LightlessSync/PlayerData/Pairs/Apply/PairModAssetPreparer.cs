using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Immutable;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Resolves, downloads, and optimizes one pair's mod assets before apply.</summary>
    internal sealed class PairModAssetPreparer(
        ILogger logger,
        LightlessMediator mediator,
        FileDownloadManager downloadManager,
        FileCacheManager fileCacheManager,
        PairAssetResolver assetResolver,
        PlayerPerformanceService playerPerformanceService,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        LightlessConfigService lightlessConfigService,
        TextureDownscaleService textureDownscaleService,
        PairProcessingLimiter pairProcessingLimiter,
        IPairPerformanceSubject performanceSubject,
        CancellationToken pairLifetimeToken)
    {
        public async Task<PairAssetPreparationOutcome> PrepareAsync(PlayerRealizationPlan plan,
            GameObjectHandler? handler, CancellationToken cancellationToken)
        {
            var applicationBase = plan.ApplicationBase;
            var moddedPaths = new Dictionary<(string GamePath, string? Hash), string>();
            PairAssetResolutionResult? latestResolution = null;

            PairAssetsBlocked Block(PairAssetPreparationFailureKind kind, string reason)
            {
                return new PairAssetsBlocked(new PairAssetPreparationFailure(kind, reason), latestResolution);
            }

            if (!plan.ChangeSet.RequiresModdedPathUpdate)
            {
                return new PairAssetsReady(plan.DesiredSnapshot, moddedPaths, PairPostApplyOptimization.Empty);
            }

            var ownerKey = GetOwnerKey(performanceSubject);
            var priority = GetDownloadPriority(performanceSubject);
            var optimizationPolicy = CaptureOptimizationPolicy(performanceSubject);
            var originalTextureHashes = CaptureOriginalAssetHashes(
                plan.DesiredSnapshot, performanceSubject.ShouldUseOriginalTexture);
            var originalModelHashes = CaptureOriginalAssetHashes(
                plan.DesiredSnapshot, performanceSubject.ShouldUseOriginalModel);

            var resolutionSession = assetResolver.CreateResolutionSession(applicationBase, plan.DesiredSnapshot,
                originalTextureHashes, originalModelHashes, optimizationPolicy.OptimizeTextures);
            var cachedTransfers = new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase);
            List<FileReplacementData> pendingReplacements = [];
            var resolveAttempts = 0;
            var noProgressAttempts = 0;
            IAsyncDisposable preparationLease;
            using (OperationTimingProfile.MeasureCurrent("download.wait_pair_slot"))
            {
                preparationLease = await pairProcessingLimiter
                    .AcquirePreparationAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            await using var preparationLeaseScope = preparationLease;
            cancellationToken.ThrowIfCancellationRequested();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using (OperationTimingProfile.MeasureCurrent("download.resolve"))
                {
                    latestResolution = await assetResolver.RealizePendingAsync(resolutionSession, cancellationToken)
                        .ConfigureAwait(false);
                    pendingReplacements = latestResolution.Value.MissingFiles;
                    moddedPaths = latestResolution.Value.ModdedDictionary;
                }

                if (pendingReplacements.Count == 0 || resolveAttempts++ >= 10)
                {
                    break;
                }

                if (!downloadManager.IsReady)
                {
                    return Block(PairAssetPreparationFailureKind.FileTransferNotInitialized,
                        "File transfer not initialized");
                }

                if (handler is not { Address: not 0 })
                {
                    return Block(PairAssetPreparationFailureKind.HandlerUnavailable, "Handler not available for download");
                }

                DownloadPreparationResult preparation;
                using (OperationTimingProfile.MeasureCurrent("download.prepare"))
                {
                    preparation = await downloadManager
                        .PrepareDownloadsAsync(handler, pendingReplacements, cachedTransfers, cancellationToken, ownerKey,
                            optimizationPolicy.OptimizeTextures, originalTextureHashes)
                        .ConfigureAwait(false);
                }

                foreach (var transfer in preparation.DiscoveredTransfers)
                {
                    if (!string.IsNullOrWhiteSpace(transfer.Hash))
                    {
                        cachedTransfers[transfer.Hash] = transfer;
                    }
                }

                if (preparation.Disposition == DownloadPreparationDisposition.ResolvePending)
                {
                    noProgressAttempts = 0;
                    continue;
                }

                if (preparation.Disposition == DownloadPreparationDisposition.WaitForStateChange)
                {
                    var timeout = ResolveWaitTimeout(preparation.WaitReason, ++noProgressAttempts);
                    using (OperationTimingProfile.MeasureCurrent("download.wait_state"))
                    {
                        await downloadManager
                            .WaitForDownloadStateChangeAsync(preparation.ObservedStateVersion, timeout, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    continue;
                }

                if (preparation.Disposition != DownloadPreparationDisposition.ExecuteTransfers)
                {
                    throw new InvalidOperationException(
                        $"Unsupported download preparation disposition: {preparation.Disposition}");
                }

                noProgressAttempts = 0;
                var transfers = preparation.Transfers.ToList();
                mediator.Publish(new EventMessage(new Event(performanceSubject.PlayerName, performanceSubject.UserData,
                    nameof(PairHandler), EventSeverity.Informational, $"Starting download for {transfers.Count} files")));
                foreach (var transfer in transfers)
                {
                    if (!string.IsNullOrWhiteSpace(transfer.Hash) && transfer.TotalRaw > 0)
                    {
                        fileCacheManager.UpdateSizeInfo(transfer.Hash, transfer.TotalRaw);
                    }
                }

                if (!playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(performanceSubject, plan.DesiredSnapshot,
                        transfers, false))
                {
                    downloadManager.ClearCharacterDownloads(ownerKey);
                    return Block(PairAssetPreparationFailureKind.VRAMThreshold,
                        "Auto pause triggered by VRAM usage thresholds");
                }

                if (handler is not { Address: not 0 } downloadHandler)
                {
                    return Block(PairAssetPreparationFailureKind.HandlerUnavailable, "Handler not available for download");
                }

                using (OperationTimingProfile.MeasureCurrent("download.execute"))
                {
                    var downloadResult = await downloadManager.DownloadFiles(
                            preparation.Connection
                            ?? throw new InvalidOperationException("Download preparation has no connection"),
                            downloadHandler,
                            pendingReplacements,
                            transfers,
                            cancellationToken,
                            true, true, ownerKey, priority,
                            preparation.Xubc7OutputPolicies, preparation.OriginalTextureHashes)
                        .ConfigureAwait(false);
                    if (downloadResult.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
                    {
                        return Block(PairAssetPreparationFailureKind.StorageUnavailable,
                            "Storage does not have enough free space for required character files");
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (pendingReplacements.Count > 0)
            {
                logger.LogDebug(
                    "[BASE-{appBase}] Retaining desired mod state for {handler} because {missing} replacement hashes remain unresolved",
                    applicationBase, GetLogIdentifier(performanceSubject), pendingReplacements.Count);
                return Block(PairAssetPreparationFailureKind.AssetResolutionPending,
                    "Required character files are still unavailable");
            }

            var preparedSnapshot = ProjectRealizedFiles(plan.DesiredSnapshot, moddedPaths);
            var scheduled = ScheduleAssetOptimization(preparedSnapshot, optimizationPolicy, originalTextureHashes,
                originalModelHashes, pairLifetimeToken);
            if (scheduled.TextureHashes.Count > 0 && optimizationPolicy.WaitForTexturesBeforeApply)
            {
                using (OperationTimingProfile.MeasureCurrent("download.wait_texture_jobs"))
                {
                    latestResolution = await PairAwaitedTextureOptimization.RefreshAsync(resolutionSession,
                            latestResolution.Value, scheduled,
                            (hashes, token) => textureDownscaleService.WaitForPendingJobsAsync(hashes, token),
                            textureDownscaleService.GetOutputVersion,
                            assetResolver.RealizePendingAsync, cancellationToken)
                        .ConfigureAwait(false);
                }

                pendingReplacements = latestResolution.Value.MissingFiles;
                moddedPaths = latestResolution.Value.ModdedDictionary;
                if (pendingReplacements.Count > 0)
                {
                    return Block(PairAssetPreparationFailureKind.AssetResolutionPending,
                        "Optimized character files could not be resolved");
                }

                preparedSnapshot = ProjectRealizedFiles(plan.DesiredSnapshot, moddedPaths);
            }

            var postApplyOptimization = PairPostApplyOptimization.From(
                scheduled, optimizationPolicy.WaitForTexturesBeforeApply);
            PlayerPerformanceCheckResult performanceCheck;
            using (OperationTimingProfile.MeasureCurrent("download.thresholds"))
            {
                performanceCheck = playerPerformanceService
                    .EvaluatePerformanceThresholds(performanceSubject, preparedSnapshot, cancellationToken, moddedPaths);
            }

            return performanceCheck.Allowed
                ? new PairAssetsReady(preparedSnapshot, moddedPaths, postApplyOptimization, latestResolution,
                    performanceCheck.Measurement)
                : Block(PairAssetPreparationFailureKind.PerformanceThreshold,
                    "Auto pause triggered by performance thresholds");
        }

        internal static CharacterSyncSnapshot ProjectRealizedFiles(CharacterSyncSnapshot desired,
            IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths)
        {
            CharacterSyncBuilder? builder = null;
            foreach (var objectKind in PairTrackedObjectKinds.All)
            {
                ImmutableArray<NormalizedFileReplacement> files =
                    desired.GetFiles(API.Data.Enum.PairChangeType.ModdedPaths, objectKind);
                ImmutableArray<NormalizedFileReplacement>.Builder? realized = null;
                for (int index = 0; index < files.Length; index++)
                {
                    NormalizedFileReplacement replacement = files[index];
                    string? lookupHash = replacement.FileSwapPath.Length > 0 ? null : replacement.Hash;
                    int firstMissing = 0;
                    while (firstMissing < replacement.GamePaths.Length
                        && moddedPaths.ContainsKey((replacement.GamePaths[firstMissing], lookupHash)))
                    {
                        firstMissing++;
                    }

                    if (replacement.GamePaths.Length > 0 && firstMissing == replacement.GamePaths.Length)
                    {
                        realized?.Add(replacement);
                        continue;
                    }

                    if (realized is null)
                    {
                        realized = ImmutableArray.CreateBuilder<NormalizedFileReplacement>(files.Length);
                        for (int previous = 0; previous < index; previous++)
                        {
                            realized.Add(files[previous]);
                        }
                    }

                    ImmutableArray<string>.Builder? gamePaths = null;
                    if (firstMissing > 0)
                    {
                        gamePaths = ImmutableArray.CreateBuilder<string>();
                        for (int pathIndex = 0; pathIndex < firstMissing; pathIndex++)
                        {
                            gamePaths.Add(replacement.GamePaths[pathIndex]);
                        }
                    }

                    for (int pathIndex = firstMissing + 1; pathIndex < replacement.GamePaths.Length; pathIndex++)
                    {
                        string gamePath = replacement.GamePaths[pathIndex];
                        if (moddedPaths.ContainsKey((gamePath, lookupHash)))
                        {
                            gamePaths ??= ImmutableArray.CreateBuilder<string>();
                            gamePaths.Add(gamePath);
                        }
                    }

                    if (gamePaths is not null)
                    {
                        realized.Add(new NormalizedFileReplacement(replacement.Hash, replacement.FileSwapPath,
                            gamePaths.ToImmutable()));
                    }
                }

                if (realized is not null)
                {
                    builder ??= new CharacterSyncBuilder(desired);
                    builder.SetFiles(API.Data.Enum.PairChangeType.ModdedPaths, objectKind, realized.ToImmutable());
                }
            }

            return builder?.Build() ?? desired;
        }

        private static TimeSpan ResolveWaitTimeout(DownloadPreparationWaitReason reason, int noProgressAttempts)
        {
            return reason switch
            {
                DownloadPreparationWaitReason.DownloadInProgress => TimeSpan.FromSeconds(10),
                DownloadPreparationWaitReason.MetadataUnavailable => TimeSpan.FromMilliseconds(noProgressAttempts switch
                {
                    <= 1 => 100,
                    2 => 250,
                    3 => 500,
                    4 => 1000,
                    _ => 2000
                }),
                _ => TimeSpan.Zero
            };
        }

        private PairAssetOptimizationScheduleResult ScheduleAssetOptimization(CharacterSyncSnapshot snapshot,
            AssetOptimizationPolicy policy, IReadOnlySet<string> originalTextureHashes,
            IReadOnlySet<string> originalModelHashes, CancellationToken cancellationToken)
        {
            if (!policy.OptimizeTextures && !policy.OptimizeModels)
            {
                return PairAssetOptimizationScheduleResult.Empty;
            }

            var targets = assetOptimizationScheduler.CollectTargets(snapshot, policy.OptimizeTextures, policy.OptimizeModels);
            return assetOptimizationScheduler.Schedule(targets, policy.OptimizeTextures, policy.OptimizeModels, false,
                originalTextureHashes.Contains, originalModelHashes.Contains, AssetProcessingPriority.Foreground,
                cancellationToken);
        }

        private AssetOptimizationPolicy CaptureOptimizationPolicy(IPairPerformanceSubject subject)
        {
            var config = playerPerformanceConfigService.Current;
            var isPreferred = subject.IsDirectlyPaired && subject.HasStickyPermissions;
            return new AssetOptimizationPolicy(
                PairOptimizationService.IsTextureOptimizationEnabled(config) &&
                !(config.SkipTextureDownscaleForPreferredPairs && isPreferred),
                config.EnableModelDecimation && !(config.SkipModelDecimationForPreferredPairs && isPreferred),
                config.OptimizeTexturesBeforeApply);
        }

        private DownloadPriority GetDownloadPriority(IPairPerformanceSubject subject)
        {
            if (!lightlessConfigService.Current.PrioritizeDirectAndPreferredPairDownloads)
            {
                return DownloadPriority.Normal;
            }

            return subject.IsDirectlyPaired || subject.HasStickyPermissions
                ? DownloadPriority.High
                : DownloadPriority.Normal;
        }

        private static string GetOwnerKey(IPairPerformanceSubject subject)
        {
            return !string.IsNullOrWhiteSpace(subject.UserData.UID) ? subject.UserData.UID : subject.Ident;
        }

        private static string GetLogIdentifier(IPairPerformanceSubject subject)
        {
            var alias = string.IsNullOrEmpty(subject.UserData.AliasOrUID) ? subject.Ident : subject.UserData.AliasOrUID;
            return string.Equals(alias, subject.Ident, StringComparison.Ordinal) ? alias : $"{alias} ({subject.Ident})";
        }

        private static HashSet<string> CaptureOriginalAssetHashes(CharacterSyncSnapshot snapshot,
            Func<string, bool> shouldUseOriginal)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var objectKind in PairTrackedObjectKinds.All)
            {
                result.UnionWith(snapshot.GetFiles(API.Data.Enum.PairChangeType.ModdedPaths, objectKind)
                    .Where(replacement =>
                        !string.IsNullOrWhiteSpace(replacement.Hash) && shouldUseOriginal(replacement.Hash))
                    .Select(static replacement => replacement.Hash));
            }

            return result;
        }

        private readonly record struct AssetOptimizationPolicy(
            bool OptimizeTextures,
            bool OptimizeModels,
            bool WaitForTexturesBeforeApply);
    }
}
