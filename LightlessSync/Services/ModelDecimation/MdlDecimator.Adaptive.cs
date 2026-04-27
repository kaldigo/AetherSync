using LightlessSync.LightlessConfiguration.Configurations;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const int TopologyAdaptiveMaxTriangles = 128;
    private const int TopologyAdaptiveExtendedMaxTriangles = 640;
    private const float TopologyAdaptiveDemandStart = 0.3f;
    private const float TopologyAdaptiveBoundaryStart = 0.65f;
    private const float TopologyAdaptiveBoundaryDemandStart = 0.5f;
    private const float TopologyAdaptiveProtectedMax = 0.5f;
    private const float TopologyAdaptiveSeamRelaxPressure = 0.7f;
    private const float TopologyAdaptiveDemandSeamRelaxPressure = 0.6f;
    private const float TopologyAdaptiveNoOpUvSeamAngleCos = 0.96f;
    private const float TopologyAdaptiveBoundaryCollapsePressure = 0.9f;
    private const float TopologyAdaptiveBoundarySoftCollapsePressure = 0.82f;

    private static float ComputeTopologyDemandPressure(int componentTriangles, int targetTriangles)
    {
        if (componentTriangles <= 0)
        {
            return 0f;
        }

        var clampedTargetTriangles = Math.Clamp(targetTriangles, 0, componentTriangles);
        var reductionDemand = 1f - clampedTargetTriangles / (float)componentTriangles;
        return ComputeAdaptivePressureSegment(reductionDemand, TopologyAdaptiveDemandStart);
    }

    private static float ComputeTopologyPressure(
        int componentTriangles,
        float boundaryRatio,
        float protectedRatio,
        bool isBodyMesh,
        float demandPressure)
    {
        if (isBodyMesh || componentTriangles <= 0)
        {
            return 0f;
        }

        var clampedDemandPressure = Math.Clamp(demandPressure, 0f, 1f);
        var sizePressure = 1f - Math.Clamp(componentTriangles / (float)TopologyAdaptiveMaxTriangles, 0f, 1f);
        if (sizePressure <= 0f)
        {
            if (clampedDemandPressure <= 0f || componentTriangles >= TopologyAdaptiveExtendedMaxTriangles)
            {
                return 0f;
            }

            var extendedSpan = Math.Max(1, TopologyAdaptiveExtendedMaxTriangles - TopologyAdaptiveMaxTriangles);
            var overSmallRange = Math.Max(0, componentTriangles - TopologyAdaptiveMaxTriangles);
            var extendedSizePressure = 1f - Math.Clamp(overSmallRange / (float)extendedSpan, 0f, 1f);
            sizePressure = extendedSizePressure * clampedDemandPressure;
            if (sizePressure <= 0f)
            {
                return 0f;
            }
        }
        else if (clampedDemandPressure > 0f)
        {
            sizePressure = MathF.Min(1f, sizePressure + clampedDemandPressure * 0.2f);
        }

        var boundaryStart = LerpFloat(TopologyAdaptiveBoundaryStart, TopologyAdaptiveBoundaryDemandStart, clampedDemandPressure);
        var boundaryPressure = ComputeAdaptivePressureSegment(boundaryRatio, boundaryStart);
        if (boundaryPressure <= 0f)
        {
            return 0f;
        }

        var protectedAllowance = 1f - Math.Clamp(protectedRatio / TopologyAdaptiveProtectedMax, 0f, 1f);
        if (protectedAllowance <= 0f)
        {
            return 0f;
        }

        return Math.Clamp((sizePressure * 0.4f + boundaryPressure * 0.45f + clampedDemandPressure * 0.15f) * protectedAllowance, 0f, 1f);
    }

    private static float ComputeBoundaryVertexRatio(int[] indices, int vertexCount)
    {
        if (vertexCount <= 0 || indices.Length < 3)
        {
            return 0f;
        }

        var edgeCounts = new Dictionary<long, int>(indices.Length);
        for (var i = 0; i + 2 < indices.Length; i += 3)
        {
            var i0 = indices[i];
            var i1 = indices[i + 1];
            var i2 = indices[i + 2];
            IncrementEdgeCount(edgeCounts, i0, i1, vertexCount);
            IncrementEdgeCount(edgeCounts, i1, i2, vertexCount);
            IncrementEdgeCount(edgeCounts, i2, i0, vertexCount);
        }

        if (edgeCounts.Count == 0)
        {
            return 0f;
        }

        var boundaryVertices = new HashSet<int>();
        foreach (var edge in edgeCounts)
        {
            if (edge.Value != 1)
            {
                continue;
            }

            var key = edge.Key;
            var i0 = (int)(key >> 32);
            var i1 = unchecked((int)(key & uint.MaxValue));
            boundaryVertices.Add(i0);
            boundaryVertices.Add(i1);
        }

        return boundaryVertices.Count / (float)vertexCount;
    }

    private static float ComputeProtectedVertexRatio(bool[]? protectedVertices, int vertexCount)
    {
        if (protectedVertices == null || protectedVertices.Length == 0 || vertexCount <= 0)
        {
            return 0f;
        }

        var limit = Math.Min(vertexCount, protectedVertices.Length);
        if (limit <= 0)
        {
            return 0f;
        }

        var protectedCount = 0;
        for (var i = 0; i < limit; i++)
        {
            if (protectedVertices[i])
            {
                protectedCount++;
            }
        }

        return protectedCount / (float)limit;
    }

    private static void IncrementEdgeCount(Dictionary<long, int> edgeCounts, int index0, int index1, int vertexCount)
    {
        if (index0 == index1 || (uint)index0 >= vertexCount || (uint)index1 >= vertexCount)
        {
            return;
        }

        var min = Math.Min(index0, index1);
        var max = Math.Max(index0, index1);
        var key = ((long)(uint)min << 32) | (uint)max;
        edgeCounts.TryGetValue(key, out var count);
        edgeCounts[key] = count + 1;
    }

    private static float ComputeNearBodyRatio(float[] distanceSq, float thresholdSq, int vertexCount)
    {
        if (vertexCount <= 0 || distanceSq.Length == 0 || thresholdSq <= 0f)
        {
            return 0f;
        }

        var limit = Math.Min(vertexCount, distanceSq.Length);
        if (limit <= 0)
        {
            return 0f;
        }

        var nearCount = 0;
        for (var i = 0; i < limit; i++)
        {
            if (distanceSq[i] <= thresholdSq)
            {
                nearCount++;
            }
        }

        return nearCount / (float)limit;
    }

    private static float ComputeBodyCollisionPressure(float nearBodyRatio, float adaptiveNearRatio)
    {
        var clampedNearRatio = Math.Clamp(nearBodyRatio, 0f, 1f);
        var clampedAdaptiveNearRatio = Math.Clamp(adaptiveNearRatio, 0f, 1f);
        if (clampedNearRatio <= clampedAdaptiveNearRatio || clampedAdaptiveNearRatio >= 1f)
        {
            return 0f;
        }

        return (clampedNearRatio - clampedAdaptiveNearRatio) / (1f - clampedAdaptiveNearRatio);
    }

    private static float ComputeBodyCollisionThreshold(
        float averageEdgeLength,
        ModelDecimationAdvancedSettings tuning,
        float distanceFactor,
        float relaxFactor = 1f)
    {
        var scaledDistance = averageEdgeLength * MathF.Max(0f, distanceFactor) + tuning.BodyCollisionProxyInflate;
        scaledDistance *= MathF.Max(0f, relaxFactor);
        return MathF.Max(scaledDistance, tuning.MinBodyCollisionDistance);
    }

    private static float ComputeBodyProtectionDistanceQuery(float threshold, ModelDecimationAdvancedSettings tuning)
        => MathF.Max(threshold * tuning.BodyCollisionProtectionFactor, threshold);

    private static float? ComputeBaseBodyDistanceQuery(float averageEdgeLength, ModelDecimationAdvancedSettings tuning)
    {
        var threshold = ComputeBodyCollisionThreshold(averageEdgeLength, tuning, tuning.BodyCollisionDistanceFactor);
        var queryDistance = ComputeBodyProtectionDistanceQuery(threshold, tuning);
        return queryDistance > 0f ? queryDistance : null;
    }

    private static float ComputeAdaptivePressureSegment(float pressure, float start)
    {
        var clampedPressure = Math.Clamp(pressure, 0f, 1f);
        var clampedStart = Math.Clamp(start, 0f, 1f);
        if (clampedPressure <= clampedStart || clampedStart >= 1f)
        {
            return 0f;
        }

        return (clampedPressure - clampedStart) / (1f - clampedStart);
    }

    private static float LerpFloat(float start, float end, float amount)
    {
        var clampedAmount = Math.Clamp(amount, 0f, 1f);
        return start + (end - start) * clampedAmount;
    }
}
