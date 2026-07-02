using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class CharaDataCharacterHandler : DisposableMediatorSubscriberBase
{
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcManager _ipcManager;
    private readonly Lock _handledCharaLock = new();
    private readonly HashSet<HandledCharaDataEntry> _handledCharaData = [];
    private int _cutsceneUpdateRunning;

    public IEnumerable<HandledCharaDataEntry> HandledCharaData
    {
        get
        {
            lock (_handledCharaLock)
            {
                return _handledCharaData.ToList();
            }
        }
    }

    public CharaDataCharacterHandler(ILogger<CharaDataCharacterHandler> logger, LightlessMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory, DalamudUtilService dalamudUtilService,
        IpcManager ipcManager)
        : base(logger, mediator)
    {
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _dalamudUtilService = dalamudUtilService;
        _ipcManager = ipcManager;
        mediator.Subscribe<GposeEndMessage>(this, (_) =>
        {
            foreach (var chara in GetHandledCharaSnapshot())
            {
                FireAndForgetRevertHandledChara(chara);
            }
        });

        mediator.Subscribe<CutsceneFrameworkUpdateMessage>(this, (_) => ScheduleCutsceneFrameworkUpdate());
    }

    private void ScheduleCutsceneFrameworkUpdate()
    {
        if (Interlocked.Exchange(ref _cutsceneUpdateRunning, 1) != 0)
        {
            return;
        }

        _ = HandleCutsceneFrameworkUpdateAsync();
    }

    private async Task HandleCutsceneFrameworkUpdateAsync()
    {
        try
        {
            if (!_dalamudUtilService.IsInGpose)
            {
                return;
            }

            foreach (var entry in GetHandledCharaSnapshot())
            {
                var chara = await _dalamudUtilService
                    .GetGposeCharacterFromObjectTableByNameAsync(entry.Name, onlyGposeCharacters: true)
                    .ConfigureAwait(false);
                if (chara is not null)
                {
                    continue;
                }

                await RevertChara(entry.Name, entry.CustomizePlus).ConfigureAwait(false);
                lock (_handledCharaLock)
                {
                    _handledCharaData.Remove(entry);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to process cutscene character update");
        }
        finally
        {
            Volatile.Write(ref _cutsceneUpdateRunning, 0);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var chara in GetHandledCharaSnapshot())
        {
            FireAndForgetRevertHandledChara(chara);
        }
    }

    public async Task RevertChara(string name, Guid? cPlusId)
    {
        Guid applicationId = Guid.NewGuid();
        await _ipcManager.Glamourer.RevertByNameAsync(Logger, name, applicationId).ConfigureAwait(false);
        if (cPlusId != null)
        {
            await _ipcManager.CustomizePlus.RevertByIdAsync(cPlusId).ConfigureAwait(false);
        }
        using var handler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
            () => _dalamudUtilService.TryGetGposeCharacterAddressByName(name, _dalamudUtilService.IsInGpose, out var address) ? address : IntPtr.Zero, false)
            .ConfigureAwait(false);
        if (handler.Address != nint.Zero)
            await _ipcManager.Penumbra.RedrawAsync(Logger, handler, applicationId, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<bool> RevertHandledChara(string name)
    {
        HandledCharaDataEntry? handled;
        lock (_handledCharaLock)
        {
            handled = _handledCharaData.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            if (handled != null)
            {
                _handledCharaData.Remove(handled);
            }
        }

        if (handled == null) return false;
        await _dalamudUtilService.RunOnFrameworkThread(() => RevertChara(handled.Name, handled.CustomizePlus)).ConfigureAwait(false);
        return true;
    }

    public Task RevertHandledChara(HandledCharaDataEntry? handled)
    {
        if (handled == null) return Task.CompletedTask;
        lock (_handledCharaLock)
        {
            _handledCharaData.Remove(handled);
        }

        return _dalamudUtilService.RunOnFrameworkThread(() => RevertChara(handled.Name, handled.CustomizePlus));
    }

    internal void AddHandledChara(HandledCharaDataEntry handledCharaDataEntry)
    {
        lock (_handledCharaLock)
        {
            _handledCharaData.Add(handledCharaDataEntry);
        }
    }

    public void UpdateHandledData(Dictionary<string, CharaDataMetaInfoExtendedDto?> newData)
    {
        lock (_handledCharaLock)
        {
            foreach (var handledData in _handledCharaData)
            {
                if (newData.TryGetValue(handledData.MetaInfo.FullId, out var metaInfo) && metaInfo != null)
                {
                    handledData.MetaInfo = metaInfo;
                }
            }
        }
    }

    public async Task<GameObjectHandler?> TryCreateGameObjectHandler(string name, bool gPoseOnly = false)
    {
        var handler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
            () => _dalamudUtilService.TryGetGposeCharacterAddressByName(name, gPoseOnly && _dalamudUtilService.IsInGpose, out var address) ? address : IntPtr.Zero, false)
            .ConfigureAwait(false);
        if (handler.Address == nint.Zero) return null;
        return handler;
    }

    public async Task<GameObjectHandler?> TryCreateGameObjectHandler(int index)
    {
        var handler = await _gameObjectHandlerFactory.Create(ObjectKind.Player,
            () => _dalamudUtilService.TryGetCharacterAddressByObjectIndex(index, out var address) ? address : IntPtr.Zero, false)
            .ConfigureAwait(false);
        if (handler.Address == nint.Zero) return null;
        return handler;
    }

    private List<HandledCharaDataEntry> GetHandledCharaSnapshot()
    {
        lock (_handledCharaLock)
        {
            return _handledCharaData.ToList();
        }
    }

    private void FireAndForgetRevertHandledChara(HandledCharaDataEntry? handled)
    {
        _ = FireAndForgetRevertHandledCharaAsync(handled);
    }

    private async Task FireAndForgetRevertHandledCharaAsync(HandledCharaDataEntry? handled)
    {
        try
        {
            await RevertHandledChara(handled).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handled character during background cleanup");
        }
    }
}
