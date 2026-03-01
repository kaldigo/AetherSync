using LightlessSync.API.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> download orchestration stage used before apply dispatch </summary>
internal sealed class PairApplyDownloadStage : IPairApplyDownloadStage
{
    private readonly ILogger _logger;
    private readonly LightlessMediator _mediator;
    private readonly FileDownloadManager _downloadManager;
    private readonly IPairApplyQueue _applyQueue;
    private readonly Func<string> _getLogIdentifier;
    private readonly Func<string?> _getPlayerName;
    private readonly Func<UserData> _getPrimaryUserData;
    private readonly Func<UserData> _getPrimaryUserDataSafe;
    private readonly Func<string> _getIdent;
    private readonly Func<bool> _shouldSkipDownscale;
    private readonly Func<bool> _shouldSkipDecimation;
    private readonly Func<Guid, CharacterData, CancellationToken, PairAssetResolutionResult> _resolveAssets;
    private readonly Func<HashSet<string>> _snapshotForbiddenHashes;
    private readonly Func<string, HashSet<string>?, bool> _isForbiddenHash;
    private readonly Func<Task?> _getPairDownloadTask;
    private readonly Action<Task?> _setPairDownloadTask;
    private readonly Func<string?> _getLastDownloadCancelReason;
    private readonly Func<DateTime?> _getLastDownloadCancelAt;
    private readonly Action<IEnumerable<DownloadFileTransfer>> _persistDownloadRawSizes;
    private readonly Func<CharacterData, List<DownloadFileTransfer>, bool> _checkVramThresholds;
    private readonly Func<CharacterData, Task<bool>> _checkBothThresholds;
    private readonly Action<string, string> _recordFailure;
    private readonly Action<CharacterData, bool, string?, string?> _cacheApplyState;
    private readonly Action<bool> _restoreApplyIntent;
    private readonly Action<Guid, CharacterData, IReadOnlyCollection<string>, IReadOnlyCollection<string>, CancellationToken> _scheduleOptimizationCompletionReapply;
    private readonly Func<GameObjectHandler?> _getCharaHandler;
    private readonly Action _clearDownload;

    public PairApplyDownloadStage(
        ILogger logger,
        LightlessMediator mediator,
        FileDownloadManager downloadManager,
        IPairApplyQueue applyQueue,
        Func<string> getLogIdentifier,
        Func<string?> getPlayerName,
        Func<UserData> getPrimaryUserData,
        Func<UserData> getPrimaryUserDataSafe,
        Func<string> getIdent,
        Func<bool> shouldSkipDownscale,
        Func<bool> shouldSkipDecimation,
        Func<Guid, CharacterData, CancellationToken, PairAssetResolutionResult> resolveAssets,
        Func<HashSet<string>> snapshotForbiddenHashes,
        Func<string, HashSet<string>?, bool> isForbiddenHash,
        Func<Task?> getPairDownloadTask,
        Action<Task?> setPairDownloadTask,
        Func<string?> getLastDownloadCancelReason,
        Func<DateTime?> getLastDownloadCancelAt,
        Action<IEnumerable<DownloadFileTransfer>> persistDownloadRawSizes,
        Func<CharacterData, List<DownloadFileTransfer>, bool> checkVramThresholds,
        Func<CharacterData, Task<bool>> checkBothThresholds,
        Action<string, string> recordFailure,
        Action<CharacterData, bool, string?, string?> cacheApplyState,
        Action<bool> restoreApplyIntent,
        Action<Guid, CharacterData, IReadOnlyCollection<string>, IReadOnlyCollection<string>, CancellationToken> scheduleOptimizationCompletionReapply,
        Func<GameObjectHandler?> getCharaHandler,
        Action clearDownload)
    {
        _logger = logger;
        _mediator = mediator;
        _downloadManager = downloadManager;
        _applyQueue = applyQueue;
        _getLogIdentifier = getLogIdentifier;
        _getPlayerName = getPlayerName;
        _getPrimaryUserData = getPrimaryUserData;
        _getPrimaryUserDataSafe = getPrimaryUserDataSafe;
        _getIdent = getIdent;
        _shouldSkipDownscale = shouldSkipDownscale;
        _shouldSkipDecimation = shouldSkipDecimation;
        _resolveAssets = resolveAssets;
        _snapshotForbiddenHashes = snapshotForbiddenHashes;
        _isForbiddenHash = isForbiddenHash;
        _getPairDownloadTask = getPairDownloadTask;
        _setPairDownloadTask = setPairDownloadTask;
        _getLastDownloadCancelReason = getLastDownloadCancelReason;
        _getLastDownloadCancelAt = getLastDownloadCancelAt;
        _persistDownloadRawSizes = persistDownloadRawSizes;
        _checkVramThresholds = checkVramThresholds;
        _checkBothThresholds = checkBothThresholds;
        _recordFailure = recordFailure;
        _cacheApplyState = cacheApplyState;
        _restoreApplyIntent = restoreApplyIntent;
        _scheduleOptimizationCompletionReapply = scheduleOptimizationCompletionReapply;
        _getCharaHandler = getCharaHandler;
        _clearDownload = clearDownload;
    }

    public async Task<PairApplyDownloadStageResult> ExecuteAsync(PairApplyDownloadStageRequest request)
    {
        var applicationBase = request.ApplicationBase;
        var charaData = request.CharacterData;
        var updatedData = request.UpdatedData;
        var updateModdedPaths = request.UpdateModdedPaths;
        var downloadToken = request.DownloadToken;
        var consumedForceApplyMods = request.ConsumedForceApplyMods;
        Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];

        if (!updateModdedPaths)
        {
            return new PairApplyDownloadStageResult(true, moddedPaths);
        }

        bool skipDownscaleForPair = _shouldSkipDownscale();
        bool skipDecimationForPair = _shouldSkipDecimation();
        var user = _getPrimaryUserData();

        // bounded retry loop: resolve cache map, download missing hashes, then recalc unresolved entries
        int attempts = 0;
        var downloadedTextureHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var downloadedModelHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolution = _resolveAssets(applicationBase, charaData, downloadToken);
        List<FileReplacementData> toDownloadReplacements = resolution.MissingFiles;
        moddedPaths = resolution.ModdedDictionary;

        while (toDownloadReplacements.Count > 0 && attempts++ <= 10 && !downloadToken.IsCancellationRequested)
        {
            var pairDownloadTask = _getPairDownloadTask();
            if (pairDownloadTask != null && !pairDownloadTask.IsCompleted)
            {
                _logger.LogDebug("[BASE-{appBase}] Finishing prior running download task for player {name}, {kind}", applicationBase, _getPlayerName(), updatedData);
                try
                {
                    await pairDownloadTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogDebug("[BASE-{appBase}] Prior download task canceled for {handler} (reason={reason}, at={at})",
                        applicationBase,
                        _getLogIdentifier(),
                        _getLastDownloadCancelReason() ?? "unknown",
                        _getLastDownloadCancelAt()?.ToString("O") ?? "n/a");
                }
            }

            if (!_downloadManager.IsReady)
            {
                _logger.LogDebug("[BASE-{appBase}] File transfer not initialized for {handler}, returning", applicationBase, _getLogIdentifier());
                _cacheApplyState(charaData, consumedForceApplyMods, "File transfer not initialized", "FileTransferNotInitialized");
                return new PairApplyDownloadStageResult(false, moddedPaths);
            }

            _logger.LogDebug("[BASE-{appBase}] Downloading missing files for player {name}, {kind}", applicationBase, _getPlayerName(), updatedData);

            _mediator.Publish(new EventMessage(new Event(_getPlayerName(), user, nameof(PairHandler), EventSeverity.Informational,
                $"Starting download for {toDownloadReplacements.Count} files")));

            var handlerForDownload = _getCharaHandler();
            var toDownloadFiles = await _downloadManager.InitiateDownloadList(handlerForDownload!, toDownloadReplacements, downloadToken).ConfigureAwait(false);

            var ownerUid = _getPrimaryUserDataSafe().UID;
            if (string.IsNullOrWhiteSpace(ownerUid))
            {
                ownerUid = _getIdent();
            }

            _persistDownloadRawSizes(toDownloadFiles);

            if (!_checkVramThresholds(charaData, toDownloadFiles))
            {
                _recordFailure("Auto pause triggered by VRAM usage thresholds", "VRAMThreshold");
                _clearDownload();
                _restoreApplyIntent(consumedForceApplyMods);
                return new PairApplyDownloadStageResult(false, moddedPaths);
            }

            var nextDownloadTask = _downloadManager.DownloadFiles(handlerForDownload, toDownloadReplacements, toDownloadFiles, downloadToken, skipDownscaleForPair, skipDecimationForPair, ownerUid: ownerUid);
            _setPairDownloadTask(nextDownloadTask);
            _applyQueue.SignalIdleStateChanged();
            _ = nextDownloadTask.ContinueWith(
                _ => _applyQueue.SignalIdleStateChanged(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            await nextDownloadTask.ConfigureAwait(false);

            if (downloadToken.IsCancellationRequested)
            {
                _logger.LogTrace("[BASE-{appBase}] Detected cancellation", applicationBase);
                _cacheApplyState(charaData, consumedForceApplyMods, null, null);
                return new PairApplyDownloadStageResult(false, moddedPaths);
            }

            foreach (var replacement in toDownloadReplacements)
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

            resolution = _resolveAssets(applicationBase, charaData, downloadToken);
            toDownloadReplacements = resolution.MissingFiles;
            moddedPaths = resolution.ModdedDictionary;

            var forbiddenHashes = _snapshotForbiddenHashes();
            if (toDownloadReplacements.TrueForAll(c => _isForbiddenHash(c.Hash, forbiddenHashes)))
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), downloadToken).ConfigureAwait(false);
        }

        if (toDownloadReplacements.Count > 0)
        {
            _logger.LogDebug(
                "[BASE-{appBase}] Continuing apply for {handler} with {missing} unresolved replacement hashes after retries",
                applicationBase,
                _getLogIdentifier(),
                toDownloadReplacements.Count);
        }

        if (!await _checkBothThresholds(charaData).ConfigureAwait(false))
        {
            _recordFailure("Auto pause triggered by performance thresholds", "PerformanceThreshold");
            _restoreApplyIntent(consumedForceApplyMods);
            return new PairApplyDownloadStageResult(false, moddedPaths);
        }

        _scheduleOptimizationCompletionReapply(applicationBase, charaData, downloadedTextureHashes, downloadedModelHashes, downloadToken);
        return new PairApplyDownloadStageResult(true, moddedPaths);
    }
}
