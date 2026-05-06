using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.Runtime;

internal enum HousingPlacementStatus
{
    Unknown,
    Valid,
    Invalid,
}

internal sealed record HousingPlacementEvaluation(
    Guid ObjectId,
    HousingPlacementStatus Status,
    string Message);

internal sealed class HousingPlacementEvaluator(
    IObjectHousingModePolicy housingModePolicy,
    IObjectCatalogService catalogService,
    HousingPlacementNativeQuery nativeQuery)
{
    private const int FloorClearanceProbeCount = 4;
    private const float NativeRayLift = 0.20f;
    private const float NativeRayMaxDistance = 100f;
    private const float FloatingTolerance = 0.08f;
    private const float WallNormalDotThreshold = 0.65f;
    private const float PileLimitScale = 0.01f;
    private const float PileLimitBroadphaseScale = 1.1f;

    private static readonly Vector3[] FloorClearanceDirections =
    [
        Vector3.UnitX,
        -Vector3.UnitX,
        Vector3.UnitZ,
        -Vector3.UnitZ,
    ];

    private static readonly IReadOnlyDictionary<Guid, HousingPlacementEvaluation> EmptyEvaluations =
        new Dictionary<Guid, HousingPlacementEvaluation>();

    private readonly Dictionary<Guid, CachedEvaluation> _cache = [];

    public IReadOnlyDictionary<Guid, HousingPlacementEvaluation> Evaluate(
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        ObjectHousingModeState state = housingModePolicy.GetState();
        if (!state.IsHousingMode)
        {
            _cache.Clear();
            return EmptyEvaluations;
        }

        Dictionary<Guid, ObjectBoundsSnapshot> boundsById = BuildBoundsLookup(boundsSnapshots);
        Dictionary<Guid, HousingFurnitureMetadata> metadataById = BuildFurnitureMetadataLookup(localSnapshots);
        int footprintSignature = BuildFootprintSignature(localSnapshots, metadataById);
        Dictionary<Guid, HousingPlacementEvaluation> evaluations = [];
        HashSet<Guid> evaluatedIds = [];
        foreach (ObjectSnapshot snapshot in localSnapshots)
        {
            if (snapshot.Kind != ObjectKind.Furniture)
            {
                continue;
            }

            evaluatedIds.Add(snapshot.Id);
            if (!boundsById.TryGetValue(snapshot.Id, out ObjectBoundsSnapshot? boundsSnapshot))
            {
                evaluations[snapshot.Id] = new HousingPlacementEvaluation(
                    snapshot.Id,
                    HousingPlacementStatus.Unknown,
                    "Furniture bounds are not available yet.");
                continue;
            }

            EvaluationCacheKey cacheKey = new(state, snapshot, boundsSnapshot, footprintSignature);
            if (_cache.TryGetValue(snapshot.Id, out CachedEvaluation cached)
                && cached.Key == cacheKey)
            {
                evaluations[snapshot.Id] = cached.Evaluation;
                continue;
            }

            HousingPlacementEvaluation evaluation = EvaluateFurniture(snapshot, boundsSnapshot, localSnapshots, metadataById);
            _cache[snapshot.Id] = new CachedEvaluation(cacheKey, evaluation);
            evaluations[snapshot.Id] = evaluation;
        }

        ApplyAttachmentEvaluations(localSnapshots, evaluations);

        foreach (Guid cachedId in _cache.Keys.Except(evaluatedIds).ToList())
        {
            _cache.Remove(cachedId);
        }

        return evaluations;
    }

    private HousingPlacementEvaluation EvaluateFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        if (snapshot.Model is not FurnitureModel furnitureModel
            || string.IsNullOrWhiteSpace(furnitureModel.SharedGroupPath))
        {
            return Invalid(snapshot.Id, "Housing mode requires a valid furniture shared group path.");
        }

        if (!metadataById.TryGetValue(snapshot.Id, out HousingFurnitureMetadata? metadata))
        {
            return Unknown(snapshot.Id, "Furniture housing metadata is not available.");
        }

        return metadata.Surface == HousingPlacementSurface.Wall
            ? EvaluateWallFurniture(snapshot, boundsSnapshot, metadata, localSnapshots, metadataById)
            : EvaluateFloorLikeFurniture(snapshot, boundsSnapshot, metadata, localSnapshots, metadataById);
    }

    private HousingPlacementEvaluation EvaluateFloorLikeFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        HousingFurnitureMetadata metadata,
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        if (metadata.Surface == HousingPlacementSurface.Tabletop
            && snapshot.Model is FurnitureModel { AttachmentParentId: not null })
        {
            return EvaluateAttachedTabletopFurniture(snapshot, metadata, localSnapshots, metadataById);
        }

        if (!TryResolvePlacementSurface(snapshot, out ObjectSurfaceHit hit))
        {
            return Invalid(snapshot.Id, "Furniture does not have a valid housing placement surface.");
        }

        if (!HousingSurfacePolicy.TryValidateSurface(metadata, hit, out string surfaceError))
        {
            return Invalid(snapshot.Id, surfaceError);
        }

        if (MathF.Abs(snapshot.Transform.Position.Y - hit.Point.Y) > FloatingTolerance)
        {
            return Invalid(snapshot.Id, "Furniture is not aligned to its placement surface.");
        }

        if (metadata.Surface == HousingPlacementSurface.Floor
            && !TryValidateFloorClearance(snapshot.Transform.Position, boundsSnapshot, out string clearanceError))
        {
            return Invalid(snapshot.Id, clearanceError);
        }

        return EvaluateSharedNativeChecks(snapshot, metadata, localSnapshots, metadataById);
    }

    private HousingPlacementEvaluation EvaluateAttachedTabletopFurniture(
        ObjectSnapshot snapshot,
        HousingFurnitureMetadata metadata,
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        HousingPlacementEvaluation sharedEvaluation = EvaluateSharedNativeChecks(snapshot, metadata, localSnapshots, metadataById);
        return sharedEvaluation.Status == HousingPlacementStatus.Valid
            ? Unknown(snapshot.Id, "Attached tabletop placement needs native parent surface validation.")
            : sharedEvaluation;
    }

    private HousingPlacementEvaluation EvaluateWallFurniture(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        HousingFurnitureMetadata metadata,
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        if (!TryResolveWallProbe(snapshot, boundsSnapshot, out Vector3 probeOrigin, out Vector3 primaryDirection, out float expectedDistance))
        {
            return Unknown(snapshot.Id, "Wall-mounted placement validation needs furniture bounds.");
        }

        if (TryValidateWallProbe(metadata, probeOrigin, primaryDirection, expectedDistance, out string errorMessage)
            || TryValidateWallProbe(metadata, probeOrigin, -primaryDirection, expectedDistance, out errorMessage))
        {
            return EvaluateSharedNativeChecks(snapshot, metadata, localSnapshots, metadataById);
        }

        return Invalid(snapshot.Id, errorMessage);
    }

    private HousingPlacementEvaluation EvaluateSharedNativeChecks(
        ObjectSnapshot snapshot,
        HousingFurnitureMetadata metadata,
        IReadOnlyList<ObjectSnapshot> localSnapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        HousingPlacementStatus containmentStatus = nativeQuery.CheckHousingContainment(snapshot.Transform.Position);
        if (containmentStatus == HousingPlacementStatus.Invalid)
        {
            return Invalid(snapshot.Id, "Furniture is outside the current housing placement area.");
        }

        if (containmentStatus == HousingPlacementStatus.Unknown)
        {
            return Unknown(snapshot.Id, "Housing placement area containment is not available.");
        }

        if (metadata.RequiresAquariumFootprintValidation && !metadata.HasAquariumFootprint)
        {
            return Unknown(snapshot.Id, "Aquarium and showcase footprint metadata is not available.");
        }

        if (metadata.HasAquariumFootprint
            && HasPileFootprintConflict(snapshot, metadata, localSnapshots, metadataById))
        {
            return Invalid(snapshot.Id, "Aquarium or showcase footprint overlaps another tabletop display item.");
        }

        return Valid(snapshot.Id);
    }

    private bool TryResolvePlacementSurface(ObjectSnapshot snapshot, out ObjectSurfaceHit hit)
    {
        Vector3 rayOrigin = snapshot.Transform.Position + (Vector3.UnitY * NativeRayLift);
        return nativeQuery.TryRaycast(rayOrigin, -Vector3.UnitY, NativeRayMaxDistance, out hit)
               && hit.Material != 0;
    }

    private bool TryValidateFloorClearance(
        Vector3 position,
        ObjectBoundsSnapshot boundsSnapshot,
        out string errorMessage)
    {
        if (!TryResolveFloorClearanceRadius(boundsSnapshot, out float radius))
        {
            errorMessage = "Floor furniture clearance validation needs furniture bounds.";
            return false;
        }

        for (var index = 0; index < FloorClearanceProbeCount; ++index)
        {
            Vector3 rayOrigin = position - (FloorClearanceDirections[index] * radius) + (Vector3.UnitY * NativeRayLift);
            if (!nativeQuery.TryRaycast(rayOrigin, -Vector3.UnitY, NativeRayMaxDistance, out ObjectSurfaceHit hit))
            {
                continue;
            }

            Vector2 offset = new(position.X - hit.Point.X, position.Z - hit.Point.Z);
            if (offset.Length() < radius)
            {
                errorMessage = "Floor furniture does not have native placement clearance.";
                return false;
            }
        }

        errorMessage = string.Empty;
        return true;
    }

    private bool TryValidateWallProbe(
        HousingFurnitureMetadata metadata,
        Vector3 probeOrigin,
        Vector3 direction,
        float expectedDistance,
        out string errorMessage)
    {
        if (!nativeQuery.TryRaycast(probeOrigin, direction, NativeRayMaxDistance, out ObjectSurfaceHit hit)
            || hit.Material == 0)
        {
            errorMessage = "Wall-mounted furniture requires a wall placement surface.";
            return false;
        }

        if (!HousingSurfacePolicy.TryValidateSurface(metadata, hit, out errorMessage))
        {
            return false;
        }

        if (expectedDistance > 0f && hit.Distance - expectedDistance > FloatingTolerance)
        {
            errorMessage = "Wall-mounted furniture is floating away from its placement surface.";
            return false;
        }

        if (!ObjectMathUtility.TryNormalize(hit.Normal, out Vector3 surfaceNormal)
            || Vector3.Dot(surfaceNormal, -direction) < WallNormalDotThreshold)
        {
            errorMessage = "Wall-mounted furniture requires a matching wall surface normal.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    private static Dictionary<Guid, ObjectBoundsSnapshot> BuildBoundsLookup(IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots)
    {
        Dictionary<Guid, ObjectBoundsSnapshot> boundsById = new(boundsSnapshots.Count);
        foreach (ObjectBoundsSnapshot boundsSnapshot in boundsSnapshots)
        {
            boundsById[boundsSnapshot.Id] = boundsSnapshot;
        }

        return boundsById;
    }

    private Dictionary<Guid, HousingFurnitureMetadata> BuildFurnitureMetadataLookup(IReadOnlyList<ObjectSnapshot> snapshots)
    {
        Dictionary<Guid, HousingFurnitureMetadata> metadataById = [];
        foreach (ObjectSnapshot snapshot in snapshots)
        {
            if (snapshot.Model is not FurnitureModel furnitureModel)
            {
                continue;
            }

            if (catalogService.TryResolveFurnitureMetadata(
                    furnitureModel.SharedGroupPath,
                    furnitureModel.HousingRowId,
                    furnitureModel.ItemRowId,
                    out HousingFurnitureMetadata? metadata))
            {
                metadataById[snapshot.Id] = metadata;
            }
        }

        return metadataById;
    }

    private static int BuildFootprintSignature(
        IReadOnlyList<ObjectSnapshot> snapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        HashCode hashCode = new();
        foreach (ObjectSnapshot snapshot in snapshots)
        {
            if (!metadataById.TryGetValue(snapshot.Id, out HousingFurnitureMetadata? metadata)
                || !metadata.HasAquariumFootprint)
            {
                continue;
            }

            hashCode.Add(snapshot.Id);
            hashCode.Add(snapshot.Transform.Position);
            hashCode.Add(snapshot.Transform.RotationDegrees.Y);
            hashCode.Add(metadata.PileFootprint);
        }

        return hashCode.ToHashCode();
    }

    private static bool HasPileFootprintConflict(
        ObjectSnapshot snapshot,
        HousingFurnitureMetadata metadata,
        IReadOnlyList<ObjectSnapshot> snapshots,
        IReadOnlyDictionary<Guid, HousingFurnitureMetadata> metadataById)
    {
        if (metadata.PileFootprint is not { HasArea: true } footprint)
        {
            return false;
        }

        foreach (ObjectSnapshot otherSnapshot in snapshots)
        {
            if (otherSnapshot.Id == snapshot.Id
                || !metadataById.TryGetValue(otherSnapshot.Id, out HousingFurnitureMetadata? otherMetadata)
                || otherMetadata.PileFootprint is not { HasArea: true } otherFootprint)
            {
                continue;
            }

            if (PileFootprintsOverlap(snapshot, footprint, otherSnapshot, otherFootprint))
            {
                return true;
            }
        }

        return false;
    }

    private static bool PileFootprintsOverlap(
        ObjectSnapshot left,
        HousingPileFootprint leftFootprint,
        ObjectSnapshot right,
        HousingPileFootprint rightFootprint)
    {
        if (!PileHeightsOverlap(left.Transform.Position.Y, leftFootprint, right.Transform.Position.Y, rightFootprint))
        {
            return false;
        }

        PileFootprintRect leftRect = BuildPileFootprintRect(left, leftFootprint);
        PileFootprintRect rightRect = BuildPileFootprintRect(right, rightFootprint);
        float broadphaseRadius = (leftRect.Radius + rightRect.Radius) * PileLimitBroadphaseScale;
        if (Vector2.DistanceSquared(leftRect.Center, rightRect.Center) > broadphaseRadius * broadphaseRadius)
        {
            return false;
        }

        return PileRectanglesOverlap(leftRect, rightRect);
    }

    private static bool PileHeightsOverlap(
        float leftY,
        HousingPileFootprint leftFootprint,
        float rightY,
        HousingPileFootprint rightFootprint)
        => leftY <= rightY + (rightFootprint.Height * PileLimitScale)
           && rightY <= leftY + (leftFootprint.Height * PileLimitScale);

    private static PileFootprintRect BuildPileFootprintRect(ObjectSnapshot snapshot, HousingPileFootprint footprint)
    {
        Quaternion rotation = ObjectTransformMath.CreateRotationQuaternion(snapshot.Transform.RotationDegrees);
        Vector2 right = ResolveFootprintAxis(Vector3.Transform(Vector3.UnitX, rotation), Vector2.UnitX);
        Vector2 forward = ResolveFootprintAxis(Vector3.Transform(Vector3.UnitZ, rotation), Vector2.UnitY);
        Vector2 halfExtents = new(
            footprint.Width * PileLimitScale * 0.5f,
            footprint.Depth * PileLimitScale * 0.5f);

        return new PileFootprintRect(
            new Vector2(snapshot.Transform.Position.X, snapshot.Transform.Position.Z),
            right,
            forward,
            halfExtents);
    }

    private static Vector2 ResolveFootprintAxis(Vector3 axis, Vector2 fallback)
    {
        Vector2 projectedAxis = new(axis.X, axis.Z);
        return ObjectMathUtility.TryNormalize(projectedAxis, out var normalizedAxis)
            ? normalizedAxis
            : fallback;
    }

    private static bool PileRectanglesOverlap(PileFootprintRect left, PileFootprintRect right)
        => OverlapsOnAxis(left, right, left.Right)
           && OverlapsOnAxis(left, right, left.Forward)
           && OverlapsOnAxis(left, right, right.Right)
           && OverlapsOnAxis(left, right, right.Forward);

    private static bool OverlapsOnAxis(PileFootprintRect left, PileFootprintRect right, Vector2 axis)
    {
        float leftRadius = left.ProjectRadius(axis);
        float rightRadius = right.ProjectRadius(axis);
        float distance = MathF.Abs(Vector2.Dot(right.Center - left.Center, axis));
        return distance <= leftRadius + rightRadius;
    }

    private static void ApplyAttachmentEvaluations(
        IReadOnlyList<ObjectSnapshot> snapshots,
        Dictionary<Guid, HousingPlacementEvaluation> evaluations)
    {
        Dictionary<Guid, ObjectSnapshot> snapshotsById = BuildSnapshotLookup(snapshots);
        Dictionary<Guid, HousingPlacementEvaluation> resolvedEvaluations = [];
        foreach (ObjectSnapshot snapshot in snapshots)
        {
            if (!evaluations.ContainsKey(snapshot.Id))
            {
                continue;
            }

            evaluations[snapshot.Id] = ResolveAttachmentEvaluation(
                snapshot.Id,
                snapshotsById,
                evaluations,
                resolvedEvaluations,
                []);
        }
    }

    private static HousingPlacementEvaluation ResolveAttachmentEvaluation(
        Guid objectId,
        IReadOnlyDictionary<Guid, ObjectSnapshot> snapshotsById,
        IReadOnlyDictionary<Guid, HousingPlacementEvaluation> evaluations,
        Dictionary<Guid, HousingPlacementEvaluation> resolvedEvaluations,
        HashSet<Guid> visitingIds)
    {
        if (resolvedEvaluations.TryGetValue(objectId, out HousingPlacementEvaluation? resolvedEvaluation))
        {
            return resolvedEvaluation!;
        }

        if (!evaluations.TryGetValue(objectId, out HousingPlacementEvaluation? evaluation))
        {
            HousingPlacementEvaluation missingEvaluation = Unknown(objectId, "Furniture placement has not been evaluated.");
            resolvedEvaluations[objectId] = missingEvaluation;
            return missingEvaluation;
        }

        if (!snapshotsById.TryGetValue(objectId, out ObjectSnapshot? snapshot)
            || snapshot is null
            || snapshot.Model is not FurnitureModel { AttachmentParentId: { } parentId })
        {
            resolvedEvaluations[objectId] = evaluation;
            return evaluation;
        }

        if (!visitingIds.Add(objectId))
        {
            HousingPlacementEvaluation cycleEvaluation = Invalid(objectId, "Furniture attachment hierarchy contains a cycle.");
            resolvedEvaluations[objectId] = cycleEvaluation;
            return cycleEvaluation;
        }

        HousingPlacementEvaluation attachmentEvaluation = ResolveParentAttachmentEvaluation(
            snapshot,
            parentId,
            evaluation,
            snapshotsById,
            evaluations,
            resolvedEvaluations,
            visitingIds);

        visitingIds.Remove(objectId);
        resolvedEvaluations[objectId] = attachmentEvaluation;
        return attachmentEvaluation;
    }

    private static HousingPlacementEvaluation ResolveParentAttachmentEvaluation(
        ObjectSnapshot snapshot,
        Guid parentId,
        HousingPlacementEvaluation evaluation,
        IReadOnlyDictionary<Guid, ObjectSnapshot> snapshotsById,
        IReadOnlyDictionary<Guid, HousingPlacementEvaluation> evaluations,
        Dictionary<Guid, HousingPlacementEvaluation> resolvedEvaluations,
        HashSet<Guid> visitingIds)
    {
        if (!snapshotsById.TryGetValue(parentId, out ObjectSnapshot? parentSnapshot)
            || parentSnapshot is null
            || parentSnapshot.Kind != ObjectKind.Furniture)
        {
            return Unknown(snapshot.Id, "Furniture attachment parent is not available in the current layout.");
        }

        HousingPlacementEvaluation parentEvaluation = ResolveAttachmentEvaluation(
            parentId,
            snapshotsById,
            evaluations,
            resolvedEvaluations,
            visitingIds);

        if (parentEvaluation.Status == HousingPlacementStatus.Invalid)
        {
            return Invalid(snapshot.Id, "Furniture attachment parent placement is invalid.");
        }

        if (parentEvaluation.Status == HousingPlacementStatus.Unknown
            && evaluation.Status == HousingPlacementStatus.Valid)
        {
            return Unknown(snapshot.Id, "Furniture attachment parent placement is not verified.");
        }

        return evaluation;
    }

    private static Dictionary<Guid, ObjectSnapshot> BuildSnapshotLookup(IReadOnlyList<ObjectSnapshot> snapshots)
    {
        Dictionary<Guid, ObjectSnapshot> snapshotsById = new(snapshots.Count);
        foreach (ObjectSnapshot snapshot in snapshots)
        {
            snapshotsById[snapshot.Id] = snapshot;
        }

        return snapshotsById;
    }

    private static bool TryResolveFloorClearanceRadius(ObjectBoundsSnapshot boundsSnapshot, out float radius)
    {
        if (boundsSnapshot.LocalBounds is { } localBounds)
        {
            Vector3 halfExtents = localBounds.HalfExtents;
            radius = MathF.Min(MathF.Abs(halfExtents.X), MathF.Abs(halfExtents.Z));
        }
        else
        {
            Vector3 halfExtents = (boundsSnapshot.Max - boundsSnapshot.Min) * 0.5f;
            radius = MathF.Min(MathF.Abs(halfExtents.X), MathF.Abs(halfExtents.Z));
        }

        return radius > ObjectMathUtility.ScalarEpsilon;
    }

    private static bool TryResolveWallProbe(
        ObjectSnapshot snapshot,
        ObjectBoundsSnapshot boundsSnapshot,
        out Vector3 probeOrigin,
        out Vector3 direction,
        out float expectedDistance)
    {
        Quaternion rotation = ObjectTransformMath.CreateRotationQuaternion(snapshot.Transform.RotationDegrees);
        direction = Vector3.Transform(-Vector3.UnitZ, rotation);
        if (!ObjectMathUtility.TryNormalize(direction, out direction))
        {
            probeOrigin = default;
            expectedDistance = 0f;
            return false;
        }

        if (boundsSnapshot.LocalBounds is { } localBounds)
        {
            probeOrigin = localBounds.Transform.Translation;
            expectedDistance = ObjectShapeMath.ComputeOrientedBoundsSupportExtent(rotation, localBounds.HalfExtents, direction);
        }
        else
        {
            probeOrigin = (boundsSnapshot.Min + boundsSnapshot.Max) * 0.5f;
            Vector3 halfExtents = (boundsSnapshot.Max - boundsSnapshot.Min) * 0.5f;
            expectedDistance = Vector3.Dot(halfExtents, Vector3.Abs(direction));
        }

        return true;
    }

    private static HousingPlacementEvaluation Valid(Guid objectId)
        => new(objectId, HousingPlacementStatus.Valid, string.Empty);

    private static HousingPlacementEvaluation Unknown(Guid objectId, string message)
        => new(objectId, HousingPlacementStatus.Unknown, message);

    private static HousingPlacementEvaluation Invalid(Guid objectId, string message)
        => new(objectId, HousingPlacementStatus.Invalid, message);

    private readonly record struct EvaluationCacheKey(
        ObjectHousingModeState State,
        ObjectSnapshot Snapshot,
        ObjectBoundsSnapshot BoundsSnapshot,
        int FootprintSignature);

    private readonly record struct CachedEvaluation(
        EvaluationCacheKey Key,
        HousingPlacementEvaluation Evaluation);

    private readonly record struct PileFootprintRect(
        Vector2 Center,
        Vector2 Right,
        Vector2 Forward,
        Vector2 HalfExtents)
    {
        public float Radius
            => MathF.Max(HalfExtents.X, HalfExtents.Y);

        public float ProjectRadius(Vector2 axis)
            => (MathF.Abs(Vector2.Dot(Right, axis)) * HalfExtents.X)
               + (MathF.Abs(Vector2.Dot(Forward, axis)) * HalfExtents.Y);
    }
}
