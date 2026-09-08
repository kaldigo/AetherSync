using System.Text;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

internal enum CustomizePlusMutationDisposition
{
    Applied,
    Unavailable,
    Rejected
}

internal readonly record struct CustomizePlusMutationResult(
    CustomizePlusMutationDisposition Disposition,
    Guid? ProfileId,
    IpcConnectionState ConnectionState)
{
    public static CustomizePlusMutationResult Applied(Guid? profileId)
    {
        return new CustomizePlusMutationResult(CustomizePlusMutationDisposition.Applied, profileId,
            IpcConnectionState.Available);
    }

    public static CustomizePlusMutationResult Unavailable(IpcConnectionState state)
    {
        return new CustomizePlusMutationResult(CustomizePlusMutationDisposition.Unavailable, null, state);
    }

    public static CustomizePlusMutationResult Rejected()
    {
        return new CustomizePlusMutationResult(CustomizePlusMutationDisposition.Rejected, null,
            IpcConnectionState.Available);
    }
}

public sealed class IpcCallerCustomize : IpcServiceBase, ICustomizePlusCharacterIpc
{
    private readonly ICallGateSubscriber<(int, int)> _customizePlusApiVersion;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> _customizePlusGetActiveProfile;
    private readonly ICallGateSubscriber<Guid, (int, string?)> _customizePlusGetProfileById;
    private readonly ICallGateSubscriber<ushort, string, (int, Guid?)> _customizePlusSetBodyScaleToCharacter;
    private readonly ICallGateSubscriber<Guid, int> _customizePlusDeleteByUniqueId;
    private readonly DalamudUtilService _dalamudUtil;

    public IpcCallerCustomize(ILogger<IpcCallerCustomize> logger, IDalamudPluginInterface dalamudPluginInterface,
        DalamudUtilService dalamudUtil, LightlessMediator lightlessMediator) : base(logger, lightlessMediator,
        dalamudPluginInterface, new IpcServiceDescriptor("CustomizePlus", "Customize+", new Version(0, 0, 0, 0)))
    {
        _customizePlusApiVersion =
            dalamudPluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        _customizePlusGetActiveProfile = dalamudPluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>(
            "CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        _customizePlusGetProfileById =
            dalamudPluginInterface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId");
        _customizePlusSetBodyScaleToCharacter = dalamudPluginInterface.GetIpcSubscriber<ushort, string, (int, Guid?)>(
            "CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        _customizePlusDeleteByUniqueId = dalamudPluginInterface.GetIpcSubscriber<Guid, int>(
            "CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId");
        _dalamudUtil = dalamudUtil;

        SubscribeIpc(dalamudPluginInterface.GetIpcSubscriber<ushort, Guid, object>("CustomizePlus.Profile.OnUpdate"),
            OnCustomizePlusScaleChange);

        CheckAPI();
    }

    public Task<Guid?> SetBodyScaleAsync(nint character, string scale)
    {
        return APIAvailable
            ? _dalamudUtil.RunOnFrameworkThread(() => SetBodyScaleOnFrameworkThread(character, scale))
            : Task.FromResult<Guid?>(null);
    }

    public Task RevertByIdAsync(Guid? profileId, CancellationToken cancellationToken = default)
    {
        return TryRevertByIdAsync(profileId, cancellationToken);
    }

    private Task<bool> TryRevertByIdAsync(Guid? profileId, CancellationToken cancellationToken = default)
    {
        return APIAvailable && profileId is { } id
            ? _dalamudUtil.RunOnFrameworkThread(() => TryRevertByIdOnFrameworkThread(id), cancellationToken)
            : Task.FromResult(false);
    }

    CustomizePlusMutationResult ICustomizePlusCharacterIpc.ReconcileOnFrameworkThread(int objectIndex, string scale,
        Guid? currentProfileId)
    {
        var connectionState = State;
        if (connectionState != IpcConnectionState.Available)
        {
            return CustomizePlusMutationResult.Unavailable(connectionState);
        }

        try
        {
            if (!string.IsNullOrEmpty(scale))
            {
                return TrySetBodyScaleForObjectIndexOnFrameworkThread(objectIndex, scale);
            }

            if (currentProfileId.HasValue && !TryRevertByIdOnFrameworkThread(currentProfileId.Value))
            {
                return CustomizePlusMutationResult.Rejected();
            }

            return CustomizePlusMutationResult.Applied(null);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Customize+ rejected temporary profile reconciliation");
            return CustomizePlusMutationResult.Rejected();
        }
    }

    private Guid? SetBodyScaleOnFrameworkThread(nint character, string scale)
    {
        if (!APIAvailable || !IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
        {
            return null;
        }

        var result = TrySetBodyScaleForObjectIndexOnFrameworkThread(chara.ObjectIndex, scale);
        return result.Disposition == CustomizePlusMutationDisposition.Applied ? result.ProfileId : null;
    }

    private CustomizePlusMutationResult TrySetBodyScaleForObjectIndexOnFrameworkThread(int objectIndex, string scale)
    {
        _dalamudUtil.EnsureIsOnFramework();
        var decodedScale = Encoding.UTF8.GetString(Convert.FromBase64String(scale));
        Logger.LogTrace("CustomizePlus applying for object index {objectIndex}", objectIndex);
        var result = _customizePlusSetBodyScaleToCharacter.InvokeFunc((ushort)objectIndex, decodedScale);
        if (result.Item1 != (int)CustomizePlusIpcError.Success || result.Item2 is null)
        {
            Logger.LogWarning(
                "Customize+ rejected temporary profile apply for object index {objectIndex}: error {error}, profile ID present: {hasProfileId}",
                objectIndex, result.Item1, result.Item2.HasValue);
            return CustomizePlusMutationResult.Rejected();
        }

        return CustomizePlusMutationResult.Applied(result.Item2.Value);
    }

    private bool TryRevertByIdOnFrameworkThread(Guid profileId)
    {
        if (!APIAvailable)
        {
            return false;
        }

        _dalamudUtil.EnsureIsOnFramework();
        var result = _customizePlusDeleteByUniqueId.InvokeFunc(profileId);
        return result is (int)CustomizePlusIpcError.Success or (int)CustomizePlusIpcError.ProfileNotFound;
    }

    ValueTask<string> ICustomizePlusCharacterIpc.CaptureScaleAsync(nint character, CancellationToken cancellationToken)
    {
        return new ValueTask<string>(CaptureAuthoritativeAsync(async () =>
            {
                var scale = await _dalamudUtil.RunOnFrameworkThread(() =>
                    {
                        if (!IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
                        {
                            throw new InvalidOperationException("Customize+ capture target is no longer available.");
                        }

                        var res = _customizePlusGetActiveProfile.InvokeFunc(chara.ObjectIndex);
                        Logger.LogTrace("CustomizePlus GetActiveProfile returned {err}", res.Item1);
                        if (res.Item1 == (int)CustomizePlusIpcError.ProfileNotFound)
                        {
                            return string.Empty;
                        }

                        if (res.Item1 != (int)CustomizePlusIpcError.Success || res.Item2 is null)
                        {
                            throw new InvalidOperationException(
                                $"Customize+ could not capture object index {chara.ObjectIndex}: error {res.Item1}.");
                        }

                        var profile = _customizePlusGetProfileById.InvokeFunc(res.Item2.Value);
                        return profile.Item1 switch
                        {
                            (int)CustomizePlusIpcError.Success when profile.Item2 is { Length: > 0 } data => data,
                            (int)CustomizePlusIpcError.Success => throw new InvalidOperationException(
                                $"Customize+ returned no data for active profile {res.Item2.Value}."),
                            _ => throw new InvalidOperationException(
                                $"Customize+ could not read active profile {res.Item2.Value}: error {profile.Item1}.")
                        };
                    })
                    .ConfigureAwait(false);

                return Convert.ToBase64String(Encoding.UTF8.GetBytes(scale));
            })
            .WaitAsync(cancellationToken));
    }

    private enum CustomizePlusIpcError
    {
        Success = 0,
        ProfileNotFound = 3
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            var version = _customizePlusApiVersion.InvokeFunc();
            return version is { Item1: 6, Item2: >= 0 } ? IpcConnectionState.Available : IpcConnectionState.VersionMismatch;
        });
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.CustomizePlus));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.CustomizePlus));
        }
    }

    private void OnCustomizePlusScaleChange(ushort c, Guid _)
    {
        Mediator.Publish(new CustomizePlusMessage(_dalamudUtil.TryGetCharacterAddressByObjectIndex(c, out var address)
            ? address
            : null));
    }

    ValueTask<bool> ICustomizePlusCharacterIpc.TryRevertByIdAsync(Guid profileId)
    {
        return new ValueTask<bool>(TryRevertByIdAsync(profileId));
    }
}
