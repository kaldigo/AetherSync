namespace LightlessSync.PlayerData.Integrations;

/// <summary>
/// Implemented by the player and owned-object handlers. Checks the handler and
/// target before integration code runs on the framework thread, and performs
/// any redraw required after cleanup.
/// </summary>
internal interface IPairTargetEffectAdmission
{
    bool IsHandlerLifetimeCurrent(PairHandlerRealizationLease handlerLease);

    bool ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded);

    ValueTask<bool> ExecuteCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
        CancellationToken cancellationToken);

    ValueTask<PairCleanupStepResult> RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken);
}
