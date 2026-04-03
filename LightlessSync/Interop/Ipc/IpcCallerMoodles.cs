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

        _moodlesOnChange.Subscribe(OnMoodlesChange);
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
        _lightlessMediator.Publish(new MoodlesChangeMessage(address));
    }

    private void OnMoodlesReady()
    {
        CheckAPI();
        _lightlessMediator.Publish(new MoodlesReadyMessage());
    }

    private void OnMoodlesUnloading()
    {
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

    public async Task<string?> GetStatusAsync(nint address)
    {
        if (!APIAvailable) return null;

        try
        {
            return await _dalamudUtil.RunOnFrameworkThread(() => _moodlesGetStatus.InvokeFunc(address)).ConfigureAwait(false);

        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not Get Moodles Status");
            return null;
        }
    }

    public async Task SetStatusAsync(nint pointer, string status)
    {
        if (!APIAvailable) return;
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() => _moodlesSetStatus.InvokeAction(pointer, status)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not Set Moodles Status");
        }
    }

    public async Task RevertStatusAsync(nint pointer)
    {
        if (!APIAvailable) return;
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() => _moodlesRevertStatus.InvokeAction(pointer)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not Set Moodles Status");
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
