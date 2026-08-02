using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.ActorTracking;

public sealed unsafe class DrawObjectTrackingService : IHostedService, IDisposable, IMediatorSubscriber
{
    private readonly ILogger<DrawObjectTrackingService> _logger;
    private readonly IFramework _framework;
    private readonly IGameInteropProvider _interop;
    private readonly LightlessMediator _mediator;
    private readonly LightlessConfigService _configService;

    private Hook<GameObject.Delegates.EnableDraw>? _enableDrawHook;
    private Hook<CharacterBase.Delegates.Create>? _createCharacterBaseHook;
    private Hook<CharacterBase.Delegates.Destroy>? _destroyCharacterBaseHook;

    private readonly ThreadLocal<Stack<nint>> _lastGameObject = new(() => new Stack<nint>());
    private readonly ConcurrentDictionary<nint, GameObjectLink> _drawObjectToGameObject = new();
    private readonly ConcurrentDictionary<nint, DrawObjectLink> _gameObjectToDrawObject = new();

    private readonly Lock _waiterLock = new();
    private readonly Dictionary<nint, List<TaskCompletionSource<bool>>> _drawLinkWaiters = [];

    public DrawObjectTrackingService(
        ILogger<DrawObjectTrackingService> logger,
        IFramework framework,
        IGameInteropProvider interop,
        LightlessMediator mediator,
        LightlessConfigService configService)
    {
        _logger = logger;
        _framework = framework;
        _interop = interop;
        _mediator = mediator;
        _configService = configService;

        _mediator.Subscribe<ActorAddressUntrackedMessage>(this, msg => HandleActorUntracked(msg.Address));
        _mediator.Subscribe<ActorAddressTrackedMessage>(this, HandleActorTracked);
        _mediator.Subscribe<ActorAddressReplacedMessage>(this, HandleActorReplaced);
        _mediator.Subscribe<DalamudLogoutMessage>(this, _ => ClearMappings());
    }

    public bool HooksActive { get; private set; }
    public LightlessMediator Mediator => _mediator;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            InitializeHooks();
            _ = _framework.RunOnFrameworkThread(SeedExistingDrawObjectsSafely);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize DrawObjectTrackingService hooks, disabling draw-object tracking.");
            DisposeHooks();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        DisposeHooks();
        _mediator.UnsubscribeAll(this);
        ClearMappings();
        return Task.CompletedTask;
    }

    public bool TryGetDrawObject(nint gameObject, out nint drawObject)
    {
        drawObject = nint.Zero;
        if (!_gameObjectToDrawObject.TryGetValue(gameObject, out var link))
            return false;

        if (!ValidateGameObjectLinkIfOnFramework(gameObject, link))
        {
            return false;
        }

        drawObject = link.DrawObject;
        return true;
    }

    public bool HasDrawObjectLinked(nint gameObject)
    {
        if (gameObject == nint.Zero)
            return false;

        if (!_gameObjectToDrawObject.TryGetValue(gameObject, out var link))
            return false;

        return ValidateGameObjectLinkIfOnFramework(gameObject, link);
    }

    private bool ValidateGameObjectLinkIfOnFramework(nint gameObject, DrawObjectLink link)
    {
        if (!_framework.IsInFrameworkUpdateThread)
            return true;

        if (ValidateGameObjectLink(gameObject, link.ObjectIndex))
            return true;

        UnlinkDrawObject(link.DrawObject);
        return false;
    }

    public Task<bool> WaitForDrawObjectLinkedAsync(nint gameObject, int timeoutMs, CancellationToken cancellationToken = default)
    {
        if (gameObject == nint.Zero)
            return Task.FromResult(false);

        if (HasDrawObjectLinked(gameObject))
            return Task.FromResult(true);

        if (timeoutMs <= 0)
            return Task.FromResult(false);

        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AddDrawLinkWaiter(gameObject, waiter);
        if (HasDrawObjectLinked(gameObject))
        {
            RemoveDrawLinkWaiter(gameObject, waiter);
            return Task.FromResult(true);
        }

        var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeoutMs);
        var reg = timeoutCts.Token.Register(() => waiter.TrySetResult(false));

        return waiter.Task.ContinueWith(task =>
        {
            RemoveDrawLinkWaiter(gameObject, waiter);
            reg.Dispose();
            timeoutCts.Dispose();
            return task.Status == TaskStatus.RanToCompletion && task.Result;
        }, TaskScheduler.Default);
    }

    private void InitializeHooks()
    {
        if (HooksActive)
            return;

        _enableDrawHook = _interop.HookFromSignature<GameObject.Delegates.EnableDraw>(
            Penumbra.GameData.Sigs.EnableDraw,
            EnableDrawDetour);
        _createCharacterBaseHook = _interop.HookFromAddress<CharacterBase.Delegates.Create>(
            (nint)CharacterBase.MemberFunctionPointers.Create,
            CreateCharacterBaseDetour);
        _destroyCharacterBaseHook = _interop.HookFromAddress<CharacterBase.Delegates.Destroy>(
            (nint)CharacterBase.MemberFunctionPointers.Destroy,
            DestroyCharacterBaseDetour);
        _enableDrawHook.Enable();
        _createCharacterBaseHook.Enable();
        _destroyCharacterBaseHook.Enable();

        HooksActive = true;
        _logger.LogTrace("DrawObjectTrackingService hooks enabled.");
    }

    private void SeedExistingDrawObjectsSafely()
    {
        if (!HooksActive)
            return;

        try
        {
            SeedExistingDrawObjects();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to seed draw objects present when DrawObjectTrackingService started.");
        }
    }

    private void DisposeHooks()
    {
        var hadHooks = HooksActive
            || _enableDrawHook is not null
            || _createCharacterBaseHook is not null
            || _destroyCharacterBaseHook is not null;

        _enableDrawHook?.Disable();
        _createCharacterBaseHook?.Disable();
        _destroyCharacterBaseHook?.Disable();

        _enableDrawHook?.Dispose();
        _createCharacterBaseHook?.Dispose();
        _destroyCharacterBaseHook?.Dispose();

        _enableDrawHook = null;
        _createCharacterBaseHook = null;
        _destroyCharacterBaseHook = null;

        HooksActive = false;

        if (hadHooks)
        {
            _logger.LogTrace("DrawObjectTrackingService hooks disabled.");
        }
    }

    private void ClearMappings()
    {
        _drawObjectToGameObject.Clear();
        _gameObjectToDrawObject.Clear();
        CompleteAllDrawLinkWaiters(false);
        if (_lastGameObject.IsValueCreated)
        {
            _lastGameObject.Value!.Clear();
        }
    }

    private Stack<nint> GameObjectStack
        => _lastGameObject.Value!;

    private nint LastGameObject
        => _lastGameObject.IsValueCreated && _lastGameObject.Value!.Count > 0
            ? _lastGameObject.Value!.Peek()
            : nint.Zero;

    private void HandleActorUntracked(nint address)
    {
        if (address == nint.Zero)
            return;

        if (_gameObjectToDrawObject.TryRemove(address, out var drawLink))
        {
            _drawObjectToGameObject.TryRemove(drawLink.DrawObject, out _);
            PublishUnlinked(address, drawLink.DrawObject);
        }

        CompleteDrawLinkWaiters(address, false);
    }

    private void HandleActorTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        TryLinkExistingDrawObject(msg.Address, msg.ObjectIndex);
    }

    private void HandleActorReplaced(ActorAddressReplacedMessage msg)
    {
        if (msg.OldAddress == nint.Zero || msg.NewAddress == nint.Zero || msg.OldAddress == msg.NewAddress)
            return;

        if (!_gameObjectToDrawObject.TryGetValue(msg.OldAddress, out var oldLink))
        {
            TryLinkExistingDrawObject(msg.NewAddress, msg.ObjectIndex);
            return;
        }

        _gameObjectToDrawObject.TryRemove(msg.OldAddress, out _);
        _gameObjectToDrawObject[msg.NewAddress] = new DrawObjectLink(oldLink.DrawObject, msg.ObjectIndex);
        _drawObjectToGameObject[oldLink.DrawObject] = new GameObjectLink(msg.NewAddress, msg.ObjectIndex);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "[Draw] actor replace migration: oldActor={OldActor:X} newActor={NewActor:X} drawObject={DrawObject:X}",
                msg.OldAddress,
                msg.NewAddress,
                oldLink.DrawObject);
        }

        PublishUnlinked(msg.OldAddress, oldLink.DrawObject);
        PublishLinked(msg.NewAddress, oldLink.DrawObject);
        CompleteDrawLinkWaiters(msg.OldAddress, false);
        CompleteDrawLinkWaiters(msg.NewAddress, true);
    }

    private void LinkDrawObject(nint gameObject, nint drawObject, ushort objectIndex)
    {
        if (gameObject == nint.Zero || drawObject == nint.Zero)
            return;

        var hasExistingDraw = _gameObjectToDrawObject.TryGetValue(gameObject, out var existingDraw);
        if (hasExistingDraw && existingDraw.DrawObject == drawObject)
        {
            if (!_drawObjectToGameObject.TryGetValue(drawObject, out var currentActor)
                || currentActor.GameObject == gameObject)
            {
                SetDrawObjectLink(gameObject, drawObject, objectIndex);
                CompleteDrawLinkWaiters(gameObject, true);
                return;
            }
        }

        if (hasExistingDraw && existingDraw.DrawObject != drawObject)
        {
            _drawObjectToGameObject.TryRemove(existingDraw.DrawObject, out _);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[Draw] link replace: gameObject={GameObject:X} oldDraw={OldDraw:X} newDraw={NewDraw:X}", gameObject, existingDraw.DrawObject, drawObject);
            }
            PublishUnlinked(gameObject, existingDraw.DrawObject);
        }

        if (_drawObjectToGameObject.TryGetValue(drawObject, out var existingActor)
            && existingActor.GameObject != gameObject)
        {
            _gameObjectToDrawObject.TryRemove(existingActor.GameObject, out _);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("[Draw] link replace: drawObject={DrawObject:X} oldActor={OldActor:X} newActor={NewActor:X}", drawObject, existingActor.GameObject, gameObject);
            }
            PublishUnlinked(existingActor.GameObject, drawObject);
        }

        SetDrawObjectLink(gameObject, drawObject, objectIndex);
        if (_configService.Current.VerboseDiagnosticLogging)
        {
            _logger.LogTrace("[Draw] link: gameObject={GameObject:X} drawObject={DrawObject:X}", gameObject, drawObject);
        }
        CompleteDrawLinkWaiters(gameObject, true);
        PublishLinked(gameObject, drawObject);
    }

    private void UnlinkDrawObject(nint drawObject)
    {
        if (drawObject == nint.Zero)
            return;

        if (_drawObjectToGameObject.TryRemove(drawObject, out var gameObject))
        {
            _gameObjectToDrawObject.TryRemove(gameObject.GameObject, out _);
            if (_configService.Current.VerboseDiagnosticLogging)
            {
                _logger.LogTrace("[Draw] unlink: gameObject={GameObject:X} drawObject={DrawObject:X}", gameObject.GameObject, drawObject);
            }
            PublishUnlinked(gameObject.GameObject, drawObject);
        }
    }

    private void SetDrawObjectLink(nint gameObject, nint drawObject, ushort objectIndex)
    {
        _gameObjectToDrawObject[gameObject] = new DrawObjectLink(drawObject, objectIndex);
        _drawObjectToGameObject[drawObject] = new GameObjectLink(gameObject, objectIndex);
    }

    private void PublishLinked(nint gameObject, nint drawObject)
    {
        var message = new DrawObjectLinkedMessage(gameObject, drawObject);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void PublishUnlinked(nint gameObject, nint drawObject)
    {
        var message = new DrawObjectUnlinkedMessage(gameObject, drawObject);
        if (_framework.IsInFrameworkUpdateThread)
        {
            _mediator.Publish(message);
            return;
        }

        _ = _framework.RunOnFrameworkThread(() => _mediator.Publish(message));
    }

    private void TryLinkExistingDrawObject(nint gameObject, ushort objectIndex)
    {
        if (gameObject == nint.Zero)
            return;

        // startup seeding handles actor events received before draw hooks start
        if (!HooksActive)
            return;

        if (_gameObjectToDrawObject.ContainsKey(gameObject))
            return;

        if (_framework.IsInFrameworkUpdateThread)
        {
            TryLinkExistingDrawObjectInternal(gameObject, objectIndex);
        }
        else
        {
            _ = _framework.RunOnFrameworkThread(() => TryLinkExistingDrawObjectInternal(gameObject, objectIndex));
        }
    }

    private void TryLinkExistingDrawObjectInternal(nint gameObject, ushort objectIndex)
    {
        if (!NativeGameObjectUtils.TryFindGameObjectByAddress(gameObject, objectIndex, out var obj))
            return;

        var drawObject = (nint)obj->DrawObject;
        if (drawObject == nint.Zero)
            return;

        if (_configService.Current.VerboseDiagnosticLogging)
        {
            _logger.LogTrace("[Draw] backfill link: gameObject={GameObject:X} drawObject={DrawObject:X}", gameObject, drawObject);
        }
        LinkDrawObject(gameObject, drawObject, obj->ObjectIndex);
    }

    private void EnableDrawDetour(GameObject* gameObject)
    {
        GameObjectStack.Push((nint)gameObject);
        try
        {
            _enableDrawHook!.Original(gameObject);
        }
        finally
        {
            if (GameObjectStack.Count > 0)
            {
                GameObjectStack.Pop();
            }
        }
    }

    private CharacterBase* CreateCharacterBaseDetour(uint model, CustomizeData* customize, EquipmentModelId* equipment, byte unk)
    {
        var result = _createCharacterBaseHook!.Original(model, customize, equipment, unk);
        if (result != null)
        {
            var gameObject = LastGameObject;
            if (gameObject != nint.Zero)
            {
                if (NativeGameObjectUtils.TryFindGameObjectByAddress(gameObject, 0, out var obj))
                {
                    LinkDrawObject(gameObject, (nint)result, obj->ObjectIndex);
                }
            }
        }

        return result;
    }

    private void DestroyCharacterBaseDetour(CharacterBase* characterBase)
    {
        if (characterBase != null)
        {
            UnlinkDrawObject((nint)characterBase);
        }

        _destroyCharacterBaseHook!.Original(characterBase);
    }

    private unsafe void SeedExistingDrawObjects()
    {
        var manager = GameObjectManager.Instance();
        if (manager == null)
            return;

        var objects = manager->Objects.IndexSorted;
        for (var i = 0; i < objects.Length; i++)
        {
            var obj = objects[i].Value;
            if (!NativeGameObjectUtils.IsValidObjectTableEntry(obj, i))
                continue;

            var drawObject = obj->DrawObject;
            if (drawObject == null)
                continue;

            LinkDrawObject((nint)obj, (nint)drawObject, obj->ObjectIndex);
        }
    }

    private unsafe bool ValidateGameObjectLink(nint gameObject, ushort objectIndex)
    {
        if (!NativeGameObjectUtils.TryFindGameObjectByAddress(gameObject, objectIndex, out var liveObject))
            return false;

        if (liveObject->ObjectIndex != objectIndex)
            UpdateLinkIndex(gameObject, liveObject->ObjectIndex);

        return true;
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct DrawObjectLink(nint DrawObject, ushort ObjectIndex);
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct GameObjectLink(nint GameObject, ushort ObjectIndex);

    public void Dispose()
    {
        DisposeHooks();
        _mediator.UnsubscribeAll(this);
        ClearMappings();
        GC.SuppressFinalize(this);
    }

    private void AddDrawLinkWaiter(nint gameObject, TaskCompletionSource<bool> waiter)
    {
        lock (_waiterLock)
        {
            if (!_drawLinkWaiters.TryGetValue(gameObject, out var waiters))
            {
                waiters = [];
                _drawLinkWaiters[gameObject] = waiters;
            }

            waiters.Add(waiter);
        }
    }

    private void RemoveDrawLinkWaiter(nint gameObject, TaskCompletionSource<bool> waiter)
    {
        lock (_waiterLock)
        {
            if (!_drawLinkWaiters.TryGetValue(gameObject, out var waiters))
                return;

            waiters.Remove(waiter);
            if (waiters.Count == 0)
            {
                _drawLinkWaiters.Remove(gameObject);
            }
        }
    }

    private void CompleteDrawLinkWaiters(nint gameObject, bool linked)
    {
        List<TaskCompletionSource<bool>>? waiters = null;
        lock (_waiterLock)
        {
            if (_drawLinkWaiters.TryGetValue(gameObject, out var waiting))
            {
                waiters = waiting;
                _drawLinkWaiters.Remove(gameObject);
            }
        }

        if (waiters is null)
            return;

        foreach (var waiter in waiters)
        {
            waiter.TrySetResult(linked);
        }
    }

    private void CompleteAllDrawLinkWaiters(bool linked)
    {
        List<TaskCompletionSource<bool>> waiters = [];
        lock (_waiterLock)
        {
            foreach (var entry in _drawLinkWaiters.Values)
            {
                waiters.AddRange(entry);
            }

            _drawLinkWaiters.Clear();
        }

        foreach (var waiter in waiters)
        {
            waiter.TrySetResult(linked);
        }
    }

    private void UpdateLinkIndex(nint gameObject, ushort objectIndex)
    {
        if (!_gameObjectToDrawObject.TryGetValue(gameObject, out var drawLink))
            return;

        if (drawLink.ObjectIndex == objectIndex)
            return;

        var updated = new DrawObjectLink(drawLink.DrawObject, objectIndex);
        _gameObjectToDrawObject[gameObject] = updated;
        _drawObjectToGameObject[drawLink.DrawObject] = new GameObjectLink(gameObject, objectIndex);
    }
}
