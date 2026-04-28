using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Instance;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Resource;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using SceneBgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;

namespace LightlessSync.Objects.Resources;

[StructLayout(LayoutKind.Explicit)]
internal struct ObjectGetResourceParameters
{
    [FieldOffset(16)] public uint SegmentOffset;
    [FieldOffset(20)] public uint SegmentLength;

    public bool IsPartialRead
        => SegmentLength != 0;
}

internal sealed unsafe class ObjectResourceHooks : IDisposable
{
    public delegate ResourceHandle* GetResourceSyncDelegate(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte* file,
        uint line);

    public delegate ResourceHandle* GetResourceAsyncDelegate(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line);

    public delegate byte ModelResourceLoadDelegate(ModelResourceHandle* handle, void* contents, byte flag);
    public delegate byte MaterialResourceSubfileLoadDelegate(MaterialResourceHandle* handle);
    public delegate byte ApricotResourceLoadDelegate(ResourceHandle* handle, nint unknown0, byte flag);
    public delegate byte BgObjectLoadAnimationDataDelegate(SceneBgObject* bgObject, byte* modelPath);
    public delegate void SharedGroupLayoutResourceLoadDelegate(SharedGroupLayoutInstance* instance, ResourceHandle* handle);
    public delegate void TimeLineLayoutCreatePrimaryDelegate(TimeLineLayoutInstance* instance, Transform* transform, void* pathOrType);
    public delegate void LayoutSharedGroupInsertObjectDelegate(LayoutSharedGroupObject* instance, ILayoutInstance* layoutInstance);
    public delegate nint ResourceHandleIncRefDelegate(ResourceHandle* handle);
    public delegate byte ResourceHandleDecRefDelegate(ResourceHandle* handle);
    public delegate ulong SchedulerTimelineLoadResourcesDelegate(SchedulerTimeline* timeline);
    public delegate SchedulerResource* GetCachedScheduleResourceDelegate(
        SchedulerResourceManagement* resourceManagement,
        ScheduleResourceLoadData* loadData,
        byte useMap);

    private readonly ILogger _logger;
    private readonly Action[] _enableHooks;
    private readonly IDisposable[] _hookDisposables;

    public readonly Hook<GetResourceSyncDelegate>? GetResourceSyncHook;
    public readonly Hook<GetResourceAsyncDelegate>? GetResourceAsyncHook;
    public readonly Hook<ModelResourceLoadDelegate>? ModelResourceLoadHook;
    public readonly Hook<MaterialResourceSubfileLoadDelegate>? MaterialResourceLoadTexFilesHook;
    public readonly Hook<MaterialResourceSubfileLoadDelegate>? MaterialResourceLoadShpkFilesHook;
    public readonly Hook<ApricotResourceLoadDelegate>? ApricotResourceLoadHook;
    public readonly Hook<BgObjectLoadAnimationDataDelegate>? BgObjectLoadAnimationDataHook;
    public readonly Hook<SharedGroupLayoutResourceLoadDelegate>? SharedGroupLayoutResourceLoadHook;
    public readonly Hook<TimeLineLayoutCreatePrimaryDelegate>? TimeLineLayoutCreatePrimaryHook;
    public readonly Hook<LayoutSharedGroupInsertObjectDelegate>? LayoutSharedGroupInsertObjectHook;
    public readonly Hook<ResourceHandleIncRefDelegate>? ResourceHandleIncRefHook;
    public readonly Hook<ResourceHandleDecRefDelegate>? ResourceHandleDecRefHook;
    public readonly Hook<SchedulerTimelineLoadResourcesDelegate>? SchedulerTimelineLoadResourcesHook;
    public readonly Hook<GetCachedScheduleResourceDelegate>? GetCachedScheduleResourceHook;

    public ObjectResourceHooks(
        ILogger logger,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        GetResourceSyncDelegate getResourceSyncDetour,
        GetResourceAsyncDelegate getResourceAsyncDetour,
        ModelResourceLoadDelegate modelResourceLoadDetour,
        MaterialResourceSubfileLoadDelegate materialResourceLoadTexFilesDetour,
        MaterialResourceSubfileLoadDelegate materialResourceLoadShpkFilesDetour,
        ApricotResourceLoadDelegate apricotResourceLoadDetour,
        BgObjectLoadAnimationDataDelegate bgObjectLoadAnimationDataDetour,
        SharedGroupLayoutResourceLoadDelegate sharedGroupLayoutResourceLoadDetour,
        TimeLineLayoutCreatePrimaryDelegate timeLineLayoutCreatePrimaryDetour,
        LayoutSharedGroupInsertObjectDelegate layoutSharedGroupInsertObjectDetour,
        ResourceHandleIncRefDelegate resourceHandleIncRefDetour,
        ResourceHandleDecRefDelegate resourceHandleDecRefDetour,
        SchedulerTimelineLoadResourcesDelegate schedulerTimelineLoadResourcesDetour,
        GetCachedScheduleResourceDelegate getCachedScheduleResourceDetour)
    {
        _logger = logger;

        GetResourceSyncHook = CreateSignatureHook(gameInteropProvider, sigScanner, ObjectSignatures.ResourceSync, getResourceSyncDetour);
        GetResourceAsyncHook = CreateSignatureHook(gameInteropProvider, sigScanner, ObjectSignatures.ResourceAsync, getResourceAsyncDetour);
        ModelResourceLoadHook = CreateSignatureHook(gameInteropProvider, sigScanner, ObjectSignatures.ModelLoad, modelResourceLoadDetour);
        MaterialResourceLoadTexFilesHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.MaterialTextureLoad, materialResourceLoadTexFilesDetour);
        MaterialResourceLoadShpkFilesHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.MaterialShaderLoad, materialResourceLoadShpkFilesDetour);
        ApricotResourceLoadHook = CreateSignatureHook(gameInteropProvider, sigScanner, ObjectSignatures.ApricotLoad, apricotResourceLoadDetour);
        BgObjectLoadAnimationDataHook = CreateCallSiteHook(gameInteropProvider, sigScanner, ObjectSignatures.BgObjectAnimationLoad, bgObjectLoadAnimationDataDetour);
        SharedGroupLayoutResourceLoadHook = CreateVirtualFunctionHook(gameInteropProvider, ObjectSignatures.SharedGroupLayoutResourceLoad, sharedGroupLayoutResourceLoadDetour);
        TimeLineLayoutCreatePrimaryHook = CreateVirtualFunctionHook(gameInteropProvider, ObjectSignatures.TimeLineLayoutCreatePrimary, timeLineLayoutCreatePrimaryDetour);
        LayoutSharedGroupInsertObjectHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.LayoutSharedGroupInsertObject, layoutSharedGroupInsertObjectDetour);
        ResourceHandleIncRefHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.ResourceHandleIncRef, resourceHandleIncRefDetour);
        ResourceHandleDecRefHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.ResourceHandleDecRef, resourceHandleDecRefDetour);
        SchedulerTimelineLoadResourcesHook = CreateAddressHook(gameInteropProvider, ObjectSignatures.SchedulerTimelineLoadResources, schedulerTimelineLoadResourcesDetour);
        GetCachedScheduleResourceHook = CreateSignatureHook(gameInteropProvider, sigScanner, ObjectSignatures.CachedScheduleResource, getCachedScheduleResourceDetour);

        _enableHooks =
        [
            CreateEnableAction(GetResourceSyncHook),
            CreateEnableAction(GetResourceAsyncHook),
            CreateEnableAction(ModelResourceLoadHook),
            CreateEnableAction(MaterialResourceLoadTexFilesHook),
            CreateEnableAction(MaterialResourceLoadShpkFilesHook),
            CreateEnableAction(ApricotResourceLoadHook),
            CreateEnableAction(BgObjectLoadAnimationDataHook),
            CreateEnableAction(SharedGroupLayoutResourceLoadHook),
            CreateEnableAction(TimeLineLayoutCreatePrimaryHook),
            CreateEnableAction(LayoutSharedGroupInsertObjectHook),
            CreateEnableAction(ResourceHandleIncRefHook),
            CreateEnableAction(ResourceHandleDecRefHook),
            CreateEnableAction(SchedulerTimelineLoadResourcesHook),
            CreateEnableAction(GetCachedScheduleResourceHook),
        ];

        _hookDisposables = CreateDisposableList(
            GetResourceSyncHook,
            GetResourceAsyncHook,
            ModelResourceLoadHook,
            MaterialResourceLoadTexFilesHook,
            MaterialResourceLoadShpkFilesHook,
            ApricotResourceLoadHook,
            BgObjectLoadAnimationDataHook,
            SharedGroupLayoutResourceLoadHook,
            TimeLineLayoutCreatePrimaryHook,
            LayoutSharedGroupInsertObjectHook,
            ResourceHandleIncRefHook,
            ResourceHandleDecRefHook,
            SchedulerTimelineLoadResourcesHook,
            GetCachedScheduleResourceHook);
    }

    public bool CanResolveCollectionResources(ObjectRootPathKind kind)
    {
        if (!HasCoreCollectionHooks())
        {
            return false;
        }

        return kind switch
        {
            ObjectRootPathKind.BgModel => HasModelCollectionHooks()
                && BgObjectLoadAnimationDataHook != null,
            ObjectRootPathKind.FurnitureSharedGroup => HasModelCollectionHooks()
                && ApricotResourceLoadHook != null
                && SharedGroupLayoutResourceLoadHook != null
                && TimeLineLayoutCreatePrimaryHook != null
                && LayoutSharedGroupInsertObjectHook != null
                && SchedulerTimelineLoadResourcesHook != null
                && GetCachedScheduleResourceHook != null,
            ObjectRootPathKind.Vfx => ApricotResourceLoadHook != null,
            _ => false,
        };
    }

    public void Enable()
    {
        foreach (var enableHook in _enableHooks)
        {
            enableHook();
        }
    }

    public void Dispose()
    {
        foreach (var hook in _hookDisposables)
        {
            hook.Dispose();
        }
    }

    private bool HasCoreCollectionHooks()
        => GetResourceSyncHook != null
        && GetResourceAsyncHook != null
        && ResourceHandleIncRefHook != null
        && ResourceHandleDecRefHook != null;

    private bool HasModelCollectionHooks()
        => ModelResourceLoadHook != null
        && MaterialResourceLoadTexFilesHook != null
        && MaterialResourceLoadShpkFilesHook != null;

    private Hook<TDelegate>? CreateSignatureHook<TDelegate>(
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        ObjectSignatures.SignatureHookTarget target,
        TDelegate detour)
        where TDelegate : Delegate
        => ObjectInteropHookUtility.CreateHook(_logger, gameInteropProvider, sigScanner, target.Signature, detour, target.Label);

    private Hook<TDelegate>? CreateAddressHook<TDelegate>(
        IGameInteropProvider gameInteropProvider,
        ObjectSignatures.AddressHookTarget target,
        TDelegate detour)
        where TDelegate : Delegate
        => ObjectInteropHookUtility.CreateHookFromAddress(_logger, gameInteropProvider, target.Address, detour, target.Label);

    private Hook<TDelegate>? CreateCallSiteHook<TDelegate>(
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner,
        ObjectSignatures.CallSiteHookTarget target,
        TDelegate detour)
        where TDelegate : Delegate
        => ObjectInteropHookUtility.CreateHook(_logger, gameInteropProvider, sigScanner, target.Signature, detour, target.Label);

    private Hook<TDelegate>? CreateVirtualFunctionHook<TDelegate>(
        IGameInteropProvider gameInteropProvider,
        ObjectSignatures.VtableHookTarget target,
        TDelegate detour)
        where TDelegate : Delegate
    {
        var functionAddress = ObjectNativeUtility.TryResolveVtableFunction(_logger, target);
        if (functionAddress == nint.Zero)
        {
            return null;
        }

        return ObjectInteropHookUtility.CreateHookFromAddress(_logger, gameInteropProvider, functionAddress, detour, target.Label);
    }

    private static Action CreateEnableAction<TDelegate>(Hook<TDelegate>? hook)
        where TDelegate : Delegate
        => () => hook?.Enable();

    private static IDisposable[] CreateDisposableList(params IDisposable?[] hooks)
        => hooks.Where(static hook => hook != null).Cast<IDisposable>().ToArray();
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ScheduleResourceLoadData
{
    public byte* Path;
    public uint Id;
}
