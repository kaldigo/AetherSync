using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc.Penumbra;

public abstract class PenumbraBase(ILogger logger, DalamudUtilService dalamudUtil, LightlessMediator mediator)
    : IpcInteropBase(logger)
{
    protected DalamudUtilService DalamudUtil { get; } = dalamudUtil;

    protected LightlessMediator Mediator { get; } = mediator;

    protected sealed override void HandleStateChange(IpcConnectionState previous, IpcConnectionState current) { }
}
