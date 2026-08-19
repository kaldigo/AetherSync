using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies framework thread only customization ipc in grouped passes </summary>
internal sealed class PairFrameworkCustomizationApplicator(
    ILogger logger,
    DalamudUtilService dalamudUtil,
    IpcManager ipcManager,
    PairFrameworkCustomizationApplicator.Runtime runtime)
{
    private const PairApplyObjectChanges FrameworkCustomizationMask =
        PairApplyObjectChanges.Glamourer
        | PairApplyObjectChanges.Customize
        | PairApplyObjectChanges.Heels
        | PairApplyObjectChanges.Honorific
        | PairApplyObjectChanges.Moodles
        | PairApplyObjectChanges.PetNames;

    private const PairApplyObjectChanges BeforeManipulationFrameworkCustomizationMask =
        PairApplyObjectChanges.Glamourer;

    private const PairApplyObjectChanges PostManipulationFrameworkCustomizationMask =
        PairApplyObjectChanges.Customize
        | PairApplyObjectChanges.Heels
        | PairApplyObjectChanges.Honorific
        | PairApplyObjectChanges.Moodles
        | PairApplyObjectChanges.PetNames;

    internal sealed record Runtime(
        Func<string> GetLogIdentifier,
        Func<Guid?> GetCustomizeId,
        Action<Guid?> StoreCustomizeId,
        Func<nint, string, bool> TryApplyMoodlesOnFrameworkThread);

    private readonly record struct Batch(
        GameObjectHandler Handler,
        ObjectKind ObjectKind,
        PairApplyObjectChanges Changes,
        PlayerRealizationRequest Realization,
        Guid ApplicationId,
        int? PenumbraAssignedObjectIndex,
        Guid? CurrentCustomizeId);

    private readonly record struct BatchResult(
        bool UpdatedCustomizeId,
        Guid? CustomizeId,
        bool FailedGlamourerApply,
        bool FailedMoodlesApply);

    internal enum Pass
    {
        All,
        BeforeManipulation,
        AfterManipulation,
    }

    public Task<bool> ApplyAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PairApplyObjectChanges changes,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex,
        Pass pass = Pass.All)
    {
        var filteredChanges = changes & GetMask(pass);
        if (filteredChanges == PairApplyObjectChanges.None)
            return Task.FromResult(true);

        return ApplyCoreAsync(handler, objectKind, filteredChanges, realization, applicationId, token, penumbraAssignedObjectIndex);
    }

    public async Task ReapplyLivePoseAfterApplyAsync(
        GameObjectHandler handler,
        PairApplyIntent intent,
        PairRedrawDecision redrawDecision,
        Guid applicationId,
        CancellationToken token)
    {
        if (!ShouldReapplyLivePose(intent, redrawDecision))
        {
            return;
        }

        try
        {
            await ipcManager.LivePose.ReapplyRetainedPoseAsync(handler, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{applicationId}] Failed to restore LivePose state for {handler}", applicationId, runtime.GetLogIdentifier());
        }
    }

    internal static bool ShouldReapplyLivePose(PairApplyIntent intent, PairRedrawDecision redrawDecision)
        => intent.ForceApplyCustomization || redrawDecision != PairRedrawDecision.None;

    private static PairApplyObjectChanges GetMask(Pass pass)
        => pass switch
        {
            Pass.BeforeManipulation => BeforeManipulationFrameworkCustomizationMask,
            Pass.AfterManipulation  => PostManipulationFrameworkCustomizationMask,
            _                       => FrameworkCustomizationMask,
        };

    private async Task<bool> ApplyCoreAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PairApplyObjectChanges changes,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        token.ThrowIfCancellationRequested();
        var batch = CreateBatch(handler, objectKind, changes, realization, applicationId, penumbraAssignedObjectIndex);
        var result = await dalamudUtil
            .RunOnFrameworkThread(() => ApplyOnFrameworkThread(batch), token)
            .ConfigureAwait(false);

        StoreResult(applicationId, result);
        token.ThrowIfCancellationRequested();
        return !result.FailedGlamourerApply;
    }

    private Batch CreateBatch(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PairApplyObjectChanges changes,
        PlayerRealizationRequest realization,
        Guid applicationId,
        int? penumbraAssignedObjectIndex)
    {
        var customizeId = changes.Has(PlayerChanges.Customize)
            ? runtime.GetCustomizeId()
            : null;

        return new Batch(
            handler,
            objectKind,
            changes,
            realization,
            applicationId,
            penumbraAssignedObjectIndex,
            customizeId);
    }

    private void StoreResult(Guid applicationId, BatchResult result)
    {
        if (result.UpdatedCustomizeId)
            runtime.StoreCustomizeId(result.CustomizeId);

        if (result.FailedMoodlesApply)
        {
            logger.LogTrace(
                "[{applicationId}] Skipping Moodles apply for {handler}: target unavailable or failed to capture baseline snapshot",
                applicationId,
                runtime.GetLogIdentifier());
        }
    }

    private BatchResult ApplyOnFrameworkThread(Batch batch)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.PairFrameworkCustomization);
        dalamudUtil.EnsureIsOnFramework();

        var changes = batch.Changes;
        var handler = batch.Handler;
        var objectKind = batch.ObjectKind;
        var realization = batch.Realization;
        var address = handler.Address;
        Guid? nextCustomizeId = null;
        var updatedCustomizeId = false;
        var failedGlamourerApply = false;
        var failedMoodlesApply = false;

        if (changes.Has(PlayerChanges.Glamourer))
        {
            realization.TryGetObjectValue(PairChangeType.Glamourer, objectKind, out var glamourerData);
            failedGlamourerApply = !ipcManager.Glamourer.ApplyAllOrRevertDirectOnFrameworkThread(
                logger,
                handler,
                glamourerData,
                batch.ApplicationId,
                batch.PenumbraAssignedObjectIndex);
        }

        if (changes.Has(PlayerChanges.Customize))
        {
            realization.TryGetObjectValue(PairChangeType.CustomizePlus, objectKind, out var customizePlusData);
            nextCustomizeId = ipcManager.CustomizePlus.ApplyOrRevertOnFrameworkThread(address, customizePlusData, batch.CurrentCustomizeId);
            updatedCustomizeId = true;
        }

        if (changes.Has(PlayerChanges.Heels))
            ipcManager.Heels.SetOffsetForPlayerOnFrameworkThread(address, realization.GetSharedValue(PairChangeType.Heels));

        if (changes.Has(PlayerChanges.Honorific))
            ipcManager.Honorific.SetTitleOnFrameworkThread(address, realization.GetSharedValue(PairChangeType.Honorific));

        if (changes.Has(PlayerChanges.Moodles))
            failedMoodlesApply = !runtime.TryApplyMoodlesOnFrameworkThread(address, realization.GetSharedValue(PairChangeType.Moodles));

        if (changes.Has(PlayerChanges.PetNames))
            ipcManager.PetNames.SetPlayerDataOnFrameworkThread(address, realization.GetSharedValue(PairChangeType.PetNames));

        return new BatchResult(updatedCustomizeId, nextCustomizeId, failedGlamourerApply, failedMoodlesApply);
    }
}
