using LightlessSync.API.Data;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> apply guard decision coordinator backed by runtime callbacks </summary>
internal sealed class PairApplyGuards(
    ILogger logger,
    LightlessMediator mediator,
    PairApplyGuards.Runtime runtime)
{
    private const string RuntimeUnavailableReason = "Cannot apply character data: you are in GPose, a Cutscene or Penumbra/Glamourer is not available";

    internal sealed record Runtime(
        Func<string?> PlayerName,
        Func<string> LogIdentifier,
        Func<bool> IsInCombat,
        Func<bool> IsPerforming,
        Func<bool> IsInCutscene,
        Func<bool> IsInGpose,
        Func<bool> IsApplyBlockedDuringLoadScreen,
        Func<bool> IsPenumbraAvailable,
        Func<bool> IsGlamourerAvailable,
        Action<Guid, PairInboundUpdate, IReadOnlyList<PairInboundDeltaHint>?> SetDowntimeData,
        Action<bool> SetUploading,
        Action<string, string> RecordFailure,
        Func<bool> IsCharaHandlerNull,
        Func<bool> IsPlayerPointerZero,
        Action<Guid, string> LogApplyCheckState,
        Action<Guid, PairInboundUpdate, IReadOnlyList<PairInboundDeltaHint>?, string, string> CaptureDeferredApplyState);

    public bool TryDeferForRuntimeState(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
    {
        if (runtime.IsInCombat() || runtime.IsPerforming())
        {
            const string reason = "Cannot apply character data: you are in combat or performing music, deferring application";
            mediator.Publish(new EventMessage(new Event(runtime.PlayerName(), user, nameof(PairHandler), EventSeverity.Warning, reason)));
            logger.LogDebug("[BASE-{appBase}] Received data but player is in combat or performing", applicationBase);
            runtime.SetDowntimeData(applicationBase, inboundUpdate, deltaHints);
            runtime.SetUploading(false);
            runtime.LogApplyCheckState(applicationBase, "CombatOrPerformance");
            return true;
        }

        if (runtime.IsInCutscene() || runtime.IsInGpose())
        {
            mediator.Publish(new EventMessage(new Event(runtime.PlayerName(), user, nameof(PairHandler), EventSeverity.Warning, RuntimeUnavailableReason)));
            logger.LogInformation(
                "[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning",
                applicationBase,
                runtime.LogIdentifier());
            runtime.RecordFailure(RuntimeUnavailableReason, "CutsceneOrGpose");
            runtime.SetUploading(false);
            runtime.LogApplyCheckState(applicationBase, "CutsceneOrGpose");
            return true;
        }

        if (runtime.IsApplyBlockedDuringLoadScreen())
        {
            logger.LogDebug("[BASE-{appBase}] Deferring apply for {handler}: load screen still active",
                applicationBase,
                runtime.LogIdentifier());
            runtime.SetUploading(false);
            runtime.LogApplyCheckState(applicationBase, "LoadScreen");
            runtime.CaptureDeferredApplyState(applicationBase, inboundUpdate, deltaHints, "LoadScreen", "Load screen active");
            return true;
        }

        if (runtime.IsPenumbraAvailable() && runtime.IsGlamourerAvailable())
        {
            return false;
        }

        mediator.Publish(new EventMessage(new Event(runtime.PlayerName(), user, nameof(PairHandler), EventSeverity.Warning, RuntimeUnavailableReason)));
        logger.LogInformation(
            "[BASE-{appbase}] Application of data for {player} while in cutscene/gpose or Penumbra/Glamourer unavailable, returning",
            applicationBase,
            runtime.LogIdentifier());
        runtime.RecordFailure(RuntimeUnavailableReason, "PluginUnavailable");
        runtime.SetUploading(false);
        runtime.LogApplyCheckState(applicationBase, "PluginUnavailable");
        return true;
    }

    public void HandleInvalidHandlerApply(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
    {
        mediator.Publish(new EventMessage(new Event(runtime.PlayerName(), user, nameof(PairHandler), EventSeverity.Warning,
            "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
        logger.LogDebug("[BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
            applicationBase, runtime.IsCharaHandlerNull(), runtime.IsPlayerPointerZero());
        runtime.LogApplyCheckState(applicationBase, "InvalidState");
        runtime.SetUploading(false);
        runtime.CaptureDeferredApplyState(applicationBase, inboundUpdate, deltaHints, "InvalidState", "Invalid state");
    }

    public void HandleNotReadyHandlerApply(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
    {
        _ = user;
        logger.LogDebug("[BASE-{appBase}] Deferring apply for {handler}: tracked actor is present but handler is not ready yet (charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull})",
            applicationBase, runtime.LogIdentifier(), runtime.IsCharaHandlerNull(), runtime.IsPlayerPointerZero());
        runtime.LogApplyCheckState(applicationBase, "ActorNotReady");
        runtime.SetUploading(false);
        runtime.CaptureDeferredApplyState(applicationBase, inboundUpdate, deltaHints, "ActorNotReady", "Actor not ready");
    }
}
