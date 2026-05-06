using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.Utils;
using LightlessSync.UI;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class EditorWindow
{
    private static readonly (int Start, int End)[] BoundsEdges =
    [
        (0, 1),
        (1, 2),
        (2, 3),
        (3, 0),
        (4, 5),
        (5, 6),
        (6, 7),
        (7, 4),
        (0, 4),
        (1, 5),
        (2, 6),
        (3, 7),
    ];

    private void DrawBoundsOverlay(IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        if (!BoundsInteractionSettings.BoundsEnabled || boundsSnapshots.Count == 0)
        {
            return;
        }

        var viewport = ImGui.GetMainViewport();

        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        using var windowRounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 0f);
        using var windowBorderSize = ImRaii.PushStyle(ImGuiStyleVar.WindowBorderSize, 0f);

        const ImGuiWindowFlags overlayFlags =
            ImGuiWindowFlags.NoDecoration
          | ImGuiWindowFlags.NoInputs
          | ImGuiWindowFlags.NoNav
          | ImGuiWindowFlags.NoSavedSettings
          | ImGuiWindowFlags.NoBackground;

        using var overlay = BeginBoundsOverlayWindow("##objectBoundsOverlay", overlayFlags);
        if (!overlay.Success)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var thickness = MathF.Max(1.5f * ImGuiHelpers.GlobalScale, 1f);
        DrawBoundsOverlayPass(drawList, viewport.Pos, viewport.Size, boundsSnapshots, thickness, selected: false);
        DrawBoundsOverlayPass(drawList, viewport.Pos, viewport.Size, boundsSnapshots, thickness, selected: true);
    }

    private void DrawHousingPlacementOverlay(
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        IReadOnlyDictionary<Guid, HousingPlacementEvaluation> evaluations)
    {
        if (boundsSnapshots.Count == 0 || evaluations.Count == 0)
        {
            return;
        }

        var viewport = ImGui.GetMainViewport();

        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        using var windowRounding = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, 0f);
        using var windowBorderSize = ImRaii.PushStyle(ImGuiStyleVar.WindowBorderSize, 0f);

        const ImGuiWindowFlags overlayFlags =
            ImGuiWindowFlags.NoDecoration
          | ImGuiWindowFlags.NoInputs
          | ImGuiWindowFlags.NoNav
          | ImGuiWindowFlags.NoSavedSettings
          | ImGuiWindowFlags.NoBackground;

        using var overlay = BeginBoundsOverlayWindow("##objectHousingPlacementOverlay", overlayFlags);
        if (!overlay.Success)
        {
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
        var thickness = MathF.Max(2.25f * ImGuiHelpers.GlobalScale, 1.4f);
        var color = EditorColors.Color(1f, 0.16f, 0.14f, 0.82f);
        foreach (ObjectBoundsSnapshot boundsSnapshot in boundsSnapshots)
        {
            if (!evaluations.TryGetValue(boundsSnapshot.Id, out HousingPlacementEvaluation? evaluation)
                || evaluation.Status != HousingPlacementStatus.Invalid)
            {
                continue;
            }

            DrawBoundsOverlayBox(
                drawList,
                viewport.Pos,
                viewport.Size,
                boundsSnapshot,
                color,
                thickness);
        }
    }

    private void DrawBoundsOverlayPass(
        ImDrawListPtr drawList,
        Vector2 viewportPos,
        Vector2 viewportSize,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        float thickness,
        bool selected)
    {
        foreach (var boundsSnapshot in boundsSnapshots)
        {
            if (!ShouldDrawBoundsSnapshot(boundsSnapshot))
            {
                continue;
            }

            if (_editorSelection.Contains(boundsSnapshot.Id) != selected)
            {
                continue;
            }

            DrawBoundsOverlayBox(
                drawList,
                viewportPos,
                viewportSize,
                boundsSnapshot,
                ResolveBoundsOverlayColor(boundsSnapshot.Kind, selected),
                thickness);
        }
    }

    private static ImRaiiScope.WindowScope BeginBoundsOverlayWindow(string name, ImGuiWindowFlags flags)
        => ImRaiiScope.Window(name, flags);

    private void DrawBoundsOverlayBox(
        ImDrawListPtr drawList,
        Vector2 viewportPos,
        Vector2 viewportSize,
        ObjectBoundsSnapshot boundsSnapshot,
        Vector4 color,
        float thickness)
    {
        if (boundsSnapshot.OverlayShape is not null)
        {
            DrawOverlayShape(drawList, viewportPos, viewportSize, boundsSnapshot.OverlayShape, color, thickness);
            return;
        }

        Span<Vector3> worldCorners = stackalloc Vector3[8];
        if (_gizmo.Settings.BoundsOverlaySpace == BoundsOverlaySpace.Local && boundsSnapshot.LocalBounds.HasValue)
        {
            ObjectShapeMath.CopyOrientedBoxCorners(boundsSnapshot.LocalBounds.Value, worldCorners);
        }
        else
        {
            ObjectShapeMath.CopyAxisAlignedBoxCorners(boundsSnapshot.Min, boundsSnapshot.Max, worldCorners);
        }

        foreach (var (start, end) in BoundsEdges)
        {
            DrawWorldLine(drawList, viewportPos, viewportSize, worldCorners[start], worldCorners[end], color, thickness);
        }
    }

    private Vector4 ResolveBoundsOverlayColor(ObjectKind kind, bool selected)
        => selected
            ? EditorColors.WithAlpha(ResolveSelectedBoundsOverlayColor(kind), ResolveBoundsOverlayOpacity(selected: true))
            : EditorColors.WithAlpha(EditorColors.BoundsOverlay(kind), ResolveBoundsOverlayOpacity(selected: false));

    private Vector4 ResolveSelectedBoundsOverlayColor(ObjectKind kind)
        => kind switch
        {
            ObjectKind.BgObject => BoundsInteractionSettings.SelectedBoundsColors.BgObject,
            ObjectKind.Furniture => BoundsInteractionSettings.SelectedBoundsColors.Furniture,
            ObjectKind.Light => BoundsInteractionSettings.SelectedBoundsColors.Light,
            ObjectKind.Vfx => BoundsInteractionSettings.SelectedBoundsColors.Vfx,
            _ => EditorColors.LightlessPurpleActive,
        };

    private float ResolveBoundsOverlayOpacity(bool selected)
        => Math.Clamp(
            selected
                ? BoundsInteractionSettings.SelectedBoundsOpacity
                : BoundsInteractionSettings.InactiveBoundsOpacity,
            0f,
            1f);

    private void DrawOverlayShape(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, ObjectOverlayShapeSnapshot overlayShape, Vector4 color, float thickness)
    {
        switch (overlayShape.Kind)
        {
            case ObjectOverlayShapeKind.Sphere:
                DrawSphereShape(drawList, viewportPos, viewportSize, overlayShape, color, thickness);
                break;
            case ObjectOverlayShapeKind.Cone:
                DrawConeShape(drawList, viewportPos, viewportSize, overlayShape, color, thickness);
                break;
            case ObjectOverlayShapeKind.SquarePyramid:
                DrawSquarePyramidShape(drawList, viewportPos, viewportSize, overlayShape, color, thickness);
                break;
        }
    }

    private void DrawSphereShape(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, ObjectOverlayShapeSnapshot overlayShape, Vector4 color, float thickness)
    {
        Span<Vector3> xyRing = stackalloc Vector3[ObjectShapeMath.WireCircleSegmentCount];
        Span<Vector3> xzRing = stackalloc Vector3[ObjectShapeMath.WireCircleSegmentCount];
        Span<Vector3> yzRing = stackalloc Vector3[ObjectShapeMath.WireCircleSegmentCount];
        ObjectShapeMath.CopyCirclePoints(overlayShape.Transform, overlayShape.Range, Vector3.UnitX, Vector3.UnitY, xyRing);
        ObjectShapeMath.CopyCirclePoints(overlayShape.Transform, overlayShape.Range, Vector3.UnitX, Vector3.UnitZ, xzRing);
        ObjectShapeMath.CopyCirclePoints(overlayShape.Transform, overlayShape.Range, Vector3.UnitY, Vector3.UnitZ, yzRing);
        DrawClosedPolyline(drawList, viewportPos, viewportSize, xyRing, color, thickness);
        DrawClosedPolyline(drawList, viewportPos, viewportSize, xzRing, color, thickness);
        DrawClosedPolyline(drawList, viewportPos, viewportSize, yzRing, color, thickness);
    }

    private void DrawConeShape(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, ObjectOverlayShapeSnapshot overlayShape, Vector4 color, float thickness)
    {
        Span<Vector3> basePoints = stackalloc Vector3[ObjectShapeMath.WireCircleSegmentCount];
        ObjectShapeMath.CopyConeBasePoints(overlayShape.Transform, overlayShape.Range, overlayShape.AngleDegrees, basePoints);
        DrawClosedPolyline(drawList, viewportPos, viewportSize, basePoints, color, thickness);

        var apex = overlayShape.Transform.Translation;
        DrawWorldLine(drawList, viewportPos, viewportSize, apex, basePoints[0], color, thickness);
        DrawWorldLine(drawList, viewportPos, viewportSize, apex, basePoints[basePoints.Length / 4], color, thickness);
        DrawWorldLine(drawList, viewportPos, viewportSize, apex, basePoints[basePoints.Length / 2], color, thickness);
        DrawWorldLine(drawList, viewportPos, viewportSize, apex, basePoints[(basePoints.Length * 3) / 4], color, thickness);
    }

    private void DrawSquarePyramidShape(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, ObjectOverlayShapeSnapshot overlayShape, Vector4 color, float thickness)
    {
        Span<Vector3> baseCorners = stackalloc Vector3[4];
        ObjectShapeMath.CopySquarePyramidBaseCorners(overlayShape.Transform, overlayShape.Range, overlayShape.AngleDegrees, baseCorners);
        DrawClosedPolyline(drawList, viewportPos, viewportSize, baseCorners, color, thickness);

        var apex = overlayShape.Transform.Translation;
        foreach (var baseCorner in baseCorners)
        {
            DrawWorldLine(drawList, viewportPos, viewportSize, apex, baseCorner, color, thickness);
        }
    }

    private void DrawClosedPolyline(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, ReadOnlySpan<Vector3> points, Vector4 color, float thickness)
    {
        if (points.Length < 2)
        {
            return;
        }

        for (var index = 0; index < points.Length; ++index)
        {
            DrawWorldLine(drawList, viewportPos, viewportSize, points[index], points[(index + 1) % points.Length], color, thickness);
        }
    }

    private void DrawWorldLine(ImDrawListPtr drawList, Vector2 viewportPos, Vector2 viewportSize, Vector3 start, Vector3 end, Vector4 color, float thickness)
    {
        if (!ObjectViewportProjectionUtility.TryProjectWorldLineToViewport(start, end, viewportPos, viewportSize, out var screenStart, out var screenEnd))
        {
            return;
        }

        drawList.AddLine(
            screenStart,
            screenEnd,
            ImGui.GetColorU32(color),
            thickness);
    }
}
