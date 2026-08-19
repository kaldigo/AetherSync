using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public class RedrawManager(
    LightlessMediator lightlessMediator,
    ActorDrawReadinessService actorDrawReadiness)
{
    private readonly SemaphoreSlim _redrawSemaphore = new(2, 2);
    private CancellationTokenSource _disposalCts = new();

    public async Task RunWithRedrawSlotAsync(Func<CancellationToken, Task> action, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(action);

        using (OperationTimingProfile.MeasureCurrent("redraw.slot_wait"))
        {
            await _redrawSemaphore.WaitAsync(token).ConfigureAwait(false);
        }

        try
        {
            await action(token).ConfigureAwait(false);
        }
        finally
        {
            _redrawSemaphore.Release();
        }
    }

    public Task PenumbraRedrawInternalAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Action<ICharacter> action,
        CancellationToken token)
        => PenumbraRedrawInternalAsync(
            logger,
            handler,
            applicationId,
            character =>
            {
                action(character);
                return true;
            },
            token);

    public async Task PenumbraRedrawInternalAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<ICharacter, bool> action,
        CancellationToken token)
    {
        lightlessMediator.Publish(new PenumbraStartRedrawMessage(handler.Address));

        try
        {
            using var actionCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposalCts.Token);
            actionCts.CancelAfter(TimeSpan.FromSeconds(15));

            var actionApplied = false;
            bool invoked;
            using (OperationTimingProfile.MeasureCurrent("redraw.invoke_wait"))
            {
                invoked = await actorDrawReadiness
                    .InvokeOnFrameworkWhenNotDrawingAsync(
                        logger,
                        handler,
                        applicationId,
                        character => actionApplied = action(character),
                        15000,
                        actionCts.Token)
                    .ConfigureAwait(false);
            }

            if (!invoked || !actionApplied)
            {
                actionCts.Token.ThrowIfCancellationRequested();
                if (!invoked)
                {
                    logger.LogDebug("[{applicationId}] Redraw action skipped because target was unavailable or still drawing for {handler}", applicationId, handler);
                }

                return;
            }

            if (!_disposalCts.Token.IsCancellationRequested)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(token, _disposalCts.Token);
                bool drawCompleted;
                using (OperationTimingProfile.MeasureCurrent("redraw.post_wait"))
                {
                    drawCompleted = await actorDrawReadiness
                        .WaitUntilNotDrawingAsync(
                            logger,
                            handler,
                            applicationId,
                            ActorDrawReadinessService.ActorDrawWaitOptions.AfterMutation(30000),
                            waitCts.Token)
                        .ConfigureAwait(false);
                }

                if (!drawCompleted)
                {
                    waitCts.Token.ThrowIfCancellationRequested();
                    logger.LogDebug("[{applicationId}] Redraw draw wait did not complete for {handler}", applicationId, handler);
                }
            }

            token.ThrowIfCancellationRequested();
        }
        finally
        {
            lightlessMediator.Publish(new PenumbraEndRedrawMessage(handler.Address));
        }
    }

    internal void Cancel()
    {
        _disposalCts = _disposalCts.CancelRecreate();
    }
}
