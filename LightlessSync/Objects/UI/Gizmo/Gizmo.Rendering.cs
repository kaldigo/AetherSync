using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class Gizmo
{
    private static string AxisLabel(GizmoAxis axis)
        => axis switch
        {
            GizmoAxis.X => "X",
            GizmoAxis.Y => "Y",
            GizmoAxis.Z => "Z",
            _ => string.Empty,
        };

    private static uint GetAxisColor(GizmoAxis axis, bool isActive, bool isHovered)
        => ImGui.GetColorU32(GetAxisColorVector(axis, isActive, isHovered));

    private static Vector4 GetAxisColorVector(GizmoAxis axis, bool isActive, bool isHovered)
    {
        var index = GizmoAxisUtility.ToIndex(axis);
        if (index < 0)
        {
            return ObjectEditorColors.Text;
        }

        var baseColor = ObjectEditorColors.GizmoAxisBase(axis);
        var intensity = isActive ? 1.35f : isHovered ? 1.15f : 0.95f;
        return ObjectEditorColors.Color(
            MathF.Min(baseColor.X * intensity, 1f),
            MathF.Min(baseColor.Y * intensity, 1f),
            MathF.Min(baseColor.Z * intensity, 1f),
            0.95f);
    }

    private static Vector4 GetAxisGlowColorVector(GizmoAxis axis, bool isActive)
    {
        var index = GizmoAxisUtility.ToIndex(axis);
        if (index < 0)
        {
            return ObjectEditorColors.Color(0f, 0f, 0f, 0.2f);
        }

        var baseColor = ObjectEditorColors.GizmoAxisBase(axis);
        return ObjectEditorColors.Color(baseColor.X, baseColor.Y, baseColor.Z, isActive ? 0.45f : 0.25f);
    }

    private static uint GetAxisBackgroundColor(GizmoAxis axis, bool isActive)
    {
        var index = GizmoAxisUtility.ToIndex(axis);
        if (index < 0)
        {
            return ImGui.GetColorU32(ImGuiCol.TextDisabled);
        }

        var baseColor = ObjectEditorColors.GizmoAxisBase(axis);
        return ImGui.GetColorU32(ObjectEditorColors.Color(baseColor.X, baseColor.Y, baseColor.Z, isActive ? 0.45f : 0.20f));
    }

    private static float ResolveGizmoAlpha(bool isFocused)
        => isFocused ? GizmoConstants.ActiveAlpha : GizmoConstants.IdleAlpha;

    private static float ClampGizmoAlpha(float value)
        => Math.Clamp(value, 0f, 1f);

    private static bool HasActiveModifierIndicators()
        => ObjectGizmoInputUtility.HasActiveModifierIndicators();

    private static bool IsSlowDragModifierActive()
        => ObjectGizmoInputUtility.IsSlowDragModifierActive();

    private static bool IsPrecisionSnapModifierActive()
        => ObjectGizmoInputUtility.IsPrecisionSnapModifierActive();

    private static float GetModifierIndicatorFontSize()
        => ObjectGizmoInputUtility.GetModifierIndicatorFontSize();

    private void DrawObjectGizmoDragMetrics(Vector2 referencePosition)
    {
        if (!TryBuildObjectGizmoMetricInfo(out var metricInfo))
        {
            return;
        }

        var text = metricInfo.Text;
        var drawList = ImGui.GetForegroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        var padding = new Vector2(6f * scale, 4f * scale);
        var textSize = ImGui.CalcTextSize(text);
        var modifierHeight = HasActiveModifierIndicators()
            ? (GetModifierIndicatorFontSize() + (3f * scale))
            : 0f;
        var boxSize = textSize + (padding * 2f) + new Vector2(0f, modifierHeight);
        var position = ResolveDragMetricsPosition(referencePosition, boxSize, scale);
        var rectMin = position;
        var rectMax = position + boxSize;

        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(ObjectEditorColors.Color(0f, 0f, 0f, 0.55f)), 4f * scale);
        var textPos = rectMin + padding;
        drawList.AddText(textPos, ImGui.GetColorU32(ImGuiCol.Text), text);
        DrawModifierIndicatorRow(drawList, textPos, textSize, scale);
    }

    private void DrawTranslationDragPath(ImDrawListPtr drawList, in ObjectGizmoContext context, float scale)
    {
        if (!ObjectViewportProjectionUtility.TryProjectWorldPointToViewport(
                context.ViewProjection,
                TranslationDragState.StartPosition,
                context.ViewportPos,
                context.ViewportSize,
                out var startPos))
        {
            return;
        }

        var color = ImGui.GetColorU32(ObjectEditorColors.GizmoTranslationDragPath);
        drawList.AddLine(startPos, context.ScreenPos, color, GizmoConstants.TranslationDragPathThickness * scale);
        drawList.AddCircleFilled(startPos, GizmoConstants.TranslationDragStartMarkerRadius * scale, color, 32);
    }

    private static void DrawSuppressedGizmoAxis(ImDrawListPtr drawList, GizmoAxisVisualState state, float scale)
    {
        drawList.AddLine(
            state.ScreenStart,
            state.ScreenEnd,
            ImGui.GetColorU32(ObjectEditorColors.GizmoTranslationDragSuppressed),
            GizmoConstants.AxisLineThickness * scale * 0.75f);
    }

    private static void DrawAxisArrowhead(ImDrawListPtr drawList, GizmoAxisVisualState state, float scale, Vector4 axisColor)
    {
        if (!ObjectMathUtility.TryNormalize(state.ScreenDirection, out var direction))
        {
            return;
        }

        var normal = new Vector2(-direction.Y, direction.X);
        var arrowLength = GizmoConstants.AxisArrowLength * scale;
        var arrowWidth = GizmoConstants.AxisArrowWidth * scale;
        var tip = state.ScreenEnd;
        var basePoint = tip - (direction * arrowLength);
        var left = basePoint + (normal * arrowWidth);
        var right = basePoint - (normal * arrowWidth);

        drawList.AddTriangleFilled(tip, left, right, ImGui.GetColorU32(axisColor));
        drawList.AddTriangle(tip, left, right, ImGui.GetColorU32(ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, MathF.Min(axisColor.W + 0.15f, 1f))), 1.1f * scale);
    }

    private static void DrawScaleHandle(ImDrawListPtr drawList, Vector2 position, float scale, Vector4 axisColor, bool isActive, bool isHovered)
    {
        var half = new Vector2(GizmoConstants.ScaleHandleSize * scale * 0.5f);
        var highlight = isActive || isHovered;
        var fillColor = ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, highlight ? 0.95f : 0.65f);
        drawList.AddRectFilled(position - half, position + half, ImGui.GetColorU32(fillColor), 2.5f * scale);
        drawList.AddRect(position - half, position + half, ImGui.GetColorU32(ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, 0.95f)), 2.5f * scale);
    }

    private static void DrawAxisLabel(ImDrawListPtr drawList, GizmoAxisVisualState state, float scale, Vector4 axisColor, string label, bool isActive, bool isHovered)
    {
        if (string.IsNullOrEmpty(label))
        {
            return;
        }

        var direction = !ObjectMathUtility.TryNormalize(state.ScreenDirection, out var normalizedDirection)
            ? Vector2.UnitX
            : normalizedDirection;
        var center = state.ScreenEnd + (direction * GizmoConstants.AxisLabelDistance * scale);
        var textSize = ImGui.CalcTextSize(label);
        var padding = new Vector2(GizmoConstants.AxisLabelPadding * scale);
        var rectMin = center - (textSize * 0.5f) - padding;
        var rectMax = center + (textSize * 0.5f) + padding;
        var backgroundColor = ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, isActive || isHovered ? 0.95f : 0.70f);
        var textColor = isActive || isHovered
            ? ObjectEditorColors.Color(0f, 0f, 0f, 0.95f)
            : ObjectEditorColors.Color(0.05f, 0.05f, 0.05f, 0.90f);

        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(backgroundColor), GizmoConstants.AxisLabelRoundness * scale);
        drawList.AddRect(rectMin, rectMax, ImGui.GetColorU32(ObjectEditorColors.Color(axisColor.X, axisColor.Y, axisColor.Z, 0.95f)), GizmoConstants.AxisLabelRoundness * scale, ImDrawFlags.None, 1.05f * scale);
        drawList.AddText(center - (textSize * 0.5f), ImGui.GetColorU32(textColor), label);
    }

    private static void DrawCircularCenterHandle(ImDrawListPtr drawList, Vector2 screenPos, float scale, bool isHovered, bool isActive, bool alignToSurfaceNormal)
    {
        var radius = GizmoConstants.CenterPointRadius * scale;
        var fillColor = isActive
            ? ObjectEditorColors.Color(1f, 1f, 1f, 1f)
            : isHovered
                ? ObjectEditorColors.Color(1f, 1f, 1f, 0.98f)
                : ObjectEditorColors.Color(1f, 1f, 1f, 0.95f);
        drawList.AddCircleFilled(screenPos, radius, ImGui.GetColorU32(fillColor), 32);

        if (!isHovered && !isActive)
        {
            return;
        }

        var accentColor = alignToSurfaceNormal
            ? ObjectEditorColors.LightlessGreen
            : ObjectEditorColors.LightlessBlue;
        accentColor.W = isActive ? 0.95f : 0.80f;
        drawList.AddCircle(
            screenPos,
            ResolveCenterInteractionRadius(scale),
            ImGui.GetColorU32(accentColor),
            48,
            MathF.Max(1.4f * scale, 1f));
    }

    private void DrawObjectGizmoLabel(ImDrawListPtr drawList, in ObjectGizmoContext context, float scale)
    {
        var modeLabel = Mode switch
        {
            GizmoTransformMode.Translation => "Move",
            GizmoTransformMode.Rotation => "Rotate",
            GizmoTransformMode.Scale => "Scale",
            _ => string.Empty,
        };

        var labelRoot = context.SelectionCount == 1
            ? context.PrimarySnapshot.Name
            : $"{context.SelectionCount} objects";
        var label = string.IsNullOrEmpty(modeLabel)
            ? labelRoot
            : $"{labelRoot} [{modeLabel}]";
        var textSize = ImGui.CalcTextSize(label);
        var textPos = context.ScreenPos + new Vector2((GizmoConstants.CenterPointRadius * scale) + (6f * scale), -(textSize.Y * 0.5f));
        drawList.AddText(textPos, ImGui.GetColorU32(ImGuiCol.Text), label);
    }

    private void DrawRotationAxisPath(
        ImDrawListPtr drawList,
        in RotationProjectionContext projection,
        float thickness,
        GizmoAxis axis,
        bool isActive,
        bool isHovered)
    {
        var axisDirection = ResolveAxisWorldDirection(axis, projection.Rotation, projection.UseWorldSpace);
        var rotationMathProjection = CreateRotationMathProjection(projection);
        Vector2? previousPos = null;
        var previousVisible = false;
        var hasPrevious = false;

        for (var index = 0; index <= GizmoConstants.RotationRingSegments; ++index)
        {
            var angle = (index / (float)GizmoConstants.RotationRingSegments) * (MathF.PI * 2f);
            if (!ObjectGizmoRotationMath.TryProjectAxisPoint(rotationMathProjection, axisDirection, angle, out var currentPos, out var isVisible))
            {
                hasPrevious = false;
                previousPos = null;
                previousVisible = false;
                continue;
            }

            if (hasPrevious && previousPos.HasValue)
            {
                var segmentVisible = previousVisible && isVisible;
                var color = segmentVisible
                    ? GetAxisColor(axis, isActive, isHovered)
                    : GetAxisBackgroundColor(axis, isActive);
                drawList.AddLine(previousPos.Value, currentPos, color, thickness);
            }

            hasPrevious = true;
            previousPos = currentPos;
            previousVisible = isVisible;
        }
    }

    private void DrawRotationDragHighlight(
        ImDrawListPtr drawList,
        in RotationProjectionContext projection,
        float scale)
    {
        if (!RotationDragState.RotationDragStartAngle.HasValue || RotationDragState.ActiveAxis == GizmoAxis.None)
        {
            return;
        }

        var deltaRadians = RotationDragState.RotationDragAppliedRadians;
        if (MathF.Abs(deltaRadians) <= 0.0001f)
        {
            return;
        }

        var steps = Math.Clamp((int)(MathF.Abs(deltaRadians) / (MathF.PI * 2f) * GizmoConstants.RotationRingSegments), 4, GizmoConstants.RotationRingSegments);
        var axisDirection = ResolveAxisWorldDirection(RotationDragState.ActiveAxis, projection.Rotation, projection.UseWorldSpace);
        var rotationMathProjection = CreateRotationMathProjection(projection);
        var highlightColor = ObjectEditorColors.GizmoRotationDragHighlight;
        var arcColor = ImGui.GetColorU32(highlightColor);
        var fillColor = ImGui.GetColorU32(ObjectEditorColors.WithAlpha(highlightColor, GizmoConstants.RotationHighlightSectorFillAlpha));
        var boundaryColor = ImGui.GetColorU32(ObjectEditorColors.WithAlpha(highlightColor, GizmoConstants.RotationHighlightSectorBoundaryAlpha));
        var arcThickness = GizmoConstants.RotationRingThickness * scale * GizmoConstants.RotationHighlightThicknessMultiplier;
        var boundaryThickness = GizmoConstants.AxisLineThickness * scale * GizmoConstants.RotationHighlightSectorBoundaryThicknessMultiplier;
        Vector2? previous = null;
        for (var index = 0; index <= steps; ++index)
        {
            var t = index / (float)steps;
            var angle = RotationDragState.RotationDragStartAngle.Value + (deltaRadians * t);
            if (!ObjectGizmoRotationMath.TryProjectAxisPoint(rotationMathProjection, axisDirection, ObjectGizmoRotationMath.NormalizeAngle(angle), out var projected, out _))
            {
                previous = null;
                continue;
            }

            if (previous.HasValue)
            {
                DrawRotationDragSectorFillSegment(drawList, projection.Center, previous.Value, projected, fillColor);
                drawList.AddLine(previous.Value, projected, arcColor, arcThickness);
            }

            previous = projected;
        }

        DrawRotationDragSectorBoundary(
            drawList,
            projection.Center,
            rotationMathProjection,
            axisDirection,
            RotationDragState.RotationDragStartAngle.Value,
            boundaryColor,
            boundaryThickness);
        DrawRotationDragSectorBoundary(
            drawList,
            projection.Center,
            rotationMathProjection,
            axisDirection,
            RotationDragState.RotationDragStartAngle.Value + deltaRadians,
            boundaryColor,
            boundaryThickness);
    }

    private static void DrawRotationDragSectorBoundary(
        ImDrawListPtr drawList,
        Vector2 center,
        in ObjectGizmoRotationMath.Projection projection,
        Vector3 axisDirection,
        float angle,
        uint color,
        float thickness)
    {
        if (!ObjectGizmoRotationMath.TryProjectAxisPoint(
                projection,
                axisDirection,
                ObjectGizmoRotationMath.NormalizeAngle(angle),
                out var point,
                out _))
        {
            return;
        }

        drawList.AddLine(center, point, color, thickness);
    }

    private void DrawRotationSnapTicks(
        ImDrawListPtr drawList,
        in RotationProjectionContext projection,
        float scale,
        GizmoAxis axis,
        float stepDegrees,
        float angleOffset)
    {
        if (stepDegrees <= 0f)
        {
            return;
        }

        var axisDirection = ResolveAxisWorldDirection(axis, projection.Rotation, projection.UseWorldSpace);
        var rotationMathProjection = CreateRotationMathProjection(projection);
        var stepRadians = stepDegrees * (MathF.PI / 180f);
        var tickCount = Math.Max(1, (int)MathF.Ceiling(MathF.Tau / stepRadians));
        var tickHalfLength = GizmoConstants.RotationSnapTickLength * scale * 0.5f;
        var majorTickHalfLength = GizmoConstants.RotationSnapMajorTickLength * scale * 0.5f;
        var tickThickness = GizmoConstants.RotationSnapTickThickness * scale;
        var visibleColor = ImGui.GetColorU32(ObjectEditorColors.Color(0f, 0f, 0f, GizmoConstants.RotationSnapTickAlpha));
        var hiddenColor = ImGui.GetColorU32(ObjectEditorColors.Color(0f, 0f, 0f, GizmoConstants.RotationSnapTickHiddenAlpha));
        var majorStepRadians = MathF.PI * 0.5f;

        for (var index = 0; index < tickCount; ++index)
        {
            var angle = angleOffset + (index * stepRadians);
            if (!ObjectGizmoRotationMath.TryProjectAxisPoint(
                    rotationMathProjection,
                    axisDirection,
                    ObjectGizmoRotationMath.NormalizeAngle(angle),
                    out var projected,
                    out var isVisible))
            {
                continue;
            }

            var radial = projected - projection.Center;
            if (!ObjectMathUtility.TryNormalize(radial, out var radialDirection))
            {
                continue;
            }

            var normalizedAngle = ObjectGizmoRotationMath.NormalizeAngle(angle - angleOffset);
            var majorStepIndex = normalizedAngle / majorStepRadians;
            var isMajorTick = MathF.Abs(majorStepIndex - MathF.Round(majorStepIndex)) <= 0.001f;
            var currentTickHalfLength = isMajorTick ? majorTickHalfLength : tickHalfLength;
            drawList.AddLine(
                projected - (radialDirection * currentTickHalfLength),
                projected + (radialDirection * currentTickHalfLength),
                isVisible ? visibleColor : hiddenColor,
                tickThickness);
        }
    }

    private static void DrawRotationDragSectorFillSegment(ImDrawListPtr drawList, Vector2 center, Vector2 start, Vector2 end, uint color)
    {
        var signedArea = ((start.X - center.X) * (end.Y - center.Y)) - ((start.Y - center.Y) * (end.X - center.X));
        if (signedArea < 0f)
        {
            (start, end) = (end, start);
        }

        drawList.AddTriangleFilled(center, start, end, color);
    }

    private static void DrawModifierIndicatorRow(ImDrawListPtr drawList, Vector2 textPos, Vector2 textSize, float scale)
    {
        if (!HasActiveModifierIndicators())
        {
            return;
        }

        var iconPosition = new Vector2(textPos.X, textPos.Y + textSize.Y + (3f * scale));
        var iconSize = GetModifierIndicatorFontSize();
        var iconSpacing = iconSize + (4f * scale);

        if (IsSlowDragModifierActive())
        {
            DrawModifierIndicatorIcon(drawList, iconPosition, iconSize, FontAwesomeIcon.SyncAlt.ToIconString());
            iconPosition.X += iconSpacing;
        }

        if (IsPrecisionSnapModifierActive())
        {
            DrawModifierIndicatorIcon(drawList, iconPosition, iconSize, FontAwesomeIcon.Crosshairs.ToIconString());
        }
    }

    private static void DrawModifierIndicatorIcon(ImDrawListPtr drawList, Vector2 position, float fontSize, string icon)
    {
        drawList.AddText(UiBuilder.IconFont, fontSize, position, ImGui.GetColorU32(ObjectEditorColors.Color(1f, 1f, 1f, 0.55f)), icon);
    }

    private static Vector2 ResolveDragMetricsPosition(Vector2 referencePosition, Vector2 boxSize, float scale)
    {
        var io = ImGui.GetIO();
        var margin = 8f * scale;
        var rightPosition = referencePosition + new Vector2(18f * scale, 32f * scale);
        var leftPosition = referencePosition + new Vector2(-(boxSize.X + (18f * scale)), 32f * scale);

        var rightMin = rightPosition;
        var rightMax = rightPosition + boxSize;
        var mousePadding = 10f * scale;
        var overlapsMouse = io.MousePos.X >= rightMin.X - mousePadding
                            && io.MousePos.X <= rightMax.X + mousePadding
                            && io.MousePos.Y >= rightMin.Y - mousePadding
                            && io.MousePos.Y <= rightMax.Y + mousePadding;

        var position = overlapsMouse || rightMax.X > io.DisplaySize.X - margin
            ? leftPosition
            : rightPosition;
        position.X = Math.Clamp(position.X, margin, Math.Max(margin, io.DisplaySize.X - boxSize.X - margin));
        position.Y = Math.Clamp(position.Y, margin, Math.Max(margin, io.DisplaySize.Y - boxSize.Y - margin));
        return position;
    }
}
