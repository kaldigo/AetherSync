using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerMoodles : IpcServiceBase, IMoodlesCharacterIpc
{
    private readonly ICallGateSubscriber<int> _moodlesApiVersion;
    private readonly ICallGateSubscriber<nint, string> _moodlesGetStatus;
    private readonly ICallGateSubscriber<nint, string, object> _moodlesSetStatus;
    private readonly ICallGateSubscriber<string, object> _applyMoodlesToPlayer;
    private readonly DalamudUtilService _dalamudUtil;

    public IpcCallerMoodles(ILogger<IpcCallerMoodles> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi,
        new IpcServiceDescriptor("Moodles", "Moodles", new Version(0, 0, 0, 0)))
    {
        _dalamudUtil = dalamudUtil;

        _moodlesApiVersion = pi.GetIpcSubscriber<int>("Moodles.Version");
        _moodlesGetStatus = pi.GetIpcSubscriber<nint, string>("Moodles.GetStatusManagerByPtrV2");
        _moodlesSetStatus = pi.GetIpcSubscriber<nint, string, object>("Moodles.SetStatusManagerByPtrV2");
        _applyMoodlesToPlayer = pi.GetIpcSubscriber<string, object>("Moodles.ApplyMoodlesByString");

        SubscribeIpc(pi.GetIpcSubscriber<nint, object>("Moodles.StatusManagerModified"), OnMoodlesChange);
        SubscribeIpc(pi.GetIpcSubscriber<object>("Moodles.Ready"), OnMoodlesReady);
        SubscribeIpc(pi.GetIpcSubscriber<object>("Moodles.Unloading"), OnMoodlesUnloading);
        SubscribeIpc(pi.GetIpcSubscriber<nint, string, object>("Moodles.RequestApplyMoodles"), OnRequestedApply);
        CheckAPI();
        Mediator.Subscribe<ApplyMoodlesMessage>(this,
            msg => _ = ApplyMoodlesToPlayer(msg.source, msg.data, MediatorExecutionScope.Capture()));
    }

    private void OnRequestedApply(nint target, string data)
    {
        Mediator.Publish(new RequestApplyMoodlesMessage(target, data));
    }

    private async Task ApplyMoodlesToPlayer(UserData user, string data, IMediatorExecutionGuard? guard)
    {
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    void Apply()
                    {
                        if (!APIAvailable)
                        {
                            return;
                        }

                        Logger.LogTrace("Applying Moodles from {User} to player.", user.AliasOrUID);
                        _applyMoodlesToPlayer.InvokeAction(data);
                    }

                    if (guard is null)
                    {
                        Apply();
                    }
                    else
                    {
                        _ = guard.TryRun(Apply);
                    }
                })
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "ApplyMoodlesToPlayer failed");
        }
    }

    private void OnMoodlesChange(nint address)
    {
        Mediator.Publish(new MoodlesMessage(address));
    }

    private void OnMoodlesReady()
    {
        CheckAPI();
    }

    private void OnMoodlesUnloading()
    {
        SetConnectionState(IpcConnectionState.NotReady);
        Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Moodles));
    }

    ValueTask<string> IMoodlesCharacterIpc.CaptureStatusAsync(nint address, CancellationToken cancellationToken)
    {
        return new ValueTask<string>(CaptureAuthoritativeAsync(() => _dalamudUtil.RunOnFrameworkThread(() =>
                _moodlesGetStatus.InvokeFunc(address) ??
                throw new InvalidOperationException("Moodles could not capture the requested rendered player.")))
            .WaitAsync(cancellationToken));
    }

    string? IMoodlesCharacterIpc.GetStatusOnFrameworkThread(nint address)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            return _moodlesGetStatus.InvokeFunc(address);
        }, null, "Could not get Moodles status");
    }

    bool IMoodlesCharacterIpc.TrySetStatusOnFrameworkThread(nint pointer, string status)
    {
        return CallIpcOr(() =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            _moodlesSetStatus.InvokeAction(pointer, status);
            return true;
        }, false, "Could not set Moodles status");
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
            _moodlesApiVersion.InvokeFunc() >= 4 ? IpcConnectionState.Available : IpcConnectionState.VersionMismatch);
    }

    protected override void OnConnectionStateChanged(IpcConnectionState previous, IpcConnectionState current)
    {
        base.OnConnectionStateChanged(previous, current);
        if (current == IpcConnectionState.Available)
        {
            Mediator.Publish(new CharacterIntegrationReadyMessage(PairChangeType.Moodles));
        }
        else if (CharacterIntegrationIpcState.IsMissingOrDisabled(current))
        {
            Mediator.Publish(new CharacterIntegrationDisabledMessage(PairChangeType.Moodles));
        }
    }
}
