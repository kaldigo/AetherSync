using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Rendering.Drawing;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.Utils;
using LightlessSync.UI;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class EditorWindow
{
    private void SubmitBoundsOverlay(IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        if (!BoundsInteractionSettings.BoundsEnabled || boundsSnapshots.Count == 0)
        {
            return;
        }

        var thickness = MathF.Max(1.5f * ImGuiHelpers.GlobalScale, 1f);
        var batch = _drawManager.BeginPass(DrawPassKind.Bounds, "Bounds", DrawLayer.CurrentWindow);
        AddBoundsDrawPass(batch, boundsSnapshots, thickness, selected: false);
        AddBoundsDrawPass(batch, boundsSnapshots, thickness, selected: true);
    }

    private void SubmitHousingPlacementOverlay(
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        IReadOnlyDictionary<Guid, HousingPlacementEvaluation> evaluations)
    {
        if (boundsSnapshots.Count == 0 || evaluations.Count == 0)
        {
            return;
        }

        var thickness = MathF.Max(2.25f * ImGuiHelpers.GlobalScale, 1.4f);
        var color = EditorColors.Color(1f, 0.16f, 0.14f, 0.82f);
        var batch = _drawManager.BeginPass(DrawPassKind.HousingPlacement, "Housing Placement", DrawLayer.CurrentWindow);
        foreach (ObjectBoundsSnapshot boundsSnapshot in boundsSnapshots)
        {
            if (!evaluations.TryGetValue(boundsSnapshot.Id, out HousingPlacementEvaluation? evaluation)
                || evaluation.Status != HousingPlacementStatus.Invalid)
            {
                continue;
            }

            AddBoundsOverlayBox(batch, boundsSnapshot, color, thickness);
        }
    }

    private void DrawCurrentWindowLayer()
    {
        if (!_drawManager.HasPendingLayer(DrawLayer.CurrentWindow))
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

        using var overlay = BeginEditorOverlayWindow("##objectEditorOverlay", overlayFlags);
        if (!overlay.Success)
        {
            return;
        }

        _drawManager.DrawLayer(viewport.Pos, viewport.Size, DrawLayer.CurrentWindow);
    }

    private void AddBoundsDrawPass(
        DrawBatch batch,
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

            AddBoundsOverlayBox(
                batch,
                boundsSnapshot,
                ResolveBoundsOverlayColor(boundsSnapshot.Kind, selected),
                thickness);
        }
    }

    private static ImRaiiScope.WindowScope BeginEditorOverlayWindow(string name, ImGuiWindowFlags flags)
        => ImRaiiScope.Window(name, flags);

    private void AddBoundsOverlayBox(
        DrawBatch batch,
        ObjectBoundsSnapshot boundsSnapshot,
        Vector4 color,
        float thickness)
    {
        if (boundsSnapshot.OverlayShape is not null)
        {
            AddOverlayShape(batch, boundsSnapshot.OverlayShape, color, thickness);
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

        ShapeBuilder.AddBox(batch, worldCorners, color, thickness);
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

    private static void AddOverlayShape(DrawBatch batch, ObjectOverlayShapeSnapshot overlayShape, Vector4 color, float thickness)
    {
        switch (overlayShape.Kind)
        {
            case ObjectOverlayShapeKind.Sphere:
                ShapeBuilder.AddSphere(batch, overlayShape.Transform, overlayShape.Range, color, thickness);
                break;
            case ObjectOverlayShapeKind.Cone:
                ShapeBuilder.AddCone(batch, overlayShape.Transform, overlayShape.Range, overlayShape.AngleDegrees, color, thickness);
                break;
            case ObjectOverlayShapeKind.SquarePyramid:
                ShapeBuilder.AddSquarePyramid(batch, overlayShape.Transform, overlayShape.Range, overlayShape.AngleDegrees, color, thickness);
                break;
        }
    }
}
