using LightlessSync.Interop.Ipc;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> penumbra state stage used before visual apply </summary>
internal sealed class PairApplyPenumbraStage(
    ILogger logger,
    DalamudUtilService dalamudUtil,
    IpcManager ipcManager,
    IPairAnimationPolicy animationPolicy,
    PairApplyPenumbraStage.Runtime runtime)
{
    internal sealed record Runtime(
        Func<string> GetLogIdentifier,
        Action<bool, string?, string?> CacheApplyState,
        PairPapMappingSplit SplitPapMappings,
        Func<Guid, IReadOnlyDictionary<string, string>, bool> IsModStateAlreadyApplied,
        Action<Guid, IReadOnlyDictionary<string, string>> StoreAppliedModState);

    public async Task<PairApplyPenumbraStageResult> ExecuteAsync(PairApplyPenumbraStageRequest request)
    {
        var applicationId = request.ApplicationId;
        var realization = request.Realization;
        var applicationBase = realization.ApplicationBase;
        var handlerForApply = request.HandlerForApply;
        var modApplyState = realization.DesiredModState;
        var moddedPaths = request.ModdedPaths;
        var changeSet = realization.ChangeSet;
        var penumbraCollection = request.PenumbraCollection;
        var consumedForceApplyMods = realization.ConsumedForceApplyMods;
        var token = request.Token;
        var logIdentifier = runtime.GetLogIdentifier();

        if (!changeSet.RequiresModdedPathUpdate)
            return new PairApplyPenumbraStageResult(true, null);

        if (modApplyState is null)
        {
            logger.LogWarning("[{applicationId}] Missing mod apply state for {handler} while penumbra update is required",
                applicationId,
                logIdentifier);
            runtime.CacheApplyState(consumedForceApplyMods, "Mod apply state missing for penumbra stage", "ModApplyStateMissing");
            return new PairApplyPenumbraStageResult(false, null);
        }

        var objectIndex = await dalamudUtil.RunOnFrameworkThread(() => handlerForApply.GetGameObject()?.ObjectIndex).ConfigureAwait(false);
        if (objectIndex is null)
        {
            logger.LogDebug("[{applicationId}] Unable to resolve object index for {handler} before penumbra apply",
                applicationId,
                logIdentifier);
            runtime.CacheApplyState(consumedForceApplyMods, "Handler not available for penumbra apply", "HandlerUnavailable");
            return new PairApplyPenumbraStageResult(false, null);
        }

        runtime.SplitPapMappings(moddedPaths, out var withoutPap, out var papOnly);
        var appliedModdedPaths = withoutPap;

        if (papOnly.Count > 0)
        {
            var removedPapCount = await animationPolicy
                .StripIncompatiblePapAsync(handlerForApply, realization.DesiredData, modApplyState, papOnly, token)
                .ConfigureAwait(false);
            if (removedPapCount > 0)
            {
                logger.LogDebug("[{applicationId}] Removed {count} incompatible pap or sklb mappings for {handler}",
                    applicationId,
                    removedPapCount,
                    logIdentifier);
            }

            if (papOnly.Count > 0)
            {
                foreach (var (key, value) in papOnly)
                {
                    appliedModdedPaths[key.GamePath] = value;
                }
            }
        }

        var modStateAlreadyApplied = runtime.IsModStateAlreadyApplied(penumbraCollection, appliedModdedPaths);

        token.ThrowIfCancellationRequested();
        logger.LogTrace("[{applicationId}] Applying penumbra state for {handler}", applicationId, logIdentifier);
        await ipcManager.Penumbra.AssignTemporaryCollectionAsync(logger, penumbraCollection, objectIndex.Value).ConfigureAwait(false);

        if (modStateAlreadyApplied)
        {
            logger.LogTrace(
                "[{applicationId}] Skipping temp files rewrite for {handler}: mod state already applied",
                applicationId,
                logIdentifier);
            return new PairApplyPenumbraStageResult(true, objectIndex.Value);
        }

        await ipcManager.Penumbra.SetTemporaryModsAsync(
            logger,
            applicationId,
            penumbraCollection,
            appliedModdedPaths).ConfigureAwait(false);

        runtime.StoreAppliedModState(penumbraCollection, appliedModdedPaths);
        token.ThrowIfCancellationRequested();
        logger.LogTrace("[BASE-{appBase}] Penumbra state applied for {handler}", applicationBase, logIdentifier);
        return new PairApplyPenumbraStageResult(true, objectIndex.Value);
    }
}
