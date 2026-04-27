using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using static FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Handlers;

public sealed class GameObjectHandler : DisposableMediatorSubscriberBase, IHighPriorityMediatorSubscriber
{
    private const ulong LoadingRenderFlag = 2048;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly Func<IntPtr> _getAddress;
    private readonly bool _isPlayerRelated;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly Lock _frameworkUpdateGate = new();
    private bool _frameworkUpdateSubscribed;
    private byte _classJob = 0;
    private int _generation;
    private uint _lastEntityId = uint.MaxValue;
    private Task? _delayedZoningTask;
    private bool _haltProcessing = false;
    private CancellationTokenSource _zoningCts = new();

    public GameObjectHandler(ILogger<GameObjectHandler> logger, PerformanceCollectorService performanceCollector,
        LightlessMediator mediator, DalamudUtilService dalamudUtil, ActorObjectService actorObjectService, ObjectKind objectKind, Func<IntPtr> getAddress, bool isPlayerRelated = false) : base(logger, mediator)
    {
        _performanceCollector = performanceCollector;
        ObjectKind = objectKind;
        _dalamudUtil = dalamudUtil;
        _actorObjectService = actorObjectService;
        _getAddress = () =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            return getAddress.Invoke();
        };
        _isPlayerRelated = isPlayerRelated;
        Name = string.Empty;

        if (_isPlayerRelated)
        {
            EnableFrameworkUpdates();
            Mediator.Subscribe<ZoneSwitchEndMessage>(this, _ => ZoneSwitchEnd());
            Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => ZoneSwitchStart());
            Mediator.Subscribe<CutsceneStartMessage>(this, _ => _haltProcessing = true);
            Mediator.Subscribe<CutsceneEndMessage>(this, _ =>
            {
                _haltProcessing = false;
                ZoneSwitchEnd();
            });
            Mediator.Subscribe<PenumbraStartRedrawMessage>(this, msg =>
            {
                if (msg.Address == Address)
                {
                    _haltProcessing = true;
                }
            });
            Mediator.Subscribe<PenumbraEndRedrawMessage>(this, msg =>
            {
                if (msg.Address == Address)
                {
                    _haltProcessing = false;
                }
            });
        }

        Mediator.Publish(new GameObjectHandlerCreatedMessage(this, _isPlayerRelated));

        _dalamudUtil.RunOnFrameworkThread(CheckAndUpdateObject).GetAwaiter().GetResult();
    }

    public enum DrawCondition
    {
        None,
        ObjectZero,
        DrawObjectZero,
        RenderFlags,
        ModelInSlotLoaded,
        ModelFilesInSlotLoaded
    }

    public IntPtr Address { get; private set; }
    public ulong GameObjectId { get; private set; } = ulong.MaxValue;
    public ushort ObjectIndex { get; private set; }
    public DrawCondition CurrentDrawCondition { get; set; } = DrawCondition.None;
    public bool IsPlayerRelated => _isPlayerRelated;
    public byte Gender { get; private set; }
    public string Name { get; private set; }
    public uint EntityId { get; private set; } = uint.MaxValue;
    public ObjectKind ObjectKind { get; }
    public byte RaceId { get; private set; }
    public byte TribeId { get; private set; }
    private byte[] CustomizeData { get; set; } = new byte[26];
    private IntPtr DrawObjectAddress { get; set; }
    private byte[] EquipSlotData { get; set; } = new byte[40];
    private ushort[] MainHandData { get; set; } = new ushort[3];
    private ushort[] OffHandData { get; set; } = new ushort[3];

    public async Task ActOnFrameworkAfterEnsureNoDrawAsync(Action<Dalamud.Game.ClientState.Objects.Types.ICharacter> act, CancellationToken token)
    {
        while (await _dalamudUtil.RunOnFrameworkThread(() =>
        {
            EnsureLatestObjectState();
            if (CurrentDrawCondition != DrawCondition.None) return true;
            var gameObj = _dalamudUtil.CreateGameObject(Address);
            if (gameObj is Dalamud.Game.ClientState.Objects.Types.ICharacter chara)
            {
                act.Invoke(chara);
            }
            return false;
        }).ConfigureAwait(false))
        {
            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }

    public void CompareNameAndThrow(string name)
    {
        if (!string.Equals(Name, name, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Player name not equal to requested name, pointer invalid");
        }
        if (Address == IntPtr.Zero)
        {
            throw new InvalidOperationException("Player pointer is zero, pointer invalid");
        }
    }

    public Dalamud.Game.ClientState.Objects.Types.IGameObject? GetGameObject()
    {
        return _dalamudUtil.CreateGameObject(Address);
    }

    public void Invalidate()
    {
        Address = IntPtr.Zero;
        DrawObjectAddress = IntPtr.Zero;
        EntityId = uint.MaxValue;
        GameObjectId = ulong.MaxValue;
        ObjectIndex = 0;
        _haltProcessing = false;
    }

    public void Refresh()
    {
        _dalamudUtil.RunOnFrameworkThread(CheckAndUpdateObject).GetAwaiter().GetResult();
    }

    public async Task<bool> IsBeingDrawnRunOnFrameworkAsync()
    {
        return await _dalamudUtil.RunOnFrameworkThread(IsBeingDrawn).ConfigureAwait(false);
    }

    public override string ToString()
    {
        var scope = _isPlayerRelated ? "Local" : "Other";
        return $"{scope}/{ObjectKind}:{Name} ({Address:X},{DrawObjectAddress:X})";
    }

    private void CheckAndUpdateObject() => CheckAndUpdateObject(allowPublish: true);

    private unsafe void CheckAndUpdateObject(bool allowPublish)
    {
        var prevAddr = Address;
        var prevDrawObj = DrawObjectAddress;

        static bool CompareAndUpdateWeapon(in Weapon weapon, ushort[] buf3)
        {
            bool changed = false;

            if (buf3[0] != weapon.ModelSetId) { buf3[0] = weapon.ModelSetId; changed = true; }
            if (buf3[1] != weapon.Variant) { buf3[1] = weapon.Variant; changed = true; }
            if (buf3[2] != weapon.SecondaryId) { buf3[2] = weapon.SecondaryId; changed = true; }

            return changed;
        }

        var nextAddr = _getAddress();

        string? nameFromSnapshot = null;
        nint nextDrawObj = 0;
        uint nextEntityId;
        ushort nextObjectIndex = 0;

        if (PtrGuard.TryRead(nextAddr, _dalamudUtil.IsWine, out FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject goSnap))
        {
            nextDrawObj = (nint)goSnap.DrawObject;
            if (!PtrGuard.LooksLikePtr(nextDrawObj, _dalamudUtil.IsWine))
                nextDrawObj = 0;

            nextEntityId = goSnap.EntityId;
            nextObjectIndex = goSnap.ObjectIndex;

            fixed (byte* pName = goSnap.Name)
            {
                nameFromSnapshot = PtrGuard.Utf8Z(new ReadOnlySpan<byte>(pName, 64));
            }
        }
        else
        {
            nextAddr = 0;
            nextDrawObj = 0;
            nextEntityId = uint.MaxValue;
            nextObjectIndex = 0;
        }

        Address = nextAddr;
        DrawObjectAddress = nextDrawObj;
        EntityId = nextEntityId;
        ObjectIndex = nextObjectIndex;
        if (Address != IntPtr.Zero)
        {
            GameObjectId = _dalamudUtil.CreateGameObject(Address)?.GameObjectId ?? ulong.MaxValue;
        }
        else
        {
            GameObjectId = ulong.MaxValue;
        }

        bool nameChange = false;
        if (!string.IsNullOrEmpty(nameFromSnapshot) &&
            !string.Equals(nameFromSnapshot, Name, StringComparison.Ordinal))
        {
            Name = nameFromSnapshot;
            nameChange = true;
        }

        if (!_isPlayerRelated)
        {
            UpdatePassiveTrackedState();
            return;
        }

        if (Address == 0)
        {
            CurrentDrawCondition = DrawCondition.ObjectZero;
        }
        else if (DrawObjectAddress == 0)
        {
            CurrentDrawCondition = DrawCondition.DrawObjectZero;
        }
        else
        {
            var renderFlags = goSnap.RenderFlags;
            if ((ulong)renderFlags == LoadingRenderFlag)
            {
                CurrentDrawCondition = DrawCondition.RenderFlags;
            }
            else if (PtrGuard.TryRead(DrawObjectAddress, _dalamudUtil.IsWine, out CharacterBase cbSnap))
            {
                if (cbSnap.HasModelInSlotLoaded != 0)
                    CurrentDrawCondition = DrawCondition.ModelInSlotLoaded;
                else if (cbSnap.HasModelFilesInSlotLoaded != 0)
                    CurrentDrawCondition = DrawCondition.ModelFilesInSlotLoaded;
                else
                    CurrentDrawCondition = DrawCondition.None;
            }
            else
            {
                CurrentDrawCondition = DrawCondition.None;
            }
        }

        if (_haltProcessing || !allowPublish) return;

        bool addrDiff = Address != prevAddr;

        bool entityIdDiff = EntityId != _lastEntityId;
        if (addrDiff || entityIdDiff)
        {
            _lastEntityId = EntityId;

            Array.Clear(EquipSlotData);
            Array.Clear(CustomizeData);
            Array.Clear(MainHandData);
            Array.Clear(OffHandData);
            _classJob = 0;

            Interlocked.Increment(ref _generation);

            if (_isPlayerRelated)
                Mediator.Publish(new ClearCacheForObjectMessage(this));
        }

        bool drawObjDiff = DrawObjectAddress != prevDrawObj;

        if (Address != 0 && PtrGuard.TryRead(Address, _dalamudUtil.IsWine, out Character charaSnap))
        {
            bool equipDiff = false;
            bool customizeDiff = false;

            var classJob = charaSnap.CharacterData.ClassJob;
            if (classJob != _classJob)
            {
                _classJob = classJob;
                Mediator.Publish(new ClassJobChangedMessage(this));
            }

            var equipSpan = MemoryMarshal.AsBytes(
                MemoryMarshal.CreateReadOnlySpan(
                    ref charaSnap.DrawData.EquipmentModelIds[0], 10));

            equipDiff = CompareAndUpdateEquipByteData(equipSpan);

            ref var mh = ref charaSnap.DrawData.Weapon(WeaponSlot.MainHand);
            ref var oh = ref charaSnap.DrawData.Weapon(WeaponSlot.OffHand);

            if (PtrGuard.TryRead((nint)mh.DrawObject, _dalamudUtil.IsWine, out Weapon mhWeapon))
                equipDiff |= CompareAndUpdateWeapon(in mhWeapon, MainHandData);

            if (PtrGuard.TryRead((nint)oh.DrawObject, _dalamudUtil.IsWine, out Weapon ohWeapon))
                equipDiff |= CompareAndUpdateWeapon(in ohWeapon, OffHandData);

            if (equipDiff && !_isPlayerRelated)
            {
                return;
            }

            Span<byte> cust = stackalloc byte[26];
            for (int i = 0; i < 26; i++)
                cust[i] = charaSnap.DrawData.CustomizeData.Data[i];

            customizeDiff = CompareAndUpdateCustomizeData(cust);

            if (_isPlayerRelated && ObjectKind == ObjectKind.Player)
            {
                var gender = charaSnap.DrawData.CustomizeData.Sex;
                var raceId = charaSnap.DrawData.CustomizeData.Race;
                var tribeId = charaSnap.DrawData.CustomizeData.Tribe;

                if (gender != Gender || raceId != RaceId || tribeId != TribeId)
                {
                    Mediator.Publish(new CensusUpdateMessage(gender, raceId, tribeId));
                    Gender = gender;
                    RaceId = raceId;
                    TribeId = tribeId;
                }
            }
            if ((addrDiff || drawObjDiff || equipDiff || customizeDiff || nameChange) && _isPlayerRelated)
            {
                Mediator.Publish(new CreateCacheForObjectMessage(this));
            }
        }
        else if (addrDiff || drawObjDiff)
        {
            CurrentDrawCondition = DrawCondition.DrawObjectZero;

            if (_isPlayerRelated && ObjectKind != ObjectKind.Player)
                Mediator.Publish(new ClearCacheForObjectMessage(this));
        }
    }

    private unsafe void UpdatePassiveTrackedState()
    {
        if (Address == IntPtr.Zero)
        {
            DrawObjectAddress = IntPtr.Zero;
            GameObjectId = ulong.MaxValue;
            EntityId = uint.MaxValue;
            ObjectIndex = 0;
            CurrentDrawCondition = DrawCondition.ObjectZero;
            return;
        }

        if (_actorObjectService.TryResolveDescriptorByAddressOnFrameworkThread(Address, out var descriptor)
            || _actorObjectService.TryGetTrackedDescriptor(Address, out descriptor))
        {
            ObjectIndex = descriptor.ObjectIndex;
            if (!string.IsNullOrWhiteSpace(descriptor.Name))
            {
                Name = descriptor.Name;
            }
        }

        if (PtrGuard.TryRead(Address, _dalamudUtil.IsWine, out FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject goSnap))
        {
            var drawObjectAddress = (nint)goSnap.DrawObject;
            DrawObjectAddress = PtrGuard.LooksLikePtr(drawObjectAddress, _dalamudUtil.IsWine)
                ? drawObjectAddress
                : IntPtr.Zero;
            EntityId = goSnap.EntityId;
        }
        else
        {
            DrawObjectAddress = IntPtr.Zero;
            EntityId = uint.MaxValue;
        }

        if (_actorObjectService.TryGetObjectRuntimeStateOnFrameworkThread(Address, out var runtimeState))
        {
            ObjectIndex = runtimeState.ObjectIndex != 0 ? runtimeState.ObjectIndex : ObjectIndex;
            CurrentDrawCondition = MapDrawCondition(runtimeState.DrawCondition);
            if (runtimeState.DrawCondition == ActorObjectService.ObjectDrawCondition.DrawObjectZero)
            {
                DrawObjectAddress = IntPtr.Zero;
            }
        }
        else
        {
            CurrentDrawCondition = DrawCondition.ObjectZero;
            DrawObjectAddress = IntPtr.Zero;
        }

        var gameObject = _dalamudUtil.CreateGameObject(Address);
        GameObjectId = gameObject?.GameObjectId ?? ulong.MaxValue;
    }

    private static DrawCondition MapDrawCondition(ActorObjectService.ObjectDrawCondition drawCondition)
        => drawCondition switch
        {
            ActorObjectService.ObjectDrawCondition.None => DrawCondition.None,
            ActorObjectService.ObjectDrawCondition.ObjectZero => DrawCondition.ObjectZero,
            ActorObjectService.ObjectDrawCondition.DrawObjectZero => DrawCondition.DrawObjectZero,
            ActorObjectService.ObjectDrawCondition.RenderFlags => DrawCondition.RenderFlags,
            ActorObjectService.ObjectDrawCondition.ModelInSlotLoaded => DrawCondition.ModelInSlotLoaded,
            ActorObjectService.ObjectDrawCondition.ModelFilesInSlotLoaded => DrawCondition.ModelFilesInSlotLoaded,
            _ => DrawCondition.None,
        };

    private bool CompareAndUpdateCustomizeData(ReadOnlySpan<byte> customizeData)
    {
        bool hasChanges = false;
        int len = Math.Min(customizeData.Length, CustomizeData.Length);

        for (int i = 0; i < len; i++)
        {
            byte data = customizeData[i];
            if (CustomizeData[i] != data)
            {
                CustomizeData[i] = data;
                hasChanges = true;
            }
        }

        return hasChanges;
    }

    private bool CompareAndUpdateEquipByteData(ReadOnlySpan<byte> equipSlotData)
    {
        bool hasChanges = false;
        int len = Math.Min(equipSlotData.Length, EquipSlotData.Length);

        for (int i = 0; i < len; i++)
        {
            byte data = equipSlotData[i];
            if (EquipSlotData[i] != data)
            {
                EquipSlotData[i] = data;
                hasChanges = true;
            }
        }
        return hasChanges;
    }

    private bool IsCurrentGeneration(int gen) => gen == Volatile.Read(ref _generation);

    private void FrameworkUpdate()
    {
        try
        {
            var zoningDelayActive = !(_delayedZoningTask?.IsCompleted ?? true);
            _performanceCollector.LogPerformance(this, $"CheckAndUpdateObject>{(_isPlayerRelated ? "Local" : "Other")}+{ObjectKind}/{(string.IsNullOrEmpty(Name) ? "Unk" : Name)}", () => CheckAndUpdateObject(allowPublish: !zoningDelayActive));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during FrameworkUpdate of {this}", this);
        }
    }

    private bool IsBeingDrawn()
    {
        EnsureLatestObjectState();
        return _dalamudUtil.IsAnythingDrawing || CurrentDrawCondition != DrawCondition.None;
    }

    private void EnsureLatestObjectState()
    {
        if (!_isPlayerRelated || _haltProcessing || !_frameworkUpdateSubscribed)
        {
            CheckAndUpdateObject();
        }
    }

    private void EnableFrameworkUpdates()
    {
        lock (_frameworkUpdateGate)
        {
            if (_frameworkUpdateSubscribed)
            {
                return;
            }

            Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => FrameworkUpdate());
            _frameworkUpdateSubscribed = true;
        }
    }

    private unsafe DrawCondition IsBeingDrawnUnsafe()
    {
        if (Address == IntPtr.Zero) return DrawCondition.ObjectZero;
        if (DrawObjectAddress == IntPtr.Zero) return DrawCondition.DrawObjectZero;
        var visibilityFlags = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)Address)->RenderFlags;
        if ((ulong)visibilityFlags == LoadingRenderFlag) return DrawCondition.RenderFlags;

        if (PtrGuard.TryRead(DrawObjectAddress, _dalamudUtil.IsWine, out CharacterBase cbSnap))
        {
            var modelInSlotLoaded = cbSnap.HasModelInSlotLoaded != 0;
            if (modelInSlotLoaded) return DrawCondition.ModelInSlotLoaded;
            var modelFilesInSlotLoaded = cbSnap.HasModelFilesInSlotLoaded != 0;
            if (modelFilesInSlotLoaded) return DrawCondition.ModelFilesInSlotLoaded;
        }

        return DrawCondition.None;
    }

    private void ZoneSwitchEnd()
    {
        if (!_isPlayerRelated) return;

        try
        {
            _zoningCts?.CancelAfter(2500);
        }
        catch (ObjectDisposedException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Zoning CTS cancel issue");
        }
    }

    private void ZoneSwitchStart()
    {
        if (!_isPlayerRelated) return;

        _zoningCts = new();
        _delayedZoningTask = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(120), _zoningCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // ignore cancelled
            }
            finally
            {
                _zoningCts.Dispose();
            }
        }, _zoningCts.Token);
    }
}