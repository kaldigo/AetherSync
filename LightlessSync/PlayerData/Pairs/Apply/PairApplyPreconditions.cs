using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> pre dispatch apply checks with delegate callbacks </summary>
internal sealed class PairApplyPreconditions(
    ILogger logger,
    PairApplyPreconditions.Runtime runtime)
{
    private const string ApplyCharacterDataOperation = "ApplyCharacterData";

    internal sealed record Runtime(
        Func<UserData> GetPrimaryUserData,
        Func<string, Guid, bool> BlockIfBlacklisted,
        Action SetLastApplyAttemptAtNow,
        Action ClearFailureState,
        Func<Guid, PairInboundUpdate, bool> TryValidateInboundUpdateForApply,
        Func<Guid, PairInboundUpdate, IReadOnlyList<PairInboundDeltaHint>?, UserData, bool> TryDeferForRuntimeState,
        Func<bool> HasReadyHandler,
        Func<bool> CanConstructHandlerFromTracking,
        Func<bool> TryConstructHandlerFromTracking,
        Func<bool> HasTrackedActorCandidate,
        Func<string> GetLogIdentifier,
        Func<bool> GetForceApplyMods,
        Func<string?> GetCachedDataHash);

    public bool TryPrepare(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, out UserData user)
    {
        user = runtime.GetPrimaryUserData();

        if (runtime.BlockIfBlacklisted(ApplyCharacterDataOperation, applicationBase))
        {
            return false;
        }

        runtime.SetLastApplyAttemptAtNow();
        runtime.ClearFailureState();

        if (!runtime.TryValidateInboundUpdateForApply(applicationBase, inboundUpdate))
        {
            return false;
        }

        return !runtime.TryDeferForRuntimeState(applicationBase, inboundUpdate, deltaHints, user);
    }

    public PairApplyHandlerReadyState EnsureHandlerReady()
    {
        if (runtime.HasReadyHandler())
        {
            return PairApplyHandlerReadyState.Ready;
        }

        if (runtime.CanConstructHandlerFromTracking() && runtime.TryConstructHandlerFromTracking())
        {
            return PairApplyHandlerReadyState.Ready;
        }

        return runtime.HasTrackedActorCandidate()
            ? PairApplyHandlerReadyState.NotReady
            : PairApplyHandlerReadyState.Invalid;
    }

    public void LogApplyCharacterDataState(Guid applicationBase, PairInboundUpdate inboundUpdate)
    {
        var intent = inboundUpdate.Intent;
        logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}",
            applicationBase, runtime.GetLogIdentifier(), intent.ForceApplyCustomization, runtime.GetForceApplyMods() || intent.ForceApplyMods);
        if (inboundUpdate.CharacterData is not null)
        {
            logger.LogDebug("[BASE-{appbase}] Hash for data is {newHash}, cached hash is {oldHash}, inbound type is {type}",
                applicationBase, inboundUpdate.CharacterData.DataHash.Value, runtime.GetCachedDataHash() ?? "NODATA", inboundUpdate.Type);
        }
        else
        {
            logger.LogDebug("[BASE-{appbase}] Using typed delta input, cached hash is {oldHash}, inbound type is {type}",
                applicationBase, runtime.GetCachedDataHash() ?? "NODATA", inboundUpdate.Type);
        }
    }
}
