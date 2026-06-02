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
using Penumbra.String;
using System.Globalization;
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
    /// <param name="kind">the root object resource kind</param>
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
    private delegate ResourceCategory* ResolveResourceCategoryDelegate(ResourceCategory* categoryId, byte* path);

    private enum RedirectResolutionStatus
    {
        NotFound,
        Resolved,
        Rejected,
    }

    private readonly record struct ScopedResourceRequest(
        ObjectCollectionResolveData Collection,
        string RequestedPath,
        bool WasScoped);

    private readonly record struct ResolvedResourceLoad(
        string ResourceCollectionId,
        string LoadPath,
        string TrackedPath);

    private enum ScopedDependencyResourceType : uint
    {
        Avfx = 0x61766678,
        Mdl = 0x006D646C,
        Mtrl = 0x6D74726C,
        Sgb = 0x00736762,
        Tmb = 0x00746D62,
    }

    private const int SharedGroupResourceEventListenerOffset = 0x30;

    private readonly ILogger<ObjectResourceLoader> _logger;
    private readonly IDataManager _gameData;
    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly IObjectFileReadService _fileReadService;
    private readonly IObjectResourceTracker _resourceTracker;
    private readonly ThreadLocal<string> _activeCollectionId = new(static () => string.Empty);
    private readonly ObjectResourceIncRefGuard _incRefGuard;
    private readonly ResolveResourceCategoryDelegate? _resolveResourceCategory;
    private readonly ObjectResourceHooks _hooks;
    private readonly ObjectDisposalState _disposeState = new();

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
        _incRefGuard = new ObjectResourceIncRefGuard(_logger);
        _resolveResourceCategory = ObjectInteropHookUtility.CreateDelegate<ResolveResourceCategoryDelegate>(
            _logger,
            sigScanner,
            ObjectSignatures.ResourceCategoryFromPath);

        _hooks = new ObjectResourceHooks(
            _logger,
            gameInteropProvider,
            sigScanner,
            GetResourceSyncDetour,
            GetResourceAsyncDetour,
            ModelResourceLoadDetour,
            MaterialResourceLoadTexFilesDetour,
            MaterialResourceLoadShpkFilesDetour,
            ApricotResourceLoadDetour,
            BgObjectLoadAnimationDataDetour,
            SharedGroupLayoutResourceLoadDetour,
            LayoutSharedGroupInsertObjectDetour,
            ResourceHandleIncRefDetour,
            ResourceHandleDecRefDetour,
            SchedulerTimelineLoadResourcesDetour,
            GetCachedScheduleResourceDetour);
        _hooks.Enable();
    }

    public IDisposable EnterRootLoadScope(string resourceCollectionId)
    {
        if (IsDisposing)
        {
            return default(LoadScopeToken);
        }

        string normalizedCollectionId = ObjectCollectionKeyUtility.NormalizeCollectionId(resourceCollectionId);
        return normalizedCollectionId.Length == 0
            ? default(LoadScopeToken)
            : EnterCollectionScopeToken(normalizedCollectionId);
    }

    public bool CanResolveCollectionResources(ObjectRootPathKind kind)
        => !IsDisposing && _hooks.CanResolveCollectionResources(kind);

    public void Dispose()
    {
        if (!_disposeState.TryBeginDispose())
        {
            return;
        }

        _hooks.Dispose();
        _incRefGuard.Dispose();
        _activeCollectionId.Dispose();
    }

    private bool IsDisposing
        => _disposeState.IsDisposing;

    private bool TryReadActiveCollectionId(out string activeCollectionId)
    {
        activeCollectionId = string.Empty;
        if (IsDisposing)
        {
            return false;
        }

        return ObjectThreadLocalUtility.TryRead(_activeCollectionId, string.Empty, out activeCollectionId);
    }

    private bool TryWriteActiveCollectionId(string collectionId)
    {
        if (IsDisposing)
        {
            return false;
        }

        return ObjectThreadLocalUtility.TryWrite(_activeCollectionId, collectionId);
    }

    private byte ModelResourceLoadDetour(ModelResourceHandle* handle, void* contents, byte flag)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        if (!TryReadActualScopedHandlePath((ResourceHandle*)handle, out string actualPath))
        {
            return _hooks.ModelResourceLoadHook!.Original(handle, contents, flag);
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope((ResourceHandle*)handle, pathPointer, pathByteCount);
            return _hooks.ModelResourceLoadHook!.Original(handle, contents, flag);
        }
    }

    private byte ApricotResourceLoadDetour(ResourceHandle* handle, nint unknown0, byte flag)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        if (!TryReadActualScopedHandlePath(handle, out string actualPath))
        {
            return _hooks.ApricotResourceLoadHook!.Original(handle, unknown0, flag);
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope(handle, pathPointer, pathByteCount);
            return _hooks.ApricotResourceLoadHook!.Original(handle, unknown0, flag);
        }
    }

    private bool BgObjectLoadAnimationDataDetour(SceneBgObject* bgObject, byte* modelPath)
    {
        using var scope = EnterBgObjectModelScopeToken(bgObject);
        return _hooks.BgObjectLoadAnimationDataHook!.Original(bgObject, modelPath);
    }

    private byte MaterialResourceLoadTexFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        if (!TryReadActualScopedHandlePath((ResourceHandle*)handle, out string actualPath))
        {
            return _hooks.MaterialResourceLoadTexFilesHook!.Original(handle);
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope((ResourceHandle*)handle, pathPointer, pathByteCount);
            return _hooks.MaterialResourceLoadTexFilesHook!.Original(handle);
        }
    }

    private byte MaterialResourceLoadShpkFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        if (!TryReadActualScopedHandlePath((ResourceHandle*)handle, out string actualPath))
        {
            return _hooks.MaterialResourceLoadShpkFilesHook!.Original(handle);
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope((ResourceHandle*)handle, pathPointer, pathByteCount);
            return _hooks.MaterialResourceLoadShpkFilesHook!.Original(handle);
        }
    }

    private void SharedGroupLayoutResourceLoadDetour(ResourceEventListener* listener, ResourceHandle* handle)
    {
        var sharedGroup = ResolveSharedGroupInstance(listener);
        using var scope = EnterSharedGroupResourceLoadScopeToken(sharedGroup, handle);
        if (!TryReadActualScopedHandlePath(handle, out string actualPath))
        {
            _hooks.SharedGroupLayoutResourceLoadHook!.Original(listener, handle);
            RefreshSharedGroupChildState(scope, sharedGroup);
            return;
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope(handle, pathPointer, pathByteCount);
            _hooks.SharedGroupLayoutResourceLoadHook!.Original(listener, handle);
        }

        RefreshSharedGroupChildState(scope, sharedGroup);
    }

    private void LayoutSharedGroupInsertObjectDetour(LayoutSharedGroupObject* instance, ILayoutInstance* layoutInstance)
    {
        var sharedGroup = instance != null ? instance->Instance : null;
        using var scope = EnterSharedGroupInstanceScopeToken(sharedGroup);
        _hooks.LayoutSharedGroupInsertObjectHook!.Original(instance, layoutInstance);
        if (!scope.IsActive)
        {
            return;
        }

        RefreshSharedGroupChildState(scope, sharedGroup);
    }

    private nint ResourceHandleIncRefDetour(ResourceHandle* handle)
    {
        if (IsDisposing || handle == null || handle->RefCount != 0)
        {
            return _hooks.ResourceHandleIncRefHook!.OriginalDisposeSafe(handle);
        }

        using var scope = _incRefGuard.EnterScope();
        return _hooks.ResourceHandleIncRefHook!.OriginalDisposeSafe(handle);
    }

    private byte ResourceHandleDecRefDetour(ResourceHandle* handle)
    {
        if (!IsDisposing && handle != null && handle->RefCount <= 1)
        {
            _resourceTracker.RemoveTrackedHandle((nint)handle);
        }

        return _hooks.ResourceHandleDecRefHook!.OriginalDisposeSafe(handle);
    }

    private ulong SchedulerTimelineLoadResourcesDetour(SchedulerTimeline* timeline)
    {
        if (IsDisposing || !TryReadActiveCollectionId(out string activeCollectionId))
        {
            return _hooks.SchedulerTimelineLoadResourcesHook!.Original(timeline);
        }

        LoadScopeToken scope = default;
        if (activeCollectionId.Length == 0)
        {
            scope = EnterSchedulerTimelineResourceScopeToken(timeline);
            _ = TryReadActiveCollectionId(out activeCollectionId);
        }

        try
        {
            ulong result = CallSchedulerTimelineLoadResourcesOriginal(timeline);
            if (!IsDisposing)
            {
                RegisterSchedulerTimelineResource(timeline, activeCollectionId);
            }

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
        if (TryReadActiveCollectionId(out string activeCollectionId) && activeCollectionId.Length > 0)
        {
            return null;
        }

        return _hooks.GetCachedScheduleResourceHook!.Original(resourceManagement, loadData, useMap);
    }

    private ResourceHandle* GetResourceSyncDetour(
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        uint* resourceHash,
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
        uint* resourceHash,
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
        uint* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
    {
        if (IsDisposing
            || _incRefGuard.ShouldBypassRedirect(
                isSync,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                hasHandleLock != 0))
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

        if (!TryReadResourcePath(path, out string requestedPath)
            || ObjectScopedResourcePathUtility.IsForeignScopedPath(requestedPath)
            || !TryResolveScopedResourceRequest(requestedPath, out ScopedResourceRequest request))
        {
            if (ObjectScopedResourcePathUtility.TryParse(requestedPath, out ObjectScopedResourcePath scopedPath))
            {
                return CallOriginalWithPath(
                    isSync,
                    resourceManager,
                    categoryId,
                    resourceType,
                    scopedPath.Path,
                    getResourceParameters,
                    hasHandleLock,
                    file,
                    line);
            }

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

        using var scope = EnterCollectionScopeToken(request.Collection.CollectionId);
        var redirectStatus = ResolveResourceLoad(
            request,
            resourceType == null ? 0 : *resourceType,
            out ResolvedResourceLoad resolvedLoad);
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

        ResourceHandle* resourceHandle = CallOriginalWithPath(
            isSync,
            resourceManager,
            categoryId,
            resourceType,
            resolvedLoad.LoadPath,
            getResourceParameters,
            hasHandleLock,
            file,
            line);
        RegisterLoadedHandle(resourceHandle, resolvedLoad);
        return resourceHandle;
    }

    private RedirectResolutionStatus ResolveResourceLoad(
        ScopedResourceRequest request,
        uint resourceType,
        out ResolvedResourceLoad resolvedLoad)
    {
        resolvedLoad = default;

        string normalizedRequestedPath = ObjectResourcePathUtility.NormalizeTrackedPath(request.RequestedPath);
        if (normalizedRequestedPath.Length == 0)
        {
            return RedirectResolutionStatus.NotFound;
        }

        bool requestedLocalFile = ObjectResourcePathUtility.IsLocalFilePath(normalizedRequestedPath);
        if (request.Collection.Redirects.Count == 0)
        {
            if (!request.WasScoped)
            {
                return RedirectResolutionStatus.NotFound;
            }

            resolvedLoad = new ResolvedResourceLoad(
                request.Collection.CollectionId,
                normalizedRequestedPath,
                normalizedRequestedPath);
            return RedirectResolutionStatus.Resolved;
        }

        string loadPath = normalizedRequestedPath;
        string trackedPath = normalizedRequestedPath;
        if (!requestedLocalFile && request.Collection.TryResolvePath(normalizedRequestedPath, out ObjectResolvedPath redirectedPath))
        {
            if (!ObjectResourcePathUtility.IsSupportedRedirection(normalizedRequestedPath, redirectedPath))
            {
                return RedirectResolutionStatus.Rejected;
            }

            if (!ObjectResourcePathUtility.Exists(_gameData, redirectedPath))
            {
                return RedirectResolutionStatus.Rejected;
            }

            if (redirectedPath.IsLocalFile
                && !_fileReadService.CanLoadLocalFilePath(redirectedPath.Path))
            {
                return RedirectResolutionStatus.Rejected;
            }

            loadPath = redirectedPath.Path;
            trackedPath = redirectedPath.Path;
        }
        else if (!request.WasScoped && !ShouldCarryCollectionScope(resourceType))
        {
            return RedirectResolutionStatus.NotFound;
        }

        if (ShouldCarryCollectionScope(resourceType))
        {
            loadPath = ObjectScopedResourcePathUtility.Create(request.Collection.ResourceScopeId, loadPath);
        }

        resolvedLoad = new ResolvedResourceLoad(
            request.Collection.CollectionId,
            loadPath,
            trackedPath);
        return RedirectResolutionStatus.Resolved;
    }

    private bool TryResolveScopedResourceRequest(string requestedPath, out ScopedResourceRequest request)
    {
        request = default;
        if (ObjectScopedResourcePathUtility.TryParse(requestedPath, out ObjectScopedResourcePath scopedPath))
        {
            if (!_collectionStore.TryGetCollectionByResourceScopeId(scopedPath.ResourceScopeId, out ObjectCollectionResolveData scopedCollection))
            {
                return false;
            }

            request = new ScopedResourceRequest(scopedCollection, scopedPath.Path, WasScoped: true);
            return true;
        }

        if (!TryReadActiveCollectionId(out string activeCollectionId)
            || activeCollectionId.Length == 0
            || !_collectionStore.TryGetCollection(activeCollectionId, out ObjectCollectionResolveData collection))
        {
            return false;
        }

        request = new ScopedResourceRequest(collection, requestedPath, WasScoped: false);
        return true;
    }

    private LoadScopeToken EnterRegisteredHandleScopeToken(nint resourceHandleAddress)
    {
        if (IsDisposing || resourceHandleAddress == nint.Zero)
        {
            return default;
        }

        if (TryEnterScopedHandleScope(resourceHandleAddress, out LoadScopeToken scopedHandleScope))
        {
            return scopedHandleScope;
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

    private bool TryEnterScopedHandleScope(nint resourceHandleAddress, out LoadScopeToken scope)
    {
        scope = default;
        var resourceHandle = (ResourceHandle*)resourceHandleAddress;
        if (resourceHandle == null
            || !ObjectScopedResourcePathUtility.TryParse(resourceHandle->FileName.ToString(), out ObjectScopedResourcePath scopedPath)
            || !_collectionStore.TryGetCollectionByResourceScopeId(scopedPath.ResourceScopeId, out ObjectCollectionResolveData collection))
        {
            return false;
        }

        scope = EnterCollectionScopeToken(collection.CollectionId);
        return true;
    }

    private LoadScopeToken EnterSharedGroupInstanceScopeToken(SharedGroupLayoutInstance* instance)
        => instance == null
            ? default
            : EnterRegisteredHandleScopeToken((nint)instance->ResourceHandle);

    private LoadScopeToken EnterSharedGroupResourceLoadScopeToken(SharedGroupLayoutInstance* instance, ResourceHandle* handle)
    {
        LoadScopeToken scope = EnterSharedGroupInstanceScopeToken(instance);
        return scope.IsActive
            ? scope
            : EnterRegisteredHandleScopeToken((nint)handle);
    }

    private static SharedGroupLayoutInstance* ResolveSharedGroupInstance(ResourceEventListener* listener)
        => listener == null
            ? null
            : (SharedGroupLayoutInstance*)((byte*)listener - SharedGroupResourceEventListenerOffset);

    private static void RefreshSharedGroupChildState(LoadScopeToken scope, SharedGroupLayoutInstance* instance)
    {
        if (!scope.IsActive || instance == null)
        {
            return;
        }

        ObjectLayoutInterop.RefreshVisualSharedGroupState(instance);
    }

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
        if (!TryReadActiveCollectionId(out string previousCollectionId)
            || !TryWriteActiveCollectionId(resourceCollectionId))
        {
            return default;
        }

        return new LoadScopeToken(this, previousCollectionId);
    }

    private void RestoreCollectionScope(string previousCollectionId)
        => _ = TryWriteActiveCollectionId(previousCollectionId);

    private ulong CallSchedulerTimelineLoadResourcesOriginal(SchedulerTimeline* timeline)
    {
        ResourceHandle* resourceHandle = ResolveSchedulerTimelineResourceHandle(timeline);
        if (!TryReadActualScopedHandlePath(resourceHandle, out string actualPath))
        {
            return _hooks.SchedulerTimelineLoadResourcesHook!.Original(timeline);
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(actualPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(actualPath, pathBytes, pathByteCount);
        fixed (byte* pathPointer = pathBytes)
        {
            using var pathScope = new ObjectResourceHandlePathScope(resourceHandle, pathPointer, pathByteCount);
            return _hooks.SchedulerTimelineLoadResourcesHook!.Original(timeline);
        }
    }

    private static bool TryReadResourcePath(byte* path, out string resourcePath)
    {
        resourcePath = string.Empty;
        if (path == null)
        {
            return false;
        }

        var length = 0;
        while (path[length] != 0)
        {
            length++;
        }

        if (length == 0)
        {
            return false;
        }

        resourcePath = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(path, length));
        return resourcePath.Length > 0;
    }

    private static bool TryReadActualScopedHandlePath(ResourceHandle* handle, out string actualPath)
    {
        actualPath = string.Empty;
        if (handle == null
            || !ObjectScopedResourcePathUtility.TryParse(handle->FileName.ToString(), out ObjectScopedResourcePath scopedPath))
        {
            return false;
        }

        actualPath = scopedPath.Path;
        return actualPath.Length > 0;
    }

    private static bool ShouldCarryCollectionScope(uint resourceType)
        => (ScopedDependencyResourceType)resourceType is ScopedDependencyResourceType.Avfx
            or ScopedDependencyResourceType.Mdl
            or ScopedDependencyResourceType.Mtrl
            or ScopedDependencyResourceType.Sgb
            or ScopedDependencyResourceType.Tmb;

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

    private ResourceHandle* CallOriginalWithPath(
        bool isSync,
        ResourceManager* resourceManager,
        ResourceCategory* categoryId,
        uint* resourceType,
        string resourcePath,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
    {
        var pathByteCount = Encoding.UTF8.GetByteCount(resourcePath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(resourcePath, pathBytes, pathByteCount);

        fixed (byte* pathPointer = pathBytes)
        {
            ResourceCategory resolvedCategory = default;
            ResourceCategory* categoryPointer = TryResolveResourceCategory(categoryId, resourcePath, out resolvedCategory)
                ? &resolvedCategory
                : categoryId;
            var resourceHash = unchecked((uint)ComputeResourceHash(resourcePath, getResourceParameters));
            return CallOriginal(
                isSync,
                resourceManager,
                categoryPointer,
                resourceType,
                &resourceHash,
                pathPointer,
                getResourceParameters,
                hasHandleLock,
                file,
                line);
        }
    }

    private bool TryResolveResourceCategory(ResourceCategory* currentCategory, string resourcePath, out ResourceCategory resolvedCategory)
    {
        resolvedCategory = default;
        if (currentCategory == null || _resolveResourceCategory == null)
        {
            return false;
        }

        string categoryPath = ObjectScopedResourcePathUtility.Strip(resourcePath);
        if (categoryPath.Length == 0 || ObjectResourcePathUtility.IsLocalFilePath(categoryPath))
        {
            return false;
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(categoryPath);
        Span<byte> pathBytes = pathByteCount <= ObjectResourcePathEncoding.StackByteLimit
            ? stackalloc byte[pathByteCount + 1]
            : new byte[pathByteCount + 1];
        ObjectResourcePathEncoding.WriteNullTerminatedUtf8(categoryPath, pathBytes, pathByteCount);

        fixed (byte* pathPointer = pathBytes)
        {
            ResourceCategory category = *currentCategory;
            ResourceCategory* resolvedCategoryPointer = _resolveResourceCategory(&category, pathPointer);
            if (resolvedCategoryPointer == null)
            {
                return false;
            }

            resolvedCategory = *resolvedCategoryPointer;
            return true;
        }
    }

    private void RegisterLoadedHandle(ResourceHandle* resourceHandle, ResolvedResourceLoad resolvedLoad)
    {
        if (IsDisposing
            || resourceHandle == null
            || resolvedLoad.ResourceCollectionId.Length == 0
            || resolvedLoad.TrackedPath.Length == 0)
        {
            return;
        }

        _resourceTracker.RegisterOrUpdateHandleScope(
            (nint)resourceHandle,
            new ObjectResourceScope(resolvedLoad.ResourceCollectionId, resolvedLoad.TrackedPath));
    }

    private void RegisterSchedulerTimelineResource(SchedulerTimeline* timeline, string resourceCollectionId)
    {
        if (IsDisposing || resourceCollectionId.Length == 0)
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
        uint* resourceHash,
        byte* path,
        ObjectGetResourceParameters* getResourceParameters,
        byte hasHandleLock,
        byte* file,
        uint line)
        => isSync
            ? _hooks.GetResourceSyncHook!.OriginalDisposeSafe(
                resourceManager,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                file,
                line)
            : _hooks.GetResourceAsyncHook!.OriginalDisposeSafe(
                resourceManager,
                categoryId,
                resourceType,
                resourceHash,
                path,
                getResourceParameters,
                hasHandleLock,
                file,
                line);

    private readonly struct LoadScopeToken : IDisposable
    {
        private readonly ObjectResourceLoader? _owner;
        private readonly string _previousCollectionId;

        public LoadScopeToken(ObjectResourceLoader owner, string previousCollectionId)
        {
            _owner = owner;
            _previousCollectionId = previousCollectionId;
        }

        public bool IsActive
            => _owner != null;

        public void Dispose()
            => _owner?.RestoreCollectionScope(_previousCollectionId);
    }
}
