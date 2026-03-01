using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> applies per object customization batches after penumbra stage </summary>
internal sealed class PairApplyCustomizationStage : IPairApplyCustomizationStage
{
    private readonly ILogger _logger;
    private readonly Func<string> _getLogIdentifier;
    private readonly Func<KeyValuePair<ObjectKind, HashSet<PlayerChanges>>, CharacterData, CancellationToken, Guid, Task<bool>> _applyCustomizationBatch;

    public PairApplyCustomizationStage(
        ILogger logger,
        Func<string> getLogIdentifier,
        Func<KeyValuePair<ObjectKind, HashSet<PlayerChanges>>, CharacterData, CancellationToken, Guid, Task<bool>> applyCustomizationBatch)
    {
        _logger = logger;
        _getLogIdentifier = getLogIdentifier;
        _applyCustomizationBatch = applyCustomizationBatch;
    }

    public async Task<PairApplyCustomizationStageResult> ExecuteAsync(PairApplyCustomizationStageRequest request)
    {
        var applicationId = request.ApplicationId;
        var updatedData = request.UpdatedData;
        var charaData = request.CharacterData;
        var token = request.Token;
        var playerApplied = true;

        foreach (var kind in updatedData)
        {
            var applied = await _applyCustomizationBatch(kind, charaData, token, applicationId).ConfigureAwait(false);
            if (kind.Key == ObjectKind.Player)
            {
                playerApplied = applied;
                if (!applied)
                {
                    _logger.LogDebug("[{applicationId}] Player customization apply failed for {handler}, scheduling reapply", applicationId, _getLogIdentifier());
                }
            }

            token.ThrowIfCancellationRequested();
        }

        return new PairApplyCustomizationStageResult(playerApplied);
    }
}
