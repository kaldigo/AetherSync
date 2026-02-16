using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using static FFXIVClientStructs.FFXIV.Client.Game.Character.DrawDataContainer;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;
using VisibilityFlags = FFXIVClientStructs.FFXIV.Client.Game.Object.VisibilityFlags;

namespace LightlessSync.PlayerData.Handlers;

public sealed class GameObjectHandler : DisposableMediatorSubscriberBase, IHighPriorityMediatorSubscriber
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly Func<IntPtr> _getAddress;
    private readonly bool _isOwnedObject;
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
        LightlessMediator mediator, DalamudUtilService dalamudUtil, ObjectKind objectKind, Func<IntPtr> getAddress, bool ownedObject = true) : base(logger, mediator)
    {
        _performanceCollector = performanceCollector;
        ObjectKind = objectKind;
        _dalamudUtil = dalamudUtil;
        _getAddress = () =>
        {
            _dalamudUtil.EnsureIsOnFramework();
            return getAddress.Invoke();
        };
        _isOwnedObject = ownedObject;
        Name = string.Empty;

        if (ownedObject)
        {
            Mediator.Subscribe<TransientResourceChangedMessage>(this, (msg) =>
            {
                if (_delayedZoningTask?.IsCompleted ?? true)
                {
                    if (msg.Address != Address) return;
                    Mediator.Publish(new CreateCacheForObjectMessage(this));
                }
            });
        }

        if (_isOwnedObject)
        {
            EnableFrameworkUpdates();
        }

        Mediator.Subscribe<ZoneSwitchEndMessage>(this, (_) => ZoneSwitchEnd());
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, (_) => ZoneSwitchStart());

        Mediator.Subscribe<CutsceneStartMessage>(this, (_) =>
        {
            _haltProcessing = true;
        });
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) =>
        {
            _haltProcessing = false;
            ZoneSwitchEnd();
        });
        Mediator.Subscribe<PenumbraStartRedrawMessage>(this, (msg) =>
        {
            if (msg.Address == Address)
            {
                _haltProcessing = true;
            }
        });
        Mediator.Subscribe<PenumbraEndRedrawMessage>(this, (msg) =>
        {
            if (msg.Address == Address)
            {
                _haltProcessing = false;
            }
        });

        Mediator.Publish(new GameObjectHandlerCreatedMessage(this, _isOwnedObject));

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
    public DrawCondition CurrentDrawCondition { get; set; } = DrawCondition.None;
    public byte Gender { get; }
    public string Name { get; private set; }
    public uint EntityId { get; private set; } = uint.MaxValue;
    public ObjectKind ObjectKind { get; }
    public byte RaceId { get; }
    public byte TribeId { get; }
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
        var owned = _isOwnedObject ? "Self" : "Other";
        return $"{owned}/{ObjectKind}:{Name} ({Address:X},{DrawObjectAddress:X})";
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

        if (PtrGuard.TryRead(nextAddr, _dalamudUtil.IsWine, out FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject goSnap))
        {
            nextDrawObj = (nint)goSnap.DrawObject;
            if (!PtrGuard.LooksLikePtr(nextDrawObj, _dalamudUtil.IsWine))
                nextDrawObj = 0;

            nextEntityId = goSnap.EntityId;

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
        }

        Address = nextAddr;
        DrawObjectAddress = nextDrawObj;
        EntityId = nextEntityId;

        bool nameChange = false;
        if (!string.IsNullOrEmpty(nameFromSnapshot) &&
            !string.Equals(nameFromSnapshot, Name, StringComparison.Ordinal))
        {
            Name = nameFromSnapshot;
            nameChange = true;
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
            if (renderFlags != VisibilityFlags.None)
            {
                CurrentDrawCondition = DrawCondition.RenderFlags;
            }
            else if (ObjectKind == ObjectKind.Player && PtrGuard.TryRead(DrawObjectAddress, _dalamudUtil.IsWine, out CharacterBase cbSnap))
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

            if (_isOwnedObject)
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
                Logger.LogTrace("[{this}] classjob changed from {old} to {new}", this, _classJob, classJob);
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

            if (equipDiff && !_isOwnedObject)
            {
                Logger.LogTrace("[{this}] Changed", this);
                return;
            }

            Span<byte> cust = stackalloc byte[26];
            for (int i = 0; i < 26; i++)
                cust[i] = charaSnap.DrawData.CustomizeData.Data[i];

            customizeDiff = CompareAndUpdateCustomizeData(cust);

            if ((addrDiff || drawObjDiff || equipDiff || customizeDiff || nameChange) && _isOwnedObject)
            {
                Logger.LogDebug("[{this}] Changed, Sending CreateCacheObjectMessage", this);
                Mediator.Publish(new CreateCacheForObjectMessage(this));
            }
        }
        else if (addrDiff || drawObjDiff)
        {
            CurrentDrawCondition = DrawCondition.DrawObjectZero;
            Logger.LogTrace("[{this}] Changed", this);

            if (_isOwnedObject && ObjectKind != ObjectKind.Player)
                Mediator.Publish(new ClearCacheForObjectMessage(this));
        }
    }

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
            _performanceCollector.LogPerformance(this, $"CheckAndUpdateObject>{(_isOwnedObject ? "Self" : "Other")}+{ObjectKind}/{(string.IsNullOrEmpty(Name) ? "Unk" : Name)}", () => CheckAndUpdateObject(allowPublish: !zoningDelayActive));
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error during FrameworkUpdate of {this}", this);
        }
    }

    private bool IsBeingDrawn()
    {
        EnsureLatestObjectState();

        if (_dalamudUtil.IsAnythingDrawing)
        {
            Logger.LogTrace("[{this}] IsBeingDrawn, Global draw block", this);
            return true;
        }

        Logger.LogTrace("[{this}] IsBeingDrawn, Condition: {cond}", this, CurrentDrawCondition);
        return CurrentDrawCondition != DrawCondition.None;
    }

    private void EnsureLatestObjectState()
    {
        if (_haltProcessing || !_frameworkUpdateSubscribed)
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
        if (visibilityFlags != VisibilityFlags.None) return DrawCondition.RenderFlags;

        if (ObjectKind == ObjectKind.Player)
        {
            var modelInSlotLoaded = (((CharacterBase*)DrawObjectAddress)->HasModelInSlotLoaded != 0);
            if (modelInSlotLoaded) return DrawCondition.ModelInSlotLoaded;
            var modelFilesInSlotLoaded = (((CharacterBase*)DrawObjectAddress)->HasModelFilesInSlotLoaded != 0);
            if (modelFilesInSlotLoaded) return DrawCondition.ModelFilesInSlotLoaded;
        }

        return DrawCondition.None;
    }

    private void ZoneSwitchEnd()
    {
        if (!_isOwnedObject) return;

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
        if (!_isOwnedObject) return;

        _zoningCts = new();
        Logger.LogDebug("[{obj}] Starting Delay After Zoning", this);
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
                Logger.LogDebug("[{this}] Delay after zoning complete", this);
                _zoningCts.Dispose();
            }
        }, _zoningCts.Token);
    }
}