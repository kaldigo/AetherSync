using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using Pulsar.Api;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerPulsar : IpcServiceBase, IPulsarCharacterIpc
{
    private readonly DalamudUtilService _dalamudUtil;

    private readonly ICallGateSubscriber<bool> _isEnabled;
    private readonly ICallGateSubscriber<PulsarApiVersion> _apiVersion;
    private readonly ICallGateSubscriber<PulsarPlayerData?> _getPlayerData;
    private readonly ICallGateSubscriber<ulong, string, string?, string, object?> _setPlayerData;
    private readonly ICallGateSubscriber<ulong, object?> _clearPlayerData;

    public IpcCallerPulsar(ILogger<IpcCallerPulsar> logger, IDalamudPluginInterface pluginInterface,
        DalamudUtilService dalamudUtil, LightlessMediator mediator) : base(logger, mediator, pluginInterface,
        new IpcServiceDescriptor("Pulsar", "Pulsar", new Version(0, 0, 3, 0)))
    {
        _dalamudUtil = dalamudUtil;

        _isEnabled = pluginInterface.GetIpcSubscriber<bool>(PulsarIpcEndpoints.IsEnabled);
        _apiVersion = pluginInterface.GetIpcSubscriber<PulsarApiVersion>(PulsarIpcEndpoints.ApiVersion);
        _getPlayerData = pluginInterface.GetIpcSubscriber<PulsarPlayerData?>(PulsarIpcEndpoints.GetPlayerData);
        _setPlayerData =
            pluginInterface.GetIpcSubscriber<ulong, string, string?, string, object?>(PulsarIpcEndpoints.SetPlayerData);
        _clearPlayerData = pluginInterface.GetIpcSubscriber<ulong, object?>(PulsarIpcEndpoints.ClearPlayerData);

        SubscribeIpc(pluginInterface.GetIpcSubscriber<object?>(PulsarIpcEndpoints.Ready), OnReady);
        SubscribeIpc(pluginInterface.GetIpcSubscriber<object?>(PulsarIpcEndpoints.Disposing), OnDisposing);
        SubscribeIpc(pluginInterface.GetIpcSubscriber<PulsarPlayerData?, object?>(PulsarIpcEndpoints.PlayerDataChanged),
            OnPlayerDataChanged);

        CheckAPI();
    }

    PulsarPlayerData? IPulsarCharacterIpc.CapturePlayerData()
    {
        return CaptureAuthoritative(_getPlayerData.InvokeFunc);
    }

    bool IPulsarCharacterIpc.TryApplyOnFrameworkThread(nint characterAddress, string currentPath, string? prefetchPath,
        string payload)
    {
        return TryMutate(characterAddress,
            address => _setPlayerData.InvokeAction(address, currentPath, prefetchPath, payload), "apply");
    }

    bool IPulsarCharacterIpc.TryClearOnFrameworkThread(nint characterAddress)
    {
        return TryMutate(characterAddress, _clearPlayerData.InvokeAction, "clear");
    }

    private bool TryMutate(nint characterAddress, Action<ulong> mutation, string operation)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            mutation(unchecked((ulong)characterAddress));
            return true;
        }, false, "Could not {Operation} Pulsar data for {Address:X}", operation, characterAddress);
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            if (!_isEnabled.InvokeFunc())
            {
                return IpcConnectionState.PluginDisabled;
            }

            return _apiVersion.InvokeFunc() == PulsarApiVersions.Current
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        });
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Pulsar));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Pulsar));
        }
    }

    private void OnReady()
    {
        CheckAPI();
    }

    private void OnDisposing()
    {
        SetConnectionState(IpcConnectionState.NotReady);
        Mediator.Publish(new PulsarChangedMessage(null));
    }

    private void OnPlayerDataChanged(PulsarPlayerData? playerData)
    {
        Mediator.Publish(new PulsarChangedMessage(playerData));
    }
}