using LightlessSync.API.Data;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies penumbra mod and manipulation state before customization stage </summary>
internal sealed class PairApplyPenumbraStage : IPairApplyPenumbraStage
{
    private readonly ILogger _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly IpcManager _ipcManager;
    private readonly IPairAnimationPolicy _animationPolicy;
    private readonly Func<string> _getLogIdentifier;
    private readonly Action<CharacterData, bool, string?, string?> _cacheApplyState;
    private readonly PairPapMappingSplit _splitPapMappings;
    private readonly Action<Dictionary<(string GamePath, string? Hash), string>> _updateLastAppliedDataBytes;

    public PairApplyPenumbraStage(
        ILogger logger,
        DalamudUtilService dalamudUtil,
        IpcManager ipcManager,
        IPairAnimationPolicy animationPolicy,
        Func<string> getLogIdentifier,
        Action<CharacterData, bool, string?, string?> cacheApplyState,
        PairPapMappingSplit splitPapMappings,
        Action<Dictionary<(string GamePath, string? Hash), string>> updateLastAppliedDataBytes)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _ipcManager = ipcManager;
        _animationPolicy = animationPolicy;
        _getLogIdentifier = getLogIdentifier;
        _cacheApplyState = cacheApplyState;
        _splitPapMappings = splitPapMappings;
        _updateLastAppliedDataBytes = updateLastAppliedDataBytes;
    }

    public async Task<PairApplyPenumbraStageResult> ExecuteAsync(PairApplyPenumbraStageRequest request)
    {
        var applicationBase = request.ApplicationBase;
        var applicationId = request.ApplicationId;
        var handlerForApply = request.HandlerForApply;
        var charaData = request.CharacterData;
        var moddedPaths = request.ModdedPaths;
        var updateModdedPaths = request.UpdateModdedPaths;
        var updateManip = request.UpdateManip;
        var penumbraCollection = request.PenumbraCollection;
        var consumedForceApplyMods = request.ConsumedForceApplyMods;
        var token = request.Token;

        if (updateModdedPaths)
        {
            var objIndex = await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var gameObject = handlerForApply.GetGameObject();
                return gameObject?.ObjectIndex;
            }).ConfigureAwait(false);

            if (!objIndex.HasValue)
            {
                _logger.LogDebug("[BASE-{applicationId}] GameObject not available for {handler}, caching data for later application", applicationBase, _getLogIdentifier());
                _cacheApplyState(charaData, consumedForceApplyMods, "Game object not available for application", "GameObjectUnavailable");
                return new PairApplyPenumbraStageResult(false);
            }

            await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(_logger, penumbraCollection, objIndex.Value).ConfigureAwait(false);

            _splitPapMappings(moddedPaths, out var withoutPap, out var papOnly);
            var hasPap = papOnly.Count > 0;

            await _ipcManager.Penumbra.SetTemporaryModsAsync(
                _logger,
                applicationId,
                penumbraCollection,
                withoutPap.ToDictionary(k => k.Key.GamePath, k => k.Value, StringComparer.Ordinal)).ConfigureAwait(false);

            if (hasPap)
            {
                var removedPap = await _animationPolicy.StripIncompatiblePapAsync(handlerForApply, charaData, papOnly, token).ConfigureAwait(false);
                if (removedPap > 0)
                {
                    _logger.LogTrace("[{applicationId}] Removed {removedPap} incompatible PAP mappings found for {handler}", applicationId, removedPap, _getLogIdentifier());
                }

                var merged = new Dictionary<(string GamePath, string? Hash), string>(withoutPap, withoutPap.Comparer);
                foreach (var kv in papOnly)
                {
                    merged[kv.Key] = kv.Value;
                }

                await _ipcManager.Penumbra.SetTemporaryModsAsync(
                    _logger,
                    applicationId,
                    penumbraCollection,
                    merged.ToDictionary(k => k.Key.GamePath, k => k.Value, StringComparer.Ordinal)).ConfigureAwait(false);
            }

            _updateLastAppliedDataBytes(moddedPaths);
        }

        if (updateManip)
        {
            await _ipcManager.Penumbra.SetManipulationDataAsync(_logger, applicationId, penumbraCollection, charaData.ManipulationData).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        return new PairApplyPenumbraStageResult(true);
    }
}
