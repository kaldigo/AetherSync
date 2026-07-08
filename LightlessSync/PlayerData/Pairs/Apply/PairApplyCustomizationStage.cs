using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies player visual batches after penumbra stage </summary>
internal sealed class PairApplyCustomizationStage(
    ILogger logger,
    PairApplyCustomizationStage.Runtime runtime)
{
    internal sealed record Runtime(
        Func<string> GetLogIdentifier,
        Func<PairApplyObjectChangeEntry, PlayerRealizationRequest, CancellationToken, Guid, PairApplyTargetReadiness, int?, Task<bool>> ApplyCustomizationBatch);

    public async Task<PairApplyCustomizationStageResult> ExecuteAsync(PairApplyCustomizationStageRequest request)
    {
        var applicationId = request.ApplicationId;
        var realization = request.Realization;
        var changeSet = realization.ChangeSet;
        var token = request.Token;
        var penumbraAssignedObjectIndex = request.PenumbraAssignedObjectIndex;
        var playerApplied = true;
        var allApplied = true;

        if (!changeSet.HasCustomizationChanges)
        {
            return new PairApplyCustomizationStageResult(playerApplied, allApplied);
        }

        foreach (var kind in changeSet.UpdatedData)
        {
            if (kind.ObjectKind is not ObjectKind.Player
                || !kind.Changes.RequiresCustomizationStage())
            {
                continue;
            }

            var applied = await runtime.ApplyCustomizationBatch(
                kind,
                realization,
                token,
                applicationId,
                request.PreparedTarget,
                penumbraAssignedObjectIndex).ConfigureAwait(false);
            if (!applied)
            {
                allApplied = false;
            }

            if (kind.ObjectKind == ObjectKind.Player)
            {
                playerApplied = applied;
                if (!applied)
                {
                    logger.LogDebug("[{applicationId}] Player customization apply failed for {handler}, scheduling reapply", applicationId, runtime.GetLogIdentifier());
                }
            }

            token.ThrowIfCancellationRequested();
        }

        return new PairApplyCustomizationStageResult(playerApplied, allApplied);
    }
}
