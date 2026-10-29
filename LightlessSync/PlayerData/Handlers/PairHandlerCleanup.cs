using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler
{
    private static readonly TimeSpan TerminalCleanupTimeout = TimeSpan.FromSeconds(60);

    private async Task RunTerminalCleanupAsync(string reason, CancellationToken cancellationToken)
    {
        var applicationId = Guid.NewGuid();
        CancelRuntimeOperations(reason);
        SetVisibility(false, reason);
        SetUploading(false);
        var quiescence = _cleanupQuiescenceGate.BeginTerminalQuiescence();
        Task pauseTransition;
        lock (_pauseTransitionGate)
        {
            pauseTransition = _pauseTransitionTask;
        }

        try
        {
            await _visibleReplacement.StopAsync().ConfigureAwait(false);
            await WaitForTerminalMutationDrainAsync(quiescence, pauseTransition).ConfigureAwait(false);
        }
        catch
        {
            // Disposal must still clean up even if stopping current work failed.
        }

        var name = PlayerName;
        var cleanupTarget = CaptureCleanupTarget();
        var user = _pair.UserData;
        var alias = GetPrimaryAliasOrUid();

        try
        {
            ClearDownloadState();
            if (!string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandler), EventSeverity.Informational,
                    "Disposing User")));
            }
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "Error on disposal of {name}", name);
        }

        if (cancellationToken.IsCancellationRequested || IsGameFrameworkExiting())
        {
            await _ownedObjectSyncCoordinator.RetireAsync(reason, false, CancellationToken.None).ConfigureAwait(false);
            Logger.LogWarning("Runtime is stopping, skipping external disposal for {name} ({user})", name, alias);
            return;
        }

        try
        {
            await _retirementAppearanceRelease.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TerminalCleanupTimeout);
            await ShutdownSequence.RunAsync(
                    () => _ownedObjectSyncCoordinator.RetireAsync(reason, true, cts.Token),
                    () => RunOrderedCleanupAsync(applicationId, reason, PairCleanupMode.RevertAndReleaseStructuralSources,
                        cleanupTarget, cts.Token))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("External disposal cancelled for {handler}", GetLogIdentifier());
        }
        catch (Exception exception)
        {
            Logger.LogDebug(exception, "Async disposal revert failed for {handler}", GetLogIdentifier());
        }
    }

    internal static Task WaitForTerminalMutationDrainAsync(Task quiescence, Task pauseTransition)
    {
        return Task.WhenAll(quiescence, pauseTransition);
    }

    private PairTarget? CaptureCleanupTarget(PairTarget? capturedTarget = null)
    {
        return capturedTarget is not null ? capturedTarget :
            TryCapturePlayerCleanupTarget(out var currentTarget) ? currentTarget : null;
    }

    private async Task<PairCleanupReport?> RunOrderedCleanupAsync(Guid applicationId, string reason, PairCleanupMode mode,
        PairTarget? cleanupTarget, CancellationToken cancellationToken)
    {
        if (!IsRealizationLifetimeCurrent(_realizationHandlerLease))
        {
            return null;
        }

        await _integrationLifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var context = new PairCleanupContext(applicationId, reason, mode, cleanupTarget, this, _effectReceipts,
                PairCleanupScope.Handler, _penumbraSession);
            var run = _integrationCleanupRunner.CreateRun(context);
            var report = context.ReleasesStructuralSources
                ? await _integrationCleanupRunner.RunUntilCompleteAsync(run, cancellationToken).ConfigureAwait(false)
                : await _integrationCleanupRunner.RunWithRetriesAsync(run, cancellationToken).ConfigureAwait(false);
            if (report.RequiresRetry)
            {
                Logger.LogWarning(
                    "[{applicationId}] Ordered cleanup for {handler} during {reason} exhausted its retry window: {steps}",
                    applicationId, GetLogIdentifier(), reason,
                    string.Join("; ", report.IncompleteSteps.Select(static step => $"{step.Step}: {step.Reason}")));
            }

            return report;
        }
        finally
        {
            _integrationLifecycleGate.Release();
        }
    }

    private async ValueTask<PairCleanupStepResult> RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        if (context.Target is not { } cleanupTarget)
        {
            return PairCleanupStepResult.Retry("cleanup redraw target is unavailable");
        }

        var handler = CurrentGameObjectHandler;
        if (handler is null || handler.Address == nint.Zero || handler.Address != cleanupTarget.Address)
        {
            return PairCleanupStepResult.Retry("cleanup redraw handler is unavailable");
        }

        if (!_ipcManager.Penumbra.APIAvailable)
        {
            return PairCleanupStepResult.Retry("Penumbra is unavailable for the cleanup redraw barrier");
        }

        await _ownedObjectSyncCoordinator.RedrawRenderedForStructuralCleanupAsync(context.ApplicationId, cancellationToken)
            .ConfigureAwait(false);

        var redrawRequested = false;
        var targetAdmitted = await context.ExecuteOnValidatedTargetAsync(target =>
            {
                if (_dalamudUtil.IsZoning)
                {
                    return;
                }

                Logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedrawDirectCleanup", context.ApplicationId);
                redrawRequested = _ipcManager.Penumbra.TryRequestImmediateRedraw(target.ObjectIndex, RedrawType.Redraw);
            }, cancellationToken)
            .ConfigureAwait(false);
        if (!targetAdmitted)
        {
            return PairCleanupStepResult.Retry("cleanup redraw target changed before the redraw request");
        }

        if (!redrawRequested)
        {
            return PairCleanupStepResult.Retry("Penumbra rejected the cleanup redraw request");
        }

        var stable = await _actorDrawReadiness.WaitUntilNotDrawingAsync(Logger, handler, context.ApplicationId,
                ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(10000), cancellationToken)
            .ConfigureAwait(false);
        return stable
            ? PairCleanupStepResult.Completed()
            : PairCleanupStepResult.Retry("cleanup target did not become draw-stable");
    }

    bool IPairTargetEffectAdmission.IsHandlerLifetimeCurrent(PairHandlerRealizationLease handlerLease)
    {
        return IsRealizationLifetimeCurrent(handlerLease);
    }

    bool IPairTargetEffectAdmission.ExecuteApplyTargetOnFrameworkThread(PairTarget target, Func<PairTarget, bool> action,
        CancellationToken cancellationToken, out bool actionSucceeded)
    {
        return ExecutePlayerApplyTargetOnFrameworkThread(target, action, cancellationToken, out actionSucceeded);
    }

    ValueTask<bool> IPairTargetEffectAdmission.ExecuteCleanupTargetAsync(PairTarget target, Action<PairTarget>? action,
        CancellationToken cancellationToken)
    {
        return ExecutePlayerCleanupTargetAsync(target, action ?? (static _ => { }), cancellationToken);
    }

    ValueTask<PairCleanupStepResult> IPairTargetEffectAdmission.RunCleanupRedrawBarrierAsync(PairCleanupContext context,
        CancellationToken cancellationToken)
    {
        return RunCleanupRedrawBarrierAsync(context, cancellationToken);
    }
}
