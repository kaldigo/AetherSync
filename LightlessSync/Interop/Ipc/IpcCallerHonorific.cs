using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Text;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerHonorific : IpcServiceBase
{
    private static readonly IpcServiceDescriptor HonorificDescriptor = new("Honorific", "Honorific", new Version(0, 0, 0, 0));

    private readonly ICallGateSubscriber<(uint major, uint minor)> _honorificApiVersion;
    private readonly ICallGateSubscriber<int, object> _honorificClearCharacterTitle;
    private readonly ICallGateSubscriber<object> _honorificDisposing;
    private readonly ICallGateSubscriber<string> _honorificGetLocalCharacterTitle;
    private readonly ICallGateSubscriber<string, object> _honorificLocalCharacterTitleChanged;
    private readonly ICallGateSubscriber<object> _honorificReady;
    private readonly ICallGateSubscriber<int, string, object> _honorificSetCharacterTitle;
    private readonly ILogger<IpcCallerHonorific> _logger;
    private readonly LightlessMediator _lightlessMediator;
    private readonly DalamudUtilService _dalamudUtil;
    private int _localTitleChangeVersion;

    public IpcCallerHonorific(ILogger<IpcCallerHonorific> logger, IDalamudPluginInterface pi, DalamudUtilService dalamudUtil,
        LightlessMediator lightlessMediator) : base(logger, lightlessMediator, pi, HonorificDescriptor)
    {
        _logger = logger;
        _lightlessMediator = lightlessMediator;
        _dalamudUtil = dalamudUtil;
        _honorificApiVersion = pi.GetIpcSubscriber<(uint, uint)>("Honorific.ApiVersion");
        _honorificGetLocalCharacterTitle = pi.GetIpcSubscriber<string>("Honorific.GetLocalCharacterTitle");
        _honorificClearCharacterTitle = pi.GetIpcSubscriber<int, object>("Honorific.ClearCharacterTitle");
        _honorificSetCharacterTitle = pi.GetIpcSubscriber<int, string, object>("Honorific.SetCharacterTitle");
        _honorificLocalCharacterTitleChanged = pi.GetIpcSubscriber<string, object>("Honorific.LocalCharacterTitleChanged");
        _honorificDisposing = pi.GetIpcSubscriber<object>("Honorific.Disposing");
        _honorificReady = pi.GetIpcSubscriber<object>("Honorific.Ready");

        _honorificLocalCharacterTitleChanged.Subscribe(OnHonorificLocalCharacterTitleChanged);
        _honorificDisposing.Subscribe(OnHonorificDisposing);
        _honorificReady.Subscribe(OnHonorificReady);

        CheckAPI();
    }
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
        {
            return;
        }

        Interlocked.Increment(ref _localTitleChangeVersion);
        _honorificLocalCharacterTitleChanged.Unsubscribe(OnHonorificLocalCharacterTitleChanged);
        _honorificDisposing.Unsubscribe(OnHonorificDisposing);
        _honorificReady.Unsubscribe(OnHonorificReady);
    }

    public async Task ClearTitleAsync(nint character)
    {
        if (!APIAvailable) return;
        await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            var gameObj = _dalamudUtil.CreateGameObject(character);
            if (gameObj is IPlayerCharacter c)
            {
                if (c.ObjectIndex == 0)
                {
                    _logger.LogTrace("Skipping Honorific clear for local player");
                    return;
                }

                _logger.LogTrace("Honorific removing for {addr}", c.Address.ToString("X"));
                _honorificClearCharacterTitle!.InvokeAction(c.ObjectIndex);
            }
        }).ConfigureAwait(false);
    }

    public async Task<string> GetTitle()
    {
        if (!APIAvailable) return string.Empty;
        return await _dalamudUtil
            .RunOnFrameworkThread(() => EncodeTitleJson(_honorificGetLocalCharacterTitle.InvokeFunc()))
            .ConfigureAwait(false);
    }

    public async Task SetTitleAsync(IntPtr character, string honorificDataB64)
    {
        if (!APIAvailable) return;
        _logger.LogTrace("Applying Honorific data to {chara}", character.ToString("X"));
        try
        {
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                var gameObj = _dalamudUtil.CreateGameObject(character);
                if (gameObj is IPlayerCharacter pc)
                {
                    if (pc.ObjectIndex == 0)
                    {
                        _logger.LogTrace("Skipping Honorific apply for local player");
                        return;
                    }

                    string honorificData = string.IsNullOrEmpty(honorificDataB64) ? string.Empty : Encoding.UTF8.GetString(Convert.FromBase64String(honorificDataB64));
                    if (string.IsNullOrEmpty(honorificData))
                    {
                        _honorificClearCharacterTitle!.InvokeAction(pc.ObjectIndex);
                    }
                    else
                    {
                        _honorificSetCharacterTitle!.InvokeAction(pc.ObjectIndex, honorificData);
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Could not apply Honorific data");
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
            return _honorificApiVersion.InvokeFunc() is { Item1: 3, Item2: >= 1 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query Honorific API version");
            return IpcConnectionState.Error;
        }
    }

    private void OnHonorificDisposing()
    {
        Interlocked.Increment(ref _localTitleChangeVersion);
        _logger.LogTrace("Honorific disposing; clearing local title");
        _lightlessMediator.Publish(new HonorificMessage(string.Empty));
    }

    private void OnHonorificLocalCharacterTitleChanged(string titleJson)
    {
        Interlocked.Increment(ref _localTitleChangeVersion);
        _lightlessMediator.Publish(new HonorificMessage(EncodeTitleJson(titleJson)));
    }

    private void OnHonorificReady()
    {
        CheckAPI();
        _lightlessMediator.Publish(new HonorificReadyMessage());
        _ = PublishCurrentLocalTitleAsync();
    }

    private async Task PublishCurrentLocalTitleAsync()
    {
        try
        {
            var version = Interlocked.Increment(ref _localTitleChangeVersion);
            string? titleData = await GetCurrentLocalTitleDataIfPlayerPresentAsync().ConfigureAwait(false);
            if (titleData is null || version != Volatile.Read(ref _localTitleChangeVersion))
            {
                return;
            }

            _lightlessMediator.Publish(new HonorificMessage(titleData));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not refresh Honorific local title");
        }
    }

    private async Task<string?> GetCurrentLocalTitleDataIfPlayerPresentAsync()
    {
        if (!APIAvailable)
        {
            return null;
        }

        return await _dalamudUtil.RunOnFrameworkThread<string?>(() =>
        {
            if (!_dalamudUtil.GetIsPlayerPresent())
            {
                return null;
            }

            return EncodeTitleJson(_honorificGetLocalCharacterTitle.InvokeFunc());
        }).ConfigureAwait(false);
    }

    private static string EncodeTitleJson(string titleJson)
        => string.IsNullOrEmpty(titleJson) ? string.Empty : Convert.ToBase64String(Encoding.UTF8.GetBytes(titleJson));
}
