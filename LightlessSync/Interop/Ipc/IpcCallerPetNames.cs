using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerPetNames : IpcServiceBase, IPetNamesCharacterIpc
{
    private readonly DalamudUtilService _dalamudUtil;

    private readonly ICallGateSubscriber<(uint, uint)> _apiVersion;
    private readonly ICallGateSubscriber<bool> _enabled;

    private readonly ICallGateSubscriber<string> _getPlayerData;
    private readonly ICallGateSubscriber<string, object> _setPlayerData;
    private readonly ICallGateSubscriber<ushort, object> _clearPlayerData;

    public IpcCallerPetNames(ILogger<IpcCallerPetNames> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi,
        new IpcServiceDescriptor("PetRenamer", "Pet Renamer", new Version(0, 0, 0, 0)))
    {
        _dalamudUtil = dalamudUtil;

        _apiVersion = pi.GetIpcSubscriber<(uint, uint)>("PetRenamer.ApiVersion");
        _enabled = pi.GetIpcSubscriber<bool>("PetRenamer.IsEnabled");

        _getPlayerData = pi.GetIpcSubscriber<string>("PetRenamer.GetPlayerData");
        _setPlayerData = pi.GetIpcSubscriber<string, object>("PetRenamer.SetPlayerData");
        _clearPlayerData = pi.GetIpcSubscriber<ushort, object>("PetRenamer.ClearPlayerData");

        SubscribeIpc(pi.GetIpcSubscriber<object>("PetRenamer.OnReady"), OnPetNicknamesReady);
        SubscribeIpc(pi.GetIpcSubscriber<object>("PetRenamer.OnDisposing"), OnPetNicknamesDispose);
        SubscribeIpc(pi.GetIpcSubscriber<string, object>("PetRenamer.OnPlayerDataChanged"), OnLocalPetNicknamesDataChange);

        CheckAPI();
    }

    private void OnPetNicknamesReady()
    {
        CheckAPI();
    }

    private void OnPetNicknamesDispose()
    {
        SetConnectionState(IpcConnectionState.NotReady);
        Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.PetNames));
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            if (!_enabled.InvokeFunc())
            {
                return IpcConnectionState.PluginDisabled;
            }

            var version = _apiVersion.InvokeFunc();
            return version.Item1 == 4 ? IpcConnectionState.Available : IpcConnectionState.VersionMismatch;
        });
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.PetNames));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.PetNames));
        }
    }

    string IPetNamesCharacterIpc.CaptureNames()
    {
        return CaptureAuthoritative(() =>
        {
            var playerData = _getPlayerData.InvokeFunc();
            if (string.IsNullOrEmpty(playerData))
            {
                throw new InvalidOperationException("Pet Renamer returned no data for the local player.");
            }

            return playerData;
        });
    }

    bool IPetNamesCharacterIpc.TryApplyOnFrameworkThread(string playerData)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Applying target-independent Pet Nicknames data");
            _setPlayerData.InvokeAction(playerData);
            return true;
        }, false, "Could not apply Pet Nicknames data");
    }

    bool IPetNamesCharacterIpc.TryClearOnFrameworkThread(int objectIndex)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            Logger.LogTrace("Pet Nicknames removing for object index {objectIndex}", objectIndex);
            _clearPlayerData.InvokeAction((ushort)objectIndex);
            return true;
        }, false, "Could not clear Pet Nicknames data");
    }

    private void OnLocalPetNicknamesDataChange(string data)
    {
        Mediator.Publish(new PetNamesMessage(data));
    }
}
