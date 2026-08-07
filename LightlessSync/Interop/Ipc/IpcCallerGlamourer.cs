using Dalamud.Plugin;
using Glamourer.Api.Enums;
using Glamourer.Api.Helpers;
using Glamourer.Api.IpcSubscribers;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerGlamourer : IpcServiceBase
{
    private static readonly IpcServiceDescriptor GlamourerDescriptor = new("Glamourer", "Glamourer", new Version(1, 3, 0, 10));
    private readonly ILogger<IpcCallerGlamourer> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly LightlessMediator _lightlessMediator;
    private readonly RedrawManager _redrawManager;

    private readonly ApiVersion _glamourerApiVersions;
    private readonly ApplyState? _glamourerApplyAll;
    private readonly GetStateBase64? _glamourerGetAllCustomization;
    private readonly ReapplyState _glamourerReapply;
    private readonly RevertState _glamourerRevert;
    private readonly RevertStateName _glamourerRevertByName;
    private readonly UnlockState _glamourerUnlock;
    private readonly UnlockStateName _glamourerUnlockByName;
    private readonly EventSubscriber<nint>? _glamourerStateChanged;

    private bool _shownGlamourerUnavailable = false;
    private readonly uint LockCode = 0x6D617265;

    public IpcCallerGlamourer(ILogger<IpcCallerGlamourer> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil, LightlessMediator lightlessMediator,
        RedrawManager redrawManager) : base(logger, lightlessMediator, pi, GlamourerDescriptor)
    {
        _glamourerApiVersions = new ApiVersion(pi);
        _glamourerGetAllCustomization = new GetStateBase64(pi);
        _glamourerApplyAll = new ApplyState(pi);
        _glamourerReapply = new ReapplyState(pi);
        _glamourerRevert = new RevertState(pi);
        _glamourerRevertByName = new RevertStateName(pi);
        _glamourerUnlock = new UnlockState(pi);
        _glamourerUnlockByName = new UnlockStateName(pi);

        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _lightlessMediator = lightlessMediator;
        _redrawManager = redrawManager;
        CheckAPI();

        _glamourerStateChanged = StateChanged.Subscriber(pi, GlamourerChanged);
        _glamourerStateChanged.Enable();

        Mediator.Subscribe<DalamudLoginMessage>(this, s => _shownGlamourerUnavailable = false);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        _redrawManager.Cancel();
        _glamourerStateChanged?.Dispose();
    }

    public async Task ApplyAllAsync(ILogger logger, GameObjectHandler handler, string? customization, Guid applicationId, CancellationToken token, bool fireAndForget = false)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization) || _dalamudUtil.IsZoning) return;

        await _redrawManager.RunWithRedrawSlotAsync(
            redrawToken => _redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, (chara) =>
            {
                try
                {
                    logger.LogDebug("[{appid}] Calling on IPC: GlamourerApplyAll", applicationId);
                    _glamourerApplyAll!.Invoke(customization, chara.ObjectIndex, LockCode);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[{appid}] Failed to apply Glamourer data", applicationId);
                }
            }, redrawToken),
            token).ConfigureAwait(false);
    }

    public async Task<string> GetCharacterCustomizationAsync(IntPtr character)
    {
        if (!APIAvailable) return string.Empty;
        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                return IpcTargetResolver.TryGetCharacter(_dalamudUtil, character, out var chara)
                    ? _glamourerGetAllCustomization!.Invoke(chara.ObjectIndex).Item2 ?? string.Empty
                    : string.Empty;
            }).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task ReapplyAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning) return;

        await _redrawManager.RunWithRedrawSlotAsync(
            redrawToken => _redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, (chara) =>
            {
                try
                {
                    logger.LogDebug("[{appid}] Calling on IPC: GlamourerReapply", applicationId);
                    _glamourerReapply.Invoke(chara.ObjectIndex, LockCode, ApplyFlag.Once);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[{appid}] Error during GlamourerReapply", applicationId);
                }
            }, redrawToken),
            token).ConfigureAwait(false);
    }

    public async Task<bool> ReapplyDirectAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return false;
        }

        token.ThrowIfCancellationRequested();
        return await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            return IpcTargetResolver.TryGetCharacterObjectIndex(handler, out var objectIndex)
                && ReapplyObjectIndexOnFrameworkThread(logger, objectIndex, applicationId, "GlamourerReapplyDirect", "Error during GlamourerReapplyDirect");
        }, token).ConfigureAwait(false);
    }

    public async Task ReapplyByObjectIndexAsync(ILogger logger, ushort objectIndex, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || _dalamudUtil.IsZoning)
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(() => ReapplyObjectIndexOnFrameworkThread(
            logger,
            objectIndex,
            applicationId,
            "GlamourerReapplyByObjectIndex",
            "Error during GlamourerReapplyByObjectIndex"), token).ConfigureAwait(false);
    }

    public async Task ApplyAllDirectAsync(ILogger logger, GameObjectHandler handler, string? customization, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization))
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(
            () => ApplyAllDirectOnFrameworkThread(logger, handler, customization, applicationId),
            token).ConfigureAwait(false);
    }

    public async Task ApplyAllByObjectIndexAsync(ILogger logger, ushort objectIndex, string? customization, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization))
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(
            () => ApplyAllByObjectIndexOnFrameworkThread(logger, objectIndex, customization, applicationId),
            token).ConfigureAwait(false);
    }

    public async Task RevertDirectAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable)
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(
            () => RevertDirectOnFrameworkThread(logger, handler, applicationId),
            token).ConfigureAwait(false);
    }

    public async Task RevertByObjectIndexAsync(ILogger logger, ushort objectIndex, Guid applicationId, CancellationToken token)
    {
        if (!APIAvailable)
        {
            return;
        }

        token.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(
            () => RevertByObjectIndexOnFrameworkThread(logger, objectIndex, applicationId),
            token).ConfigureAwait(false);
    }

    internal bool ApplyAllOrRevertDirectOnFrameworkThread(
        ILogger logger,
        GameObjectHandler handler,
        string? customization,
        Guid applicationId,
        int? objectIndex)
    {
        if (IpcTargetResolver.TryGetOptionalObjectIndex(objectIndex, out var index))
        {
            if (string.IsNullOrEmpty(customization))
                return RevertByObjectIndexOnFrameworkThread(logger, index, applicationId);

            return ApplyAllByObjectIndexOnFrameworkThread(logger, index, customization, applicationId);
        }

        if (string.IsNullOrEmpty(customization))
            return RevertDirectOnFrameworkThread(logger, handler, applicationId);

        return ApplyAllDirectOnFrameworkThread(logger, handler, customization, applicationId);
    }

    internal bool ApplyAllDirectOnFrameworkThread(ILogger logger, GameObjectHandler handler, string? customization, Guid applicationId)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization))
            return false;

        if (!IpcTargetResolver.TryGetCharacterObjectIndex(handler, out var objectIndex))
            return false;

        return ApplyAllObjectIndexOnFrameworkThread(
            logger,
            objectIndex,
            customization,
            applicationId,
            "GlamourerApplyAllDirect",
            "Failed to apply Glamourer data directly");
    }

    internal bool ApplyAllByObjectIndexOnFrameworkThread(ILogger logger, ushort objectIndex, string? customization, Guid applicationId)
    {
        if (!APIAvailable || string.IsNullOrEmpty(customization))
            return false;

        return ApplyAllObjectIndexOnFrameworkThread(
            logger,
            objectIndex,
            customization,
            applicationId,
            "GlamourerApplyAllByObjectIndex",
            "Failed to apply Glamourer data by object index");
    }

    internal bool RevertDirectOnFrameworkThread(ILogger logger, GameObjectHandler handler, Guid applicationId)
    {
        if (!APIAvailable)
            return false;

        if (!IpcTargetResolver.TryGetCharacterObjectIndex(handler, out var objectIndex))
            return false;

        return RevertObjectIndexOnFrameworkThread(
            logger,
            objectIndex,
            applicationId,
            "GlamourerUnlockDirect",
            "GlamourerRevertDirect",
            "Error during GlamourerRevertDirect");
    }

    internal bool RevertByObjectIndexOnFrameworkThread(ILogger logger, ushort objectIndex, Guid applicationId)
    {
        if (!APIAvailable)
            return false;

        return RevertObjectIndexOnFrameworkThread(
            logger,
            objectIndex,
            applicationId,
            "GlamourerUnlockByObjectIndex",
            "GlamourerRevertByObjectIndex",
            "Error during GlamourerRevertByObjectIndex");
    }

    private bool ApplyAllObjectIndexOnFrameworkThread(
        ILogger logger,
        ushort objectIndex,
        string customization,
        Guid applicationId,
        string operation,
        string failureMessage)
    {
        _dalamudUtil.EnsureIsOnFramework();
        try
        {
            logger.LogDebug("[{appid}] Calling on IPC: {operation}", applicationId, operation);
            var result = _glamourerApplyAll!.Invoke(customization, objectIndex, LockCode);
            return IsSuccessfulResult(logger, result, applicationId, failureMessage);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{appid}] {message}", applicationId, failureMessage);
        }

        return false;
    }

    private bool ReapplyObjectIndexOnFrameworkThread(
        ILogger logger,
        ushort objectIndex,
        Guid applicationId,
        string operation,
        string failureMessage)
    {
        _dalamudUtil.EnsureIsOnFramework();
        try
        {
            logger.LogDebug("[{appid}] Calling on IPC: {operation}", applicationId, operation);
            var result = _glamourerReapply.Invoke(objectIndex, LockCode, ApplyFlag.Once);
            return IsSuccessfulResult(logger, result, applicationId, failureMessage);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{appid}] {message}", applicationId, failureMessage);
        }

        return false;
    }

    private bool RevertObjectIndexOnFrameworkThread(
        ILogger logger,
        ushort objectIndex,
        Guid applicationId,
        string unlockOperation,
        string revertOperation,
        string failureMessage)
    {
        _dalamudUtil.EnsureIsOnFramework();
        try
        {
            logger.LogDebug("[{appid}] Calling On IPC: {operation}", applicationId, unlockOperation);
            _glamourerUnlock.Invoke(objectIndex, LockCode);
            logger.LogDebug("[{appid}] Calling On IPC: {operation}", applicationId, revertOperation);
            var result = _glamourerRevert.Invoke(objectIndex, LockCode);
            return IsSuccessfulResult(logger, result, applicationId, failureMessage, acceptNothingDone: true);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[{appid}] {message}", applicationId, failureMessage);
        }

        return false;
    }

    private static bool IsSuccessfulResult(
        ILogger logger,
        GlamourerApiEc result,
        Guid applicationId,
        string failureMessage,
        bool acceptNothingDone = false)
    {
        if (result == GlamourerApiEc.Success
            || acceptNothingDone && result == GlamourerApiEc.NothingDone)
        {
            return true;
        }

        logger.LogWarning(
            "[{appid}] {message}: Glamourer returned {result}",
            applicationId,
            failureMessage,
            result);
        return false;
    }

    public async Task RevertAsync(ILogger logger, GameObjectHandler handler, Guid applicationId, CancellationToken token)
    {
        if ((!APIAvailable) || _dalamudUtil.IsZoning) return;
        await _redrawManager.RunWithRedrawSlotAsync(
            redrawToken => _redrawManager.PenumbraRedrawInternalAsync(logger, handler, applicationId, (chara) =>
            {
                try
                {
                    logger.LogDebug("[{appid}] Calling On IPC: GlamourerUnlockName", applicationId);
                    _glamourerUnlock.Invoke(chara.ObjectIndex, LockCode);
                    logger.LogDebug("[{appid}] Calling On IPC: GlamourerRevert", applicationId);
                    _glamourerRevert.Invoke(chara.ObjectIndex, LockCode);
                    logger.LogDebug("[{appid}] Calling On IPC: PenumbraRedraw", applicationId);

                    _lightlessMediator.Publish(new PenumbraRedrawCharacterMessage(chara));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "[{appid}] Error during GlamourerRevert", applicationId);
                }
            }, redrawToken),
            token).ConfigureAwait(false);
    }

    public async Task RevertByNameAsync(
        ILogger logger,
        string name,
        Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        if ((!APIAvailable) || _dalamudUtil.IsZoning) return;

        cancellationToken.ThrowIfCancellationRequested();
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            RevertByName(logger, name, applicationId);

        }, cancellationToken).ConfigureAwait(false);
    }

    public void RevertByName(ILogger logger, string name, Guid applicationId)
    {
        if ((!APIAvailable) || _dalamudUtil.IsZoning) return;

        try
        {
            logger.LogDebug("[{appid}] Calling On IPC: GlamourerRevertByName", applicationId);
            _glamourerRevertByName.Invoke(name, LockCode);
            logger.LogDebug("[{appid}] Calling On IPC: GlamourerUnlockName", applicationId);
            _glamourerUnlockByName.Invoke(name, LockCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during Glamourer RevertByName");
        }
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
            var version = _glamourerApiVersions.Invoke();
            return version is { Major: 1, Minor: >= 1 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query Glamourer API version");
            return IpcConnectionState.Error;
        }
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);

        if (current == IpcConnectionState.Available)
        {
            _shownGlamourerUnavailable = false;
            return;
        }

        if (_shownGlamourerUnavailable || current == IpcConnectionState.Unknown)
        {
            return;
        }

        _shownGlamourerUnavailable = true;
        _lightlessMediator.Publish(new NotificationMessage("Glamourer inactive",
            "Your Glamourer installation is not active or out of date. Update Glamourer to continue to use Lightless. If you just updated Glamourer, ignore this message.",
            NotificationType.Error));
    }

    private void GlamourerChanged(nint address)
    {
        _lightlessMediator.Publish(new GlamourerChangedMessage(address));
    }
}
