using Dalamud.Plugin;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace LightlessSync.Interop.Ipc.Penumbra;

public sealed class PenumbraRedraw : PenumbraBase
{
    private readonly RedrawManager _redrawManager;
    private readonly RedrawObject _penumbraRedraw;
    private readonly EventSubscriber<nint, int> _penumbraObjectIsRedrawn;

    public PenumbraRedraw(
        ILogger logger,
        IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil,
        LightlessMediator mediator,
        RedrawManager redrawManager) : base(logger, pluginInterface, dalamudUtil, mediator)
    {
        _redrawManager = redrawManager;

        _penumbraRedraw = new RedrawObject(pluginInterface);
        _penumbraObjectIsRedrawn = GameObjectRedrawn.Subscriber(pluginInterface, HandlePenumbraRedrawEvent);
    }

    public override string Name => "Penumbra.Redraw";

    public void CancelPendingRedraws()
        => _redrawManager.Cancel();

    public void RequestImmediateRedraw(int objectIndex, RedrawType redrawType)
    {
        if (!IsAvailable)
        {
            return;
        }

        _penumbraRedraw.Invoke(objectIndex, redrawType);
    }

    public Task RedrawAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
        => RedrawAsync(logger, handler, applicationId, shouldRedraw: null, token);

    internal Task RedrawIfNeededAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<bool> shouldRedraw,
        CancellationToken token)
        => RedrawAsync(logger, handler, applicationId, shouldRedraw, token);

    private async Task RedrawAsync(
        ILogger logger,
        GameObjectHandler handler,
        Guid applicationId,
        Func<bool>? shouldRedraw,
        CancellationToken token)
    {
        if (!IsAvailable || DalamudUtil.IsZoning)
        {
            return;
        }

        await _redrawManager.RunWithRedrawSlotAsync(
            redrawToken => _redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, chara =>
            {
                if (shouldRedraw is not null && !shouldRedraw())
                {
                    return false;
                }

                using var profile = LightlessProfiler.Measure(ProfileZone.PairRedrawRequest);
                logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedraw", applicationId);
                _penumbraRedraw.Invoke(chara.ObjectIndex, RedrawType.Redraw);
                return true;
            }, redrawToken),
            token).ConfigureAwait(false);
    }

    public async Task<bool> RedrawDirectAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if (!IsAvailable)
        {
            logger.LogDebug("[{ApplicationId}] PenumbraRedrawDirect skipped: Penumbra IPC unavailable", applicationId);
            return false;
        }

        if (DalamudUtil.IsZoning)
        {
            logger.LogDebug("[{ApplicationId}] PenumbraRedrawDirect skipped: zoning", applicationId);
            return false;
        }

        token.ThrowIfCancellationRequested();
        return await DalamudUtil.RunOnFrameworkThread(() =>
        {
            using var profile = LightlessProfiler.Measure(ProfileZone.PairDirectRedrawRequest);
            if (!IpcTargetResolver.TryGetCharacter(handler, out var chara))
            {
                logger.LogDebug("[{ApplicationId}] PenumbraRedrawDirect skipped: redraw target is not a character ({Handler})", applicationId, handler);
                return false;
            }

            logger.LogDebug("[{ApplicationId}] Calling on IPC: PenumbraRedrawDirect", applicationId);
            _penumbraRedraw.Invoke(chara.ObjectIndex, RedrawType.Redraw);
            return true;
        }, token).ConfigureAwait(false);
    }

    private void HandlePenumbraRedrawEvent(IntPtr objectAddress, int objectTableIndex)
        => Mediator.Publish(new PenumbraRedrawMessage(objectAddress, objectTableIndex, false));

    protected override void HandleStateChange(IpcConnectionState previous, IpcConnectionState current)
    {
    }

    public override void Dispose()
    {
        base.Dispose();
        _penumbraObjectIsRedrawn.Dispose();
    }
}
