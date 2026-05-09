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
using Penumbra.String;
using Penumbra.String.Classes;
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
    private enum RedirectResolutionStatus
    {
        NotFound,
        Resolved,
        Rejected,
    }

    private readonly record struct ResolvedRedirect(string ResourceCollectionId, string RequestedPath, string RedirectedPath, int RedirectedHash);

    private readonly ILogger<ObjectResourceLoader> _logger;
    private readonly IDataManager _gameData;
    private readonly IObjectResolvedCollectionStore _collectionStore;
    private readonly IObjectFileReadService _fileReadService;
    private readonly IObjectResourceTracker _resourceTracker;
    private readonly ThreadLocal<string> _activeCollectionId = new(static () => string.Empty);
    private readonly ObjectResourceIncRefGuard _incRefGuard;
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
        return _hooks.ModelResourceLoadHook!.Original(handle, contents, flag);
    }

    private byte ApricotResourceLoadDetour(ResourceHandle* handle, nint unknown0, byte flag)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _hooks.ApricotResourceLoadHook!.Original(handle, unknown0, flag);
    }

    private bool BgObjectLoadAnimationDataDetour(SceneBgObject* bgObject, byte* modelPath)
    {
        using var scope = EnterBgObjectModelScopeToken(bgObject);
        return _hooks.BgObjectLoadAnimationDataHook!.Original(bgObject, modelPath);
    }

    private byte MaterialResourceLoadTexFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _hooks.MaterialResourceLoadTexFilesHook!.Original(handle);
    }

    private byte MaterialResourceLoadShpkFilesDetour(MaterialResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        return _hooks.MaterialResourceLoadShpkFilesHook!.Original(handle);
    }

    private void SharedGroupLayoutResourceLoadDetour(SharedGroupLayoutInstance* instance, ResourceHandle* handle)
    {
        using var scope = EnterRegisteredHandleScopeToken((nint)handle);
        _hooks.SharedGroupLayoutResourceLoadHook!.Original(instance, handle);
    }

    private void LayoutSharedGroupInsertObjectDetour(LayoutSharedGroupObject* instance, ILayoutInstance* layoutInstance)
    {
        using var scope = EnterSharedGroupInstanceScopeToken(instance != null ? instance->Instance : null);
        _hooks.LayoutSharedGroupInsertObjectHook!.Original(instance, layoutInstance);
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
            ulong result = _hooks.SchedulerTimelineLoadResourcesHook!.Original(timeline);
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
            var redirectedHash = unchecked((uint)redirect.RedirectedHash);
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

        if (!TryReadActiveCollectionId(out string activeCollectionId))
        {
            return RedirectResolutionStatus.NotFound;
        }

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
                && !_fileReadService.CanLoadLocalFilePath(redirectedPath.Path))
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
        if (IsDisposing || resourceHandleAddress == nint.Zero)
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
        if (!TryReadActiveCollectionId(out string previousCollectionId)
            || !TryWriteActiveCollectionId(resourceCollectionId))
        {
            return default;
        }

        return new LoadScopeToken(this, previousCollectionId);
    }

    private void RestoreCollectionScope(string previousCollectionId)
        => _ = TryWriteActiveCollectionId(previousCollectionId);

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
        if (IsDisposing
            || resourceHandle == null
            || redirect.ResourceCollectionId.Length == 0
            || redirect.RedirectedPath.Length == 0)
        {
            return;
        }

        _resourceTracker.RegisterOrUpdateHandleScope(
            (nint)resourceHandle,
            new ObjectResourceScope(redirect.ResourceCollectionId, redirect.RedirectedPath));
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

        public void Dispose()
            => _owner?.RestoreCollectionScope(_previousCollectionId);
    }
}
