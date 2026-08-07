using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Utility;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Text;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerCustomize : IpcServiceBase
{
    private static readonly IpcServiceDescriptor CustomizeDescriptor = new("CustomizePlus", "Customize+", new Version(0, 0, 0, 0));

    private readonly ICallGateSubscriber<(int, int)> _customizePlusApiVersion;
    private readonly ICallGateSubscriber<ushort, (int, Guid?)> _customizePlusGetActiveProfile;
    private readonly ICallGateSubscriber<Guid, (int, string?)> _customizePlusGetProfileById;
    private readonly ICallGateSubscriber<ushort, Guid, object> _customizePlusOnScaleUpdate;
    private readonly ICallGateSubscriber<ushort, int> _customizePlusRevertCharacter;
    private readonly ICallGateSubscriber<ushort, string, (int, Guid?)> _customizePlusSetBodyScaleToCharacter;
    private readonly ICallGateSubscriber<Guid, int> _customizePlusDeleteByUniqueId;
    private readonly ILogger<IpcCallerCustomize> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly LightlessMediator _lightlessMediator;

    public IpcCallerCustomize(ILogger<IpcCallerCustomize> logger, IDalamudPluginInterface dalamudPluginInterface,
        DalamudUtilService dalamudUtil, LightlessMediator lightlessMediator) : base(logger, lightlessMediator, dalamudPluginInterface, CustomizeDescriptor)
    {
        _customizePlusApiVersion = dalamudPluginInterface.GetIpcSubscriber<(int, int)>("CustomizePlus.General.GetApiVersion");
        _customizePlusGetActiveProfile = dalamudPluginInterface.GetIpcSubscriber<ushort, (int, Guid?)>("CustomizePlus.Profile.GetActiveProfileIdOnCharacter");
        _customizePlusGetProfileById = dalamudPluginInterface.GetIpcSubscriber<Guid, (int, string?)>("CustomizePlus.Profile.GetByUniqueId");
        _customizePlusRevertCharacter = dalamudPluginInterface.GetIpcSubscriber<ushort, int>("CustomizePlus.Profile.DeleteTemporaryProfileOnCharacter");
        _customizePlusSetBodyScaleToCharacter = dalamudPluginInterface.GetIpcSubscriber<ushort, string, (int, Guid?)>("CustomizePlus.Profile.SetTemporaryProfileOnCharacter");
        _customizePlusOnScaleUpdate = dalamudPluginInterface.GetIpcSubscriber<ushort, Guid, object>("CustomizePlus.Profile.OnUpdate");
        _customizePlusDeleteByUniqueId = dalamudPluginInterface.GetIpcSubscriber<Guid, int>("CustomizePlus.Profile.DeleteTemporaryProfileByUniqueId");

        _customizePlusOnScaleUpdate.Subscribe(OnCustomizePlusScaleChange);
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _lightlessMediator = lightlessMediator;

        CheckAPI();
    }

    public async Task RevertAsync(nint character, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(
            () => RevertOnFrameworkThread(character),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<Guid?> SetBodyScaleAsync(nint character, string scale, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable) return null;
        return await _dalamudUtil.RunOnFrameworkThread(
            () => SetBodyScaleOnFrameworkThread(character, scale),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RevertByIdAsync(Guid? profileId, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable || profileId == null) return;

        await _dalamudUtil.RunOnFrameworkThread(
            () => RevertByIdOnFrameworkThread(profileId.Value),
            cancellationToken).ConfigureAwait(false);
    }

    internal Guid? ApplyOrRevertOnFrameworkThread(nint character, string? scale, Guid? currentProfileId)
    {
        if (!APIAvailable) return null;

        if (!string.IsNullOrEmpty(scale))
            return SetBodyScaleOnFrameworkThread(character, scale);

        if (currentProfileId.HasValue)
            RevertByIdOnFrameworkThread(currentProfileId.Value);

        return null;
    }

    internal void RevertOnFrameworkThread(nint character)
    {
        if (!APIAvailable) return;

        if (!IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
            return;

        _logger.LogTrace("CustomizePlus reverting for {chara}", chara.Address.ToString("X"));
        _customizePlusRevertCharacter!.InvokeFunc(chara.ObjectIndex);
    }

    internal Guid? SetBodyScaleOnFrameworkThread(nint character, string scale)
    {
        if (!APIAvailable) return null;

        if (!IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
            return null;

        string decodedScale = Encoding.UTF8.GetString(Convert.FromBase64String(scale));
        _logger.LogTrace("CustomizePlus applying for {chara}", chara.Address.ToString("X"));
        if (scale.IsNullOrEmpty())
        {
            _customizePlusRevertCharacter!.InvokeFunc(chara.ObjectIndex);
            return null;
        }

        var result = _customizePlusSetBodyScaleToCharacter!.InvokeFunc(chara.ObjectIndex, decodedScale);
        return result.Item2;
    }

    internal void RevertByIdOnFrameworkThread(Guid profileId)
    {
        if (!APIAvailable) return;

        _dalamudUtil.EnsureIsOnFramework();
        _ = _customizePlusDeleteByUniqueId.InvokeFunc(profileId);
    }

    public async Task<string?> GetScaleAsync(nint character)
    {
        if (!APIAvailable) return null;
        var scale = await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara))
                return string.Empty;

            var res = _customizePlusGetActiveProfile.InvokeFunc(chara.ObjectIndex);
            _logger.LogTrace("CustomizePlus GetActiveProfile returned {err}", res.Item1);
            if (res.Item1 != 0 || res.Item2 == null) return string.Empty;
            return _customizePlusGetProfileById.InvokeFunc(res.Item2.Value).Item2;
        }).ConfigureAwait(false);
        if (string.IsNullOrEmpty(scale)) return string.Empty;
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(scale));
    }

    protected override IpcConnectionState EvaluateState()
    {
        var state = base.EvaluateState();
        if (state != IpcConnectionState.Available)
        {
            return state;
        }

        try
        {
            var version = _customizePlusApiVersion.InvokeFunc();
            return version.Item1 == 6 && version.Item2 >= 0
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to query Customize+ API version");
            return IpcConnectionState.Error;
        }
    }

    private void OnCustomizePlusScaleChange(ushort c, Guid g)
    {
        _lightlessMediator.Publish(new CustomizePlusMessage(
            _dalamudUtil.TryGetCharacterAddressByObjectIndex(c, out var address) ? address : null));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        _customizePlusOnScaleUpdate.Unsubscribe(OnCustomizePlusScaleChange);
    }
}
