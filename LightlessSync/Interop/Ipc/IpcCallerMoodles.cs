using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.API.Data;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerMoodles : IpcServiceBase
{
    private static readonly IpcServiceDescriptor MoodlesDescriptor = new("Moodles", "Moodles", new Version(0, 0, 0, 0));

    private readonly ICallGateSubscriber<int> _moodlesApiVersion;
    private readonly ICallGateSubscriber<nint, object> _moodlesOnChange;
    private readonly ICallGateSubscriber<nint, string> _moodlesGetStatus;
    private readonly ICallGateSubscriber<object> _moodlesReady;
    private readonly ICallGateSubscriber<nint, string, object> _moodlesSetStatus;
    private readonly ICallGateSubscriber<nint, object> _moodlesRevertStatus;
    private readonly ICallGateSubscriber<object> _moodlesUnloading;
    private readonly ICallGateSubscriber<nint, string, object> _requestApplyMoodles;
    private readonly ICallGateSubscriber<string, object> _applyMoodlesToPlayer;
    private readonly ILogger<IpcCallerMoodles> _logger;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly LightlessMediator _lightlessMediator;

    private enum StatusOperation
    {
        Get,
        Set,
        Revert,
    }

    public IpcCallerMoodles(ILogger<IpcCallerMoodles> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi, MoodlesDescriptor)
    {
        _logger = logger;
        _dalamudUtil = dalamudUtil;
        _lightlessMediator = lightlessMediator;

        _moodlesApiVersion = pi.GetIpcSubscriber<int>("Moodles.Version");
        _moodlesOnChange = pi.GetIpcSubscriber<nint, object>("Moodles.StatusManagerModified");
        _moodlesGetStatus = pi.GetIpcSubscriber<nint, string>("Moodles.GetStatusManagerByPtrV2");
        _moodlesReady = pi.GetIpcSubscriber<object>("Moodles.Ready");
        _moodlesSetStatus = pi.GetIpcSubscriber<nint, string, object>("Moodles.SetStatusManagerByPtrV2");
        _moodlesRevertStatus = pi.GetIpcSubscriber<nint, object>("Moodles.ClearStatusManagerByPtrV2");
        _moodlesUnloading = pi.GetIpcSubscriber<object>("Moodles.Unloading");

        _moodlesOnChange.Subscribe(OnMoodlesChange);
        _moodlesReady.Subscribe(OnMoodlesReady);
        _moodlesUnloading.Subscribe(OnMoodlesUnloading);

        _requestApplyMoodles = pi.GetIpcSubscriber<nint, string, object>("Moodles.RequestApplyMoodles");
        _applyMoodlesToPlayer = pi.GetIpcSubscriber<string, object>("Moodles.ApplyMoodlesByString");

        _requestApplyMoodles.Subscribe(OnRequestedApply);
        CheckAPI();
        Mediator.Subscribe<ApplyMoodlesMessage>(this, (msg) => ApplyMoodlesToPlayer(msg.source, msg.data));
    }

    private void OnRequestedApply(nint target, string data)
    {
        _lightlessMediator.Publish(new RequestApplyMoodlesMessage(target, data));
    }
    
    private async Task ApplyMoodlesToPlayer(UserData user, string data)
    {
        if (!APIAvailable) return;
        try
        {
            _logger.LogTrace($"Applying Moodles from {user.AliasOrUID} to player.");
            await _dalamudUtil.RunOnFrameworkThread(() => _applyMoodlesToPlayer.InvokeAction(data)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "ApplyMoodlesToPlayer failed");
        }
    }
    
    private void OnMoodlesChange(nint address)
    {
        _lightlessMediator.Publish(new MoodlesMessage(address));
    }

    private void OnMoodlesReady()
    {
        CheckAPI();
        _lightlessMediator.Publish(new MoodlesReadyMessage());
    }

    private void OnMoodlesUnloading()
    {
        SetConnectionState(IpcConnectionState.NotReady);
        _lightlessMediator.Publish(new MoodlesClearMessage());
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        _moodlesOnChange.Unsubscribe(OnMoodlesChange);
        _moodlesReady.Unsubscribe(OnMoodlesReady);
        _moodlesUnloading.Unsubscribe(OnMoodlesUnloading);
        _requestApplyMoodles.Unsubscribe(OnRequestedApply);
    }

    public async Task<string?> GetStatusAsync(nint address, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable) return null;

        return await _dalamudUtil.RunOnFrameworkThread(
            () => GetStatusOnFrameworkThread(address),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SetStatusAsync(nint pointer, string status, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(
            () => SetStatusOnFrameworkThread(pointer, status),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task RevertStatusAsync(nint pointer)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(() => RevertStatusOnFrameworkThread(pointer)).ConfigureAwait(false);
    }

    internal string? GetStatusOnFrameworkThread(nint address)
    {
        return RunStatusOperation(() => _moodlesGetStatus.InvokeFunc(address), null, StatusOperation.Get);
    }

    internal bool SetStatusOnFrameworkThread(nint pointer, string status)
    {
        return RunStatusOperation(() =>
        {
            _moodlesSetStatus.InvokeAction(pointer, status);
            return true;
        }, false, StatusOperation.Set);
    }

    internal bool RevertStatusOnFrameworkThread(nint pointer)
    {
        return RunStatusOperation(() =>
        {
            _moodlesRevertStatus.InvokeAction(pointer);
            return true;
        }, false, StatusOperation.Revert);
    }

    private T RunStatusOperation<T>(Func<T> action, T fallback, StatusOperation operation)
    {
        if (!APIAvailable) return fallback;

        try
        {
            _dalamudUtil.EnsureIsOnFramework();
            return action();
        }
        catch (Exception e)
        {
            LogStatusOperationFailure(e, operation);
            return fallback;
        }
    }

    private void LogStatusOperationFailure(Exception exception, StatusOperation operation)
    {
        switch (operation)
        {
            case StatusOperation.Get:
                _logger.LogWarning(exception, "Could not Get Moodles Status");
                return;
            case StatusOperation.Set:
            case StatusOperation.Revert:
                _logger.LogWarning(exception, "Could not Set Moodles Status");
                return;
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
            return _moodlesApiVersion.InvokeFunc() >= 4
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query Moodles API version");
            return IpcConnectionState.Error;
        }
    }
}
