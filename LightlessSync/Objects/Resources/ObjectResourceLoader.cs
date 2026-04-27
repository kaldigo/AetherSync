using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Base;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Instance;
using FFXIVClientStructs.FFXIV.Client.System.Scheduler.Resource;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using Penumbra.GameData;
using Penumbra.String;
using Penumbra.String.Classes;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SceneBgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;

namespace LightlessSync.Objects.Resources;

/// <summary>
/// Provides object scoped native resource loading for root creates and typed dependent loads.
/// </summary>
internal interface IObjectResourceLoader : IDisposable
{
    /// <summary>
    /// Checks whether object scoped resource redirects can be applied for one root resource kind.
    /// </summary>
    /// <param name="kind">the root obejct resource kind</param>
    /// <returns>true when all required hooks for that resource family are available</returns>
    bool CanResolveCollectionResources(ObjectRootPathKind kind);

    /// <summary>
    /// Enters one temporary object resource load scope for the given collection id.
    /// Nested native resource requests during that scope may resolve through the object collection.
    /// </summary>
    /// <param name="resourceCollectionId">the active object collection id</param>
    /// <returns>a disposable scope that restores the previous object collection context</returns>
    IDisposable EnterRootLoadScope(string resourceCollectionId);
}

internal sealed unsafe class ObjectResourceLoader : IObjectResourceLoader
{
    // Client::System::Resource::Handle::ModelResourceHandle::Load
    private const string ModelResourceLoadSig =
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B DA 48 8B F9 41 80 F8";

    // Client::System::Resource::Handle::ApricotResourceHandle::Load
    private const string ApricotResourceLoadSig =
        "48 89 74 24 ?? 57 48 83 EC ?? 41 0F B6 F0 48 8B F9 40 80 FE";

    // FUN_140440160(bgObject, modelPath)
    private const string BgObjectLoadAnimationDataSig =
        "E8 ?? ?? ?? ?? 0F B6 8B ?? ?? ?? ?? 84 C0 74 21";

    private const int SharedGroupLayoutResourceListenerVtableRva = 0x20ABCC8;
    private const int ResourceEventListenerLoadVtableOffset = 0x18;
    private const int TimeLineLayoutInstanceVtableRva = 0x20B31C0;
    private const int LayoutInstanceCreatePrimaryVtableOffset = 0xD8;

    private enum RedirectResolutionStatus
    {
        NotFound,
        Resolved,
        Rejected,
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ObjectGetResourceParameters
    {
        [FieldOffset(16)] public uint SegmentOffset;
        [FieldOffset(20)] public uint SegmentLength;

        public bool IsPartialRead
            => SegmentLength != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScheduleResourceLoadData
    {
        public byte* Path;
        public uint Id;
    }

    private readonly record struct ResolvedRedirect(string ResourceCollectionId, string RequestedPath, string RedirectedPath, int RedirectedHash);

    private delegate ResourceHandle* GetResourceSyncDelegate(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte* file,
        uint line);

    private delegate ResourceHandle* GetResourceAsyncDelegate(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line);

    private delegate byte ModelResourceLoadDelegate(ModelResourceHandle* handle, void* contents, byte flag);
    private delegate byte MaterialResourceSubfileLoadDelegate(MaterialResourceHandle* handle);
    private delegate byte ApricotResourceLoadDelegate(ResourceHandle* handle, nint unknown0, byte flag);
    private delegate byte BgObjectLoadAnimationDataDelegate(SceneBgObject* bgObject, byte* modelPath);
    private delegate void SharedGroupLayoutResourceLoadDelegate(SharedGroupLayoutInstance* instance, ResourceHandle* handle);
    private delegate void TimeLineLayoutCreatePrimaryDelegate(TimeLineLayoutInstance* instance, Transform* transform, void* pathOrType);
    private delegate void LayoutSharedGroupInsertObjectDelegate(LayoutSharedGroupObject* instance, ILayoutInstance* layoutInstance);
    private delegate byte ResourceHandleDecRefDelegate(ResourceHandle* handle);
    private delegate ulong SchedulerTimelineLoadResourcesDelegate(SchedulerTimeline* timeline);
    private delegate SchedulerResource* GetCachedScheduleResourceDelegate(
        SchedulerResourceManagement* resourceManagement,
        ScheduleResourceLoadData* loadData,
        byte useMap);

    private readonly ILogger<ObjectResourceLoader> _logger;
    private readonly IDataManager _gameData;
    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly IObjectFileReadService _fileReadService;
    private readonly IObjectResourceTracker _resourceTracker;
    private readonly ThreadLocal<string> _activeCollectionId = new(static () => string.Empty);

    private readonly Hook<GetResourceSyncDelegate>? _getResourceSyncHook;
    private readonly Hook<GetResourceAsyncDelegate>? _getResourceAsyncHook;
    private readonly Hook<ModelResourceLoadDelegate>? _modelResourceLoadHook;
    private readonly Hook<MaterialResourceSubfileLoadDelegate>? _materialResourceLoadTexFilesHook;
    private readonly Hook<MaterialResourceSubfileLoadDelegate>? _materialResourceLoadShpkFilesHook;
    private readonly Hook<ApricotResourceLoadDelegate>? _apricotResourceLoadHook;
    private readonly Hook<BgObjectLoadAnimationDataDelegate>? _bgObjectLoadAnimationDataHook;
    private readonly Hook<SharedGroupLayoutResourceLoadDelegate>? _sharedGroupLayoutResourceLoadHook;
    private readonly Hook<TimeLineLayoutCreatePrimaryDelegate>? _timeLineLayoutCreatePrimaryHook;
    private readonly Hook<LayoutSharedGroupInsertObjectDelegate>? _layoutSharedGroupInsertObjectHook;
    private readonly Hook<ResourceHandleDecRefDelegate>? _resourceHandleDecRefHook;
    private readonly Hook<SchedulerTimelineLoadResourcesDelegate>? _schedulerTimelineLoadResourcesHook;
    private readonly Hook<GetCachedScheduleResourceDelegate>? _getCachedScheduleResourceHook;

    public ObjectResourceLoader(
        ILogger<ObjectResourceLoader> logger,
        IDataManager gameData,
        IObjectResolvedCollectionStore collectionStore,
        IObjectFileReadService fileReadService,
        IObjectResourceTracker resourceTracker,
        IGameInteropProvider gameInteropProvider,
        ISigScanner sigScanner)
    {
        _logger = logger;
        _gameData = gameData;
        _collectionStore = collectionStore;
        _fileReadService = fileReadService;
        _resourceTracker = resourceTracker;

        _getResourceSyncHook = ObjectInteropHookUtility.CreateHook<GetResourceSyncDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            Sigs.GetResourceSync,
            GetResourceSyncDetour,
            "object resource sync");
        _getResourceAsyncHook = ObjectInteropHookUtility.CreateHook<GetResourceAsyncDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            Sigs.GetResourceAsync,
            GetResourceAsyncDetour,
            "object resource async");
        _modelResourceLoadHook = ObjectInteropHookUtility.CreateHook<ModelResourceLoadDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ModelResourceLoadSig,
            ModelResourceLoadDetour,
            "object model resource load");
        _materialResourceLoadTexFilesHook = ObjectInteropHookUtility.CreateHookFromAddress<MaterialResourceSubfileLoadDelegate>(
            _logger,
            gameInteropProvider,
            (nint)MaterialResourceHandle.MemberFunctionPointers.LoadTexFiles,
            MaterialResourceLoadTexFilesDetour,
            "object material texture load");
        _materialResourceLoadShpkFilesHook = ObjectInteropHookUtility.CreateHookFromAddress<MaterialResourceSubfileLoadDelegate>(
            _logger,
            gameInteropProvider,
            (nint)MaterialResourceHandle.MemberFunctionPointers.LoadShpkFiles,
            MaterialResourceLoadShpkFilesDetour,
            "object material shader load");
        _apricotResourceLoadHook = ObjectInteropHookUtility.CreateHook<ApricotResourceLoadDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            ApricotResourceLoadSig,
            ApricotResourceLoadDetour,
            "object apricot resource load");
        _bgObjectLoadAnimationDataHook = ObjectInteropHookUtility.CreateHook<BgObjectLoadAnimationDataDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            BgObjectLoadAnimationDataSig,
            BgObjectLoadAnimationDataDetour,
            "object bg object load animation data");
        _sharedGroupLayoutResourceLoadHook = CreateVirtualFunctionHook<SharedGroupLayoutResourceLoadDelegate>(
            gameInteropProvider,
            SharedGroupLayoutResourceListenerVtableRva,
            ResourceEventListenerLoadVtableOffset,
            SharedGroupLayoutResourceLoadDetour,
            "object shared group resource load");
        _timeLineLayoutCreatePrimaryHook = CreateVirtualFunctionHook<TimeLineLayoutCreatePrimaryDelegate>(
            gameInteropProvider,
            TimeLineLayoutInstanceVtableRva,
            LayoutInstanceCreatePrimaryVtableOffset,
            TimeLineLayoutCreatePrimaryDetour,
            "object timeline layout create primary");
        _layoutSharedGroupInsertObjectHook = ObjectInteropHookUtility.CreateHookFromAddress<LayoutSharedGroupInsertObjectDelegate>(
            _logger,
            gameInteropProvider,
            (nint)LayoutSharedGroupObject.MemberFunctionPointers.InsertObject,
            LayoutSharedGroupInsertObjectDetour,
            "object layout shared group insert object");
        _resourceHandleDecRefHook = ObjectInteropHookUtility.CreateHookFromAddress<ResourceHandleDecRefDelegate>(
            _logger,
            gameInteropProvider,
            (nint)ResourceHandle.MemberFunctionPointers.DecRef,
            ResourceHandleDecRefDetour,
            "object resource handle release");
        _schedulerTimelineLoadResourcesHook = ObjectInteropHookUtility.CreateHookFromAddress<SchedulerTimelineLoadResourcesDelegate>(
            _logger,
            gameInteropProvider,
            (nint)SchedulerTimeline.MemberFunctionPointers.LoadTimelineResources,
            SchedulerTimelineLoadResourcesDetour,
            "object scheduler timeline load resources");
        _getCachedScheduleResourceHook = ObjectInteropHookUtility.CreateHook<GetCachedScheduleResourceDelegate>(
            _logger,
            gameInteropProvider,
            sigScanner,
            Sigs.GetCachedScheduleResource,
            GetCachedScheduleResourceDetour,
            "object scheduler cached resource");

        _getResourceSyncHook?.Enable();
        _getResourceAsyncHook?.Enable();
        _modelResourceLoadHook?.Enable();
        _materialResourceLoadTexFilesHook?.Enable();
        _materialResourceLoadShpkFilesHook?.Enable();
        _apricotResourceLoadHook?.Enable();
        _bgObjectLoadAnimationDataHook?.Enable();
        _sharedGroupLayoutResourceLoadHook?.Enable();
        _timeLineLayoutCreatePrimaryHook?.Enable();
        _layoutSharedGroupInsertObjectHook?.Enable();
        _resourceHandleDecRefHook?.Enable();
        _schedulerTimelineLoadResourcesHook?.Enable();
        _getCachedScheduleResourceHook?.Enable();
    }

    public IDisposable EnterRootLoadScope(string resourceCollectionId)
    {
        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(resourceCollectionId);
        return normalizedCollectionId.Length == 0
            ? default(LoadScopeToken)
            : EnterCollectionScopeToken(normalizedCollectionId);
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
                && _bgObjectLoadAnimationDataHook != null,
            ObjectRootPathKind.FurnitureSharedGroup => HasModelCollectionHooks()
                && _apricotResourceLoadHook != null
                && _sharedGroupLayoutResourceLoadHook != null
                && _timeLineLayoutCreatePrimaryHook != null
                && _layoutSharedGroupInsertObjectHook != null
                && _schedulerTimelineLoadResourcesHook != null
                && _getCachedScheduleResourceHook != null,
            ObjectRootPathKind.Vfx => _apricotResourceLoadHook != null,
            _ => false,
        };
    }

    public void Dispose()
    {
        _getResourceSyncHook?.Dispose();
        _getResourceAsyncHook?.Dispose();
        _modelResourceLoadHook?.Dispose();
        _materialResourceLoadTexFilesHook?.Dispose();
        _materialResourceLoadShpkFilesHook?.Dispose();
        _apricotResourceLoadHook?.Dispose();
        _bgObjectLoadAnimationDataHook?.Dispose();
        _sharedGroupLayoutResourceLoadHook?.Dispose();
        _timeLineLayoutCreatePrimaryHook?.Dispose();
        _layoutSharedGroupInsertObjectHook?.Dispose();
        _resourceHandleDecRefHook?.Dispose();
        _schedulerTimelineLoadResourcesHook?.Dispose();
        _getCachedScheduleResourceHook?.Dispose();
        _activeCollectionId.Dispose();
    }

    private byte ModelResourceLoadDetour(ModelResourceHandle* handle, void* contents, byte flag)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _modelResourceLoadHook!.Original(handle, contents, flag);
    }

    private byte ApricotResourceLoadDetour(ResourceHandle* handle, nint unknown0, byte flag)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _apricotResourceLoadHook!.Original(handle, unknown0, flag);
    }

    private byte BgObjectLoadAnimationDataDetour(SceneBgObject* bgObject, byte* modelPath)
    {
        using var scope = EnterBgObjectModelScopeToken(bgObject);
        return _bgObjectLoadAnimationDataHook!.Original(bgObject, modelPath);
    }

    private byte MaterialResourceLoadTexFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _materialResourceLoadTexFilesHook!.Original(handle);
    }

    private byte MaterialResourceLoadShpkFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _materialResourceLoadShpkFilesHook!.Original(handle);
    }

    private void SharedGroupLayoutResourceLoadDetour(SharedGroupLayoutInstance* instance, ResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        _sharedGroupLayoutResourceLoadHook!.Original(instance, handle);
    }

    private void TimeLineLayoutCreatePrimaryDetour(TimeLineLayoutInstance* instance, Transform* transform, void* pathOrType)
    {
        using var scope = EnterSharedGroupInstanceScopeToken(instance != null ? instance->Parent : null);
        _timeLineLayoutCreatePrimaryHook!.Original(instance, transform, pathOrType);
    }

    private void LayoutSharedGroupInsertObjectDetour(LayoutSharedGroupObject* instance, ILayoutInstance* layoutInstance)
    {
        using var scope = EnterSharedGroupInstanceScopeToken(instance != null ? instance->Instance : null);
        _layoutSharedGroupInsertObjectHook!.Original(instance, layoutInstance);
    }

    private byte ResourceHandleDecRefDetour(ResourceHandle* handle)
    {
        if (handle != null && handle->RefCount <= 1)
        {
            _resourceTracker.RemoveTrackedHandle((nint)handle);
        }

        return _resourceHandleDecRefHook!.Original(handle);
    }

    private ulong SchedulerTimelineLoadResourcesDetour(SchedulerTimeline* timeline)
    {
        string activeCollectionId = _activeCollectionId.Value ?? string.Empty;
        LoadScopeToken scope = default;
        if (activeCollectionId.Length == 0)
        {
            scope = EnterSchedulerTimelineResourceScopeToken(timeline);
            activeCollectionId = _activeCollectionId.Value ?? string.Empty;
        }

        try
        {
            ulong result = _schedulerTimelineLoadResourcesHook!.Original(timeline);
            RegisterSchedulerTimelineResource(timeline, activeCollectionId);
            return result;
        }
        finally
        {
            scope.Dispose();
        }
    }

    private SchedulerResource* GetCachedScheduleResourceDetour(
        SchedulerResourceManagement* resourceManagement,
        ScheduleResourceLoadData* loadData,
        byte useMap)
    {
        if ((_activeCollectionId.Value ?? string.Empty).Length > 0)
        {
            return null;
        }

        return _getCachedScheduleResourceHook!.Original(resourceManagement, loadData, useMap);
    }

    private ResourceHandle* GetResourceSyncDetour(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte* file,
        uint line)
        => GetResourceDetour(
            true,
            resourceManager,
            categoryId,
            resourceType,
            resourceHash,
            path,
            getResourceParameters,
            0,
            file,
            line);

    private ResourceHandle* GetResourceAsyncDetour(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
        => GetResourceDetour(
            false,
            resourceManager,
            categoryId,
            resourceType,
            resourceHash,
            path,
            getResourceParameters,
            hasHandleLock,
            file,
            line);

    private ResourceHandle* GetResourceDetour(
        bool isSync,
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
    {
        var redirectStatus = ResolveRedirect(path, getResourceParameters, out var redirect);
        if (redirectStatus == RedirectResolutionStatus.NotFound)
        {
            return CallOriginal(
                isSync,
                resourceManager,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                hasHandleLock,
                file,
                line);
        }

        if (redirectStatus == RedirectResolutionStatus.Rejected)
        {
            return null;
        }

        var redirectedPathByteCount = Encoding.UTF8.GetByteCount(redirect.RedirectedPath);
        Span<byte> redirectedPathBytes = redirectedPathByteCount <= 1024
            ? stackalloc byte[redirectedPathByteCount + 1]
            : new byte[redirectedPathByteCount + 1];
        Encoding.UTF8.GetBytes(redirect.RedirectedPath.AsSpan(), redirectedPathBytes[..redirectedPathByteCount]);
        redirectedPathBytes[redirectedPathByteCount] = 0;

        fixed (byte* redirectedPathPointer = redirectedPathBytes)
        {
            var redirectedHash = redirect.RedirectedHash;
            var resourceHandle = CallOriginal(
                isSync,
                resourceManager,
                categoryId,
                resourceType,
                &redirectedHash,
                redirectedPathPointer,
                getResourceParameters,
                hasHandleLock,
                file,
                line);
            RegisterRedirectedHandle(resourceHandle, redirect);
            return resourceHandle;
        }
    }

    private RedirectResolutionStatus ResolveRedirect(
        byte* requestedPathPointer,
        ObjectGetResourceParameters* getResourceParameters,
        out ResolvedRedirect redirect)
    {
        redirect = default;

        var activeCollectionId = _activeCollectionId.Value ?? string.Empty;
        if (activeCollectionId.Length == 0
            || !_collectionStore.TryGetCollection(activeCollectionId, out var collection))
        {
            return RedirectResolutionStatus.NotFound;
        }

        if (!Utf8GamePath.FromPointer(requestedPathPointer, MetaDataComputation.CiCrc32, out var requestedGamePath)
            || requestedGamePath.IsEmpty)
        {
            return RedirectResolutionStatus.NotFound;
        }

        try
        {
            var normalizedRequestedPath = ObjectPathRules.NormalizeGamePath(requestedGamePath.ToString());
            if (!collection.TryResolvePath(normalizedRequestedPath, out var redirectedPath))
            {
                return RedirectResolutionStatus.NotFound;
            }

            if (!ObjectResourcePathUtility.IsSupportedRedirection(normalizedRequestedPath, redirectedPath))
            {
                return RedirectResolutionStatus.Rejected;
            }

            if (!ObjectResourcePathUtility.Exists(_gameData, redirectedPath))
            {
                return RedirectResolutionStatus.Rejected;
            }

            if (redirectedPath.IsLocalFile
                && !_fileReadService.TryTrackLocalFilePath(redirectedPath.Path))
            {
                return RedirectResolutionStatus.Rejected;
            }

            redirect = new ResolvedRedirect(
                activeCollectionId,
                normalizedRequestedPath,
                redirectedPath.Path,
                ComputeResourceHash(redirectedPath.Path, getResourceParameters));
            return RedirectResolutionStatus.Resolved;
        }
        finally
        {
            requestedGamePath.Dispose();
        }
    }

    private LoadScopeToken EnterRegisteredHandleScopeToken(nint resourceHandleAddress)
    {
        if (resourceHandleAddress == nint.Zero)
        {
            return default;
        }

        if (!_resourceTracker.TryGetHandleScope(resourceHandleAddress, out var handleScope))
        {
            return default;
        }

        if (!DoesTrackedHandleMatch(resourceHandleAddress, handleScope.ResolvedPath))
        {
            _resourceTracker.RemoveTrackedHandle(resourceHandleAddress);
            return default;
        }

        string resourceCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(handleScope.ResourceCollectionId);
        if (resourceCollectionId.Length == 0)
        {
            return default;
        }

        return EnterCollectionScopeToken(resourceCollectionId);
    }

    private LoadScopeToken EnterSharedGroupInstanceScopeToken(SharedGroupLayoutInstance* instance)
        => instance == null
            ? default
            : EnterRegisteredHandleScopeToken((nint)instance->ResourceHandle);

    private LoadScopeToken EnterBgObjectModelScopeToken(SceneBgObject* bgObject)
        => bgObject == null
            ? default
            : EnterRegisteredHandleScopeToken((nint)bgObject->ModelResourceHandle);

    private LoadScopeToken EnterSchedulerTimelineResourceScopeToken(SchedulerTimeline* timeline)
    {
        ResourceHandle* resourceHandle = ResolveSchedulerTimelineResourceHandle(timeline);
        return resourceHandle == null
            ? default
            : EnterRegisteredHandleScopeToken((nint)resourceHandle);
    }

    private LoadScopeToken EnterCollectionScopeToken(string resourceCollectionId)
    {
        var previousCollectionId = _activeCollectionId.Value ?? string.Empty;
        _activeCollectionId.Value = resourceCollectionId;
        return new LoadScopeToken(this, previousCollectionId);
    }

    private void RestoreCollectionScope(string previousCollectionId)
        => _activeCollectionId.Value = previousCollectionId;

    private bool HasCoreCollectionHooks()
        => _getResourceSyncHook != null
        && _getResourceAsyncHook != null
        && _resourceHandleDecRefHook != null;

    private bool HasModelCollectionHooks()
        => _modelResourceLoadHook != null
        && _materialResourceLoadTexFilesHook != null
        && _materialResourceLoadShpkFilesHook != null;

    private static int ComputeResourceHash(string path, ObjectGetResourceParameters* getResourceParameters)
    {
        if (!CiByteString.FromString(path, out var gamePath, MetaDataComputation.Crc32))
        {
            throw new InvalidOperationException($"could not encode redirected resource path '{path}'");
        }

        try
        {
            if (getResourceParameters == null || !getResourceParameters->IsPartialRead)
            {
                return gamePath.Crc32;
            }

            var partialPath = string.Concat(
                path,
                ".",
                getResourceParameters->SegmentOffset.ToString("x", CultureInfo.InvariantCulture),
                ".",
                getResourceParameters->SegmentLength.ToString("x", CultureInfo.InvariantCulture));
            if (!CiByteString.FromString(partialPath, out var partialGamePath, MetaDataComputation.Crc32))
            {
                return gamePath.Crc32;
            }

            try
            {
                return partialGamePath.Crc32;
            }
            finally
            {
                partialGamePath.Dispose();
            }
        }
        finally
        {
            gamePath.Dispose();
        }
    }

    private void RegisterRedirectedHandle(ResourceHandle* resourceHandle, ResolvedRedirect redirect)
    {
        if (resourceHandle == null || redirect.ResourceCollectionId.Length == 0 || redirect.RedirectedPath.Length == 0)
        {
            return;
        }

        _resourceTracker.RegisterOrUpdateHandleScope(
            (nint)resourceHandle,
            new ObjectResourceScope(redirect.ResourceCollectionId, redirect.RedirectedPath));
    }

    private void RegisterSchedulerTimelineResource(SchedulerTimeline* timeline, string resourceCollectionId)
    {
        if (resourceCollectionId.Length == 0)
        {
            return;
        }

        ResourceHandle* resourceHandle = ResolveSchedulerTimelineResourceHandle(timeline);
        if (resourceHandle == null)
        {
            return;
        }

        string resourcePath = ObjectResourcePathUtility.NormalizeTrackedPath(resourceHandle->FileName.ToString());
        if (resourcePath.Length == 0)
        {
            return;
        }

        _resourceTracker.RegisterOrUpdateHandleScope(
            (nint)resourceHandle,
            new ObjectResourceScope(resourceCollectionId, resourcePath));
    }

    private static ResourceHandle* ResolveSchedulerTimelineResourceHandle(SchedulerTimeline* timeline)
        => timeline == null || timeline->SchedulerResource == null
            ? null
            : timeline->SchedulerResource->Resource;

    private static bool DoesTrackedHandleMatch(nint resourceHandleAddress, string resolvedPath)
    {
        var resourceHandle = (ResourceHandle*)resourceHandleAddress;
        if (resourceHandle == null)
        {
            return false;
        }

        var currentPath = ObjectResourcePathUtility.NormalizeTrackedPath(resourceHandle->FileName.ToString());
        return currentPath.Length > 0
            && string.Equals(currentPath, ObjectResourcePathUtility.NormalizeTrackedPath(resolvedPath), StringComparison.OrdinalIgnoreCase);
    }

    private ResourceHandle* CallOriginal(
        bool isSync,
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        int* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
        => isSync
            ? _getResourceSyncHook!.Original(
                resourceManager,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                file,
                line)
            : _getResourceAsyncHook!.Original(
                resourceManager,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                hasHandleLock,
                file,
                line);

    private Hook<TDelegate>? CreateVirtualFunctionHook<TDelegate>(
        IGameInteropProvider gameInteropProvider,
        int vtableRva,
        int vfunctionOffset,
        TDelegate detour,
        string label)
        where TDelegate : Delegate
    {
        var functionAddress = ResolveVirtualFunctionAddress(vtableRva, vfunctionOffset, label);
        if (functionAddress == nint.Zero)
        {
            return null;
        }

        return ObjectInteropHookUtility.CreateHookFromAddress(_logger, gameInteropProvider, functionAddress, detour, label);
    }

    private nint ResolveVirtualFunctionAddress(int vtableRva, int vfunctionOffset, string label)
    {
        try
        {
            var moduleBaseAddress = Process.GetCurrentProcess().MainModule?.BaseAddress ?? nint.Zero;
            if (moduleBaseAddress == nint.Zero)
            {
                return nint.Zero;
            }

            var vtableAddress = moduleBaseAddress + vtableRva;
            var functionAddress = Marshal.ReadIntPtr(vtableAddress + vfunctionOffset);
            if (functionAddress == nint.Zero)
            {
                _logger.LogWarning("resolved zero address for {Label}", label);
            }

            return functionAddress;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "failed to resolve virtual function for {Label}", label);
            return nint.Zero;
        }
    }

    private readonly struct LoadScopeToken : IDisposable
    {
        private readonly ObjectResourceLoader? _owner;
        private readonly string _previousCollectionId;

        public LoadScopeToken(ObjectResourceLoader owner, string previousCollectionId)
        {
            _owner = owner;
            _previousCollectionId = previousCollectionId;
        }

        public void Dispose()
            => _owner?.RestoreCollectionScope(_previousCollectionId);
    }
}
