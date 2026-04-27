using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Resources;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Text;
using LayoutTransform = FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform;
using SceneLight = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Light;

namespace LightlessSync.Objects.Runtime;

/// <summary>
/// Creates scene objects from sanitized object snapshots.
/// </summary>
internal interface ISceneObjectFactory
{
    /// <summary>
    /// Tries to create one scene object for the given sanitized snapshot.
    /// </summary>
    /// <param name="snapshot">The sanitized snapshot to create.</param>
    /// <param name="sceneObject">The created scene object when successful.</param>
    /// <returns>true when the scene object was created.</returns>
    bool TryCreateSceneObject(ObjectSnapshot snapshot, out ISceneObject sceneObject);
}

internal sealed unsafe class SceneObjectFactory : ISceneObjectFactory
{
    private const short FurnitureHelperLayerId = -1;
    private const uint FurnitureHelperInstanceKey = uint.MaxValue;
    private const int FurnitureHelperType = 0xC;
    private static ReadOnlySpan<byte> VfxPoolName => "Client.System.Scheduler.Instance.VfxObject\0"u8;

    private readonly ILogger _bgObjectLogger;
    private readonly ILogger _furnitureLogger;
    private readonly ILogger _vfxLogger;
    private readonly ILogger _lightLogger;
    private readonly IFramework _framework;
    private readonly IDataManager _gameData;
    private readonly ObjectNativeBindings _nativeBindings;
    private readonly FurnitureEmoteGuard _emoteGuard;
    private readonly IObjectKindService _objectKindService;
    private readonly IObjectResourceTracker _resourceTracker;
    private readonly IObjectResourceLoader _resourceLoader;
    private readonly IObjectPathResolver _pathResolver;

    public SceneObjectFactory(
        ILoggerFactory loggerFactory,
        IFramework framework,
        IDataManager gameData,
        ObjectNativeBindings nativeBindings,
        FurnitureEmoteGuard emoteGuard,
        IObjectKindService objectKindService,
        IObjectResourceTracker resourceTracker,
        IObjectResourceLoader resourceLoader,
        IObjectPathResolver pathResolver)
    {
        _framework = framework;
        _gameData = gameData;
        _nativeBindings = nativeBindings;
        _emoteGuard = emoteGuard;
        _objectKindService = objectKindService;
        _resourceTracker = resourceTracker;
        _resourceLoader = resourceLoader;
        _pathResolver = pathResolver;
        _bgObjectLogger = loggerFactory.CreateLogger<BgSceneObject>();
        _furnitureLogger = loggerFactory.CreateLogger<FurnitureSceneObject>();
        _vfxLogger = loggerFactory.CreateLogger<VfxSceneObject>();
        _lightLogger = loggerFactory.CreateLogger<LightSceneObject>();
    }

    public bool TryCreateSceneObject(ObjectSnapshot snapshot, out ISceneObject sceneObject)
    {
        sceneObject = null!;
        return snapshot.Kind switch
        {
            ObjectKind.BgObject => TryCreateBgObject(snapshot, out sceneObject),
            ObjectKind.Furniture => TryCreateFurniture(snapshot, out sceneObject),
            ObjectKind.Vfx => TryCreateVfx(snapshot, out sceneObject),
            ObjectKind.Light => TryCreateLight(snapshot, out sceneObject),
            _ => false,
        };
    }

    private bool TryCreateBgObject(ObjectSnapshot snapshot, out ISceneObject sceneObject)
    {
        var bgObject = ObjectFrameworkUtility.RunOnFrameworkThread(_framework, () => TryCreateBgObjectUnsafe(snapshot));
        sceneObject = bgObject!;
        return bgObject != null;
    }

    private BgSceneObject? TryCreateBgObjectUnsafe(ObjectSnapshot snapshot)
    {
        var bgObjectModel = (BgObjectModel)snapshot.Model;
        if (string.IsNullOrWhiteSpace(bgObjectModel.ModelPath))
        {
            _bgObjectLogger.LogDebug("skipping bgobject create because model path is empty");
            return null;
        }

        var resolvedResource = _pathResolver.ResolveRootPath(snapshot, ObjectRootPathKind.BgModel, bgObjectModel.ModelPath);
        if (!RootResourceExists(resolvedResource))
        {
            LogRejectedRootResource(_bgObjectLogger, "bgobject", "model", resolvedResource);
            return null;
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(resolvedResource.CreatePath);
        Span<byte> pathBytes = stackalloc byte[pathByteCount + 1];
        Encoding.UTF8.GetBytes(resolvedResource.CreatePath, pathBytes);
        pathBytes[^1] = 0;

        BgObject* bgObject;
        using var resourceLoadScope = _resourceLoader.EnterRootLoadScope(resolvedResource.ResourceCollectionId);
        fixed (byte* pathPtr = pathBytes)
        fixed (byte* poolPtr = "LightlessSync.BgObject\0"u8)
        {
            bgObject = BgObject.Create(pathPtr, poolPtr);
        }

        if (bgObject == null)
        {
            _bgObjectLogger.LogWarning("bgobject create returned null for model path {ModelPath}", bgObjectModel.ModelPath);
            return null;
        }

        var sceneObject = new BgSceneObject(
            _framework,
            _bgObjectLogger,
            CreateBootstrapSnapshot(snapshot),
            bgObject,
            _gameData,
            _pathResolver,
            _resourceLoader,
            _resourceTracker,
            _nativeBindings.BgObject,
            resolvedResource.ResolvedPath);
        return FinalizeSceneObjectCreate(
            sceneObject,
            snapshot,
            createdObject => LogCreatedRootResource(
                _bgObjectLogger,
                "bgobject",
                createdObject.Address,
                resolvedResource));
    }

    private bool TryCreateFurniture(ObjectSnapshot snapshot, out ISceneObject sceneObject)
    {
        var furniture = ObjectFrameworkUtility.RunOnFrameworkThread(_framework, () => TryCreateFurnitureUnsafe(snapshot));
        sceneObject = furniture!;
        return furniture != null;
    }

    private FurnitureSceneObject? TryCreateFurnitureUnsafe(ObjectSnapshot snapshot)
    {
        var furnitureModel = (FurnitureModel)snapshot.Model;
        if (string.IsNullOrWhiteSpace(furnitureModel.SharedGroupPath))
        {
            _furnitureLogger.LogDebug("skipping furniture create because shared group path is empty");
            return null;
        }

        if (!ObjectPathRules.IsCatalogSharedGroupPath(furnitureModel.SharedGroupPath))
        {
            _furnitureLogger.LogWarning("furniture create rejected invalid shared group path {SharedGroupPath}", furnitureModel.SharedGroupPath);
            return null;
        }

        var resolvedResource = _pathResolver.ResolveRootPath(snapshot, ObjectRootPathKind.FurnitureSharedGroup, furnitureModel.SharedGroupPath);
        if (!RootResourceExists(resolvedResource))
        {
            LogRejectedRootResource(_furnitureLogger, "furniture", "shared group", resolvedResource);
            return null;
        }

        var layoutTransform = ObjectLayoutInterop.CreateTransform(snapshot.Transform);
        var pathBytes = Encoding.UTF8.GetBytes(resolvedResource.CreatePath + '\0');
        var createSharedGroup = (delegate* unmanaged<short, uint, LayoutTransform*, byte*, byte*, byte, uint, int, nint, nint, SharedGroupLayoutInstance*>)_nativeBindings.Furniture.CreateAddress;
        SharedGroupLayoutInstance* instance;
        using var resourceLoadScope = _resourceLoader.EnterRootLoadScope(resolvedResource.ResourceCollectionId);
        fixed (byte* pathPtr = pathBytes)
        {
            instance = createSharedGroup(
                FurnitureHelperLayerId,
                FurnitureHelperInstanceKey,
                &layoutTransform,
                pathPtr,
                null,
                1,
                0,
                FurnitureHelperType,
                0,
                0);
        }

        if (instance == null)
        {
            _furnitureLogger.LogWarning("furniture helper create failed for shared group path {SharedGroupPath}", furnitureModel.SharedGroupPath);
            return null;
        }

        var applySharedGroupState = (delegate* unmanaged<SharedGroupLayoutInstance*, byte, void>)_nativeBindings.Furniture.ApplyStateAddress;
        applySharedGroupState(instance, 0);

        var sceneObject = new FurnitureSceneObject(
            _framework,
            _furnitureLogger,
            CreateBootstrapSnapshot(snapshot),
            instance,
            resolvedResource.ResolvedPath,
            _resourceTracker,
            _emoteGuard,
            (delegate* unmanaged<SharedGroupLayoutInstance**, nint, void>)_nativeBindings.Furniture.DestroyAddress);
        return FinalizeSceneObjectCreate(
            sceneObject,
            snapshot,
            createdObject => LogCreatedRootResource(
                _furnitureLogger,
                "furniture shared group",
                createdObject.Address,
                resolvedResource));
    }

    private bool TryCreateLight(ObjectSnapshot snapshot, out ISceneObject sceneObject)
    {
        var light = ObjectFrameworkUtility.RunOnFrameworkThread(_framework, () => TryCreateLightUnsafe(snapshot));
        sceneObject = light!;
        return light != null;
    }

    private LightSceneObject? TryCreateLightUnsafe(ObjectSnapshot snapshot)
    {
        var lightModel = (LightModel)snapshot.Model;

        SceneLight* light;
        fixed (byte* poolPtr = "LightlessSync.Light\0"u8)
        {
            light = SceneLight.Create(LightSceneObject.ToRenderLightShape(lightModel.LightType), poolPtr);
        }

        if (light == null)
        {
            _lightLogger.LogWarning("light create returned null for type {LightType}", lightModel.LightType);
            return null;
        }

        var sceneObject = new LightSceneObject(
            _framework,
            _lightLogger,
            CreateBootstrapSnapshot(snapshot),
            light);
        return FinalizeSceneObjectCreate(
            sceneObject,
            snapshot,
            createdObject => _lightLogger.LogInformation("created light 0x{Address:X}", (ulong)createdObject.Address));
    }

    private bool TryCreateVfx(ObjectSnapshot snapshot, out ISceneObject sceneObject)
    {
        var vfx = ObjectFrameworkUtility.RunOnFrameworkThread(_framework, () => TryCreateVfxUnsafe(snapshot));
        sceneObject = vfx!;
        return vfx != null;
    }

    private VfxSceneObject? TryCreateVfxUnsafe(ObjectSnapshot snapshot)
    {
        var vfxModel = (VfxModel)snapshot.Model;
        if (string.IsNullOrWhiteSpace(vfxModel.VfxPath))
        {
            _vfxLogger.LogDebug("skipping vfx create because path is empty");
            return null;
        }

        if (!ObjectPathRules.IsVfxPath(vfxModel.VfxPath))
        {
            _vfxLogger.LogWarning("vfx create rejected invalid path {VfxPath}", vfxModel.VfxPath);
            return null;
        }

        var resolvedResource = _pathResolver.ResolveRootPath(snapshot, ObjectRootPathKind.Vfx, vfxModel.VfxPath);
        if (!RootResourceExists(resolvedResource))
        {
            LogRejectedRootResource(_vfxLogger, "vfx", "path", resolvedResource);
            return null;
        }

        var pathByteCount = Encoding.UTF8.GetByteCount(resolvedResource.CreatePath);
        Span<byte> pathBytes = stackalloc byte[pathByteCount + 1];
        Encoding.UTF8.GetBytes(resolvedResource.CreatePath, pathBytes);
        pathBytes[^1] = 0;

        VfxObject* vfxObject;
        using var resourceLoadScope = _resourceLoader.EnterRootLoadScope(resolvedResource.ResourceCollectionId);
        fixed (byte* pathPtr = pathBytes)
        fixed (byte* poolPtr = VfxPoolName)
        {
            vfxObject = VfxObject.Create(pathPtr, poolPtr);
        }

        if (vfxObject == null)
        {
            _vfxLogger.LogWarning("vfx create returned null for path {VfxPath}", vfxModel.VfxPath);
            return null;
        }

        var sceneObject = new VfxSceneObject(
            _framework,
            _vfxLogger,
            CreateBootstrapSnapshot(snapshot),
            vfxObject,
            resolvedResource.ResolvedPath,
            _resourceTracker);
        return FinalizeSceneObjectCreate(
            sceneObject,
            snapshot,
            createdObject => LogCreatedRootResource(
                _vfxLogger,
                "vfx",
                createdObject.Address,
                resolvedResource));
    }

    private ObjectSnapshot CreateBootstrapSnapshot(ObjectSnapshot snapshot)
    {
        var bootstrapSnapshot = _objectKindService.CreateDefaultSnapshot(snapshot.Kind, snapshot.Transform, snapshot.Name);
        return bootstrapSnapshot with
        {
            Id = snapshot.Id,
            Name = snapshot.Name,
            FolderPath = snapshot.FolderPath,
            CollectionId = snapshot.CollectionId,
            Locked = snapshot.Locked,
            Visible = snapshot.Visible,
            Transform = snapshot.Transform,
            Model = CreateBootstrapModel(snapshot),
            LayoutId = snapshot.LayoutId,
            CreatedAtUtc = snapshot.CreatedAtUtc,
            CreatedIn = snapshot.CreatedIn,
        };
    }

    private static ObjectData CreateBootstrapModel(ObjectSnapshot snapshot)
        => snapshot.Kind switch
        {
            ObjectKind.BgObject => new BgObjectModel
            {
                ModelPath = ((BgObjectModel)snapshot.Model).ModelPath,
            },
            ObjectKind.Furniture => new FurnitureModel
            {
                SharedGroupPath = ((FurnitureModel)snapshot.Model).SharedGroupPath,
            },
            ObjectKind.Vfx => new VfxModel
            {
                VfxPath = ((VfxModel)snapshot.Model).VfxPath,
            },
            _ => snapshot.Model,
        };

    private static TSceneObject? FinalizeSceneObjectCreate<TSceneObject>(
        TSceneObject sceneObject,
        ObjectSnapshot snapshot,
        Action<TSceneObject> onCreated)
        where TSceneObject : class, ISceneObject
    {
        if (sceneObject.TryUpdate(snapshot) != SceneObjectUpdateResult.Applied)
        {
            sceneObject.Dispose();
            return null;
        }

        onCreated(sceneObject);
        return sceneObject;
    }

    private static void LogCreatedRootResource(
        ILogger logger,
        string objectType,
        nint address,
        ObjectResolvedRootPath resolvedResource)
    {
        if (!resolvedResource.Redirected)
        {
            logger.LogInformation(
                "created {ObjectType} 0x{Address:X} using path {Path}",
                objectType,
                (ulong)address,
                resolvedResource.ResolvedPath);
            return;
        }

        logger.LogInformation(
            "created {ObjectType} 0x{Address:X} using redirected path {ResolvedPath} from {RequestedPath} in collection {CollectionId}",
            objectType,
            (ulong)address,
            resolvedResource.ResolvedPath,
            resolvedResource.RequestedPath,
            resolvedResource.ResourceCollectionId);
    }

    private static void LogRejectedRootResource(
        ILogger logger,
        string objectType,
        string pathLabel,
        ObjectResolvedRootPath resolvedResource)
    {
        if (!resolvedResource.IsReady)
        {
            logger.LogWarning(
                "{ObjectType} create rejected {PathLabel} {Path} with status {Status}",
                objectType,
                pathLabel,
                resolvedResource.ResolvedPath,
                resolvedResource.Status);
            return;
        }

        logger.LogWarning(
            "{ObjectType} create rejected missing {PathLabel} {Path}",
            objectType,
            pathLabel,
            resolvedResource.ResolvedPath);
    }

    private bool RootResourceExists(ObjectResolvedRootPath resolvedResource)
        => ObjectResourcePathUtility.Exists(_gameData, resolvedResource);
}
