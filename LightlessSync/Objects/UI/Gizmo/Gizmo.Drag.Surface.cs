using FFXIVClientStructs.FFXIV.Client.System.Input;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal sealed partial class Gizmo
{
    private void BeginObjectGizmoSurfaceDrag(in ObjectGizmoContext context)
    {
        State.BeginSurfaceDrag(context.SelectedSnapshots, context.BoundsSnapshots, context.PrimarySnapshot, context.PivotPosition);
        DisposeObjectGizmoSurfaceDragInputSuppressionLease();
        SurfaceDragInputSuppressionLease = _gameInputSuppressionService.BeginKeyboardSuppression(GizmoConstants.SurfaceDragSuppressedKeys);
    }

    private bool HandleObjectGizmoSurfaceDragLifecycle(in ObjectGizmoContext context)
    {
        var matchesCurrentTarget = SurfaceDragState.Matches(context.PrimarySnapshot.Id);
        var currentContext = context;
        if (!HandleActiveObjectGizmoDragLifecycle(
                matchesCurrentTarget,
                true,
                () =>
                {
                    HandleObjectGizmoSurfaceDragKeyboardShortcuts(currentContext);
                    UpdateObjectGizmoSurfaceDrag(currentContext);
                },
                CompleteObjectGizmoSurfaceDrag))
        {
            return false;
        }

        return true;
    }

    private void UpdateObjectGizmoSurfaceDrag(in ObjectGizmoContext context)
    {
        if (!TryResolveCurrentPlacementHit(context, out var hit))
        {
            return;
        }

        if (SurfaceDragState.IsMultiSelection)
        {
            UpdateMultiObjectGizmoSurfaceDrag(context, hit);
            return;
        }

        UpdateSingleObjectGizmoSurfaceDrag(context, hit);
    }

    private void UpdateSingleObjectGizmoSurfaceDrag(in ObjectGizmoContext context, ObjectSurfaceHit hit)
    {
        var result = ResolveSingleSurfaceDragResult(context, hit);
        var transform = ResolveSingleSurfaceDragTransform(result);

        if (!HasSurfaceDragTransformChanged(
                transform.Position,
                SurfaceDragState.LastResolvedPosition,
                transform.RotationDegrees,
                SurfaceDragState.LastResolvedRotationDegrees))
        {
            return;
        }

        _ = TryApplyAndRecordSingleSurfaceDragTransform(transform);
    }

    private void UpdateMultiObjectGizmoSurfaceDrag(in ObjectGizmoContext context, ObjectSurfaceHit hit)
    {
        if (!TryResolveMultiObjectGizmoSurfaceDragResult(context, hit, out var result))
        {
            return;
        }

        var resolvedGroupRotationDegrees = ResolveSurfaceDragSelectionRotationDegrees(result);

        if (!HasSurfaceDragTransformChanged(
                result.PivotPosition,
                SurfaceDragState.LastResolvedPosition,
                resolvedGroupRotationDegrees,
                SurfaceDragState.LastResolvedRotationDegrees))
        {
            return;
        }

        _ = TryApplySurfaceDragSelectionResult(result);
    }

    private bool TryResolveMultiObjectGizmoSurfaceDragResult(
        in ObjectGizmoContext context,
        ObjectSurfaceHit hit,
        out GizmoSurfaceDragSelectionResult result)
        => GizmoSurfaceDragSolver.TryResolveSelection(
            hit,
            SurfaceDragState.StartRotationQuaternion,
            SurfaceDragState.SelectionEntries,
            SurfaceAlignToNormal,
            SurfaceDragState.RotationSteps,
            context.CameraRight,
            out result);

    private void HandleObjectGizmoSurfaceDragKeyboardShortcuts(in ObjectGizmoContext context)
    {
        if (!SurfaceDragState.Matches(context.PrimarySnapshot.Id))
        {
            return;
        }

        var yawSteps = SurfaceDragInputSuppressionLease?.ConsumePressedCount(SeVirtualKey.R) ?? 0;
        var pitchSteps = SurfaceDragInputSuppressionLease?.ConsumePressedCount(SeVirtualKey.T) ?? 0;
        if (SurfaceDragState.IsSingleSelection && SurfaceAlignToNormal)
        {
            pitchSteps = 0;
        }

        if (yawSteps == 0 && pitchSteps == 0)
        {
            return;
        }

        if (SurfaceDragState.IsMultiSelection)
        {
            HandleMultiObjectGizmoSurfaceDragKeyboardShortcuts(context, yawSteps, pitchSteps);
            return;
        }

        HandleSingleObjectGizmoSurfaceDragKeyboardShortcuts(context, yawSteps, pitchSteps);
    }

    private void HandleMultiObjectGizmoSurfaceDragKeyboardShortcuts(in ObjectGizmoContext context, int yawSteps, int pitchSteps)
    {
        SurfaceDragState.AddRotationSteps(yawSteps, pitchSteps);
        if (!TryResolveCurrentPlacementHit(context, out var hit)
            || !TryResolveMultiObjectGizmoSurfaceDragResult(context, hit, out var result))
        {
            return;
        }

        _ = TryApplySurfaceDragSelectionResult(result);
    }

    private void HandleSingleObjectGizmoSurfaceDragKeyboardShortcuts(in ObjectGizmoContext context, int yawSteps, int pitchSteps)
    {
        SurfaceDragState.AddRotationSteps(yawSteps, pitchSteps);

        if (TryResolveCurrentPlacementHit(context, out var hit))
        {
            _ = TryApplySurfaceDragSingleResult(ResolveSingleSurfaceDragResult(context, hit));
            return;
        }
        else if (SurfaceAlignToNormal)
        {
            return;
        }

        var rotationQuaternion = GizmoSurfaceDragSolver.ResolveRotationSteps(
            SurfaceDragState.StartRotationQuaternion,
            SurfaceDragState.RotationSteps,
            surfaceNormal: null,
            context.CameraRight);

        var transform = SurfaceDragState.StartSnapshot.Transform with
        {
            Position = SurfaceDragState.LastResolvedPosition,
            RotationDegrees = ObjectTransformMath.ToRotationDegrees(rotationQuaternion, SurfaceDragState.LastResolvedRotationDegrees),
        };

        _ = TryApplyAndRecordSingleSurfaceDragTransform(transform);
    }

    private GizmoSurfaceDragSingleResult ResolveSingleSurfaceDragResult(in ObjectGizmoContext context, ObjectSurfaceHit hit)
        => GizmoSurfaceDragSolver.ResolveSingle(
            hit,
            SurfaceDragState.StartSnapshot,
            SurfaceDragState.StartRotationQuaternion,
            SurfaceDragState.RotationSteps,
            context.CameraRight,
            SurfaceDragState.PrimaryEntry,
            SurfaceAlignToNormal);

    private bool TryApplySurfaceDragSingleResult(in GizmoSurfaceDragSingleResult result)
        => TryApplyAndRecordSingleSurfaceDragTransform(ResolveSingleSurfaceDragTransform(result));

    private ObjectTransform ResolveSingleSurfaceDragTransform(in GizmoSurfaceDragSingleResult result)
        => result.Transform with
        {
            RotationDegrees = ResolveSingleSurfaceDragRotationDegrees(result),
        };

    private bool TryApplyAndRecordSingleSurfaceDragTransform(ObjectTransform transform)
    {
        if (!TryApplySurfaceDragSingleTransform(transform, out var appliedSnapshot))
        {
            return false;
        }

        SurfaceDragState.RecordSingleApply(appliedSnapshot.Transform.Position, appliedSnapshot.Transform.RotationDegrees, appliedSnapshot);
        return true;
    }

    private bool TryApplySurfaceDragSingleTransform(ObjectTransform transform, out ObjectSnapshot appliedSnapshot)
    {
        var entry = SurfaceDragState.PrimaryEntry;
        var rotation = ObjectTransformMath.CreateRotationQuaternion(transform.RotationDegrees);
        var pivotOffset = entry.ResolvePivotOffset(rotation);
        var pivotPosition = transform.Position - pivotOffset;
        var snapPolicy = ResolveSurfaceDragSnapPolicy(pivotPosition);
        var snappedPivotPosition = snapPolicy.SnapPosition(pivotPosition);
        var appliedTransform = transform with { Position = snappedPivotPosition + pivotOffset };

        if (!_mutationService.TryUpdate(SurfaceDragState.StartSnapshot with { Transform = appliedTransform }, out appliedSnapshot))
        {
            return false;
        }

        return true;
    }

    private bool TryApplySurfaceDragSelectionResult(in GizmoSurfaceDragSelectionResult result)
    {
        var snappedPivotPosition = ResolveSurfaceDragSnapPolicy(result.PivotPosition).SnapPosition(result.PivotPosition);
        var groupDelta = GizmoSelectionTransformUtility.ResolveRotationDelta(SurfaceDragState.StartRotationQuaternion, result.GroupRotation);
        var resolvedGroupRotationDegrees = ResolveSurfaceDragSelectionRotationDegrees(result);
        var selectionEntries = SurfaceDragState.SelectionEntries;
        var snapshots = new ObjectSnapshot[selectionEntries.Count];
        for (var index = 0; index < selectionEntries.Count; ++index)
        {
            var entry = selectionEntries[index];
            snapshots[index] = entry.Snapshot with
            {
                Transform = GizmoSelectionTransformUtility.ApplyRigidRotation(
                    entry,
                    snappedPivotPosition,
                    groupDelta,
                    SurfaceDragState.ResolveReferenceRotationDegrees(entry.Snapshot.Id)),
            };
        }

        if (!_mutationService.TryUpdateMany(snapshots, out var appliedSnapshots))
        {
            return false;
        }

        SurfaceDragState.RecordSelectionApply(result.PivotPosition, resolvedGroupRotationDegrees, appliedSnapshots);
        return true;
    }

    private Vector3 ResolveSingleSurfaceDragRotationDegrees(in GizmoSurfaceDragSingleResult result)
        => ObjectTransformMath.ToRotationDegrees(result.RotationQuaternion, SurfaceDragState.LastResolvedRotationDegrees);

    private Vector3 ResolveSurfaceDragSelectionRotationDegrees(in GizmoSurfaceDragSelectionResult result)
        => ObjectTransformMath.ToRotationDegrees(result.GroupRotation, SurfaceDragState.LastResolvedRotationDegrees);

    private bool TryResolveCurrentPlacementHit(in ObjectGizmoContext context, out ObjectSurfaceHit hit)
    {
        hit = new ObjectSurfaceHit(Vector3.Zero, Vector3.Zero);
        return TryBuildCurrentMouseRay(context.ViewportPos, context.ViewportSize, out var rayOrigin, out var rayDirection)
               && _placementResolver.TryResolveFromRay(rayOrigin, rayDirection, out hit);
    }
}
