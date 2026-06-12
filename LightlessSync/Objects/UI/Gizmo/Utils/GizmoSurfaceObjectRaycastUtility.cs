using LightlessSync.Objects.Models;
using LightlessSync.Objects.Utils;
using System.Numerics;

namespace LightlessSync.Objects.UI;

internal static class GizmoSurfaceObjectRaycastUtility
{
    public static bool TryRaycastObjectBounds(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        IReadOnlyList<ObjectBoundsSnapshot> boundsSnapshots,
        IReadOnlyList<GizmoSelectionEntry> excludedEntries,
        out ObjectSurfaceHit hit,
        float maxDistance)
    {
        hit = new ObjectSurfaceHit(Vector3.Zero, Vector3.Zero);
        if (!ObjectMathUtility.TryNormalize(rayDirection, out Vector3 normalizedDirection))
        {
            return false;
        }

        var closestDistance = ObjectSurfaceRaycastUtility.ResolveMaxDistance(maxDistance);
        foreach (ObjectBoundsSnapshot boundsSnapshot in boundsSnapshots)
        {
            if (IsExcluded(boundsSnapshot.Id, excludedEntries)
             || !TryRaycastBounds(rayOrigin, normalizedDirection, boundsSnapshot, out ObjectSurfaceHit candidate, closestDistance))
            {
                continue;
            }

            closestDistance = candidate.Distance;
            hit = candidate with
            {
                Source = ObjectSurfaceHitSource.ObjectBounds,
                TargetObjectId = boundsSnapshot.Id,
            };
        }

        return hit.Distance > ObjectSurfaceRaycastUtility.MinimumHitDistance;
    }

    private static bool TryRaycastBounds(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        ObjectBoundsSnapshot boundsSnapshot,
        out ObjectSurfaceHit hit,
        float maxDistance)
        => boundsSnapshot.LocalBounds is { } localBounds
            ? ObjectBoundsRaycastUtility.TryRaycastOrientedBounds(rayOrigin, rayDirection, localBounds, out hit, maxDistance)
            : ObjectBoundsRaycastUtility.TryRaycastAxisAlignedBounds(rayOrigin, rayDirection, boundsSnapshot.Min, boundsSnapshot.Max, out hit, maxDistance);

    private static bool IsExcluded(Guid id, IReadOnlyList<GizmoSelectionEntry> excludedEntries)
    {
        foreach (GizmoSelectionEntry entry in excludedEntries)
        {
            if (entry.Snapshot.Id == id)
            {
                return true;
            }
        }

        return false;
    }
}
