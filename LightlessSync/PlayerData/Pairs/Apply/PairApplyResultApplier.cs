using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies success or failure outcomes to pair handler state </summary>
internal sealed class PairApplyResultApplier : IPairApplyResultApplier
{
    private readonly ILogger _logger;
    private readonly Func<string> _getLogIdentifier;
    private readonly Action<CharacterData> _setCachedData;
    private readonly Action _resetMissingModCounts;
    private readonly Action<bool> _setForceApplyCustomization;
    private readonly Action<bool> _setForceApplyMods;
    private readonly Func<string, bool, bool> _shouldRecomputePerformanceMetrics;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly IPairPerformanceSubject _performanceSubject;
    private readonly Action _markPerformanceMetricsClean;
    private readonly Action<CharacterData> _storePerformanceMetrics;
    private readonly Action<DateTime> _setLastSuccessfulApplyAt;
    private readonly Action _clearFailureState;
    private readonly Action<string, string> _recordFailure;

    public PairApplyResultApplier(
        ILogger logger,
        Func<string> getLogIdentifier,
        Action<CharacterData> setCachedData,
        Action resetMissingModCounts,
        Action<bool> setForceApplyCustomization,
        Action<bool> setForceApplyMods,
        Func<string, bool, bool> shouldRecomputePerformanceMetrics,
        PlayerPerformanceService playerPerformanceService,
        IPairPerformanceSubject performanceSubject,
        Action markPerformanceMetricsClean,
        Action<CharacterData> storePerformanceMetrics,
        Action<DateTime> setLastSuccessfulApplyAt,
        Action clearFailureState,
        Action<string, string> recordFailure)
    {
        _logger = logger;
        _getLogIdentifier = getLogIdentifier;
        _setCachedData = setCachedData;
        _resetMissingModCounts = resetMissingModCounts;
        _setForceApplyCustomization = setForceApplyCustomization;
        _setForceApplyMods = setForceApplyMods;
        _shouldRecomputePerformanceMetrics = shouldRecomputePerformanceMetrics;
        _playerPerformanceService = playerPerformanceService;
        _performanceSubject = performanceSubject;
        _markPerformanceMetricsClean = markPerformanceMetricsClean;
        _storePerformanceMetrics = storePerformanceMetrics;
        _setLastSuccessfulApplyAt = setLastSuccessfulApplyAt;
        _clearFailureState = clearFailureState;
        _recordFailure = recordFailure;
    }

    public void CacheApplyState(
        CharacterData charaData,
        bool consumedForceApplyMods = false,
        string? failureReason = null,
        string? failureCondition = null)
    {
        _setCachedData(charaData);

        if (!string.IsNullOrWhiteSpace(failureReason))
        {
            _recordFailure(failureReason, string.IsNullOrWhiteSpace(failureCondition) ? "Unknown" : failureCondition);
        }

        RestoreApplyIntent(consumedForceApplyMods);
    }

    public void RestoreApplyIntent(bool consumedForceApplyMods)
    {
        if (!consumedForceApplyMods)
        {
            return;
        }

        _setForceApplyMods(true);
    }

    public async Task CommitApplySuccessAsync(Guid applicationId, CharacterData charaData, bool forceRecomputeMetrics)
    {
        var shouldRecomputeMetrics = _shouldRecomputePerformanceMetrics(charaData.DataHash.Value, forceRecomputeMetrics);

        _setCachedData(charaData);
        _resetMissingModCounts();
        _setForceApplyCustomization(false);
        _setForceApplyMods(false);

        if (shouldRecomputeMetrics)
        {
            _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(_performanceSubject, charaData, new List<DownloadFileTransfer>(), commitMetrics: true);
            await _playerPerformanceService.CheckTriangleUsageThresholds(_performanceSubject, charaData).ConfigureAwait(false);
            _markPerformanceMetricsClean();
        }
        else
        {
            _logger.LogTrace(
                "[{applicationId}] Skipping performance metric recompute for {handler}: unchanged data hash and no optimization updates",
                applicationId,
                _getLogIdentifier());
        }

        _storePerformanceMetrics(charaData);
        _setLastSuccessfulApplyAt(DateTime.UtcNow);
        _clearFailureState();
        _logger.LogDebug("[{applicationId}] Application finished", applicationId);
    }
}
