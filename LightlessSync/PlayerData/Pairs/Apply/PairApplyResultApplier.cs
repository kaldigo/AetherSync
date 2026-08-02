using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies success or failure outcomes to pair handler state </summary>
internal sealed class PairApplyResultApplier(
    ILogger logger,
    PlayerPerformanceService playerPerformanceService,
    IPairPerformanceSubject performanceSubject,
    PairApplyResultApplier.Runtime runtime)
{
    internal sealed record Runtime(
        Func<string> GetLogIdentifier,
        Action<CharacterData> SetRealizedData,
        Action ResetMissingModCounts,
        Action<bool> SetForceApplyCustomization,
        Action<bool> SetForceApplyMods,
        Func<bool, bool> ShouldRecomputePerformanceMetrics,
        Action MarkPerformanceMetricsClean,
        Action<CharacterData> StorePerformanceMetrics,
        Action NotifyPerformanceMetricsChanged,
        Action<DateTime> SetLastSuccessfulApplyAt,
        Action ClearFailureState,
        Action<string, string> RecordFailure);

    public void RestoreApplyIntent(bool consumedForceApplyMods)
    {
        if (!consumedForceApplyMods)
        {
            return;
        }

        runtime.SetForceApplyMods(true);
    }

    public async Task CommitApplySuccessAsync(Guid applicationId, CharacterData charaData, bool performanceMetricsReady)
    {
        bool shouldRecomputeMetrics;
        bool metricsChanged;
        using (LightlessProfiler.Measure(ProfileZone.PairApplyStateUpdate))
        {
            shouldRecomputeMetrics = runtime.ShouldRecomputePerformanceMetrics(performanceMetricsReady);
            metricsChanged = performanceMetricsReady || shouldRecomputeMetrics;

            runtime.SetRealizedData(charaData);
            runtime.ResetMissingModCounts();
            runtime.SetForceApplyCustomization(false);
            runtime.SetForceApplyMods(false);

            if (shouldRecomputeMetrics)
            {
                playerPerformanceService.CheckHeightUsageThresholds(performanceSubject, charaData);
                playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(performanceSubject, charaData, new List<DownloadFileTransfer>(), commitMetrics: true);
            }
            else if (performanceMetricsReady)
            {
                logger.LogTrace(
                    "[{applicationId}] Reusing performance metrics calculated before apply for {handler}",
                    applicationId,
                    runtime.GetLogIdentifier());
            }
            else
            {
                logger.LogTrace(
                    "[{applicationId}] Skipping performance metric recompute for {handler}: unchanged data hash and no optimization updates",
                    applicationId,
                    runtime.GetLogIdentifier());
            }
        }

        if (shouldRecomputeMetrics)
        {
            await playerPerformanceService.CheckTriangleUsageThresholds(performanceSubject, charaData).ConfigureAwait(false);
        }

        using (LightlessProfiler.Measure(ProfileZone.PairApplyFinalize))
        {
            if (metricsChanged)
            {
                runtime.MarkPerformanceMetricsClean();
            }

            runtime.StorePerformanceMetrics(charaData);
            if (metricsChanged)
            {
                runtime.NotifyPerformanceMetricsChanged();
            }

            runtime.SetLastSuccessfulApplyAt(DateTime.UtcNow);
            runtime.ClearFailureState();
            logger.LogDebug("[{applicationId}] Application finished", applicationId);
        }
    }
}
