using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using LightlessSync.Objects.Api;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Collections;
using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Rendering.Drawing;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.UI.Settings;
using LightlessSync.Objects.UI.Services;
using LightlessSync.Objects.UI.TitleBar;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text.Json;
using ObjectOutlineColorModel = LightlessSync.Objects.Models.ObjectOutlineColor;

namespace LightlessSync.Objects.UI;

internal sealed partial class EditorWindow : WindowMediatorSubscriberBase, IGizmoHost
{
    private const string ToolbarDockPopupId = "##objectToolbarDockPopup";
    private const string FolderEditorPopupId = "##objectFolderEditorPopup";
    private const string ObjectCollectionCreatePopupId = "##objectCollectionCreatePopup";

    private enum FolderEditorMode
    {
        Create,
        Rename,
    }

    private enum CatalogLayoutMode
    {
        List,
        Grid,
    }

    private sealed class BgObjectCreateState
    {
        public string ModelPath = string.Empty;
        public string CatalogFilter = string.Empty;
        public string SourceFilter = string.Empty;
        public CatalogLayoutMode CatalogLayout = CatalogLayoutMode.Grid;
        public PreviewState Preview = new();
        public Vector3 Scale = Vector3.One;
        public bool Visible = true;
        public float Transparency;
        public Vector4 DyeColor = Vector4.One;
        public bool IsCoveredFromRain;
    }

    private sealed class FurnitureCreateState
    {
        public string SharedGroupPath = string.Empty;
        public uint HousingRowId;
        public uint ItemRowId;
        public string CatalogFilter = string.Empty;
        public string CategoryFilter = string.Empty;
        public string StainFilter = string.Empty;
        public PreviewState Preview = new();
        public Vector3 Scale = Vector3.One;
        public bool Visible = true;
        public float Transparency;
        public byte StainId;
        public bool UseCustomColor;
        public Vector4 CustomColor = Vector4.One;
        public ObjectOutlineColorModel OutlineColor;
    }

    private sealed class VfxCreateState
    {
        public string VfxPath = string.Empty;
        public string CatalogFilter = string.Empty;
        public string SourceFilter = string.Empty;
        public Vector3 Scale = Vector3.One;
        public bool Visible = true;
        public Vector4 Color = Vector4.One;
    }

    private sealed class PreviewState
    {
        private const float DefaultYaw = -0.85f;
        private const float DefaultPitch = 0.34f;
        private const float DefaultZoom = 1.00f;

        public string AssetPath { get; private set; } = string.Empty;
        public float Yaw { get; private set; } = DefaultYaw;
        public float Pitch { get; private set; } = DefaultPitch;
        public float Zoom { get; private set; } = DefaultZoom;
        public ObjectPreviewBackgroundStyle BackgroundStyle { get; set; } = ObjectPreviewBackgroundStyle.White;

        public void SyncAsset(string assetPath)
        {
            var normalizedPath = ObjectPathRules.NormalizeGamePath(assetPath);
            if (string.Equals(AssetPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            AssetPath = normalizedPath;
            ResetView();
        }

        public void Orbit(Vector2 delta)
        {
            Yaw += delta.X * 0.014f;
            Pitch = Math.Clamp(Pitch - (delta.Y * 0.014f), -1.10f, 1.10f);
        }

        public void ZoomBy(float wheelDelta)
        {
            var scale = 1f - (wheelDelta * 0.10f);
            if (scale <= 0.05f)
            {
                scale = 0.05f;
            }

            Zoom = Math.Clamp(Zoom * scale, 0.65f, 2.40f);
        }

        public void ResetView()
        {
            Yaw = DefaultYaw;
            Pitch = DefaultPitch;
            Zoom = DefaultZoom;
        }

        public ObjectCatalogPreviewRequest CreateRequest(int width, int height, ObjectCatalogPreviewMode mode = ObjectCatalogPreviewMode.Detail)
            => new(
                Math.Clamp(width, 96, 640),
                Math.Clamp(height, 96, 480),
                (int)MathF.Round(Yaw * 100f),
                (int)MathF.Round(Pitch * 100f),
                (int)MathF.Round(Zoom * 100f),
                BackgroundStyle,
                mode);
    }

    private sealed class LightCreateState
    {
        public string CatalogFilter = string.Empty;
        public bool Visible = true;
        public LightModel Model = new();
    }

    private readonly record struct WorkspaceModeAction(string Id, FontAwesomeIcon Icon, string Label, WorkspaceMode Mode, bool FocusCurrentHistoryEntry = false);

    private static readonly WorkspaceModeAction[] WorkspaceModeActions =
    [
        new("##objectModeCatalogCreate", FontAwesomeIcon.FolderOpen, "Catalog + Create", WorkspaceMode.CatalogCreate),
        new("##objectModePlacedInspector", FontAwesomeIcon.Edit, "Placed + Edit", WorkspaceMode.PlacedInspector),
        new("##objectModeLayouts", FontAwesomeIcon.Folder, "Layouts", WorkspaceMode.LayoutManager),
        new("##objectModeCollections", FontAwesomeIcon.Swatchbook, "Collections", WorkspaceMode.Collections),
        new("##objectModeHistory", FontAwesomeIcon.History, "History", WorkspaceMode.History, FocusCurrentHistoryEntry: true),
        new("##objectModeSettings", FontAwesomeIcon.Cog, "Settings", WorkspaceMode.Settings),
        new("##objectModeDebug", FontAwesomeIcon.Bug, "Debug", WorkspaceMode.Debug),
    ];

    private readonly IDalamudPluginInterface             _pluginInterface;
    private readonly IObjectManager                      _objectManager;
    private readonly IObjectFolderService                _objectFolderService;
    private readonly IObjectMutationService              _mutationService;
    private readonly IObjectSceneView                    _sceneView;
    private readonly IObjectSelectionService             _objectSelectionService;
    private readonly IObjectHistoryManager               _objectHistoryManager;
    private readonly IHistoryCoordinator                 _historyCoordinator;
    private readonly IObjectLayoutManager                _layoutManager;
    private readonly IObjectLayoutFileService            _objectLayoutFileService;
    private readonly IObjectKindService                  _objectKindService;
    private readonly IObjectHousingModePolicy            _housingModePolicy;
    private readonly PlacementValidationService          _placementValidationService;
    private readonly PlacementFixExecutor                _placementFixExecutor;
    private readonly IObjectCatalogService               _objectCatalog;
    private readonly IFurnitureStainService              _furnitureStainService;
    private readonly IObjectCollectionManager            _objectCollectionManager;
    private readonly IObjectModDataSource                _objectModDataSource;
    private readonly SettingsPage                        _settingsPage;
    private readonly CatalogPreviewService               _previewService;
    private readonly IRenderer                           _renderer;
    private readonly DrawManager                         _drawManager;
    private readonly Gizmo                               _gizmo;
    private readonly EdgeGlowRenderer                    _edgeGlowRenderer;
    private readonly BackdropRenderer                    _windowBackdropRenderer;
    private readonly UiSharedService                     _uiSharedService;
    private readonly EditorTitleBarIndicatorService      _titleBarIndicatorService;
    private readonly TitleBarWindowMetrics               _titleBarWindowMetrics = new();
    private IReadOnlyList<FurnitureStainOption>          _furnitureStains = [];
    private IReadOnlyDictionary<Guid, PlacementEvaluation> _placementEvaluations =
        new Dictionary<Guid, PlacementEvaluation>();

    private readonly BgObjectCreateState          _bgObjectCreate = new();
    private readonly FurnitureCreateState         _furnitureCreate = new();
    private readonly VfxCreateState               _vfxCreate = new();
    private readonly LightCreateState             _lightCreate = new();
    private readonly SelectionService             _editorSelection = new();
    private readonly Dictionary<string, float>    _catalogFilterScroll = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float>    _catalogFilterScrollMax = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float>    _pendingCatalogFilterScroll = new(StringComparer.Ordinal);
    private readonly HashSet<string>              _collapsedPlacedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string>              _expandedCollectionModRows = new(StringComparer.OrdinalIgnoreCase);

    private static bool _scrollableCreateCardPreviewHovered;

    private static readonly IReadOnlyList<LightCatalogEntry> LightCatalogEntries =
    [
        new(LightType.WorldLight, "World Light", FontAwesomeIcon.Globe, "world", "Light that affects the entire zone globally."),
        new(LightType.AreaLight, "Area Light", FontAwesomeIcon.BorderAll, "area", "Light that emits spherically from a single point."),
        new(LightType.SpotLight, "Spot Light", FontAwesomeIcon.Crosshairs, "spot", "Light that emits in the shape of a cone with a spherical base."),
        new(LightType.FlatLight, "Flat Light", FontAwesomeIcon.GripLines, "flat", "Light that emits in a flat box-like shape."),
    ];

    private DraftKind _draftKind = DraftKind.Furniture;
    private WorkspaceMode _workspaceMode = WorkspaceMode.CatalogCreate;
    private ToolbarDockPosition _toolbarDockPosition = ToolbarDockPosition.Top;
    private bool _openToolbarDockPopupNextFrame;
    private bool _openFolderEditorPopupNextFrame;
    private bool _openObjectCollectionCreatePopupNextFrame;
    private bool _openObjectCollectionAddModPopupNextFrame;
    private bool _objectSelectionLeftMouseWasDown;
    private IDisposable? _windowBackgroundColorScope;
    private string _objectFilter = string.Empty;
    private ObjectKind? _objectKindFilter;
    private string _createPlacementFolderPath = string.Empty;
    private FolderEditorMode _folderEditorMode;
    private string _folderEditorSourcePath = string.Empty;
    private string _folderEditorInput = string.Empty;
    private string _inspectorFurnitureStainFilter = string.Empty;
    private string _layoutFileDialogDirectory = string.Empty;
    private string _layoutFileStatusMessage = string.Empty;
    private Guid? _selectedLayoutId;
    private string _layoutName = string.Empty;
    private bool _layoutFileStatusIsError;
    private Vector4 _windowBodyBackgroundColor;
    private string _selectedObjectCollectionId = string.Empty;
    private string _objectCollectionNameDraft = string.Empty;
    private string _objectCollectionNameCommitted = string.Empty;
    private string _objectCollectionNameDraftCollectionId = string.Empty;
    private string _editingObjectCollectionNameId = string.Empty;
    private string _objectCollectionCreateInput = string.Empty;
    private string _objectCollectionAddModPopupCollectionId = string.Empty;
    private string _objectCollectionModFilter = string.Empty;
    private bool _focusObjectCollectionNameEdit;
    private Vector2 _objectCollectionAddModPopupAnchorMin;
    private Vector2 _objectCollectionAddModPopupAnchorMax;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        IncludeFields = true,
    };

    public EditorWindow(
        ILogger<EditorWindow> logger,
        IDalamudPluginInterface pluginInterface,
        LightlessMediator mediator,
        PerformanceCollectorService performanceCollectorService,
        IGameInputSuppressionService gameInputSuppressionService,
        IObjectManager objectManager,
        IObjectFolderService objectFolderService,
        IObjectMutationService mutationService,
        IObjectSceneView sceneView,
        IObjectSelectionService objectSelectionService,
        IObjectHistoryManager objectHistoryManager,
        IHistoryCoordinator historyCoordinator,
        IObjectLayoutManager layoutManager,
        IObjectLayoutFileService objectLayoutFileService,
        IObjectPlacementResolver placementResolver,
        IObjectSurfaceTargetService surfaceTargetService,
        SurfacePlacementService surfacePlacementService,
        SurfaceAttachmentService surfaceAttachmentService,
        IObjectKindService objectKindService,
        IObjectHousingModePolicy housingModePolicy,
        PlacementValidationService placementValidationService,
        PlacementFixExecutor placementFixExecutor,
        IObjectCatalogService objectCatalog,
        IFurnitureStainService furnitureStainService,
        IObjectCollectionManager objectCollectionManager,
        IObjectModDataSource objectModDataSource,
        IObjectConfigurationService objectConfigurationService,
        IObjectHousingCullingService housingCullingService,
        CatalogPreviewService previewService,
        IRenderer renderer,
        EdgeGlowRenderer edgeGlowRenderer,
        BackdropRenderer windowBackdropRenderer,
        UiSharedService uiSharedService)
        : base(logger, mediator, "Lightless Objects", performanceCollectorService, subscribeToUiToggle: false)
    {
        _pluginInterface                = pluginInterface;
        _objectManager                  = objectManager;
        _objectFolderService            = objectFolderService;
        _mutationService                = mutationService;
        _sceneView                      = sceneView;
        _objectSelectionService         = objectSelectionService;
        _objectHistoryManager           = objectHistoryManager;
        _historyCoordinator             = historyCoordinator;
        _layoutManager                  = layoutManager;
        _objectLayoutFileService        = objectLayoutFileService;
        _objectKindService              = objectKindService;
        _housingModePolicy              = housingModePolicy;
        _placementValidationService     = placementValidationService;
        _placementFixExecutor           = placementFixExecutor;
        _objectCatalog                  = objectCatalog;
        _furnitureStainService          = furnitureStainService;
        _objectCollectionManager        = objectCollectionManager;
        _objectModDataSource            = objectModDataSource;
        _settingsPage                   = new SettingsPage(objectConfigurationService, housingCullingService, housingModePolicy);
        _previewService                 = previewService;
        _renderer                       = renderer;
        _drawManager                    = new DrawManager(renderer);
        _gizmo                          = new Gizmo(
            this,
            _drawManager,
            gameInputSuppressionService,
            mutationService,
            placementResolver,
            surfaceTargetService,
            surfacePlacementService,
            surfaceAttachmentService);
        _edgeGlowRenderer               = edgeGlowRenderer;
        _windowBackdropRenderer         = windowBackdropRenderer;
        _uiSharedService                = uiSharedService;
        _titleBarIndicatorService       = new EditorTitleBarIndicatorService(
            new HousingFurnitureLimitIndicatorProvider(housingModePolicy));

        RespectCloseHotkey = true;
        ShowCloseButton = true;
        _historyCoordinator.ConnectSelectionHandlers(CaptureCurrentSelectionIds, ApplyHistorySelection);
        WindowBuilder.For(this)
            .SetSizeConstraints(new Vector2(930f, 695f), new Vector2(1200f, 760f))
            .AddTitleBarButton(FontAwesomeIcon.ArrowsAlt, "Toolbar Dock Position", () => _openToolbarDockPopupNextFrame = true)
            .Apply();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _historyCoordinator.DisconnectSelectionHandlers();
            DisposeObjectIpcTester();
            _gizmo.Dispose();
            (_renderer as IDisposable)?.Dispose();
            _edgeGlowRenderer.Dispose();
            _windowBackdropRenderer.Dispose();
        }

        base.Dispose(disposing);
    }

    public override void PreDraw()
    {
        base.PreDraw();
        _windowBodyBackgroundColor = EditorColors.WindowBg;
        _windowBackgroundColorScope?.Dispose();
        _windowBackgroundColorScope = ImRaii.PushColor(ImGuiCol.WindowBg, Vector4.Zero);
    }

    public override void PostDraw()
    {
        DrawTitleBarIndicators();

        _windowBackgroundColorScope?.Dispose();
        _windowBackgroundColorScope = null;

        base.PostDraw();
    }

    protected override void DrawInternal()
    {
        _titleBarWindowMetrics.UpdateFromCurrentWindow();
        _objectCatalog.EnsureWarmup();
        _furnitureStainService.EnsureWarmup();

        if (!TryResolveEditorWarmupData(out var catalog, out var warmupStatusText, out var warmupHasFailed))
        {
            DrawWindowBackgroundGlass();
            DrawEditorWarmupScreen(warmupStatusText, warmupHasFailed);
            return;
        }

        RefreshHistoryContext();
        NormalizeDraftKindForHousingMode();
        var activeObjects = _sceneView.GetObjectSnapshots();
        var objects = _sceneView.GetPlacedObjectSnapshots();
        var objectLookup = objects.ToDictionary(static entry => entry.Id);
        var activeObjectLookup = activeObjects.ToDictionary(static entry => entry.Id);
        var activeObjectIds = activeObjects
            .Select(static entry => entry.Id)
            .ToHashSet();
        var kindInfos = _objectKindService.GetKindInfos();
        var boundsSnapshots = _sceneView.GetObjectBoundsSnapshots();
        _placementEvaluations = _placementValidationService.Evaluate(objects, boundsSnapshots);
        var layouts = _layoutManager.GetLayouts();
        var defaultLayoutId = _layoutManager.GetDefaultLayoutId();
        var selectableObjectIds = objects
            .Where(static snapshot => !snapshot.Locked)
            .Select(static snapshot => snapshot.Id)
            .ToHashSet();
        HandleSelectionChanged(_editorSelection.TryPrune(selectableObjectIds));

        ResolveEditorSelection(objectLookup, activeObjectLookup, out var selectedObjects, out var activeSelectedObjects, out var selected, out var selectedActive);

        if (_selectedLayoutId.HasValue && layouts.All(entry => entry.Id != _selectedLayoutId.Value))
        {
            _selectedLayoutId = null;
        }

        HandleObjectSelectionInput(activeSelectedObjects, boundsSnapshots);

        ResolveEditorSelection(objectLookup, activeObjectLookup, out selectedObjects, out activeSelectedObjects, out selected, out selectedActive);
        var gizmoSelected = activeSelectedObjects.Count > 0
            ? activeSelectedObjects[^1]
            : null;

        _gizmo.NormalizeMode(activeSelectedObjects);
        DrawWindowBackgroundGlass();
        DrawToolbarDockPopup();

        DrawToolbarLayout(
            objects,
            activeObjects,
            activeObjectIds,
            kindInfos,
            catalog,
            layouts,
            defaultLayoutId,
            gizmoSelected,
            activeSelectedObjects);
        _drawManager.BeginFrame();
        SubmitBoundsOverlay(boundsSnapshots);
        SubmitHousingPlacementOverlay(boundsSnapshots, _placementEvaluations);
        DrawCurrentWindowLayer(boundsSnapshots, _placementEvaluations);
        _gizmo.Draw(activeSelectedObjects, boundsSnapshots);
    }

    private void DrawToolbarLayout(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<ObjectSnapshot> activeObjects,
        IReadOnlySet<Guid> activeObjectIds,
        IReadOnlyList<ObjectKindInfo> kindInfos,
        ObjectCatalogData catalog,
        IReadOnlyList<ObjectLayoutSnapshot> layouts,
        Guid? defaultLayoutId,
        ObjectSnapshot? selected,
        IReadOnlyList<ObjectSnapshot> activeSelectedObjects)
    {
        switch (_toolbarDockPosition)
        {
            case ToolbarDockPosition.Top:
                DrawHorizontalToolbarLayout(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId, selected, activeSelectedObjects, toolbarOnTop: true);
                break;
            case ToolbarDockPosition.Bottom:
                DrawWorkspaceStrip();
                DrawHorizontalToolbarLayout(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId, selected, activeSelectedObjects, toolbarOnTop: false);
                break;
            case ToolbarDockPosition.Left:
                DrawVerticalToolbarLayout(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId, selected, activeSelectedObjects, toolbarOnLeft: true);
                break;
            case ToolbarDockPosition.Right:
                DrawVerticalToolbarLayout(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId, selected, activeSelectedObjects, toolbarOnLeft: false);
                break;
        }
    }

    private void DrawTitleBarIndicators()
    {
        _titleBarWindowMetrics.TryUpdateFromWindowName(WindowName);
        if (!_titleBarWindowMetrics.TryGet(out Vector2 windowPos, out Vector2 windowSize))
        {
            return;
        }

        IReadOnlyList<ObjectSnapshot> objects = _sceneView.GetPlacedObjectSnapshots();
        TitleBarIndicatorContext context = TitleBarIndicatorContext.Create(objects);
        IReadOnlyList<TitleBarIndicator> indicators = _titleBarIndicatorService.Build(context);
        TitleBarIndicatorRenderer.Draw(
            ImGui.GetForegroundDrawList(),
            windowPos,
            windowSize,
            WindowName ?? string.Empty,
            Flags,
            ShowCloseButton,
            AllowPinning,
            AllowClickthrough,
            TitleBarButtons,
            indicators);
    }

    private void DrawHorizontalToolbarLayout(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<ObjectSnapshot> activeObjects,
        IReadOnlySet<Guid> activeObjectIds,
        IReadOnlyList<ObjectKindInfo> kindInfos,
        ObjectCatalogData catalog,
        IReadOnlyList<ObjectLayoutSnapshot> layouts,
        Guid? defaultLayoutId,
        ObjectSnapshot? selected,
        IReadOnlyList<ObjectSnapshot> activeSelectedObjects,
        bool toolbarOnTop)
    {
        var toolbarHeight = ResolveHorizontalToolbarRowHeight();
        if (toolbarOnTop)
        {
            DrawDockedChildPanel(
                "##objectHorizontalToolbarTopPanel",
                new Vector2(0f, toolbarHeight),
                () => DrawHorizontalToolbarPanel(objects, selected, activeSelectedObjects));

            ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y * 0.5f));
            DrawWorkspaceStrip();
            DrawBody(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId);
        }
        else
        {
            var available = ImGui.GetContentRegionAvail();
            var separatorHeight = ResolveToolbarContentDividerHeight();
            var bodyHeight = MathF.Max(1f, available.Y - toolbarHeight - separatorHeight);
            DrawChildPanel(
                "##objectHorizontalToolbarBottomBodyPanel",
                new Vector2(0f, bodyHeight),
                false,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.AlwaysUseWindowPadding,
                () => DrawBody(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId));
            ImGui.SetCursorPosY(MathF.Max(0f, ImGui.GetCursorPosY() - ImGui.GetStyle().ItemSpacing.Y));
            DrawToolbarContentDivider();
            DrawDockedChildPanel(
                "##objectHorizontalToolbarBottomPanel",
                new Vector2(0f, toolbarHeight),
                () => DrawHorizontalToolbarPanel(objects, selected, activeSelectedObjects));
        }
    }

    private void DrawVerticalToolbarLayout(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<ObjectSnapshot> activeObjects,
        IReadOnlySet<Guid> activeObjectIds,
        IReadOnlyList<ObjectKindInfo> kindInfos,
        ObjectCatalogData catalog,
        IReadOnlyList<ObjectLayoutSnapshot> layouts,
        Guid? defaultLayoutId,
        ObjectSnapshot? selected,
        IReadOnlyList<ObjectSnapshot> activeSelectedObjects,
        bool toolbarOnLeft)
    {
        var layoutSize = ImGui.GetContentRegionAvail();
        using var table = ImRaii.Table(
            "##objectEditorToolbarDockLayout",
            2,
            ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoHostExtendY | ImGuiTableFlags.NoPadInnerX | ImGuiTableFlags.NoPadOuterX,
            layoutSize);
        if (!table)
        {
            return;
        }

        var toolbarSlotWidth = ResolveVerticalToolbarPanelSlotWidth();
        if (toolbarOnLeft)
        {
            ImGui.TableSetupColumn("Toolbar", ImGuiTableColumnFlags.WidthFixed, toolbarSlotWidth);
            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthStretch, 1f);
        }
        else
        {
            ImGui.TableSetupColumn("Content", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("Toolbar", ImGuiTableColumnFlags.WidthFixed, toolbarSlotWidth);
        }

        ImGui.TableNextRow();
        if (toolbarOnLeft)
        {
            ImGui.TableNextColumn();
            DrawVerticalToolbarPanel(objects, selected, activeSelectedObjects, alignToInnerEdge: false);
            ImGui.TableNextColumn();
            DrawVerticalDockedContent(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId);
        }
        else
        {
            ImGui.TableNextColumn();
            DrawVerticalDockedContent(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId);
            ImGui.TableNextColumn();
            DrawVerticalToolbarPanel(objects, selected, activeSelectedObjects, alignToInnerEdge: true);
        }
    }

    private void DrawVerticalDockedContent(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<ObjectSnapshot> activeObjects,
        IReadOnlySet<Guid> activeObjectIds,
        IReadOnlyList<ObjectKindInfo> kindInfos,
        ObjectCatalogData catalog,
        IReadOnlyList<ObjectLayoutSnapshot> layouts,
        Guid? defaultLayoutId)
    {
        DrawWorkspaceStrip();
        DrawBody(objects, activeObjects, activeObjectIds, kindInfos, catalog, layouts, defaultLayoutId);
    }

    private void DrawWorkspaceStrip()
    {
        DrawWorkspaceModeActions();
        DrawWorkspaceToolbarDivider();
    }

    private void DrawToolbarDockPopup()
    {
        if (_openToolbarDockPopupNextFrame)
        {
            var popupAnchor = ImGui.GetWindowPos() + new Vector2(ImGui.GetWindowSize().X - ImGui.GetStyle().WindowPadding.X, ImGui.GetFrameHeight());
            ImGui.SetNextWindowPos(popupAnchor, ImGuiCond.Always, new Vector2(1f, 0f));
            ImGui.OpenPopup(ToolbarDockPopupId);
            _openToolbarDockPopupNextFrame = false;
        }

        using var popup = ImRaii.Popup(ToolbarDockPopupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (!popup)
        {
            return;
        }

        var previousDockPosition = _toolbarDockPosition;
        DrawToolbarDockPad();
        if (_toolbarDockPosition != previousDockPosition)
        {
            ImGui.CloseCurrentPopup();
        }

    }

    private void DrawHorizontalToolbarPanel(IReadOnlyList<ObjectSnapshot> objects, ObjectSnapshot? selected, IReadOnlyList<ObjectSnapshot> activeSelectedObjects)
        => DrawToolbarPanelCore(objects, selected, activeSelectedObjects, vertical: false);

    private void DrawVerticalToolbarPanel(IReadOnlyList<ObjectSnapshot> objects, ObjectSnapshot? selected, IReadOnlyList<ObjectSnapshot> activeSelectedObjects, bool alignToInnerEdge)
    {
        var interiorSpacing = ResolveVerticalToolbarInteriorSpacing();
        using var interiorIndent = alignToInnerEdge
            ? ImRaii.PushIndent(interiorSpacing)
            : default;

        DrawToolbarPanelCore(objects, selected, activeSelectedObjects, vertical: true);
    }

    private void DrawToolbarPanelCore(IReadOnlyList<ObjectSnapshot> objects, ObjectSnapshot? selected, IReadOnlyList<ObjectSnapshot> activeSelectedObjects, bool vertical)
    {
        var countsByKind = BuildToolbarObjectCountsByKind(objects);

        DrawToolbarKindGroup(countsByKind, vertical);
        DrawToolbarGroupSeparator(vertical);
        DrawToolbarBoundsGroup(vertical);
        DrawToolbarGroupSeparator(vertical);
        DrawToolbarGizmoGroup(selected, activeSelectedObjects, vertical);
        DrawToolbarGroupSeparator(vertical);
        DrawToolbarHistoryGroup(vertical);
    }

    private void DrawToolbarKindGroup(IReadOnlyDictionary<ObjectKind, int> countsByKind, bool vertical)
    {
        DrawHeaderKindButton("##objectHeaderFurniture", FontAwesomeIcon.Home, "Furniture", countsByKind.GetValueOrDefault(ObjectKind.Furniture), DraftKind.Furniture);
        if (_housingModePolicy.GetState().IsHousingMode)
        {
            return;
        }

        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderKindButton("##objectHeaderLight", FontAwesomeIcon.Sun, "Light", countsByKind.GetValueOrDefault(ObjectKind.Light), DraftKind.Light);
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderKindButton("##objectHeaderVfx", FontAwesomeIcon.Magic, "VFX", countsByKind.GetValueOrDefault(ObjectKind.Vfx), DraftKind.Vfx);
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderKindButton("##objectHeaderBgObject", FontAwesomeIcon.Cube, "BgObject", countsByKind.GetValueOrDefault(ObjectKind.BgObject), DraftKind.BgObject);
    }

    private void NormalizeDraftKindForHousingMode()
    {
        if (_housingModePolicy.GetState().IsHousingMode && _draftKind != DraftKind.Furniture)
        {
            _draftKind = DraftKind.Furniture;
        }
    }

    private void DrawToolbarHistoryGroup(bool vertical)
    {
        var canUndo = _objectHistoryManager.UndoActionKind is not null;
        var canRedo = _objectHistoryManager.RedoActionKind is not null;
        var undoAccent = canUndo ? EditorColors.LightlessBlue : (Vector4?)null;
        var redoAccent = canRedo ? EditorColors.LightlessPurple : (Vector4?)null;

        using (ImRaii.Disabled(!canUndo))
        {
            DrawHeaderActionButton(
                "##objectHistoryUndo",
                FontAwesomeIcon.Undo,
                "Undo",
                "Undo",
                false,
                () => _ = TryUndoHistory(),
                undoAccent,
                useAccentFill: false,
                useNeutralHoverFill: true,
                hoverBorderColor: undoAccent,
                drawTooltip: () => DrawToolbarHistoryTooltip(undo: true, undoAccent ?? EditorColors.LightlessBlue));
        }

        if (!vertical)
        {
            ImGui.SameLine();
        }

        using (ImRaii.Disabled(!canRedo))
        {
            DrawHeaderActionButton(
                "##objectHistoryRedo",
                FontAwesomeIcon.Redo,
                "Redo",
                "Redo",
                false,
                () => _ = TryRedoHistory(),
                redoAccent,
                useAccentFill: false,
                useNeutralHoverFill: true,
                hoverBorderColor: redoAccent,
                drawTooltip: () => DrawToolbarHistoryTooltip(undo: false, redoAccent ?? EditorColors.LightlessPurple));
        }
    }

    private void DrawToolbarBoundsGroup(bool vertical)
    {
        DrawBoundsToolbarButton();
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderActionButton(
            "##objectBoundsSpace",
            GetBoundsSpaceToggleIcon(),
            GetBoundsSpaceToggleLabel(),
            "Toggle object space between world and local for bounds and gizmo transforms.",
            false,
            ToggleBoundsOverlaySpace,
            EditorColors.BoundsSpaceAccent(_gizmo.Settings.BoundsOverlaySpace));
    }

    private void DrawToolbarGizmoGroup(ObjectSnapshot? selected, IReadOnlyList<ObjectSnapshot> activeSelectedObjects, bool vertical)
    {
        var scaleEnabled = Gizmo.CanUseScaleGizmo(activeSelectedObjects);
        var scaleTooltip = ResolveScaleGizmoTooltip(selected, activeSelectedObjects);

        DrawHeaderGizmoModeButton(
            "##objectGizmoMove",
            FontAwesomeIcon.ArrowsAlt,
            "Move",
            "Toggle the movement gizmo.",
            GizmoTransformMode.Translation,
            selected,
            enabled: true);
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderGizmoModeButton(
            "##objectGizmoRotate",
            FontAwesomeIcon.SyncAlt,
            "Rotate",
            "Toggle the rotation gizmo.",
            GizmoTransformMode.Rotation,
            selected,
            enabled: true);
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawHeaderGizmoModeButton(
            "##objectGizmoScale",
            FontAwesomeIcon.CompressArrowsAlt,
            "Scale",
            scaleTooltip,
            GizmoTransformMode.Scale,
            selected,
            enabled: activeSelectedObjects.Count == 0 || scaleEnabled);
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawTransformSnapToolbarButton();
        if (!vertical)
        {
            ImGui.SameLine();
        }

        DrawSurfaceAlignToolbarButton();
    }

    private void DrawToolbarGroupSeparator(bool vertical)
    {
        if (vertical)
        {
            DrawVerticalToolbarGroupSeparator();
            return;
        }

        ImGui.SameLine();
        DrawHeaderVerticalSeparator(ResolveToolbarDockPadEdge());
        ImGui.SameLine();
    }

    private static string ResolveScaleGizmoTooltip(ObjectSnapshot? selected, IReadOnlyList<ObjectSnapshot> activeSelectedObjects)
        => activeSelectedObjects.Count > 1
            ? "Scale gizmo is only available for one selected bgobject or furniture object."
            : selected is not null && !Gizmo.CanUseScaleGizmo(selected)
                ? "Scale gizmo is not available for lights."
                : "Toggle the scale gizmo.";

    private static Dictionary<ObjectKind, int> BuildToolbarObjectCountsByKind(IReadOnlyList<ObjectSnapshot> objects)
    {
        var countsByKind = new Dictionary<ObjectKind, int>();
        foreach (var entry in objects)
        {
            countsByKind.TryGetValue(entry.Kind, out var count);
            countsByKind[entry.Kind] = count + 1;
        }

        return countsByKind;
    }

    private static Vector2 MeasureToolbarIcon(FontAwesomeIcon icon)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            return ImGui.CalcTextSize(icon.ToIconString());
        }
    }

    private static float ResolveToolbarDockPadEdge()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var iconSize = MeasureToolbarIcon(FontAwesomeIcon.Cube);
        var labelHeight = ImGui.GetTextLineHeight();
        var verticalGap = 5f * scale;
        var verticalPadding = 9f * scale;
        var minWidth = MathF.Max(iconSize.X + (16f * scale), labelHeight + (16f * scale));
        var contentHeight = iconSize.Y + verticalGap + labelHeight;
        return MathF.Max(
            60f * scale,
            MathF.Ceiling(MathF.Max(minWidth, contentHeight + (verticalPadding * 2f))));
    }

    private static float ResolveToolbarIconVerticalBias()
        => 2f * ImGuiHelpers.GlobalScale;

    private static float ResolveToolbarLabelVerticalBias()
        => 6f * ImGuiHelpers.GlobalScale;

    private static EdgeGlowStyle CreateSelectedKindButtonEdgeGlowStyle()
        => new EdgeGlowStyle
        {
            Mode = EdgeGlowMode.FullBorder,
            ColorVariant = EdgeGlowColorVariant.Colorful,
            Theme = EdgeGlowTheme.Dark,
            BorderInset = 0.35f,
            BorderWidth = 2.25f,
            Duration = 3.35f,
            Strength = 0.98f,
            Brightness = 1.25f,
            Saturation = 1.18f,
            HueRange = 16f,
            StrokeOpacity = 0.74f,
            InnerOpacity = 0.38f,
            BloomOpacity = 0.82f,
            InnerShadowAlpha = 0.08f,
            RenderScale = 1f,
            FullBorderInnerReachScale = 1.65f,
            FullBorderSweepScale = 0.58f,
            ClipToRect = true,
            ClipPadding = 12f,
        };

    private void DrawHeaderKindButton(string id, FontAwesomeIcon icon, string label, int count, DraftKind kind)
    {
        var buttonEdge = ResolveToolbarDockPadEdge();
        var buttonSize = new Vector2(buttonEdge, buttonEdge);
        var selected = _draftKind == kind;
        var accentColor = EditorColors.LightlessPurple;
        var drawColor = selected ? accentColor : EditorColors.Text;
        var neutralButtonColor = ImGui.GetColorU32(ImGuiCol.Button);
        var iconSize = MeasureToolbarIcon(icon);
        var labelSize = ImGui.CalcTextSize(label);
        var contentHeight = iconSize.Y + (5f * ImGuiHelpers.GlobalScale) + labelSize.Y;

        using var hoveredButton = ImRaii.PushColor(ImGuiCol.ButtonHovered, neutralButtonColor);
        using var activeButton = ImRaii.PushColor(ImGuiCol.ButtonActive, neutralButtonColor);

        if (ImGui.Button(id, buttonSize))
        {
            _draftKind = kind;
            selected = true;
        }

        if (selected)
        {
            _edgeGlowRenderer.DrawAroundLastItem(
                CreateSelectedKindButtonEdgeGlowStyle());
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var centerX = (min.X + max.X) * 0.5f;
        var drawList = ImGui.GetWindowDrawList();
        var iconText = icon.ToIconString();
        var itemHovered = ImGui.IsItemHovered();
        var itemActive = ImGui.IsItemActive();
        var contentStartY = min.Y + ((buttonEdge - contentHeight) * 0.5f);

        if (selected)
        {
            var borderColor = accentColor with
            {
                W = itemActive ? 1f : itemHovered ? 0.95f : 0.82f,
            };
            var borderThickness = MathF.Max(1.25f * ImGuiHelpers.GlobalScale, 1f);
            var borderInset = MathF.Max(borderThickness * 0.5f, 0.5f);
            var borderOffset = new Vector2(borderInset, borderInset);
            drawList.AddRect(
                min + borderOffset,
                max - borderOffset,
                ImGui.GetColorU32(borderColor),
                ImGui.GetStyle().FrameRounding,
                ImDrawFlags.None,
                borderThickness);
        }

        drawList.AddText(
            new Vector2(centerX - (labelSize.X * 0.5f), contentStartY + iconSize.Y + (5f * ImGuiHelpers.GlobalScale) + ResolveToolbarLabelVerticalBias()),
            ImGui.GetColorU32(drawColor),
            label);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            drawList.AddText(
                new Vector2(centerX - (iconSize.X * 0.5f), contentStartY + ResolveToolbarIconVerticalBias()),
                ImGui.GetColorU32(drawColor),
                iconText);
        }

        if (itemHovered)
        {
            var countLabel = count == 1 ? "1 placed" : $"{count} placed";
            ImGui.SetTooltip($"{label}\n{countLabel}");
        }
    }

    private void DrawBody(
        IReadOnlyList<ObjectSnapshot> objects,
        IReadOnlyList<ObjectSnapshot> activeObjects,
        IReadOnlySet<Guid> activeObjectIds,
        IReadOnlyList<ObjectKindInfo> kindInfos,
        ObjectCatalogData catalog,
        IReadOnlyList<ObjectLayoutSnapshot> layouts,
        Guid? defaultLayoutId)
    {
        if (_workspaceMode == WorkspaceMode.History)
        {
            DrawHistoryWorkspace();
            return;
        }

        if (_workspaceMode == WorkspaceMode.Collections)
        {
            DrawCollectionsWorkspace();
            return;
        }

        if (_workspaceMode == WorkspaceMode.Settings)
        {
            DrawSettingsWorkspace();
            return;
        }

        if (_workspaceMode == WorkspaceMode.Debug)
        {
            DrawDebugWorkspace();
            return;
        }

        var bodySize = ImGui.GetContentRegionAvail();
        using var table = ImRaii.Table("##objectEditorBody", 2, ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.NoHostExtendY, bodySize);
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Primary", ImGuiTableColumnFlags.WidthStretch, 1f);
        ImGui.TableSetupColumn("Secondary", ImGuiTableColumnFlags.WidthStretch, 1f);

        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        switch (_workspaceMode)
        {
            case WorkspaceMode.CatalogCreate:
                DrawChildPanel("##objectCatalogPanel", Vector2.Zero, true, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse, () => DrawCatalogPanel(catalog), transparentBackground: false);
                break;
            case WorkspaceMode.PlacedInspector:
                DrawChildPanel("##objectListPanel", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse, () => DrawObjectListPanel(objects, activeObjectIds));
                break;
            case WorkspaceMode.LayoutManager:
                DrawChildPanel("##objectLayoutListPanel", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse, () => DrawLayoutListPanel(layouts, defaultLayoutId));
                break;
        }

        ImGui.TableNextColumn();
        switch (_workspaceMode)
        {
            case WorkspaceMode.CatalogCreate:
                DrawChildPanel("##objectCreatePanel", Vector2.Zero, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse, () => DrawCreatePanel(kindInfos));
                break;
            case WorkspaceMode.PlacedInspector:
                DrawInspectorPanel(objects, activeObjectIds);
                break;
            case WorkspaceMode.LayoutManager:
                DrawLayoutInspectorPanel(objects, activeObjects, layouts, defaultLayoutId);
                break;
        }
    }

    private static void DrawChildPanel(string id, Vector2 size, bool border, ImGuiWindowFlags flags, Action draw, bool transparentBackground = true)
    {
        using var childBg = transparentBackground
            ? ImRaii.PushColor(ImGuiCol.ChildBg, Vector4.Zero)
            : default;
        var childFlags = transparentBackground
            ? flags | ImGuiWindowFlags.NoBackground
            : flags;
        using var child = ImRaii.Child(id, size, border, childFlags);
        if (child)
        {
            draw();
        }
    }

    private void DrawDockedChildPanel(string id, Vector2 size, Action draw)
    {
        var style = ImGui.GetStyle();
        using var zeroParentSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(style.ItemSpacing.X, 0f));
        using var zeroVerticalPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(style.WindowPadding.X, 0f));

        using var child = ImRaii.Child(id, size, false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
        if (child)
        {
            using var restoreInnerSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, style.ItemSpacing);
            draw();
        }
    }

    private bool TryGetWindowBodyRect(out Vector2 backgroundMin, out Vector2 backgroundMax, out float rounding, out ImDrawFlags roundingFlags)
    {
        var style = ImGui.GetStyle();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var contentMin = ImGui.GetWindowContentRegionMin();
        var titleBarHeight = MathF.Max(0f, contentMin.Y - style.WindowPadding.Y);
        backgroundMin = new Vector2(windowPos.X, windowPos.Y + titleBarHeight);
        backgroundMax = windowPos + windowSize;
        var backgroundSize = backgroundMax - backgroundMin;
        if (backgroundSize.X < 4f || backgroundSize.Y < 4f)
        {
            rounding = 0f;
            roundingFlags = ImDrawFlags.RoundCornersNone;
            return false;
        }

        rounding = MathF.Max(0f, style.WindowRounding);
        roundingFlags = titleBarHeight > 0f
            ? ImDrawFlags.RoundCornersBottom
            : ImDrawFlags.RoundCornersAll;
        return true;
    }

    private static GlassEffect.Style CreateWindowBodyGlassStyle(Vector4 backgroundColor)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var windowTint = EditorColors.WithAlpha(backgroundColor, 1f);
        var blurBase = EditorColors.Color(0.45f, 0.45f, 0.45f, 1f);
        var blurTint = Vector4.Lerp(blurBase, windowTint, 0.30f);
        var edgeBase = Vector4.Lerp(blurTint, EditorColors.LightlessBlue, 0.08f);
        return new GlassEffect.Style
        {
            TintColor = new Vector4(blurTint.X, blurTint.Y, blurTint.Z, 0.94f),
            EdgeColor = new Vector4(edgeBase.X, edgeBase.Y, edgeBase.Z, 0.30f),
            BlurMix = 0.94f,
            DistortionStrength = 16f * scale,
            HighlightStrength = 0.34f,
            FrostStrength = 0.18f,
            NoiseAmount = 0.0035f,
            ShadowStrength = 0.26f,
            EdgeBand = 34f * scale,
            ChromaticAberration = 4.8f * scale,
        };
    }

    private void DrawWindowBackgroundGlass()
    {
        if (!TryGetWindowBodyRect(out var backgroundMin, out var backgroundMax, out var rounding, out var roundingFlags))
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();

        drawList.PushClipRect(backgroundMin, backgroundMax, false);
        try
        {
            if (IsWindowBackgroundBlurActive())
            {
                _windowBackdropRenderer.GetEffect<GlassEffect>().DrawRegion(
                    drawList,
                    backgroundMin,
                    backgroundMax,
                    rounding,
                    CreateWindowBodyGlassStyle(_windowBodyBackgroundColor),
                    roundingFlags);
            }
            else
            {
                drawList.AddRectFilled(
                    backgroundMin,
                    backgroundMax,
                    ImGui.GetColorU32(_windowBodyBackgroundColor),
                    rounding,
                    roundingFlags);
            }
        }
        finally
        {
            drawList.PopClipRect();
        }
    }

    private static bool IsWindowBackgroundBlurActive()
    {
        var currentViewport = ImGui.GetWindowViewport();
        var mainViewport = ImGui.GetMainViewport();
        return !currentViewport.IsNull
            && !mainViewport.IsNull
            && currentViewport.ID == mainViewport.ID;
    }

    private bool DrawDuplicateSelectedButton()
    {
        var selectedExists = _editorSelection.HasSelection;

        using (ImRaii.Disabled(!selectedExists))
        {
            if (DrawIconButton("objectDuplicate", FontAwesomeIcon.Copy, "Duplicate Selected"))
            {
                var selectedSnapshots = ResolveSelectedCurrentObjects();
                if (selectedSnapshots.Count > 0 && TryDuplicateSelectedObjects(selectedSnapshots))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool DrawExportSelectedButton(ObjectSnapshot? selected)
    {
        using (ImRaii.Disabled(selected is null))
        {
            if (DrawIconButton("objectExportClipboard", FontAwesomeIcon.Clipboard, "Export Selected To Clipboard") && selected is not null)
            {
                ImGui.SetClipboardText(JsonSerializer.Serialize(ObjectSnapshotUtility.CreateClipboardExportSnapshot(selected), JsonOptions));
                return true;
            }
        }

        return false;
    }

    private bool DrawImportClipboardButton()
    {
        if (!DrawAccentIconButton("objectImportClipboard", FontAwesomeIcon.FileImport, "Import Object From Clipboard", EditorColors.LightlessBlue))
        {
            return false;
        }

        var clipboardText = ImGui.GetClipboardText();
        if (string.IsNullOrWhiteSpace(clipboardText))
        {
            return false;
        }

        ObjectSnapshot? importedSnapshot;
        try
        {
            importedSnapshot = JsonSerializer.Deserialize<ObjectSnapshot>(clipboardText, JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (importedSnapshot is null)
        {
            return false;
        }

        return TryImportObjectSnapshotWithHistory(importedSnapshot);
    }

    private bool DrawMoveSelectedToPlayerButton(bool selectedActive)
    {
        var selectedId = _editorSelection.PrimaryObjectId;
        var selectedExists = selectedId.HasValue;

        using (ImRaii.Disabled(!selectedExists || !selectedActive))
        {
            if (DrawIconButton("objectMoveToPlayer", FontAwesomeIcon.Running, "Move To Player"))
            {
                if (selectedId.HasValue && selectedActive)
                {
                    return TryMoveObjectToPlayerWithHistory(selectedId.Value);
                }
            }
        }

        return false;
    }

    private bool DrawToggleLockSelectedButton()
    {
        var selectedExists = _editorSelection.HasSelection;

        using (ImRaii.Disabled(!selectedExists))
        {
            var selectedSnapshots = selectedExists
                ? ResolveSelectedCurrentObjects()
                : [];
            var allLocked = selectedSnapshots.Count > 0 && selectedSnapshots.All(static snapshot => snapshot.Locked);
            var icon = allLocked ? FontAwesomeIcon.Unlock : FontAwesomeIcon.Lock;
            var tooltip = allLocked ? "Unlock Selected" : "Lock Selected";

            if (DrawIconButton("objectToggleSelectedLock", icon, tooltip))
            {
                var targetSnapshots = selectedSnapshots
                    .Where(snapshot => snapshot.Locked != !allLocked)
                    .ToList();
                if (targetSnapshots.Count > 0)
                {
                    return TryApplySelectedSnapshotUpdateWithHistory(
                        ObjectHistoryKind.Organization,
                        allLocked ? "Unlock Objects" : "Lock Objects",
                        targetSnapshots,
                        snapshot => snapshot with { Locked = !allLocked });
                }
            }
        }

        return false;
    }

    private bool DrawRemoveSelectedButton()
    {
        var selectedExists = _editorSelection.HasSelection;

        using (ImRaii.Disabled(!selectedExists))
        {
            if (DrawIconButton("objectRemoveSelected", FontAwesomeIcon.Trash, "Remove Selected"))
            {
                var selectedSnapshots = ResolveSelectedCurrentObjects();
                if (selectedSnapshots.Count > 0 && TryRemoveSelectedObjects(selectedSnapshots))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool DrawClearAllButton(bool hasPersistedObjects)
    {
        using (ImRaii.Disabled(!hasPersistedObjects))
        {
            if (DrawAccentIconButton("objectClearAll", FontAwesomeIcon.Ban, "Clear All Placed Objects", EditorColors.DimRed))
            {
                return TryClearPlacedObjectsWithHistory();
            }
        }

        return false;
    }

    private void DrawWorkspaceModeActions()
    {
        Span<float> widths = stackalloc float[WorkspaceModeActions.Length];
        ResolveWorkspaceModeActionWidths(WorkspaceModeActions, widths, ImGui.GetContentRegionAvail().X);

        for (var actionIndex = 0; actionIndex < WorkspaceModeActions.Length; actionIndex++)
        {
            var action = WorkspaceModeActions[actionIndex];
            if (actionIndex > 0)
            {
                ImGui.SameLine();
            }

            if (!DrawIconTextButton(action.Id, action.Icon, action.Label, widths[actionIndex], _workspaceMode == action.Mode))
            {
                continue;
            }

            _workspaceMode = action.Mode;
            if (action.FocusCurrentHistoryEntry)
            {
                _focusCurrentHistoryEntry = true;
            }
        }
    }

    private void DrawHeaderActionButton(
        string id,
        FontAwesomeIcon icon,
        string label,
        string tooltip,
        bool selected,
        Action onClick,
        Vector4? accentColor = null,
        bool useAccentFill = true,
        bool useNeutralHoverFill = false,
        Vector4? hoverBorderColor = null,
        Action<ImDrawListPtr, Vector2, Vector2, bool, bool>? drawBackground = null,
        Action? drawTooltip = null)
    {
        var buttonEdge = ResolveToolbarDockPadEdge();
        var buttonSize = new Vector2(buttonEdge, buttonEdge);
        var drawColor = accentColor ?? EditorColors.Text;
        var neutralButtonColor = ImGui.GetColorU32(ImGuiCol.Button);
        var iconSize = MeasureToolbarIcon(icon);
        var labelSize = ImGui.CalcTextSize(label);
        var contentHeight = iconSize.Y + (5f * ImGuiHelpers.GlobalScale) + labelSize.Y;

        using var selectedButton = selected
            ? ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive))
            : default;
        using var hoveredButton = accentColor.HasValue && useAccentFill
            ? ImRaii.PushColor(ImGuiCol.ButtonHovered, accentColor.Value with { W = 0.25f })
            : useNeutralHoverFill
                ? ImRaii.PushColor(ImGuiCol.ButtonHovered, neutralButtonColor)
            : default;
        using var activeButton = accentColor.HasValue && useAccentFill
            ? ImRaii.PushColor(ImGuiCol.ButtonActive, accentColor.Value with { W = 0.35f })
            : useNeutralHoverFill
                ? ImRaii.PushColor(ImGuiCol.ButtonActive, neutralButtonColor)
            : default;

        if (ImGui.Button(id, buttonSize))
        {
            onClick();
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var centerX = (min.X + max.X) * 0.5f;
        var drawList = ImGui.GetWindowDrawList();
        var iconText = icon.ToIconString();
        var itemHovered = ImGui.IsItemHovered();
        var itemActive = ImGui.IsItemActive();
        var contentStartY = min.Y + ((buttonEdge - contentHeight) * 0.5f);

        drawBackground?.Invoke(drawList, min, max, itemHovered, itemActive);

        var borderAccentColor = accentColor ?? (itemHovered ? hoverBorderColor : null);
        if (borderAccentColor.HasValue)
        {
            var borderColor = borderAccentColor.Value with
            {
                W = itemActive ? 1f : itemHovered ? 0.95f : 0.82f,
            };
            var borderThickness = MathF.Max(1.25f * ImGuiHelpers.GlobalScale, 1f);
            var borderInset = MathF.Max(borderThickness * 0.5f, 0.5f);
            var borderOffset = new Vector2(borderInset, borderInset);
            drawList.AddRect(
                min + borderOffset,
                max - borderOffset,
                ImGui.GetColorU32(borderColor),
                ImGui.GetStyle().FrameRounding,
                ImDrawFlags.None,
                borderThickness);
        }

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            drawList.AddText(
                new Vector2(centerX - (iconSize.X * 0.5f), contentStartY + ResolveToolbarIconVerticalBias()),
                ImGui.GetColorU32(drawColor),
                iconText);
        }

        drawList.AddText(
            new Vector2(centerX - (labelSize.X * 0.5f), contentStartY + iconSize.Y + (5f * ImGuiHelpers.GlobalScale) + ResolveToolbarLabelVerticalBias()),
            ImGui.GetColorU32(drawColor),
            label);

        if (itemHovered)
        {
            if (drawTooltip is not null)
            {
                drawTooltip();
            }
            else if (!string.IsNullOrWhiteSpace(tooltip))
            {
                ImGui.SetTooltip(tooltip);
            }
        }
    }

    private static void DrawHeaderVerticalSeparator(float height)
    {
        var separatorWidth = 10f * ImGuiHelpers.GlobalScale;
        var topInset = 6f * ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var x = start.X + (separatorWidth * 0.5f);
        drawList.AddLine(
            new Vector2(x, start.Y + topInset),
            new Vector2(x, start.Y + height - topInset),
            ImGui.GetColorU32(ImGuiCol.Separator));
        ImGui.Dummy(new Vector2(separatorWidth, height));
    }

    private void DrawToolbarContentDivider()
    {
        var style = ImGui.GetStyle();
        var dividerHeight = ResolveToolbarContentDividerHeight();
        using var zeroParentSpacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(style.ItemSpacing.X, 0f));
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var width = MathF.Max(0f, ImGui.GetContentRegionAvail().X);
        var thickness = ResolveDividerThickness();
        var spacing = style.ItemSpacing.Y;
        var color = ImGui.GetColorU32(ImGuiCol.Separator);
        var lineCenterY = start.Y + spacing + (thickness * 0.5f);

        drawList.AddLine(
            new Vector2(start.X, lineCenterY),
            new Vector2(start.X + width, lineCenterY),
            color,
            thickness);
        ImGui.Dummy(new Vector2(0f, dividerHeight));
    }

    private void DrawWorkspaceToolbarDivider()
    {
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var width = MathF.Max(0f, ImGui.GetContentRegionAvail().X);
        var thickness = ResolveDividerThickness();
        var color = ImGui.GetColorU32(ImGuiCol.Separator);
        var lineCenterY = start.Y + (thickness * 0.5f);

        drawList.AddLine(
            new Vector2(start.X, lineCenterY),
            new Vector2(start.X + width, lineCenterY),
            color,
            thickness);
        ImGui.Dummy(new Vector2(0f, ResolveWorkspaceToolbarDividerHeight()));
    }

    private void DrawVerticalToolbarGroupSeparator()
    {
        var separatorHeight = 10f * ImGuiHelpers.GlobalScale;
        var drawList = ImGui.GetWindowDrawList();
        var start = ImGui.GetCursorScreenPos();
        var width = MathF.Min(60f * ImGuiHelpers.GlobalScale, MathF.Max(0f, ImGui.GetContentRegionAvail().X));
        var color = ImGui.GetColorU32(ImGuiCol.Separator);
        var thickness = ResolveDividerThickness();
        var y = start.Y + (separatorHeight * 0.5f);
        drawList.AddLine(
            new Vector2(start.X, y),
            new Vector2(start.X + width, y),
            color,
            thickness);
        ImGui.Dummy(new Vector2(0f, separatorHeight));
    }

    private void DrawToolbarDockPad()
    {
        var buttonEdge = ResolveToolbarDockPadEdge();
        var tileSize = new Vector2(buttonEdge, buttonEdge);
        var miniEdge = MathF.Max(16f * ImGuiHelpers.GlobalScale, buttonEdge * 0.28f);
        var miniSize = new Vector2(miniEdge, miniEdge);
        var spacing = MathF.Max(3f * ImGuiHelpers.GlobalScale, 2f);
        var center = ((buttonEdge - miniEdge) * 0.5f);
        var endCursorPos = ImGui.GetCursorPos() + tileSize;

        using (ImRaii.Group())
        {
            var origin = ImGui.GetCursorPos();
            var originScreen = ImGui.GetCursorScreenPos();
            ImGui.Dummy(tileSize);

            DrawToolbarDockPadButton("##objectToolbarDockUp", FontAwesomeIcon.ArrowUp, new Vector2(origin.X + center, origin.Y), miniSize, ToolbarDockPosition.Top, "Dock toolbar to the top");
            DrawToolbarDockPadButton("##objectToolbarDockLeft", FontAwesomeIcon.ArrowLeft, new Vector2(origin.X, origin.Y + center), miniSize, ToolbarDockPosition.Left, "Dock toolbar to the left");
            DrawToolbarDockPadButton("##objectToolbarDockRight", FontAwesomeIcon.ArrowRight, new Vector2(origin.X + buttonEdge - miniEdge, origin.Y + center), miniSize, ToolbarDockPosition.Right, "Dock toolbar to the right");
            DrawToolbarDockPadButton("##objectToolbarDockDown", FontAwesomeIcon.ArrowDown, new Vector2(origin.X + center, origin.Y + buttonEdge - miniEdge), miniSize, ToolbarDockPosition.Bottom, "Dock toolbar to the bottom");

            var drawList = ImGui.GetWindowDrawList();
            var centerPoint = originScreen + new Vector2(center + (miniEdge * 0.5f), center + (miniEdge * 0.5f));
            var lineColor = EditorColors.WithAlpha(EditorColors.LightlessPurple, 0.45f);
            var lineThickness = MathF.Max(1f * ImGuiHelpers.GlobalScale, 1f);
            drawList.AddLine(
                new Vector2(centerPoint.X, centerPoint.Y - ((miniEdge * 0.5f) + spacing)),
                new Vector2(centerPoint.X, centerPoint.Y + ((miniEdge * 0.5f) + spacing)),
                ImGui.GetColorU32(lineColor),
                lineThickness);
            drawList.AddLine(
                new Vector2(centerPoint.X - ((miniEdge * 0.5f) + spacing), centerPoint.Y),
                new Vector2(centerPoint.X + ((miniEdge * 0.5f) + spacing), centerPoint.Y),
                ImGui.GetColorU32(lineColor),
                lineThickness);

            ImGui.SetCursorPos(endCursorPos);
        }
    }

    private void DrawToolbarDockPadButton(
        string id,
        FontAwesomeIcon icon,
        Vector2 cursorPos,
        Vector2 size,
        ToolbarDockPosition dockPosition,
        string tooltip)
    {
        ImGui.SetCursorPos(cursorPos);

        var selected = _toolbarDockPosition == dockPosition;
        var accentColor = EditorColors.LightlessPurple;
        using var button = selected
            ? ImRaii.PushColor(ImGuiCol.Button, accentColor with { W = 0.24f })
            : default;
        using var hovered = ImRaii.PushColor(ImGuiCol.ButtonHovered, accentColor with { W = selected ? 0.30f : 0.18f });
        using var active = ImRaii.PushColor(ImGuiCol.ButtonActive, accentColor with { W = 0.36f });
        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 5f * ImGuiHelpers.GlobalScale);

        if (ImGui.Button(id, size))
        {
            _toolbarDockPosition = dockPosition;
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var iconText = icon.ToIconString();
        var iconColor = selected ? accentColor : EditorColors.Text;
        var iconSize = MeasureToolbarIcon(icon);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            drawList.AddText(
                new Vector2(
                    min.X + ((size.X - iconSize.X) * 0.5f),
                    min.Y + ((size.Y - iconSize.Y) * 0.5f)),
                ImGui.GetColorU32(iconColor),
                iconText);
        }

        if (selected || ImGui.IsItemHovered())
        {
            var borderColor = accentColor with { W = selected ? 0.95f : 0.75f };
            drawList.AddRect(
                min,
                max,
                ImGui.GetColorU32(borderColor),
                5f * ImGuiHelpers.GlobalScale,
                ImDrawFlags.None,
                MathF.Max(1f * ImGuiHelpers.GlobalScale, 1f));
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(tooltip);
        }
    }

    private float ResolveVerticalToolbarPanelSlotWidth()
        => ResolveToolbarDockPadEdge() + ResolveVerticalToolbarInteriorSpacing();

    private static float ResolveVerticalToolbarInteriorSpacing()
        => ImGui.GetStyle().ItemSpacing.X;

    private static float ResolveHorizontalToolbarRowHeight()
        => ResolveToolbarDockPadEdge();

    private static float ResolveDividerThickness()
        => MathF.Max(1f, ImGui.GetStyle().FrameBorderSize + 1f);

    private static float ResolveToolbarContentDividerHeight()
        => ResolveDividerThickness() + (ImGui.GetStyle().ItemSpacing.Y * 2f);

    private static float ResolveWorkspaceToolbarDividerHeight()
        => ResolveDividerThickness() + ImGui.GetStyle().ItemSpacing.Y;

    private FontAwesomeIcon GetBoundsSpaceToggleIcon()
        => _gizmo.Settings.BoundsOverlaySpace == BoundsOverlaySpace.World
            ? FontAwesomeIcon.Globe
            : FontAwesomeIcon.Cube;

    private string GetBoundsSpaceToggleLabel()
        => _gizmo.Settings.BoundsOverlaySpace == BoundsOverlaySpace.World
            ? "World"
            : "Local";

    private void ToggleBoundsOverlaySpace()
        => _gizmo.Settings.BoundsOverlaySpace = _gizmo.Settings.BoundsOverlaySpace == BoundsOverlaySpace.World
            ? BoundsOverlaySpace.Local
            : BoundsOverlaySpace.World;

    private void DrawHeaderGizmoModeButton(
        string id,
        FontAwesomeIcon icon,
        string label,
        string tooltip,
        GizmoTransformMode mode,
        ObjectSnapshot? selected,
        bool enabled)
    {
        var accentColor = GetGizmoModeAccentColor(mode);
        var isActive = _gizmo.Settings.Mode == mode;
        Vector4? buttonAccentColor = enabled && isActive ? accentColor : null;
        Vector4? buttonHoverBorderColor = enabled ? accentColor : null;

        using (ImRaii.Disabled(!enabled))
        {
            DrawHeaderActionButton(
                id,
                icon,
                label,
                selected is null
                    ? $"{tooltip}\nSelect a placed object to use the gizmo"
                    : tooltip,
                false,
                () => ToggleGizmoMode(mode),
                buttonAccentColor,
                useAccentFill: false,
                useNeutralHoverFill: true,
                hoverBorderColor: buttonHoverBorderColor);
        }
    }

    private static Vector4 GetGizmoModeAccentColor(GizmoTransformMode mode)
        => EditorColors.TransformModeAccent(mode);

    private void ToggleGizmoMode(GizmoTransformMode mode)
        => _gizmo.Settings.Mode = _gizmo.Settings.Mode == mode
            ? GizmoTransformMode.None
            : mode;

    private readonly record struct IconTextButtonMetrics(float Width, float MinimumWidth, Vector2 IconSize, float Spacing);

    private static void ResolveWorkspaceModeActionWidths(ReadOnlySpan<WorkspaceModeAction> actions, Span<float> widths, float availableWidth)
    {
        if (actions.IsEmpty)
        {
            return;
        }

        var spacingWidth = ImGui.GetStyle().ItemSpacing.X * (actions.Length - 1);
        var rowWidth = MathF.Max(actions.Length, availableWidth - spacingWidth);
        Span<float> desiredWidths = stackalloc float[actions.Length];
        Span<float> minimumWidths = stackalloc float[actions.Length];
        var desiredTotal = 0f;
        var minimumTotal = 0f;

        for (var index = 0; index < actions.Length; index++)
        {
            var action = actions[index];
            var metrics = ResolveIconTextButtonMetrics(action.Icon, action.Label);
            desiredWidths[index] = metrics.Width;
            minimumWidths[index] = metrics.MinimumWidth;
            desiredTotal += metrics.Width;
            minimumTotal += metrics.MinimumWidth;
        }

        var extraWidth = desiredTotal <= rowWidth ? (rowWidth - desiredTotal) / actions.Length : 0f;
        var shrinkCapacity = desiredTotal - minimumTotal;
        var shrinkDeficit = desiredTotal - rowWidth;
        var evenWidth = rowWidth / actions.Length;
        var remainingWidth = rowWidth;

        for (var index = 0; index < actions.Length; index++)
        {
            if (index == actions.Length - 1)
            {
                widths[index] = MathF.Max(1f, remainingWidth);
                return;
            }

            var width = minimumTotal >= rowWidth
                ? evenWidth
                : desiredTotal <= rowWidth
                    ? desiredWidths[index] + extraWidth
                    : MathF.Max(minimumWidths[index], desiredWidths[index] - (shrinkDeficit * ((desiredWidths[index] - minimumWidths[index]) / shrinkCapacity)));
            widths[index] = MathF.Max(1f, width);
            remainingWidth -= widths[index];
        }
    }

    private static IconTextButtonMetrics ResolveIconTextButtonMetrics(FontAwesomeIcon icon, string text)
    {
        var iconText = icon.ToIconString();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            iconSize = ImGui.CalcTextSize(iconText);
        }

        var labelSize = ImGui.CalcTextSize(text);
        var spacing = 6f * ImGuiHelpers.GlobalScale;
        var horizontalPadding = (ImGui.GetStyle().FramePadding.X * 2f) + (18f * ImGuiHelpers.GlobalScale);
        return new IconTextButtonMetrics(
            iconSize.X + labelSize.X + spacing + horizontalPadding,
            iconSize.X + horizontalPadding,
            iconSize,
            spacing);
    }

    private static bool DrawIconTextButton(string id, FontAwesomeIcon icon, string text, float width, bool selected = false)
    {
        var buttonSize = new Vector2(MathF.Max(1f, width), 0f);
        using var selectedButton = selected
            ? ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive))
            : default;

        var clicked = ImGui.Button(id, buttonSize);

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var iconText = icon.ToIconString();
        var metrics = ResolveIconTextButtonMetrics(icon, text);
        var label = ResolveIconTextButtonLabel(text, metrics, max.X - min.X);
        var labelSize = string.IsNullOrEmpty(label) ? Vector2.Zero : ImGui.CalcTextSize(label);
        var totalWidth = metrics.IconSize.X + (string.IsNullOrEmpty(label) ? 0f : metrics.Spacing + labelSize.X);
        var startX = min.X + MathF.Max(0f, ((max.X - min.X) - totalWidth) * 0.5f);
        var iconY = min.Y + ((max.Y - min.Y - metrics.IconSize.Y) * 0.5f);
        var labelY = min.Y + ((max.Y - min.Y - labelSize.Y) * 0.5f);

        drawList.PushClipRect(min, max, true);

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            drawList.AddText(
                new Vector2(startX, iconY),
                ImGui.GetColorU32(ImGuiCol.Text),
                iconText);
        }

        if (!string.IsNullOrEmpty(label))
        {
            drawList.AddText(
                new Vector2(startX + metrics.IconSize.X + metrics.Spacing, labelY),
                ImGui.GetColorU32(ImGuiCol.Text),
                label);
        }

        drawList.PopClipRect();

        return clicked;
    }

    private static string ResolveIconTextButtonLabel(string text, IconTextButtonMetrics metrics, float buttonWidth)
    {
        var reservedWidth = metrics.MinimumWidth + metrics.Spacing;
        var availableTextWidth = buttonWidth - reservedWidth;
        return availableTextWidth <= 0f || ImGui.CalcTextSize("...").X > availableTextWidth
            ? string.Empty
            : ClipTextToWidth(text, availableTextWidth);
    }

    private readonly record struct SquareIconButtonMetrics(float Edge, Vector2 IconSize);

    private static SquareIconButtonMetrics ResolveSquareIconButtonMetrics(string iconText)
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            var iconSize = ImGui.CalcTextSize(iconText);
            var edge = MathF.Max(
                28f * ImGuiHelpers.GlobalScale,
                MathF.Ceiling(MathF.Max(iconSize.X, iconSize.Y) + (12f * ImGuiHelpers.GlobalScale)));
            return new SquareIconButtonMetrics(edge, iconSize);
        }
    }

    private static Vector2 ResolveCenteredSquareIconPosition(string iconText, Vector2 min, Vector2 size)
    {
        if (TryResolveCenteredGlyphPosition(iconText, min, size, out var glyphPosition))
        {
            return glyphPosition;
        }

        var metrics = ResolveSquareIconButtonMetrics(iconText);
        return new Vector2(
            MathF.Round(min.X + ((size.X - metrics.IconSize.X) * 0.5f)),
            MathF.Round(min.Y + ((size.Y - metrics.IconSize.Y) * 0.5f)));
    }

    private static unsafe bool TryResolveCenteredGlyphPosition(string iconText, Vector2 min, Vector2 size, out Vector2 position)
    {
        position = Vector2.Zero;
        if (string.IsNullOrEmpty(iconText))
        {
            return false;
        }

        ImFontGlyphPtr glyph = ImGui.GetFont().FindGlyphNoFallback((ushort)iconText[0]);
        if (glyph.IsNull)
        {
            return false;
        }

        var glyphWidth = glyph.X1 - glyph.X0;
        var glyphHeight = glyph.Y1 - glyph.Y0;
        position = new Vector2(
            MathF.Round(min.X + ((size.X - glyphWidth) * 0.5f) - glyph.X0),
            MathF.Round(min.Y + ((size.Y - glyphHeight) * 0.5f) - glyph.Y0));
        return true;
    }

    private static float ResolveMinimumCardTextWidth()
        => Scaled(40f);

    private static float Scaled(float value)
        => value * ImGuiHelpers.GlobalScale;

    private static Vector2 ScaledVector(float x, float y)
        => new(Scaled(x), Scaled(y));

    private static float Positive(float value)
        => MathF.Max(1f, value);

    private static float ResolveActionStripWidth(float actionEdge, int actionCount)
        => (actionEdge * actionCount) + (ImGui.GetStyle().ItemSpacing.X * MathF.Max(0, actionCount - 1));

    private static float ResolveRemainingRegionHeight(float minHeight = 1f, float bottomInset = 0f)
        => MathF.Max(minHeight, ImGui.GetContentRegionAvail().Y - bottomInset);

    private static float ResolveScrollableCardInnerHeight(float cardHeight, Vector2 padding, float contentStartY)
        => Positive(cardHeight - (padding.Y * 2f) - (ImGui.GetCursorPosY() - contentStartY) - ImGui.GetStyle().ItemSpacing.Y);

    private static Vector2 ResolveObjectListCardPadding()
        => ScaledVector(10f, 8f);

    private static float ResolveObjectListItemSpacingY()
        => Scaled(2f);

    private static float ResolveObjectListCardInnerHeight(Vector2 padding, float itemSpacingY)
        => Positive(ResolveRemainingRegionHeight(bottomInset: ImGui.GetStyle().ItemSpacing.Y) - (padding.Y * 2f) - (itemSpacingY * 2f));

    private static float ResolveObjectListEntryHeight()
        => MathF.Max(Scaled(52f), (ImGui.GetTextLineHeight() * 2f) + Scaled(20f));

    private static bool DrawIconButton(string id, FontAwesomeIcon icon, string tooltip, bool selected = false, float? edgeOverride = null)
    {
        var iconText = icon.ToIconString();
        var metrics = ResolveSquareIconButtonMetrics(iconText);
        var edge = edgeOverride ?? metrics.Edge;
        using var selectedButton = selected
            ? ImRaii.PushColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive))
            : default;

        bool clicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            clicked = ImGui.Button($"{iconText}##{id}", new Vector2(edge, edge));
        }

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(tooltip);
        }

        return clicked;
    }

    private static bool DrawAccentIconButton(string id, FontAwesomeIcon icon, string tooltip, Vector4 accentColor, float? edgeOverride = null)
    {
        var iconText = icon.ToIconString();
        var metrics = ResolveSquareIconButtonMetrics(iconText);
        var edge = edgeOverride ?? metrics.Edge;
        var size = new Vector2(edge, edge);
        var fill = EditorColors.ButtonDefault with { W = 0.88f };
        var hoverFill = accentColor with { W = 0.16f };
        var activeFill = accentColor with { W = 0.10f };
        var rounding = 6f * ImGuiHelpers.GlobalScale;

        using var button = ImRaii.PushColor(ImGuiCol.Button, fill);
        using var hovered = ImRaii.PushColor(ImGuiCol.ButtonHovered, hoverFill);
        using var active = ImRaii.PushColor(ImGuiCol.ButtonActive, activeFill);
        using var border = ImRaii.PushColor(ImGuiCol.Border, Vector4.Zero);
        using var text = ImRaii.PushColor(ImGuiCol.Text, accentColor);
        using var borderSize = ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 0f);
        using var frameRounding = ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, rounding);
        using var textAlign = ImRaii.PushStyle(ImGuiStyleVar.ButtonTextAlign, new Vector2(0.5f, 0.5f));

        bool clicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            clicked = ImGui.Button($"{iconText}##{id}", size);
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();

        drawList.AddRect(min, max, ImGui.GetColorU32(accentColor), rounding, ImDrawFlags.None, 1f * ImGuiHelpers.GlobalScale);

        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(tooltip);
        }

        return clicked;
    }

    private static void DrawPanelCard(string id, Vector4 background, Vector4 border, float rounding, Vector2 padding, Action content)
        => Components.EditorCard.DrawPanelCard(id, background, border, rounding, padding, content);

    private static void DrawPanelCard(string id, Vector4 background, Vector4 border, float rounding, Vector2 padding, float? minHeight, Action content)
        => Components.EditorCard.DrawPanelCard(id, background, border, rounding, padding, minHeight, content);

    private void CreateObject(ObjectKind kind, ObjectPlacementOverrides? overrides)
        => _ = TryCreateObjectWithHistory(ResolveCreateObjectHistoryTitle(kind), kind, overrides);

    private static string ResolveCreateObjectHistoryTitle(ObjectKind kind)
        => kind switch
        {
            ObjectKind.BgObject  => "Create BgObject",
            ObjectKind.Furniture => "Create Furniture",
            ObjectKind.Vfx       => "Create VFX",
            ObjectKind.Light     => "Create Light",
            _                    => "Create Object",
        };

    private void ResolveEditorSelection(
        IReadOnlyDictionary<Guid, ObjectSnapshot> objectLookup,
        IReadOnlyDictionary<Guid, ObjectSnapshot> activeObjectLookup,
        out IReadOnlyList<ObjectSnapshot> selectedObjects,
        out IReadOnlyList<ObjectSnapshot> activeSelectedObjects,
        out ObjectSnapshot? selectedObject,
        out bool selectedObjectActive)
    {
        selectedObjects = _editorSelection.ResolveSelectedObjects(objectLookup);
        activeSelectedObjects = _editorSelection.ResolveSelectedObjects(activeObjectLookup);

        selectedObject = _editorSelection.ResolvePrimarySelectedObject(activeObjectLookup)
            ?? _editorSelection.ResolvePrimarySelectedObject(objectLookup);
        selectedObjectActive = selectedObject is not null && activeObjectLookup.ContainsKey(selectedObject.Id);
    }

    private IReadOnlyList<ObjectSnapshot> ResolveSelectedCurrentObjects()
    {
        if (!_editorSelection.HasSelection)
        {
            return [];
        }

        var activeLookup = _sceneView.GetObjectSnapshots().ToDictionary(static entry => entry.Id);
        var placedLookup = _sceneView.GetPlacedObjectSnapshots().ToDictionary(static entry => entry.Id);
        var selectedSnapshots = new List<ObjectSnapshot>(_editorSelection.Count);
        foreach (var objectId in _editorSelection.SelectedObjectIds)
        {
            if (activeLookup.TryGetValue(objectId, out var activeSnapshot))
            {
                selectedSnapshots.Add(activeSnapshot);
                continue;
            }

            if (placedLookup.TryGetValue(objectId, out var placedSnapshot))
            {
                selectedSnapshots.Add(placedSnapshot);
            }
        }

        return selectedSnapshots;
    }

}
