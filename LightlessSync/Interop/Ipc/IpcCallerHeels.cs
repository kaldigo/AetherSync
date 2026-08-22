using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerHeels : IpcServiceBase, ISimpleHeelsCharacterIpc
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ICallGateSubscriber<(int, int)> _heelsGetApiVersion;
    private readonly ICallGateSubscriber<string> _heelsGetOffset;
    private readonly ICallGateSubscriber<int, string, object?> _heelsRegisterPlayer;
    private readonly ICallGateSubscriber<int, object?> _heelsUnregisterPlayer;

    public IpcCallerHeels(ILogger<IpcCallerHeels> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi,
        new IpcServiceDescriptor("SimpleHeels", "Simple Heels", new Version(0, 0, 0, 0)))
    {
        _dalamudUtil = dalamudUtil;
        _heelsGetApiVersion = pi.GetIpcSubscriber<(int, int)>("SimpleHeels.ApiVersion");
        _heelsGetOffset = pi.GetIpcSubscriber<string>("SimpleHeels.GetLocalPlayer");
        _heelsRegisterPlayer = pi.GetIpcSubscriber<int, string, object?>("SimpleHeels.RegisterPlayer");
        _heelsUnregisterPlayer = pi.GetIpcSubscriber<int, object?>("SimpleHeels.UnregisterPlayer");
        SubscribeIpc(pi.GetIpcSubscriber<string, object?>("SimpleHeels.LocalChanged"), HeelsOffsetChange);

        CheckAPI();
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() => _heelsGetApiVersion.InvokeFunc() is { Item1: 2, Item2: >= 1 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch);
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Heels));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Heels));
        }
    }

    private void HeelsOffsetChange(string _)
    {
        Mediator.Publish(new HeelsOffsetMessage());
    }

    ValueTask<string> ISimpleHeelsCharacterIpc.CaptureOffsetAsync(CancellationToken cancellationToken)
    {
        return new ValueTask<string>(CaptureAuthoritativeAsync(async () =>
            {
                var offset = await _dalamudUtil.RunOnFrameworkThread(_heelsGetOffset.InvokeFunc).ConfigureAwait(false);
                if (string.IsNullOrEmpty(offset))
                {
                    throw new InvalidOperationException("SimpleHeels returned no data for the local player.");
                }

                return offset;
            })
            .WaitAsync(cancellationToken));
    }

    bool ISimpleHeelsCharacterIpc.TryRestoreOnFrameworkThread(int objectIndex)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Restoring Heels data for object index {objectIndex}", objectIndex);
            _heelsUnregisterPlayer.InvokeAction(objectIndex);
            return true;
        }, false, "Could not restore Heels data for object index {objectIndex}", objectIndex);
    }

    bool ISimpleHeelsCharacterIpc.TryApplyOnFrameworkThread(int objectIndex, string data)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Applying Heels data for object index {objectIndex}", objectIndex);
            _heelsRegisterPlayer.InvokeAction(objectIndex, data);
            return true;
        }, false, "Could not apply Heels data for object index {objectIndex}", objectIndex);
    }
}
