using Vector2 = Nanomesh.Vector2F;
using Vector3 = Nanomesh.Vector3F;
using Vector3d = Nanomesh.Vector3;
using Vector4 = Nanomesh.Vector4F;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private static void RestoreProtectedVertexAttributes(
        DecodedMeshData source,
        DecodedMeshData destination,
        VertexFormat format,
        bool[] protectedVertices,
        out int protectedCount,
        out int restoredCount,
        out int missingCount)
    {
        protectedCount = 0;
        restoredCount = 0;
        missingCount = 0;

        if (source.Positions.Length == 0
            || destination.Positions.Length == 0
            || protectedVertices.Length == 0)
        {
            return;
        }

        var destinationBuckets = BuildAttributePositionBuckets(destination.Positions);

        var sourceLimit = Math.Min(source.Positions.Length, protectedVertices.Length);
        var destinationUsed = new bool[destination.Positions.Length];
        for (var sourceIndex = 0; sourceIndex < sourceLimit; sourceIndex++)
        {
            if (!protectedVertices[sourceIndex])
            {
                continue;
            }

            protectedCount++;

            var key = CreatePositionKey(source.Positions[sourceIndex]);
            if (!destinationBuckets.TryGetValue(key, out var candidates) || candidates.Count == 0)
            {
                missingCount++;
                continue;
            }

            var destinationIndex = FindBestProtectedDestinationIndex(
                source,
                destination,
                format,
                sourceIndex,
                candidates,
                destinationUsed);
            if (destinationIndex < 0)
            {
                missingCount++;
                continue;
            }

            CopyVertexAttributes(source, destination, format, sourceIndex, destinationIndex);
            destinationUsed[destinationIndex] = true;
            restoredCount++;
        }
    }

    private static int FindBestProtectedDestinationIndex(
        DecodedMeshData source,
        DecodedMeshData destination,
        VertexFormat format,
        int sourceIndex,
        List<int> candidates,
        bool[] destinationUsed)
    {
        var bestCandidate = -1;
        var bestScore = double.PositiveInfinity;
        for (var i = 0; i < candidates.Count; i++)
        {
            var destinationIndex = candidates[i];
            if ((uint)destinationIndex >= (uint)destination.Positions.Length)
            {
                continue;
            }

            var score = ComputeProtectedVertexMatchScore(source, destination, format, sourceIndex, destinationIndex);
            if (destinationUsed[destinationIndex])
            {
                score += 1_000_000d;
            }

            if (score < bestScore)
            {
                bestScore = score;
                bestCandidate = destinationIndex;
            }
        }

        return bestCandidate;
    }

    private static double ComputeProtectedVertexMatchScore(
        DecodedMeshData source,
        DecodedMeshData destination,
        VertexFormat format,
        int sourceIndex,
        int destinationIndex)
    {
        var sourcePosition = source.Positions[sourceIndex];
        var destinationPosition = destination.Positions[destinationIndex];
        var dx = sourcePosition.x - destinationPosition.x;
        var dy = sourcePosition.y - destinationPosition.y;
        var dz = sourcePosition.z - destinationPosition.z;
        var score = (dx * dx) + (dy * dy) + (dz * dz);

        if (format.UvChannelCount > 0
            && source.UvChannels != null
            && destination.UvChannels != null)
        {
            var uvCount = Math.Min(format.UvChannelCount, Math.Min(source.UvChannels.Length, destination.UvChannels.Length));
            for (var channel = 0; channel < uvCount; channel++)
            {
                var sourceChannel = source.UvChannels[channel];
                var destinationChannel = destination.UvChannels[channel];
                if (sourceChannel == null
                    || destinationChannel == null
                    || (uint)sourceIndex >= (uint)sourceChannel.Length
                    || (uint)destinationIndex >= (uint)destinationChannel.Length)
                {
                    continue;
                }

                var sourceUv = sourceChannel[sourceIndex];
                var destinationUv = destinationChannel[destinationIndex];
                var uvDx = sourceUv.x - destinationUv.x;
                var uvDy = sourceUv.y - destinationUv.y;
                score += (uvDx * uvDx) + (uvDy * uvDy);
            }
        }

        if (format.HasNormals
            && source.Normals != null
            && destination.Normals != null
            && (uint)sourceIndex < (uint)source.Normals.Length
            && (uint)destinationIndex < (uint)destination.Normals.Length
            && TryNormalizeVector3(source.Normals[sourceIndex], out var sourceNormal)
            && TryNormalizeVector3(destination.Normals[destinationIndex], out var destinationNormal))
        {
            score += 0.25d * Math.Max(0d, 1d - Vector3.Dot(sourceNormal, destinationNormal));
        }

        return score;
    }

    private static void CopyVertexAttributes(
        DecodedMeshData source,
        DecodedMeshData destination,
        VertexFormat format,
        int sourceIndex,
        int destinationIndex)
    {
        if ((uint)sourceIndex >= (uint)source.Positions.Length
            || (uint)destinationIndex >= (uint)destination.Positions.Length)
        {
            return;
        }

        destination.Positions[destinationIndex] = source.Positions[sourceIndex];

        if (format.HasNormals
            && source.Normals != null
            && destination.Normals != null
            && (uint)sourceIndex < (uint)source.Normals.Length
            && (uint)destinationIndex < (uint)destination.Normals.Length)
        {
            destination.Normals[destinationIndex] = source.Normals[sourceIndex];
        }

        if (format.HasTangent1
            && source.Tangents != null
            && destination.Tangents != null
            && (uint)sourceIndex < (uint)source.Tangents.Length
            && (uint)destinationIndex < (uint)destination.Tangents.Length)
        {
            destination.Tangents[destinationIndex] = source.Tangents[sourceIndex];
        }

        if (format.HasTangent2
            && source.Tangents2 != null
            && destination.Tangents2 != null
            && (uint)sourceIndex < (uint)source.Tangents2.Length
            && (uint)destinationIndex < (uint)destination.Tangents2.Length)
        {
            destination.Tangents2[destinationIndex] = source.Tangents2[sourceIndex];
        }

        if (format.ColorChannelCount > 0
            && source.ColorChannels != null
            && destination.ColorChannels != null)
        {
            var colorCount = Math.Min(format.ColorChannelCount, Math.Min(source.ColorChannels.Length, destination.ColorChannels.Length));
            for (var channel = 0; channel < colorCount; channel++)
            {
                var sourceChannel = source.ColorChannels[channel];
                var destinationChannel = destination.ColorChannels[channel];
                if (sourceChannel == null
                    || destinationChannel == null
                    || (uint)sourceIndex >= (uint)sourceChannel.Length
                    || (uint)destinationIndex >= (uint)destinationChannel.Length)
                {
                    continue;
                }

                destinationChannel[destinationIndex] = sourceChannel[sourceIndex];
            }
        }

        if (format.HasSkinning
            && source.BoneWeights != null
            && destination.BoneWeights != null
            && (uint)sourceIndex < (uint)source.BoneWeights.Length
            && (uint)destinationIndex < (uint)destination.BoneWeights.Length)
        {
            destination.BoneWeights[destinationIndex] = source.BoneWeights[sourceIndex];
        }

        if (format.HasPositionW
            && source.PositionWs != null
            && destination.PositionWs != null
            && (uint)sourceIndex < (uint)source.PositionWs.Length
            && (uint)destinationIndex < (uint)destination.PositionWs.Length)
        {
            destination.PositionWs[destinationIndex] = source.PositionWs[sourceIndex];
        }

        if (format.HasNormalW
            && source.NormalWs != null
            && destination.NormalWs != null
            && (uint)sourceIndex < (uint)source.NormalWs.Length
            && (uint)destinationIndex < (uint)destination.NormalWs.Length)
        {
            destination.NormalWs[destinationIndex] = source.NormalWs[sourceIndex];
        }

        if (format.UvChannelCount > 0
            && source.UvChannels != null
            && destination.UvChannels != null)
        {
            var uvCount = Math.Min(format.UvChannelCount, Math.Min(source.UvChannels.Length, destination.UvChannels.Length));
            for (var channel = 0; channel < uvCount; channel++)
            {
                var sourceChannel = source.UvChannels[channel];
                var destinationChannel = destination.UvChannels[channel];
                if (sourceChannel == null
                    || destinationChannel == null
                    || (uint)sourceIndex >= (uint)sourceChannel.Length
                    || (uint)destinationIndex >= (uint)destinationChannel.Length)
                {
                    continue;
                }

                destinationChannel[destinationIndex] = sourceChannel[sourceIndex];
            }
        }
    }

    private static bool TryRebuildStoredBitangents(
        DecodedMeshData decimated,
        int[][] decimatedSubMeshIndices,
        VertexFormat format,
        out Vector4[] rebuiltTangents)
    {
        rebuiltTangents = [];

        if (!format.HasTangent1
            || !format.HasNormals
            || decimated.Normals == null
            || decimated.Tangents == null
            || decimated.UvChannels == null
            || decimated.UvChannels.Length == 0)
        {
            return false;
        }

        var positions = decimated.Positions;
        var normals = decimated.Normals;
        var sourceTangents = decimated.Tangents;
        var vertexCount = positions.Length;
        if (vertexCount == 0
            || normals.Length != vertexCount
            || sourceTangents.Length != vertexCount)
        {
            return false;
        }

        if (!TryGetTangentUvChannel(format, decimated.UvChannels, vertexCount, out var tangentUvs))
        {
            return false;
        }

        var tangentSums = new Vector3[vertexCount];
        var bitangentSums = new Vector3[vertexCount];
        var hasContribution = new bool[vertexCount];
        var hasAnyContribution = false;

        for (var subMeshIndex = 0; subMeshIndex < decimatedSubMeshIndices.Length; subMeshIndex++)
        {
            var indices = decimatedSubMeshIndices[subMeshIndex];
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var index0 = indices[i];
                var index1 = indices[i + 1];
                var index2 = indices[i + 2];
                if ((uint)index0 >= (uint)vertexCount
                    || (uint)index1 >= (uint)vertexCount
                    || (uint)index2 >= (uint)vertexCount)
                {
                    continue;
                }

                var p0 = ToVector3(positions[index0]);
                var p1 = ToVector3(positions[index1]);
                var p2 = ToVector3(positions[index2]);
                var uvA = tangentUvs[index0];
                var uvB = tangentUvs[index1];
                var uvC = tangentUvs[index2];

                var edge1 = p1 - p0;
                var edge2 = p2 - p0;
                var uvEdge1 = uvB - uvA;
                var uvEdge2 = uvC - uvA;
                var determinant = (uvEdge1.x * uvEdge2.y) - (uvEdge2.x * uvEdge1.y);
                if (MathF.Abs(determinant) <= 1e-6f)
                {
                    continue;
                }

                var invDeterminant = 1f / determinant;
                var triangleTangent = (((uvEdge2.y * edge1) - (uvEdge1.y * edge2)) * invDeterminant);
                var triangleBitangent = (((uvEdge1.x * edge2) - (uvEdge2.x * edge1)) * invDeterminant);
                if (!IsFinite(triangleTangent) || !IsFinite(triangleBitangent))
                {
                    continue;
                }

                tangentSums[index0] += triangleTangent;
                tangentSums[index1] += triangleTangent;
                tangentSums[index2] += triangleTangent;
                bitangentSums[index0] += triangleBitangent;
                bitangentSums[index1] += triangleBitangent;
                bitangentSums[index2] += triangleBitangent;
                hasContribution[index0] = true;
                hasContribution[index1] = true;
                hasContribution[index2] = true;
                hasAnyContribution = true;
            }
        }

        if (!hasAnyContribution)
        {
            return false;
        }

        var openBorderVertices = BuildOpenBorderVertices(decimatedSubMeshIndices, vertexCount);
        rebuiltTangents = new Vector4[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            var existing = sourceTangents[i];
            if ((openBorderVertices != null && openBorderVertices[i])
                || !hasContribution[i]
                || !TryNormalizeVector3(normals[i], out var normal))
            {
                rebuiltTangents[i] = SanitizeStoredBitangent(existing);
                continue;
            }

            var tangent = tangentSums[i] - (normal * Vector3.Dot(normal, tangentSums[i]));
            var bitangent = bitangentSums[i] - (normal * Vector3.Dot(normal, bitangentSums[i]));
            if (!TryNormalizeVector3(tangent, out tangent)
                || !TryNormalizeVector3(bitangent, out bitangent))
            {
                rebuiltTangents[i] = SanitizeStoredBitangent(existing);
                continue;
            }

            var sign = ComputeBitangentSign(tangent, bitangent, normal);
            var storedBitangent = bitangent * sign;
            rebuiltTangents[i] = SanitizeStoredBitangent(new Vector4(storedBitangent.x, storedBitangent.y, storedBitangent.z, sign));
        }

        return true;
    }

    private static bool[]? BuildOpenBorderVertices(int[][] subMeshIndices, int vertexCount)
    {
        if (vertexCount <= 0 || subMeshIndices.Length == 0)
        {
            return null;
        }

        var edgeCounts = new Dictionary<EdgeKey, byte>();
        for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Length; subMeshIndex++)
        {
            var indices = subMeshIndices[subMeshIndex];
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var index0 = indices[i];
                var index1 = indices[i + 1];
                var index2 = indices[i + 2];
                if ((uint)index0 >= (uint)vertexCount
                    || (uint)index1 >= (uint)vertexCount
                    || (uint)index2 >= (uint)vertexCount)
                {
                    continue;
                }

                AddEdgeCount(edgeCounts, index0, index1);
                AddEdgeCount(edgeCounts, index1, index2);
                AddEdgeCount(edgeCounts, index2, index0);
            }
        }

        bool[]? borderVertices = null;
        foreach (var edge in edgeCounts)
        {
            if (edge.Value == 2)
            {
                continue;
            }

            borderVertices ??= new bool[vertexCount];
            borderVertices[edge.Key.From] = true;
            borderVertices[edge.Key.To] = true;
        }

        return borderVertices;
    }

    private static void AddEdgeCount(Dictionary<EdgeKey, byte> edgeCounts, int from, int to)
    {
        if (from == to)
        {
            return;
        }

        var edge = from < to ? new EdgeKey(from, to) : new EdgeKey(to, from);
        if (!edgeCounts.TryGetValue(edge, out var count))
        {
            edgeCounts[edge] = 1;
            return;
        }

        if (count < byte.MaxValue)
        {
            edgeCounts[edge] = (byte)(count + 1);
        }
    }

    private static bool TryGetTangentUvChannel(VertexFormat format, Vector2[][] uvChannels, int vertexCount, out Vector2[] tangentUvs)
    {
        tangentUvs = [];
        var channelCount = Math.Min(Math.Min(format.UvChannelCount, format.UvChannelDimensions.Length), uvChannels.Length);
        for (var channel = 0; channel < channelCount; channel++)
        {
            if (format.UvChannelDimensions[channel] <= 1)
            {
                continue;
            }

            var candidate = uvChannels[channel];
            if (candidate == null || candidate.Length != vertexCount)
            {
                continue;
            }

            tangentUvs = candidate;
            return true;
        }

        return false;
    }

    private static Vector4 SanitizeStoredBitangent(Vector4 value)
    {
        var stored = new Vector3(value.x, value.y, value.z);
        if (TryNormalizeVector3(stored, out var normalized))
        {
            stored = normalized;
        }

        var sign = float.IsFinite(value.w) && value.w < 0f ? -1f : 1f;
        return new Vector4(stored.x, stored.y, stored.z, sign);
    }

    private static float ComputeBitangentSign(Vector3 tangent, Vector3 bitangent, Vector3 normal)
        => Vector3.Dot(tangent, Vector3.Cross(normal, bitangent)) >= 0f ? -1f : 1f;

    private static bool TryNormalizeVector3(Vector3 value, out Vector3 normalized)
    {
        normalized = value;
        if (!IsFinite(value))
        {
            return false;
        }

        var magnitudeSq = value.SqrMagnitude;
        if (magnitudeSq <= 1e-12f)
        {
            return false;
        }

        normalized = value / MathF.Sqrt(magnitudeSq);
        return true;
    }

    private static bool IsFinite(Vector2 value)
        => float.IsFinite(value.x) && float.IsFinite(value.y);

    private static bool IsFinite(Vector3 value)
        => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);

    private static bool IsFinite(Vector4 value)
        => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z) && float.IsFinite(value.w);

    private readonly record struct EdgeKey(int From, int To);

    private static Vector3 ToVector3(Vector3d value)
        => new((float)value.x, (float)value.y, (float)value.z);
}
