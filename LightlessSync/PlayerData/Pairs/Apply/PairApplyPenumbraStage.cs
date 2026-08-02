using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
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
        Action<Guid, IReadOnlyDictionary<string, string>> StoreAppliedModState,
        Func<Guid, string, bool> IsManipulationAlreadyApplied,
        Action<Guid, string> StoreAppliedManipulation);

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

        int? objectIndex;
        using (OperationTimingProfile.MeasureCurrent("penumbra.object_index"))
        {
            objectIndex = request.PreparedTarget.Matches(handlerForApply)
                ? request.PreparedTarget.ObjectIndex
                : await dalamudUtil
                    .RunOnFrameworkThread<int?>(
                        () => IpcTargetResolver.TryGetGameObjectIndex(handlerForApply, out var index) ? index : null,
                        token)
                    .ConfigureAwait(false);
        }

        if (objectIndex is null)
        {
            logger.LogDebug("[{applicationId}] Unable to resolve object index for {handler} before penumbra apply",
                applicationId,
                logIdentifier);
            runtime.CacheApplyState(consumedForceApplyMods, "Handler not available for penumbra apply", "HandlerUnavailable");
            return new PairApplyPenumbraStageResult(false, null);
        }

        Dictionary<string, string> withoutPap;
        Dictionary<(string GamePath, string? Hash), string> papOnly;
        using (OperationTimingProfile.MeasureCurrent("penumbra.pap_split"))
        {
            runtime.SplitPapMappings(moddedPaths, out withoutPap, out papOnly);
        }

        var appliedModdedPaths = withoutPap;

        if (papOnly.Count > 0)
        {
            int removedPapCount;
            using (OperationTimingProfile.MeasureCurrent("penumbra.pap_filter"))
            {
                removedPapCount = await animationPolicy
                    .StripIncompatiblePapAsync(handlerForApply, realization.DesiredData, modApplyState, papOnly, token)
                    .ConfigureAwait(false);
            }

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

        var manipulationData = realization.GetSharedValue(PairChangeType.Manipulation);
        var modStateAlreadyApplied = runtime.IsModStateAlreadyApplied(penumbraCollection, appliedModdedPaths);
        var manipulationAlreadyApplied = runtime.IsManipulationAlreadyApplied(penumbraCollection, manipulationData);
        var updateState = !modStateAlreadyApplied || !manipulationAlreadyApplied;

        token.ThrowIfCancellationRequested();
        logger.LogTrace("[{applicationId}] Applying penumbra state for {handler}", applicationId, logIdentifier);
        bool applied;
        using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_state"))
        {
            applied = await ipcManager.Penumbra.ApplyTemporaryCollectionStateAsync(
                logger,
                applicationId,
                new PenumbraTemporaryCollectionState(
                    penumbraCollection,
                    objectIndex.Value,
                    AssignCollection: true,
                    ModPaths: appliedModdedPaths,
                    ManipulationData: manipulationData,
                    UpdateState: updateState),
                token).ConfigureAwait(false);
        }

        if (!applied)
        {
            runtime.CacheApplyState(consumedForceApplyMods, "Penumbra temporary state apply failed", "PenumbraApplyFailed");
            return new PairApplyPenumbraStageResult(false, null);
        }

        if (!modStateAlreadyApplied)
        {
            runtime.StoreAppliedModState(penumbraCollection, appliedModdedPaths);
        }

        if (!manipulationAlreadyApplied)
        {
            runtime.StoreAppliedManipulation(penumbraCollection, manipulationData);
        }

        if (!updateState)
        {
            logger.LogTrace(
                "[{applicationId}] Skipping temp state rewrite for {handler}: collection state already applied",
                applicationId,
                logIdentifier);
            return new PairApplyPenumbraStageResult(true, objectIndex.Value);
        }

        token.ThrowIfCancellationRequested();
        logger.LogTrace("[BASE-{appBase}] Penumbra state applied for {handler}", applicationBase, logIdentifier);
        return new PairApplyPenumbraStageResult(true, objectIndex.Value);
    }
}
