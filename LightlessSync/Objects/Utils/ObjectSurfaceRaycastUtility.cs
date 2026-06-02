using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System.Numerics;

namespace LightlessSync.Objects.Utils;

internal readonly record struct ObjectSurfaceHit(
    Vector3 Point,
    Vector3 Normal,
    ulong Material = 0,
    nint ColliderAddress = 0,
    float Distance = 0f)
{
    public bool HasCollider
        => ColliderAddress != 0;

    public bool HasMaterial(ulong materialMask)
        => (Material & materialMask) != 0;
}

internal static class ObjectSurfaceRaycastUtility
{
    public const float MinimumHitDistance = 0.001f;

    public static unsafe bool TryBuildScreenRay(
        Vector2 viewportPos,
        Vector2 viewportSize,
        Vector2 mousePosition,
        out Vector3 rayOrigin,
        out Vector3 rayDirection)
    {
        rayOrigin = default;
        rayDirection = default;

        var viewportMouse = mousePosition - viewportPos;
        if (viewportMouse.X < 0f
            || viewportMouse.Y < 0f
            || viewportMouse.X > viewportSize.X
            || viewportMouse.Y > viewportSize.Y)
        {
            return false;
        }

        var control = Control.Instance();
        if (control == null)
        {
            return false;
        }

        var activeCamera = control->CameraManager.GetActiveCamera();
        if (activeCamera == null)
        {
            return false;
        }

        var ray = activeCamera->SceneCamera.ScreenPointToRay(viewportMouse);
        var direction = new Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z);
        if (!ObjectMathUtility.TryNormalize(direction, out rayDirection))
        {
            return false;
        }

        rayOrigin = new Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z);
        return true;
    }

    public static unsafe bool TryRaycastSurface(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        out ObjectSurfaceHit hit,
        float maxDistance = 1000000f)
    {
        hit = new ObjectSurfaceHit(Vector3.Zero, Vector3.Zero);

        if (!ObjectMathUtility.TryNormalize(rayDirection, out var normalizedDirection))
        {
            return false;
        }

        if (!BGCollisionModule.RaycastMaterialFilter(rayOrigin, normalizedDirection, out var raycastHit, maxDistance))
        {
            return false;
        }

        hit = new ObjectSurfaceHit(
            raycastHit.Point,
            ResolveSurfaceNormal(raycastHit, normalizedDirection),
            raycastHit.Material,
            (nint)raycastHit.Object,
            raycastHit.Distance);
        return true;
    }

    public static Vector3 ResolveSurfaceNormal(in RaycastHit raycastHit, Vector3 rayDirection)
    {
        var triangleNormal = ComputeTriangleNormal(raycastHit.V1, raycastHit.V2, raycastHit.V3);
        if (ObjectMathUtility.HasLength(triangleNormal))
        {
            return OrientSurfaceNormal(triangleNormal, rayDirection);
        }

        if (ObjectMathUtility.TryNormalize(raycastHit.Normal, out var normalizedNormal))
        {
            return OrientSurfaceNormal(normalizedNormal, rayDirection);
        }

        return Vector3.Zero;
    }

    /// <summary> intersects a ray against one plane </summary>
    /// <param name="rayOrigin">the ray origin in world space</param>
    /// <param name="rayDirection">the ray direction in world space</param>
    /// <param name="planePoint">any point on the plane</param>
    /// <param name="planeNormal">the plane normal</param>
    /// <param name="intersectionPoint">the resolved hit point when an intersection exists in front of the ray</param>
    /// <returns>true when the ray intersects the plane in front of the origin</returns>
    public static bool TryIntersectRayPlane(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        Vector3 planePoint,
        Vector3 planeNormal,
        out Vector3 intersectionPoint)
    {
        intersectionPoint = default;
        if (!ObjectMathUtility.HasLength(rayDirection) || !ObjectMathUtility.HasLength(planeNormal))
        {
            return false;
        }

        var denominator = Vector3.Dot(rayDirection, planeNormal);
        if (ObjectMathUtility.IsNearlyZero(denominator))
        {
            return false;
        }

        var distance = Vector3.Dot(planePoint - rayOrigin, planeNormal) / denominator;
        if (distance < 0f)
        {
            return false;
        }

        intersectionPoint = rayOrigin + (rayDirection * distance);
        return true;
    }

    private static Vector3 ComputeTriangleNormal(Vector3 v1, Vector3 v2, Vector3 v3)
    {
        var edge1 = v2 - v1;
        var edge2 = v3 - v1;
        var normal = Vector3.Cross(edge1, edge2);
        return ObjectMathUtility.TryNormalize(normal, out var normalizedNormal)
            ? normalizedNormal
            : Vector3.Zero;
    }

    public static Vector3 OrientSurfaceNormal(Vector3 normal, Vector3 rayDirection)
    {
        if (!ObjectMathUtility.TryNormalize(normal, out var orientedNormal))
        {
            return Vector3.Zero;
        }

        return Vector3.Dot(orientedNormal, rayDirection) > 0f
            ? -orientedNormal
            : orientedNormal;
    }

    public static float ResolveMaxDistance(float maxDistance)
        => float.IsFinite(maxDistance) && maxDistance > MinimumHitDistance
            ? maxDistance
            : float.PositiveInfinity;
}
