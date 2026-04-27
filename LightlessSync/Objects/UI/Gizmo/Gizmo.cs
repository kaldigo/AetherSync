using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace LightlessSync.Objects.UI;

/// <summary> host callbacks and state the gizmo needs from the editor </summary>
internal interface IGizmoHost
{
    /// <summary> gets the current editor selection revision </summary>
    int GetSelectionRevision();

    /// <summary> gets the current object scene revision </summary>
    long GetSceneRevision();

    /// <summary> captures current editor selection ids for history entries </summary>
    Guid[] CaptureCurrentSelectionIds();

    /// <summary> records a completed history action after a gizmo drag finishes </summary>
    bool TryRecordCompletedHistoryAction(
        ObjectHistoryKind kind,
        string title,
        IReadOnlyList<ObjectSnapshot> beforeSnapshots,
        IReadOnlyList<ObjectSnapshot> afterSnapshots,
        IReadOnlyList<Guid>? selectionAfterApply,
        IReadOnlyList<Guid>? selectionAfterRevert);

    /// <summary> duplicates the provided selected objects through the normal history path </summary>
    bool TryDuplicateSelectedObjects(IReadOnlyList<ObjectSnapshot> selectedSnapshots);

    /// <summary> removes the provided selected objects through the normal history path </summary>
    bool TryRemoveSelectedObjects(IReadOnlyList<ObjectSnapshot> selectedSnapshots);

    /// <summary> moves one selected object to the player through the normal history path </summary>
    bool TryMoveObjectToPlayerWithHistory(Guid objectId);

    /// <summary> applies a batch object update through the normal history path </summary>
    bool TryApplySelectedSnapshotUpdateWithHistory(
        ObjectHistoryKind kind,
        string title,
        IReadOnlyList<ObjectSnapshot> selectedSnapshots,
        Func<ObjectSnapshot, ObjectSnapshot> updateFactory);
}

internal sealed partial class Gizmo : IDisposable
{
    private readonly IGizmoHost                     _host;
    private readonly IGameInputSuppressionService   _gameInputSuppressionService;
    private readonly IObjectMutationService         _mutationService;
    private readonly IObjectPlacementResolver       _placementResolver;

    public GizmoSettings Settings { get; } = new();

    private GizmoState State { get; } = new();

    private GizmoAxisVisualState[] AxisVisualStates
        => State.AxisVisualStates;

    private GizmoTranslationDragSession TranslationDragState
        => State.TranslationDrag;

    private GizmoRotationDragSession RotationDragState
        => State.RotationDrag;

    private GizmoScaleDragSession ScaleDragState
        => State.ScaleDrag;

    private GizmoSurfaceDragSession SurfaceDragState
        => State.SurfaceDrag;

    private bool HasActiveTransformDrag
        => TranslationDragState.IsDragging || RotationDragState.IsDragging || ScaleDragState.IsDragging;

    private IGameInputSuppressionLease? SurfaceDragInputSuppressionLease
    {
        get => State.SurfaceDragInputSuppressionLease;
        set => State.SurfaceDragInputSuppressionLease = value;
    }

    private Vector2 WheelCenter
        => State.WheelCenter;

    private bool WheelSuppressNextToggle
    {
        get => State.WheelSuppressNextToggle;
        set => State.SetWheelSuppressNextToggle(value);
    }

    private bool RadialActionsPage
    {
        get => State.RadialActionsPage;
        set => State.SetRadialActionsPage(value);
    }

    private ObjectGizmoRadialTooltipInfo? PendingRadialTooltip
    {
        get => State.PendingRadialTooltip;
        set => State.PendingRadialTooltip = value;
    }

    private bool TryGetActiveTransformDragState([NotNullWhen(true)] out GizmoTransformDragSession? dragState)
    {
        if (TranslationDragState.IsDragging)
        {
            dragState = TranslationDragState;
            return true;
        }

        if (RotationDragState.IsDragging)
        {
            dragState = RotationDragState;
            return true;
        }

        if (ScaleDragState.IsDragging)
        {
            dragState = ScaleDragState;
            return true;
        }

        dragState = null;
        return false;
    }

    private BoundsOverlaySpace BoundsOverlaySpace
    {
        get => Settings.BoundsOverlaySpace;
        set
        {
            if (Settings.BoundsOverlaySpace == value)
            {
                return;
            }

            Settings.BoundsOverlaySpace = value;
            State.NotifyInteractionStateChanged();
        }
    }

    private GizmoTransformMode Mode
    {
        get => Settings.Mode;
        set
        {
            if (Settings.Mode == value)
            {
                return;
            }

            Settings.Mode = value;
            State.NotifyInteractionStateChanged();
        }
    }

    private bool SurfaceAlignToNormal
    {
        get => Settings.SurfaceAlignToNormal;
        set
        {
            if (Settings.SurfaceAlignToNormal == value)
            {
                return;
            }

            Settings.SurfaceAlignToNormal = value;
            State.NotifyFrameStateChanged();
        }
    }

    public Gizmo(
        IGizmoHost host,
        IGameInputSuppressionService gameInputSuppressionService,
        IObjectMutationService mutationService,
        IObjectPlacementResolver placementResolver)
    {
        _host = host;
        _gameInputSuppressionService = gameInputSuppressionService;
        _mutationService = mutationService;
        _placementResolver = placementResolver;
    }

    public void Dispose()
        => DisposeObjectGizmoSurfaceDragInputSuppressionLease();

    public void NormalizeMode(IReadOnlyList<ObjectSnapshot> selectedObjects)
    {
        if (!CanUseScaleGizmo(selectedObjects) && Mode == GizmoTransformMode.Scale)
        {
            Mode = GizmoTransformMode.Rotation;
        }

        if (selectedObjects.Count == 0 && HasActiveTransformDrag)
        {
            CompleteObjectGizmoDrag();
        }

        if (selectedObjects.Count == 0 && SurfaceDragState.IsDragging)
        {
            CompleteObjectGizmoSurfaceDrag();
        }
    }

    public void CancelInteractions()
    {
        CompleteObjectGizmoDrag();
        CompleteObjectGizmoSurfaceDrag();
    }

    internal static bool CanUseScaleGizmo(ObjectSnapshot snapshot)
        => snapshot.Kind is ObjectKind.BgObject or ObjectKind.Furniture;

    internal static bool CanUseScaleGizmo(IReadOnlyList<ObjectSnapshot> selectedObjects)
        => selectedObjects.Count == 1 && CanUseScaleGizmo(selectedObjects[0]);

    public void Draw(IReadOnlyList<ObjectSnapshot> selectedObjects, IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        if (!TryBuildCurrentFrame(selectedObjects, boundsSnapshots, ImGui.GetIO().MousePos, out var frame))
        {
            return;
        }

        try
        {
            DrawObjectGizmoFrame(frame);
            DrawObjectGizmoWheel(frame.Context);
        }
        finally
        {
            if (PendingRadialTooltip.HasValue)
            {
                DrawObjectGizmoRadialTooltip(PendingRadialTooltip.Value);
                PendingRadialTooltip = null;
            }
        }
    }

    private bool TryBuildCurrentFrame(
        IReadOnlyList<ObjectSnapshot> selectedObjects,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        Vector2 mousePos,
        out GizmoFrame frame)
    {
        var request = CreateFrameRequest(mousePos);
        if (State.TryGetCachedFrame(request, out frame))
        {
            return true;
        }

        frame = default;
        if (!TryPrepareObjectGizmoContext(selectedObjects, boundsSnapshots, out var context))
        {
            return false;
        }

        var scale = ImGuiHelpers.GlobalScale;
        if (Mode == GizmoTransformMode.Rotation)
        {
            var radius = Math.Clamp(GizmoConstants.RotationRingBaseRadius * scale, GizmoConstants.AxisMinScreenLength, GizmoConstants.AxisMaxScreenLength);
            var rotationProjection = IsObjectGizmoDragActive(context.PrimarySnapshot.Id, GizmoTransformMode.Rotation) && RotationDragState.RotationProjection.HasValue
                ? RotationDragState.RotationProjection.Value
                : CreateRotationProjectionContext(context, radius);
            frame = new GizmoFrame(context, rotationProjection, ResolveRotationInteractionState(context, rotationProjection, mousePos, scale));
            State.StoreCachedFrame(request, frame);
            return true;
        }

        var worldSpace = Mode == GizmoTransformMode.Translation && context.UseWorldSpace;
        var axisCount = BuildLinearGizmoAxisVisualStates(context, worldSpace);
        if (axisCount <= 0)
        {
            return false;
        }

        frame = new GizmoFrame(context, axisCount, ResolveLinearInteractionState(context, Mode, axisCount, mousePos, scale));
        State.StoreCachedFrame(request, frame);
        return true;
    }

    private GizmoFrameRequest CreateFrameRequest(Vector2 mousePos)
        => new(
            ImGui.GetFrameCount(),
            State.InteractionRevision,
            Mode,
            BoundsOverlaySpace,
            _host.GetSelectionRevision(),
            _host.GetSceneRevision(),
            mousePos);

    private bool TryPrepareObjectGizmoContext(
        IReadOnlyList<ObjectSnapshot> selectedObjects,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        out ObjectGizmoContext context)
    {
        if (!TryBuildObjectGizmoContext(selectedObjects, boundsSnapshots, out context))
        {
            CompleteObjectGizmoDrag();
            CompleteObjectGizmoSurfaceDrag();
            return false;
        }

        ValidateActiveDragTargets(context);
        return true;
    }

    private void ValidateActiveDragTargets(in ObjectGizmoContext context)
    {
        if (TryGetActiveTransformDragState(out var activeTransformDrag)
            && !activeTransformDrag.Matches(context.PrimarySnapshot.Id, Mode))
        {
            CompleteObjectGizmoDrag();
        }

        if (SurfaceDragState.IsDragging && SurfaceDragState.ObjectId != context.PrimarySnapshot.Id)
        {
            CompleteObjectGizmoSurfaceDrag();
        }
    }

    private bool TryBuildObjectGizmoContext(
        IReadOnlyList<ObjectSnapshot> selectedObjects,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        out ObjectGizmoContext context)
    {
        context = default;

        if (selectedObjects.Count == 0 || Mode == GizmoTransformMode.None)
        {
            return false;
        }

        if (!ObjectViewportProjectionUtility.TryGetActiveCameraProjection(out var viewProjection, out var viewMatrix, out _))
        {
            return false;
        }

        var primarySnapshot = selectedObjects[^1];
        var pivotPosition = ObjectSelectionTransformMath.ResolveSelectionPivotPosition(selectedObjects, boundsSnapshots);
        var viewport = ImGui.GetMainViewport();
        if (!ObjectViewportProjectionUtility.TryProjectWorldPointToViewport(
                viewProjection,
                pivotPosition,
                viewport.Pos,
                viewport.Size,
                out var screenPos))
        {
            return false;
        }
        ResolveCameraOrientation(viewMatrix, pivotPosition, out var cameraViewDirection, out var cameraRight, out var cameraUp);

        var boundsSnapshot = selectedObjects.Count == 1
            ? ObjectSelectionTransformMath.FindBoundsSnapshot(boundsSnapshots, primarySnapshot.Id)
            : null;
        context = new ObjectGizmoContext(
            selectedObjects,
            primarySnapshot,
            boundsSnapshots,
            boundsSnapshot,
            pivotPosition,
            screenPos,
            viewport.Pos,
            viewport.Size,
            viewProjection,
            ObjectTransformMath.CreateRotationQuaternion(primarySnapshot.Transform.RotationDegrees),
            cameraViewDirection,
            cameraRight,
            cameraUp,
            ObjectSelectionTransformMath.ResolveSelectionGizmoAxisLength(selectedObjects, boundsSnapshots),
            BoundsOverlaySpace == LightlessSync.Objects.Models.BoundsOverlaySpace.World,
            CanUseScaleGizmo(selectedObjects));
        return true;
    }

    private static void ResolveCameraOrientation(
        Matrix4x4 viewMatrix,
        Vector3 objectPosition,
        out Vector3? cameraViewDirection,
        out Vector3? cameraRight,
        out Vector3? cameraUp)
    {
        cameraViewDirection = null;
        cameraRight = null;
        cameraUp = null;

        if (!Matrix4x4.Invert(viewMatrix, out var cameraWorld))
        {
            return;
        }

        var toCamera = cameraWorld.Translation - objectPosition;
        if (ObjectMathUtility.TryNormalize(toCamera, out var normalizedViewDirection))
        {
            cameraViewDirection = normalizedViewDirection;
        }

        var right = Vector3.TransformNormal(Vector3.UnitX, cameraWorld);
        if (ObjectMathUtility.TryNormalize(right, out var normalizedRight))
        {
            cameraRight = normalizedRight;
        }

        var up = Vector3.TransformNormal(Vector3.UnitY, cameraWorld);
        if (ObjectMathUtility.TryNormalize(up, out var normalizedUp))
        {
            cameraUp = normalizedUp;
        }
    }

    private void DrawObjectGizmoFrame(in GizmoFrame frame)
    {
        switch (Mode)
        {
            case GizmoTransformMode.Translation:
                DrawLinearObjectGizmo(frame, GizmoTransformMode.Translation);
                break;
            case GizmoTransformMode.Rotation:
                DrawRotationObjectGizmo(frame);
                break;
            case GizmoTransformMode.Scale:
                if (frame.Context.ScaleSupported)
                {
                    DrawLinearObjectGizmo(frame, GizmoTransformMode.Scale);
                }
                break;
        }
    }

    public bool IsSelectionBlocked(
        IReadOnlyList<ObjectSnapshot> activeSelectedObjects,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        Vector2 mousePos)
        => TryGetSelectionBlockFrame(activeSelectedObjects, boundsSnapshots, mousePos, out var frame)
            && frame.BlocksSelection;

    private bool TryGetSelectionBlockFrame(
        IReadOnlyList<ObjectSnapshot> activeSelectedObjects,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        Vector2 mousePos,
        out GizmoFrame frame)
    {
        frame = default;
        if (activeSelectedObjects.Count == 0
            || Mode == GizmoTransformMode.None
            || HasActiveTransformDrag
            || SurfaceDragState.IsDragging
            || IsObjectGizmoWheelOpen())
        {
            return false;
        }

        return TryBuildCurrentFrame(activeSelectedObjects, boundsSnapshots, mousePos, out frame);
    }

    private void DrawLinearObjectGizmo(in GizmoFrame frame, GizmoTransformMode mode)
    {
        var context = frame.Context;
        var drawList = ImGui.GetForegroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var axisCount = frame.AxisCount;
        var interaction = frame.LinearInteraction;
        var common = interaction.Common;
        if (common.ShouldCaptureMouse)
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
        }

        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, ClampGizmoAlpha(ImGui.GetStyle().Alpha * ResolveGizmoAlpha(common.IsFocused)));

        if (mode == GizmoTransformMode.Translation || common.SurfaceDragActive)
        {
            var preferredAxis = mode == GizmoTransformMode.Translation
                ? common.DragActive
                    ? common.ActiveAxis
                    : interaction.HoveredAxis
                : GizmoAxis.None;
            DrawTranslationSnapGrid(drawList, context, scale, preferredAxis);
        }

        var centerGlowRadius = GizmoConstants.CenterPointRadius * GizmoConstants.CenterGlowRadiusMultiplier * scale;
        drawList.AddCircleFilled(
            context.ScreenPos,
            centerGlowRadius,
            ImGui.GetColorU32(ObjectEditorColors.Color(0f, 0f, 0f, GizmoConstants.CenterGlowOpacity)),
            64);

        if (common.DragActive && mode == GizmoTransformMode.Translation)
        {
            for (var index = 0; index < axisCount; ++index)
            {
                var suppressedState = AxisVisualStates[index];
                if (suppressedState.Axis == common.ActiveAxis)
                {
                    continue;
                }

                DrawSuppressedGizmoAxis(drawList, suppressedState, scale);
            }
        }

        for (var index = 0; index < axisCount; ++index)
        {
            var state = AxisVisualStates[index];
            if (common.DragActive && state.Axis != common.ActiveAxis)
            {
                continue;
            }

            var isActive = common.DragActive && state.Axis == common.ActiveAxis;
            var isHovered = common.Phase == GizmoInteractionPhase.HoverAxis
                            && state.Axis == interaction.HoveredAxis;

            var axisColor = common.DragActive && isActive
                ? ObjectEditorColors.GizmoTranslationDragActive
                : GetAxisColorVector(state.Axis, isActive, isHovered);
            var glowColor = common.DragActive && isActive
                ? ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, 0.45f)
                : GetAxisGlowColorVector(state.Axis, isActive);
            var trimmedEnd = mode == GizmoTransformMode.Translation
                ? GetTrimmedGizmoEndpoint(state, scale)
                : state.ScreenEnd;

            drawList.AddLine(state.ScreenStart, trimmedEnd, ImGui.GetColorU32(glowColor), GizmoConstants.AxisLineThickness * scale * GizmoConstants.AxisGlowThicknessMultiplier);
            drawList.AddLine(state.ScreenStart, trimmedEnd, ImGui.GetColorU32(axisColor), GizmoConstants.AxisLineThickness * scale);

            if (mode == GizmoTransformMode.Scale)
            {
                DrawScaleHandle(drawList, state.ScreenEnd, scale, axisColor, isActive, isHovered);
            }
            else
            {
                DrawAxisArrowhead(drawList, state, scale, axisColor);
            }

            DrawAxisLabel(drawList, state, scale, axisColor, AxisLabel(state.Axis), isActive, isHovered);
        }

        DrawCommonModeOverlay(drawList, context, scale, common.CenterHovered, common.SurfaceDragActive);

        if (interaction.CanStartAxisDrag || common.CanStartSurfaceDrag)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        if (!TryStartSurfaceDragIfRequested(context, common.CanStartSurfaceDrag)
            && interaction.CanStartAxisDrag
            && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
            BeginLinearGizmoDrag(context, interaction.HoveredAxis, interaction.HoveredAxisState, mode);
        }

        if (HandleObjectGizmoDragLifecycle(context, mode) && mode == GizmoTransformMode.Translation)
        {
            DrawTranslationDragPath(drawList, context, scale);
        }

        HandleCommonModeTail(context, common.PointerInRegion, interaction.AxisHovered, common.CenterHovered, common.SurfaceDragActive);
    }

    private void DrawRotationObjectGizmo(in GizmoFrame frame)
    {
        var context = frame.Context;
        var drawList = ImGui.GetForegroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var rotationProjection = frame.RotationProjection;
        var interaction = frame.RotationInteraction;
        var common = interaction.Common;
        if (common.ShouldCaptureMouse)
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
        }

        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, ClampGizmoAlpha(ImGui.GetStyle().Alpha * ResolveGizmoAlpha(common.IsFocused)));

        if (common.SurfaceDragActive)
        {
            DrawTranslationSnapGrid(drawList, context, scale, GizmoAxis.None);
        }

        var radius = rotationProjection.ScreenRadius;
        drawList.AddCircleFilled(
            context.ScreenPos,
            radius,
            ImGui.GetColorU32(ObjectEditorColors.Color(0f, 0f, 0f, GizmoConstants.RotationBackgroundAlpha)),
            96);

        for (var index = 0; index < 3; ++index)
        {
            var axis = (GizmoAxis)(index + 1);
            if (common.DragActive && axis != common.ActiveAxis)
            {
                continue;
            }

            DrawRotationAxisPath(
                drawList,
                rotationProjection,
                GizmoConstants.RotationRingThickness * scale,
                axis,
                isActive: common.DragActive && axis == common.ActiveAxis,
                isHovered: common.Phase == GizmoInteractionPhase.HoverAxis && axis == interaction.HoverState.Axis);
        }

        if (common.DragActive)
        {
            DrawRotationDragHighlight(drawList, rotationProjection, scale);
        }

        var snapPolicy = ResolveActiveTransformSnapPolicy(context);
        if (snapPolicy.RotationEnabled && snapPolicy.RotationStepDegrees > 0f)
        {
            var tickAxis = common.DragActive
                ? common.ActiveAxis
                : common.Phase == GizmoInteractionPhase.HoverAxis
                    ? interaction.HoverState.Axis
                    : GizmoAxis.None;
            if (tickAxis != GizmoAxis.None)
            {
                var tickAngleOffset = common.DragActive && RotationDragState.RotationDragStartAngle.HasValue
                    ? RotationDragState.RotationDragStartAngle.Value
                    : 0f;
                DrawRotationSnapTicks(drawList, rotationProjection, scale, tickAxis, snapPolicy.RotationStepDegrees, tickAngleOffset);
            }
        }

        if (common.Phase == GizmoInteractionPhase.HoverAxis && interaction.HoverState.HasPoint)
        {
            drawList.AddCircle(
                interaction.HoverState.ScreenPoint,
                GizmoConstants.RotationHoverIndicatorRadius * scale,
                GetAxisColor(interaction.HoverState.Axis, false, true),
                48,
                GizmoConstants.RotationHoverIndicatorThickness * scale);
        }
        else if (common.DragActive && RotationDragState.RotationDragStartAngle.HasValue)
        {
            var axisDirection = ResolveAxisWorldDirection(RotationDragState.ActiveAxis, rotationProjection.Rotation, rotationProjection.UseWorldSpace);
            var dragIndicator = ObjectGizmoRotationMath.ProjectAxisPoint(
                CreateRotationMathProjection(rotationProjection),
                axisDirection,
                ObjectGizmoRotationMath.NormalizeAngle(RotationDragState.RotationDragStartAngle.Value));
            drawList.AddCircleFilled(
                dragIndicator,
                GizmoConstants.RotationDragIndicatorRadius * scale,
                GetAxisColor(RotationDragState.ActiveAxis, true, false),
                48);
        }

        DrawCommonModeOverlay(drawList, context, scale, common.CenterHovered, common.SurfaceDragActive);

        if (interaction.CanStartRotationDrag || common.CanStartSurfaceDrag)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        if (!TryStartSurfaceDragIfRequested(context, common.CanStartSurfaceDrag)
            && interaction.CanStartRotationDrag
            && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            ImGui.SetNextFrameWantCaptureMouse(true);
            BeginRotationGizmoDrag(context, interaction.HoverState.Axis, interaction.HoverState, rotationProjection);
        }

        HandleObjectGizmoDragLifecycle(context, GizmoTransformMode.Rotation);
        HandleCommonModeTail(context, common.PointerInRegion, interaction.AxisHovered, common.CenterHovered, common.SurfaceDragActive);
    }

    private void DrawCommonModeOverlay(
        ImDrawListPtr drawList,
        in ObjectGizmoContext context,
        float scale,
        bool centerHovered,
        bool surfaceDragActive)
    {
        DrawCircularCenterHandle(drawList, context.ScreenPos, scale, centerHovered, surfaceDragActive, SurfaceAlignToNormal);
        DrawObjectGizmoLabel(drawList, context, scale);
        if (centerHovered)
        {
            ImGui.SetTooltip(GizmoConstants.SurfaceDragTooltip);
        }
    }

    private bool TryStartSurfaceDragIfRequested(in ObjectGizmoContext context, bool canStartSurfaceDrag)
    {
        if (!canStartSurfaceDrag || !ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            return false;
        }

        ImGui.SetNextFrameWantCaptureMouse(true);
        BeginObjectGizmoSurfaceDrag(context);
        return true;
    }

    private void HandleCommonModeTail(
        in ObjectGizmoContext context,
        bool pointerInRegion,
        bool hasHoveredModeTarget,
        bool centerHovered,
        bool surfaceDragActive)
    {
        HandleObjectGizmoSurfaceDragLifecycle(context);
        HandleObjectGizmoRadialInput(pointerInRegion || hasHoveredModeTarget || centerHovered || surfaceDragActive);
    }

    private bool IsObjectGizmoWheelOpen()
        => ImGui.IsPopupOpen(GizmoConstants.WheelPopupId);

    private bool IsObjectGizmoDragActive(Guid objectId, GizmoTransformMode mode)
        => mode switch
        {
            GizmoTransformMode.Translation => TranslationDragState.Matches(objectId, mode),
            GizmoTransformMode.Rotation => RotationDragState.Matches(objectId, mode),
            GizmoTransformMode.Scale => ScaleDragState.Matches(objectId, mode),
            _ => false,
        };

    private bool TryGetMatchingTransformDragState(
        Guid objectId,
        GizmoTransformMode mode,
        [NotNullWhen(true)] out GizmoTransformDragSession? dragState)
    {
        if (TryGetActiveTransformDragState(out dragState) && dragState.Matches(objectId, mode))
        {
            return true;
        }

        dragState = null;
        return false;
    }

    private bool IsObjectGizmoSurfaceDragActive(Guid objectId)
        => SurfaceDragState.IsDragging
           && SurfaceDragState.ObjectId == objectId;

    private static bool ResolveTransformSnapActive(bool alwaysEnabled)
        => alwaysEnabled
            ? !ObjectGizmoInputUtility.IsPrecisionSnapModifierActive()
            : ObjectGizmoInputUtility.IsPrecisionSnapModifierActive();

    private GizmoTransformSnapPolicy ResolveActiveTransformSnapPolicy(in ObjectGizmoContext context)
    {
        if (TranslationDragState.Matches(context.PrimarySnapshot.Id, GizmoTransformMode.Translation))
        {
            return CreateTransformSnapPolicy(context.PivotPosition, ResolveTranslationDragSnapBasis());
        }

        if (SurfaceDragState.Matches(context.PrimarySnapshot.Id))
        {
            return CreateTransformSnapPolicy(context.PivotPosition, ResolveCurrentSurfaceDragSnapBasis());
        }

        return CreateTransformSnapPolicy(context.PivotPosition, ResolvePreviewPositionSnapBasis(context));
    }

    private GizmoTransformSnapPolicy ResolveTranslationDragSnapPolicy(Vector3 referencePosition)
        => CreateTransformSnapPolicy(referencePosition, ResolveTranslationDragSnapBasis());

    private GizmoTransformSnapPolicy ResolveSurfaceDragSnapPolicy(Vector3 referencePosition)
        => CreateTransformSnapPolicy(referencePosition, ResolveSurfaceDragSnapBasis());

    private GizmoTransformSnapPolicy CreateTransformSnapPolicy(Vector3 referencePosition, in ObjectSnapBasis positionBasis)
    {
        var snapSettings = Settings.TransformSnapSettings;
        var positionEnabled = snapSettings.PositionDragEnabled && ResolveTransformSnapActive(snapSettings.PositionEnabled);
        return new(
            new GizmoPositionSnapPolicy(positionEnabled, snapSettings.PositionStep, positionBasis, referencePosition),
            ResolveTransformSnapActive(snapSettings.RotationEnabled),
            snapSettings.RotationStepDegrees,
            ResolveTransformSnapActive(snapSettings.ScaleEnabled),
            snapSettings.ScaleStep);
    }

    private void ToggleBoundsOverlayEnabled()
        => Settings.BoundsInteractionSettings = Settings.BoundsInteractionSettings with
        {
            BoundsEnabled = !Settings.BoundsInteractionSettings.BoundsEnabled,
        };

    private static ObjectSnapBasis WorldTransformSnapBasis
        => ObjectGizmoSnapBasisUtility.World;

    private static ObjectSnapBasis CreateLocalTransformSnapBasis(Quaternion rotation)
        => ObjectGizmoSnapBasisUtility.CreateLocal(rotation);

    private static ObjectSnapBasis ResolvePreviewPositionSnapBasis(in ObjectGizmoContext context)
        => context.UseWorldSpace
            ? WorldTransformSnapBasis
            : CreateLocalTransformSnapBasis(context.Rotation);

    private ObjectSnapBasis ResolveTranslationDragSnapBasis()
        => TranslationDragState.UseWorldSpace
            ? WorldTransformSnapBasis
            : CreateLocalTransformSnapBasis(TranslationDragState.StartRotationQuaternion);

    private ObjectSnapBasis ResolveCurrentSurfaceDragSnapBasis()
        => BoundsOverlaySpace == LightlessSync.Objects.Models.BoundsOverlaySpace.World
            ? WorldTransformSnapBasis
            : CreateLocalTransformSnapBasis(ObjectTransformMath.CreateRotationQuaternion(SurfaceDragState.LastResolvedRotationDegrees));

    private ObjectSnapBasis ResolveSurfaceDragSnapBasis()
        => !SurfaceDragState.IsDragging
            ? BoundsOverlaySpace == LightlessSync.Objects.Models.BoundsOverlaySpace.World
                ? WorldTransformSnapBasis
                : CreateLocalTransformSnapBasis(SurfaceDragState.StartRotationQuaternion)
            : ResolveCurrentSurfaceDragSnapBasis();

}
