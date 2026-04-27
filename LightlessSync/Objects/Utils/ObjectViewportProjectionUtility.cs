using FFXIVClientStructs.FFXIV.Client.Game.Control;
using System.Numerics;

namespace LightlessSync.Objects.Utils;

internal static class ObjectViewportProjectionUtility
{
    private const float DepthResolveMinEpsilon = 0.05f;
    private const float DepthResolveFarDistance = 100f;
    private const float DepthResolveTolerance = 0.0001f;

    public static unsafe bool TryGetActiveCameraProjection(out Matrix4x4 viewProjection, out Matrix4x4 viewMatrix, out float nearPlane)
    {
        viewProjection = default;
        viewMatrix = default;
        nearPlane = 0f;

        var control = Control.Instance();
        if (control == null)
        {
            return false;
        }

        var activeCamera = control->CameraManager.GetActiveCamera();
        var renderCamera = activeCamera != null ? activeCamera->SceneCamera.RenderCamera : null;
        if (renderCamera == null)
        {
            return false;
        }

        viewProjection = control->ViewProjectionMatrix;
        viewMatrix = activeCamera->SceneCamera.ViewMatrix;
        viewMatrix.M44 = 1f;
        nearPlane = renderCamera->NearPlane;
        return true;
    }

    public static bool TryResolveReverseDepth(
        Matrix4x4 viewProjection,
        Matrix4x4 viewMatrix,
        float nearPlane,
        out bool reverseDepth)
    {
        reverseDepth = false;
        if (!Matrix4x4.Invert(viewMatrix, out var inverseView))
        {
            return false;
        }

        var projection = inverseView * viewProjection;
        var nearDistance = MathF.Max(nearPlane + DepthResolveMinEpsilon, DepthResolveMinEpsilon);
        var farDistance = nearDistance + DepthResolveFarDistance;

        return TryResolveProjectedDepthOrder(projection, nearDistance, farDistance, 0f, 1f, out reverseDepth)
            || TryResolveProjectedDepthOrder(projection, -nearDistance, -farDistance, 0f, 1f, out reverseDepth)
            || TryResolveProjectedDepthOrder(projection, nearDistance, farDistance, -1f, 1f, out reverseDepth)
            || TryResolveProjectedDepthOrder(projection, -nearDistance, -farDistance, -1f, 1f, out reverseDepth);
    }

    public static bool TryProjectWorldPointToViewport(
        Matrix4x4 viewProjection,
        Vector3 worldPoint,
        Vector2 viewportPos,
        Vector2 viewportSize,
        out Vector2 screenPoint)
    {
        var projected = Vector4.Transform(new Vector4(worldPoint, 1f), viewProjection);
        if (!float.IsFinite(projected.W) || projected.W <= float.Epsilon)
        {
            screenPoint = default;
            return false;
        }

        projected *= 1f / projected.W;
        screenPoint = new Vector2(
            (projected.X + 1f) * viewportSize.X * 0.5f,
            (1f - projected.Y) * viewportSize.Y * 0.5f) + viewportPos;
        return true;
    }

    public static bool TryProjectWorldLineToViewport(
        Vector3 start,
        Vector3 end,
        Vector2 viewportPos,
        Vector2 viewportSize,
        out Vector2 screenStart,
        out Vector2 screenEnd)
    {
        screenStart = default;
        screenEnd = default;

        if (!TryGetActiveCameraProjection(out var viewProjection, out var viewMatrix, out var nearPlane))
        {
            return false;
        }

        var nearClipPlane = new Vector4(viewMatrix.M13, viewMatrix.M23, viewMatrix.M33, viewMatrix.M43 + nearPlane);
        if (!TryClipLineToPlane(nearClipPlane, ref start, ref end))
        {
            return false;
        }

        if (!TryProjectWorldPointToViewport(viewProjection, start, viewportPos, viewportSize, out screenStart)
            || !TryProjectWorldPointToViewport(viewProjection, end, viewportPos, viewportSize, out screenEnd))
        {
            return false;
        }

        return true;
    }

    private static bool TryClipLineToPlane(Vector4 plane, ref Vector3 start, ref Vector3 end)
    {
        var startDot = Vector4.Dot(new Vector4(start, 1f), plane);
        var endDot = Vector4.Dot(new Vector4(end, 1f), plane);
        var startVisible = startDot < 0f;
        var endVisible = endDot < 0f;
        if (startVisible && endVisible)
        {
            return true;
        }

        if (!startVisible && !endVisible)
        {
            return false;
        }

        var segment = end - start;
        var denominator = Vector3.Dot(segment, new Vector3(plane.X, plane.Y, plane.Z));
        if (MathF.Abs(denominator) < float.Epsilon)
        {
            return false;
        }

        var t = -startDot / denominator;
        var clippedPoint = start + (segment * t);
        if (startVisible)
        {
            end = clippedPoint;
        }
        else
        {
            start = clippedPoint;
        }

        return true;
    }

    private static bool TryResolveProjectedDepthOrder(
        Matrix4x4 projection,
        float nearViewSpaceDepth,
        float farViewSpaceDepth,
        float minDepth,
        float maxDepth,
        out bool reverseDepth)
    {
        reverseDepth = false;
        if (!TryProjectDepth(projection, nearViewSpaceDepth, out var nearDepth)
            || !TryProjectDepth(projection, farViewSpaceDepth, out var farDepth))
        {
            return false;
        }

        if (!IsDepthInRange(nearDepth, minDepth, maxDepth)
            || !IsDepthInRange(farDepth, minDepth, maxDepth)
            || MathF.Abs(nearDepth - farDepth) < DepthResolveTolerance)
        {
            return false;
        }

        reverseDepth = nearDepth > farDepth;
        return true;
    }

    private static bool TryProjectDepth(Matrix4x4 projection, float viewSpaceDepth, out float depth)
    {
        var clip = Vector4.Transform(new Vector4(0f, 0f, viewSpaceDepth, 1f), projection);
        if (MathF.Abs(clip.W) < float.Epsilon)
        {
            depth = 0f;
            return false;
        }

        depth = clip.Z / clip.W;
        return float.IsFinite(depth);
    }

    private static bool IsDepthInRange(float depth, float minDepth, float maxDepth)
        => float.IsFinite(depth)
            && depth >= minDepth - DepthResolveTolerance
            && depth <= maxDepth + DepthResolveTolerance;
}
