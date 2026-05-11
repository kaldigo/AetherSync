using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public class RedrawManager
{
    private readonly LightlessMediator _lightlessMediator;
    private readonly SemaphoreSlim _redrawSemaphore = new(2, 2);
    private CancellationTokenSource _disposalCts = new();

    public RedrawManager(LightlessMediator lightlessMediator)
    {
        _lightlessMediator = lightlessMediator;
    }

    public async Task RunWithRedrawSlotAsync(Func<CancellationToken, Task> action, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(action);

        await _redrawSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await action(token).ConfigureAwait(false);
        }
        finally
        {
            _redrawSemaphore.Release();
        }
    }

    public async Task PenumbraRedrawInternalAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, Action<ICharacter> action, CancellationToken token)
    {
        _lightlessMediator.Publish(new PenumbraStartRedrawMessage(handler.Address));

        try
        {
            using CancellationTokenSource cancelToken = new CancellationTokenSource();
            using CancellationTokenSource combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken.Token, token, _disposalCts.Token);
            var combinedToken = combinedCts.Token;
            cancelToken.CancelAfter(TimeSpan.FromSeconds(15));
            await handler.ActOnFrameworkAfterEnsureNoDrawAsync(action, combinedToken).ConfigureAwait(false);

            if (!_disposalCts.Token.IsCancellationRequested)
            {
                var drawCompleted = await WaitWhileRedrawTargetIsDrawing(logger, handler, applicationId, 30000, combinedToken).ConfigureAwait(false);
                if (!drawCompleted)
                {
                    logger.LogDebug("[{applicationId}] Redraw draw wait did not complete for {handler}", applicationId, handler);
                }
            }
        }
        finally
        {
            _lightlessMediator.Publish(new PenumbraEndRedrawMessage(handler.Address));
        }
    }

    private static async Task<bool> WaitWhileRedrawTargetIsDrawing(ILogger logger, GameObjectHandler handler, Guid redrawId, int timeOut, CancellationToken token)
    {
        const int tick = 250;
        int curWaitTime = 0;
        var stillDrawing = false;

        try
        {
            logger.LogTrace("[{redrawId}] Starting wait for {handler} redraw target to draw", redrawId, handler);
            await Task.Delay(tick, token).ConfigureAwait(false);
            curWaitTime += tick;

            while (!token.IsCancellationRequested && curWaitTime < timeOut)
            {
                stillDrawing = await handler.IsTargetBeingDrawnRunOnFrameworkAsync().ConfigureAwait(false);
                if (!stillDrawing)
                {
                    break;
                }

                logger.LogTrace("[{redrawId}] Waiting for {handler} redraw target to finish drawing", redrawId, handler);
                curWaitTime += tick;
                await Task.Delay(tick, token).ConfigureAwait(false);
            }

            if (!stillDrawing)
            {
                logger.LogTrace("[{redrawId}] Redraw target finished drawing after {curWaitTime}ms", redrawId, curWaitTime);
                return true;
            }

            if (token.IsCancellationRequested)
            {
                logger.LogTrace("[{redrawId}] Redraw target draw wait canceled after {curWaitTime}ms for {handler}", redrawId, curWaitTime, handler);
                return false;
            }

            logger.LogDebug("[{redrawId}] Redraw target draw wait timeout for {handler} after {curWaitTime}ms", redrawId, handler, curWaitTime);
            return false;
        }
        catch (AccessViolationException ex)
        {
            logger.LogWarning(ex, "Error accessing {handler}, object does not exist anymore?", handler);
            return false;
        }
        catch (OperationCanceledException)
        {
            logger.LogTrace("[{redrawId}] Redraw target draw wait canceled for {handler}", redrawId, handler);
            return false;
        }
    }

    internal void Cancel()
    {
        _disposalCts = _disposalCts.CancelRecreate();
    }
}
