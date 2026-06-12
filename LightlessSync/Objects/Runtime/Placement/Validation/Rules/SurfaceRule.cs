using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.Runtime;

internal sealed class SurfaceRule(
    NativePlacementQuery nativeQuery,
    PlacementSurfaceResolver surfaceResolver,
    PlacementEvaluationFactory evaluationFactory) : IPlacementRule
{
    private const int FloorClearanceProbeCount = 4;

    private static readonly Vector3[] FloorClearanceDirections =
    [
        Vector3.UnitX,
        -Vector3.UnitX,
        Vector3.UnitZ,
        -Vector3.UnitZ,
    ];

    public bool TryEvaluate(
        PlacementValidationContext context,
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        out PlacementEvaluation evaluation)
    {
        if (!context.TryGetMetadata(snapshot.Id, out HousingFurnitureMetadata metadata))
        {
            evaluation = default!;
            return false;
        }

        evaluation = metadata.Surface switch
        {
            HousingPlacementSurface.Wall  => EvaluateWallFurniture(snapshot, boundsSnapshot, metadata),
            HousingPlacementSurface.Floor => EvaluateFloorFurniture(snapshot, boundsSnapshot, metadata),
            _                             => EvaluateFloorLikeFurniture(snapshot, boundsSnapshot, metadata),
        };
        return evaluation.Status != PlacementValidationStatus.Valid;
    }

    private PlacementEvaluation EvaluateFloorFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        HousingFurnitureMetadata metadata)
    {
        Vector3 placementPosition = snapshot.Transform.Position;
        if (!PlacementSurfaceResolver.TryResolveNativePlacementClearanceRadius(boundsSnapshot, out float radius))
        {
            return evaluationFactory.Unknown(
                snapshot.Id,
                PlacementIssueCode.MissingFloorClearance,
                "Floor furniture native placement clearance is not available yet.");
        }

        if (!surfaceResolver.TryResolveSurface(snapshot, boundsSnapshot, metadata, out ObjectSurfaceHit hit, out PlacementIssueCode issueCode, out string surfaceError))
        {
            return evaluationFactory.Invalid(snapshot, issueCode, surfaceError);
        }

        if (MathF.Abs(placementPosition.Y - hit.Point.Y) > PlacementValidationConstants.SurfaceAlignmentTolerance)
        {
            return evaluationFactory.Invalid(
                snapshot,
                PlacementIssueCode.NotAlignedToSurface,
                "Furniture is not aligned to its placement surface.");
        }

        return TryEvaluateFloorClearance(snapshot, placementPosition, radius, out PlacementEvaluation clearanceEvaluation)
            ? clearanceEvaluation
            : evaluationFactory.Valid(snapshot.Id);
    }

    private PlacementEvaluation EvaluateFloorLikeFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        HousingFurnitureMetadata metadata)
    {
        if (metadata.Surface == HousingPlacementSurface.Tabletop
            && snapshot.Model is FurnitureModel { AttachmentParentId: not null })
        {
            return evaluationFactory.Valid(snapshot.Id);
        }

        if (!surfaceResolver.TryResolveSurface(snapshot, boundsSnapshot, metadata, out ObjectSurfaceHit hit, out PlacementIssueCode issueCode, out string surfaceError))
        {
            return evaluationFactory.Invalid(snapshot, issueCode, surfaceError);
        }

        Vector3 placementPosition = snapshot.Transform.Position;
        if (MathF.Abs(placementPosition.Y - hit.Point.Y) > PlacementValidationConstants.SurfaceAlignmentTolerance)
        {
            return evaluationFactory.Invalid(
                snapshot,
                PlacementIssueCode.NotAlignedToSurface,
                "Furniture is not aligned to its placement surface.");
        }

        return evaluationFactory.Valid(snapshot.Id);
    }

    private PlacementEvaluation EvaluateWallFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        HousingFurnitureMetadata metadata)
    {
        if (snapshot.Model is FurnitureModel { AttachmentParentId: not null })
        {
            return evaluationFactory.Valid(snapshot.Id);
        }

        if (!WallPlacementGeometry.TryResolveProbe(snapshot, boundsSnapshot, out WallPlacementProbe probe))
        {
            return evaluationFactory.Unknown(
                snapshot.Id,
                PlacementIssueCode.WallBoundsUnavailable,
                "Wall-mounted placement validation needs furniture bounds.");
        }

        if (TryValidateWallProbe(metadata, probe.Origin, probe.Direction, probe.ExpectedDistance, out string errorMessage, out PlacementIssueCode issueCode)
            || TryValidateWallProbe(metadata, probe.Origin, -probe.Direction, probe.ExpectedDistance, out errorMessage, out issueCode))
        {
            return evaluationFactory.Valid(snapshot.Id);
        }

        return evaluationFactory.Invalid(snapshot, issueCode, errorMessage);
    }

    private bool TryEvaluateFloorClearance(
        ObjectSnapshot snapshot,
        Vector3 position,
        float radius,
        out PlacementEvaluation evaluation)
    {
        for (var index = 0; index < FloorClearanceProbeCount; ++index)
        {
            Vector3 direction = FloorClearanceDirections[index];
            Vector3 rayOrigin = position - (direction * radius) + (Vector3.UnitY * PlacementValidationConstants.NativeRayLift);
            if (!nativeQuery.TryRaycast(rayOrigin, direction, PlacementValidationConstants.NativeRayMaxDistance, out ObjectSurfaceHit hit))
            {
                continue;
            }

            Vector2 offset = new(position.X - hit.Point.X, position.Z - hit.Point.Z);
            if (offset.Length() < radius)
            {
                evaluation = evaluationFactory.Invalid(
                    snapshot,
                    PlacementIssueCode.MissingFloorClearance,
                    "Floor furniture does not have native placement clearance.");
                return true;
            }
        }

        evaluation = default!;
        return false;
    }

    private bool TryValidateWallProbe(
        HousingFurnitureMetadata metadata,
        Vector3 probeOrigin,
        Vector3 direction,
        float expectedDistance,
        out string errorMessage,
        out PlacementIssueCode issueCode)
    {
        if (!nativeQuery.TryRaycast(probeOrigin, direction, PlacementValidationConstants.NativeRayMaxDistance, out ObjectSurfaceHit hit)
            || hit.Material == 0)
        {
            issueCode = PlacementIssueCode.WallSurfaceUnavailable;
            errorMessage = "Wall-mounted furniture requires a wall placement surface.";
            return false;
        }

        if (!PlacementSurfacePolicy.TryValidateSurface(metadata, hit, out errorMessage))
        {
            issueCode = PlacementIssueCode.InvalidPlacementSurface;
            return false;
        }

        if (expectedDistance > 0f && hit.Distance - expectedDistance > PlacementValidationConstants.SurfaceAlignmentTolerance)
        {
            issueCode = PlacementIssueCode.WallFloatingFromSurface;
            errorMessage = "Wall-mounted furniture is floating away from its placement surface.";
            return false;
        }

        if (!ObjectMathUtility.TryNormalize(hit.Normal, out Vector3 surfaceNormal)
            || Vector3.Dot(surfaceNormal, -direction) < WallPlacementGeometry.NormalDotThreshold)
        {
            issueCode = PlacementIssueCode.WallNormalMismatch;
            errorMessage = "Wall-mounted furniture requires a matching wall surface normal.";
            return false;
        }

        issueCode = PlacementIssueCode.None;
        errorMessage = string.Empty;
        return true;
    }
}
