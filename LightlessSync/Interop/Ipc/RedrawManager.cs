using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public class RedrawManager
{
    private readonly LightlessMediator _lightlessMediator;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly SemaphoreSlim _redrawSemaphore = new(2, 2);
    private CancellationTokenSource _disposalCts = new();

    public RedrawManager(LightlessMediator lightlessMediator, DalamudUtilService dalamudUtil)
    {
        _lightlessMediator = lightlessMediator;
        _dalamudUtil = dalamudUtil;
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
                var drawCompleted = await _dalamudUtil.WaitWhileCharacterIsDrawing(logger, handler, applicationId, 30000, combinedToken).ConfigureAwait(false);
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

    internal void Cancel()
    {
        _disposalCts = _disposalCts.CancelRecreate();
    }
}
