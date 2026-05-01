using Dalamud.Plugin.Services;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Resources;
using LightlessSync.Objects.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using DrawObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;
using SceneBgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;

namespace LightlessSync.Objects.Runtime;

internal sealed unsafe class BgSceneObject : DrawSceneObject
{
    private const byte ResourceLoadedState = 7;

    private SceneBgObject* _bgObject;
    private DeferredVisualState _deferredVisualState;
    private readonly IDataManager _gameData;
    private readonly IObjectPathResolver _pathResolver;
    private readonly IObjectResourceLoader _resourceLoader;
    private readonly IObjectResourceTracker _resourceTracker;
    private readonly delegate* unmanaged<SceneBgObject*, ResourceCategory*, byte*, bool> _setModel;
    private string _modelPath = string.Empty;
    private ObjectResourceHandleRegistration _rootHandleRegistration;

    public override ObjectKind Kind
        => ObjectKind.BgObject;

    public override bool NeedsFrameworkUpdates
        => true;

    public override nint Address
        => (nint)_bgObject;

    protected override DrawObject* DrawObjectPointer
        => _bgObject != null ? (DrawObject*)_bgObject : null;

    internal BgSceneObject(
        IFramework framework,
        ILogger logger,
        ObjectSnapshot snapshot,
        SceneBgObject* bgObject,
        IDataManager gameData,
        IObjectPathResolver pathResolver,
        IObjectResourceLoader resourceLoader,
        IObjectResourceTracker resourceTracker,
        ObjectNativeBindings.BgObjectBinding bgObjectBinding,
        string modelPath)
        : base(framework, logger, snapshot)
    {
        _bgObject = bgObject;
        _gameData = gameData;
        _pathResolver = pathResolver;
        _resourceLoader = resourceLoader;
        _resourceTracker = resourceTracker;
        _setModel = (delegate* unmanaged<SceneBgObject*, ResourceCategory*, byte*, bool>)bgObjectBinding.SetModelAddress;
        _modelPath = modelPath;
        UpdateRegisteredRootHandle(snapshot);
    }

    protected override void FrameworkUpdateUnsafe()
    {
        if (_bgObject == null)
        {
            return;
        }

        _deferredVisualState.Replay<BgObjectModel>(
            Snapshot,
            ApplyRuntimeStateUnsafe,
            TryApplyVisualStateUnsafe);
        UpdateRegisteredRootHandle(Snapshot);
    }

    protected override SceneObjectUpdateResult ValidateSnapshotUpdate(ObjectSnapshot snapshot)
    {
        var bgObjectModel = (BgObjectModel)snapshot.Model;

        if (_bgObject == null)
        {
            return SceneObjectUpdateResult.RequiresRecreate;
        }

        if (string.IsNullOrWhiteSpace(bgObjectModel.ModelPath))
        {
            Logger.LogDebug("skipping bgobject update because model path is empty");
            return SceneObjectUpdateResult.Rejected;
        }

        return SceneObjectUpdateResult.Applied;
    }

    protected override SceneObjectUpdateResult ApplySnapshotUnsafe(ObjectSnapshot snapshot, ObjectSnapshot previousSnapshot)
    {
        if (NeedsModelReload(snapshot, previousSnapshot))
        {
            SceneObjectUpdateResult modelUpdateResult = SetModelUnsafe(snapshot);
            if (modelUpdateResult != SceneObjectUpdateResult.Applied)
            {
                return modelUpdateResult;
            }
        }

        var applyResult = _deferredVisualState.Apply<BgObjectModel>(
            snapshot,
            previousSnapshot,
            ApplyRuntimeStateUnsafe,
            static (model, previousModel) => model.NeedsVisualState(previousModel),
            TryApplyVisualStateUnsafe);
        UpdateRegisteredRootHandle(snapshot);
        return applyResult;
    }

    protected override SceneObjectUpdateResult RefreshResourcesUnsafe(ObjectSnapshot snapshot)
    {
        SceneObjectUpdateResult modelUpdateResult = SetModelUnsafe(snapshot);
        if (modelUpdateResult != SceneObjectUpdateResult.Applied)
        {
            return modelUpdateResult;
        }

        return _deferredVisualState.Apply<BgObjectModel>(
            snapshot,
            Snapshot,
            ApplyRuntimeStateUnsafe,
            static (model, _) => model.NeedsVisualState(null),
            TryApplyVisualStateUnsafe);
    }

    protected override bool CanResolveDrawObjectBounds(DrawObject* drawObject)
        => drawObject != null && HasLoadedGraphics();

    public override void AppendSelectionDraws(ObjectSelectionCollector collector)
    {
        if (_bgObject == null
            || !Snapshot.Visible
            || !HasLoadedGraphics()
            || string.IsNullOrWhiteSpace(_modelPath))
        {
            return;
        }

        collector.AddModel(Snapshot, _modelPath, Snapshot.Transform);
    }

    protected override void DisposeUnsafe()
    {
        if (_bgObject == null)
        {
            return;
        }

        Logger.LogInformation(
            "destroying bgobject 0x{Address:X} using model {ModelPath}",
            (ulong)(nint)_bgObject,
            _modelPath);

        _rootHandleRegistration.Clear(_resourceTracker);
        _bgObject->CleanupRender();
        _bgObject->Dtor(DestroyFlagsFree);

        _bgObject = null;
        _modelPath = string.Empty;
        _deferredVisualState.Reset();
    }

    private void ApplyRuntimeStateUnsafe(ObjectSnapshot snapshot)
    {
        if (_bgObject == null)
        {
            return;
        }

        _bgObject->Position = snapshot.Transform.Position;
        _bgObject->Rotation = CreateRotation(snapshot.Transform.RotationDegrees);
        _bgObject->Scale = snapshot.Transform.Scale;

        var drawObject = (DrawObject*)_bgObject;
        drawObject->IsVisible = snapshot.Visible;
        drawObject->NotifyTransformChanged();

        if (HasLoadedGraphics())
        {
            drawObject->UpdateTransforms(false);
        }
    }

    private bool TryApplyVisualStateUnsafe(BgObjectModel bgObjectModel)
    {
        if (_bgObject == null)
        {
            return false;
        }

        var drawObject = (DrawObject*)_bgObject;
        drawObject->IsCoveredFromRain = bgObjectModel.IsCoveredFromRain;
        if (!HasLoadedGraphics())
        {
            return false;
        }

        ObjectSceneInterop.ApplyTransparency(drawObject, bgObjectModel.Transparency);
        ApplyDyeColorUnsafe(_bgObject, bgObjectModel.DyeColor);
        return true;
    }

    private SceneObjectUpdateResult SetModelUnsafe(ObjectSnapshot snapshot)
    {
        if (_bgObject == null)
        {
            return SceneObjectUpdateResult.RequiresRecreate;
        }

        if (_setModel == null)
        {
            Logger.LogWarning("bgobject set model rejected because native SetModel is unavailable");
            return SceneObjectUpdateResult.Rejected;
        }

        var bgObjectModel = (BgObjectModel)snapshot.Model;
        ObjectResolvedRootPath resolvedResource = _pathResolver.ResolveRootPath(snapshot, ObjectRootPathKind.BgModel, bgObjectModel.ModelPath);
        if (!ObjectResourceCategoryUtility.TryResolveBgModelResourceCategory(resolvedResource.CreatePath, out uint resourceCategoryValue)
         || !RootResourceExists(resolvedResource))
        {
            LogRejectedModel(resolvedResource);
            return SceneObjectUpdateResult.Rejected;
        }

        var resourceCategory = (ResourceCategory)resourceCategoryValue;

        int pathByteCount = Encoding.UTF8.GetByteCount(resolvedResource.CreatePath);
        Span<byte> pathBytes = stackalloc byte[pathByteCount + 1];
        Encoding.UTF8.GetBytes(resolvedResource.CreatePath, pathBytes);
        pathBytes[^1] = 0;

        using (_resourceLoader.EnterRootLoadScope(resolvedResource.ResourceCollectionId))
        fixed (byte* pathPtr = pathBytes)
        {
            _ = _setModel(_bgObject, &resourceCategory, pathPtr);
        }

        if (!CurrentModelMatches(resolvedResource))
        {
            Logger.LogWarning(
                "bgobject set model rejected because assigned handle did not match requested path {ModelPath}",
                resolvedResource.ResolvedPath);
            return SceneObjectUpdateResult.Rejected;
        }

        _modelPath = resolvedResource.ResolvedPath;
        UpdateRegisteredRootHandle(snapshot);
        return SceneObjectUpdateResult.Applied;
    }

    private bool RootResourceExists(ObjectResolvedRootPath resolvedResource)
    {
        if (!resolvedResource.IsReady)
        {
            return false;
        }

        return ObjectResourcePathUtility.Exists(_gameData, resolvedResource);
    }

    private void LogRejectedModel(ObjectResolvedRootPath resolvedResource)
    {
        if (!resolvedResource.IsReady)
        {
            Logger.LogWarning(
                "bgobject set model rejected path {ModelPath} with status {Status}",
                resolvedResource.ResolvedPath,
                resolvedResource.Status);
            return;
        }

        Logger.LogWarning("bgobject set model rejected missing or invalid model path {ModelPath}", resolvedResource.ResolvedPath);
    }

    private bool CurrentModelMatches(ObjectResolvedRootPath resolvedResource)
    {
        if (_bgObject == null || _bgObject->ModelResourceHandle == null)
        {
            return false;
        }

        string currentPath = ObjectResourcePathUtility.NormalizeTrackedPath(_bgObject->ModelResourceHandle->FileName.ToString());
        string expectedPath = ObjectResourcePathUtility.NormalizeTrackedPath(resolvedResource.ResolvedPath);
        return currentPath.Length > 0
            && string.Equals(currentPath, expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    private bool HasLoadedGraphics()
        => _bgObject != null && IsGraphicsLoaded(_bgObject);

    private static bool NeedsModelReload(ObjectSnapshot snapshot, ObjectSnapshot previousSnapshot)
    {
        var model = (BgObjectModel)snapshot.Model;
        var previousModel = (BgObjectModel)previousSnapshot.Model;
        return !string.Equals(snapshot.CollectionId, previousSnapshot.CollectionId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(model.ModelPath, previousModel.ModelPath, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateRegisteredRootHandle(ObjectSnapshot snapshot)
    {
        if (_bgObject == null || snapshot.CollectionId.Length == 0)
        {
            _rootHandleRegistration.Clear(_resourceTracker);
            return;
        }

        var currentRootHandle = (nint)_bgObject->ModelResourceHandle;
        _rootHandleRegistration.Update(
            _resourceTracker,
            currentRootHandle,
            new ObjectResourceScope(snapshot.CollectionId, _modelPath));
    }

    private static bool IsGraphicsLoaded(SceneBgObject* bgObject)
        => bgObject != null
            && bgObject->ModelResourceHandle != null
            && bgObject->ModelResourceHandle->LoadState == ResourceLoadedState;

    private static void ApplyDyeColorUnsafe(SceneBgObject* bgObject, Vector4 dyeColor)
    {
        var srgbColor = new Vector4(
            MathF.Sqrt(Math.Clamp(dyeColor.X, 0f, 1f)),
            MathF.Sqrt(Math.Clamp(dyeColor.Y, 0f, 1f)),
            MathF.Sqrt(Math.Clamp(dyeColor.Z, 0f, 1f)),
            Math.Clamp(dyeColor.W, 0f, 1f));

        bgObject->TrySetStainColor(ObjectColorUtility.ToByteColor(srgbColor));
    }
}
