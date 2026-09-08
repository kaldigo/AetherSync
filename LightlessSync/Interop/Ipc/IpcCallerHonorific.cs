using System.Text;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerHonorific : IpcServiceBase, IHonorificCharacterIpc
{
    private readonly ICallGateSubscriber<(uint major, uint minor)> _honorificApiVersion;
    private readonly ICallGateSubscriber<int, object> _honorificClearCharacterTitle;
    private readonly ICallGateSubscriber<string> _honorificGetLocalCharacterTitle;
    private readonly ICallGateSubscriber<int, string, object> _honorificSetCharacterTitle;
    private readonly DalamudUtilService _dalamudUtil;

    public IpcCallerHonorific(ILogger<IpcCallerHonorific> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi,
        new IpcServiceDescriptor("Honorific", "Honorific", new Version(0, 0, 0, 0)))
    {
        _dalamudUtil = dalamudUtil;
        _honorificApiVersion = pi.GetIpcSubscriber<(uint, uint)>("Honorific.ApiVersion");
        _honorificGetLocalCharacterTitle = pi.GetIpcSubscriber<string>("Honorific.GetLocalCharacterTitle");
        _honorificClearCharacterTitle = pi.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle");
        _honorificSetCharacterTitle = pi.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle");
        SubscribeIpc(pi.GetIpcSubscriber<string, object>("Honorific.LocalCharacterTitleChanged"),
            OnHonorificLocalCharacterTitleChanged);
        SubscribeIpc(pi.GetIpcSubscriber<object>("Honorific.Disposing"), OnHonorificDisposing);
        SubscribeIpc(pi.GetIpcSubscriber<object>("Honorific.Ready"), OnHonorificReady);

        CheckAPI();
    }

    ValueTask<string> IHonorificCharacterIpc.CaptureTitleAsync(CancellationToken cancellationToken)
    {
        return new ValueTask<string>(CaptureAuthoritativeAsync(() =>
                _dalamudUtil.RunOnFrameworkThread(() => EncodeTitleJson(_honorificGetLocalCharacterTitle.InvokeFunc())))
            .WaitAsync(cancellationToken));
    }

    bool IHonorificCharacterIpc.TryApplyOnFrameworkThread(int objectIndex, string honorificDataB64)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Applying Honorific data for object index {objectIndex}", objectIndex);
            var honorificData = Encoding.UTF8.GetString(Convert.FromBase64String(honorificDataB64));
            if (honorificData.Length == 0)
            {
                _honorificClearCharacterTitle.InvokeAction(objectIndex);
            }
            else
            {
                _honorificSetCharacterTitle.InvokeAction(objectIndex, honorificData);
            }

            return true;
        }, false, "Could not apply Honorific data");
    }

    bool IHonorificCharacterIpc.TryClearOnFrameworkThread(int objectIndex)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Honorific removing for object index {objectIndex}", objectIndex);
            _honorificClearCharacterTitle.InvokeAction(objectIndex);
            return true;
        }, false, "Could not clear Honorific data");
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() => _honorificApiVersion.InvokeFunc() is { Item1: 3, Item2: >= 1 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch);
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Honorific));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Honorific));
        }
    }

    private void OnHonorificDisposing()
    {
        SetConnectionState(IpcConnectionState.NotReady);
        Logger.LogTrace("Honorific disposing; clearing the local title");
        Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Honorific));
    }

    private void OnHonorificLocalCharacterTitleChanged(string titleJson)
    {
        Mediator.Publish(new HonorificMessage(EncodeTitleJson(titleJson)));
    }

    private void OnHonorificReady()
    {
        CheckAPI();
    }

    private static string EncodeTitleJson(string titleJson)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(titleJson));
    }
}
