using System.Diagnostics;
using LightlessSync.ThirdParty.Meshoptimizer;
using Microsoft.Extensions.Logging;
using MsLogger = Microsoft.Extensions.Logging.ILogger;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const int OutputOptimizationCacheSize = 16;

    private static DecodedMeshData OptimizeMeshOutput(
        DecodedMeshData source,
        int[][] subMeshIndices,
        string modelHash,
        int meshIndex,
        MsLogger logger,
        out int[][] optimizedSubMeshIndices)
    {
        optimizedSubMeshIndices = subMeshIndices;

        var sourceVertexCount = source.Positions.Length;
        var triangleCount = CountTriangles(subMeshIndices);
        if (sourceVertexCount == 0 || triangleCount == 0 || !AreIndicesInRange(subMeshIndices, sourceVertexCount))
        {
            return source;
        }

        try
        {
            var optimizeStopwatch = Stopwatch.StartNew();
            var beforeCacheMisses = ComputeVertexCacheMissCount(subMeshIndices, sourceVertexCount, OutputOptimizationCacheSize);

            var reorderedSubMeshes = new int[subMeshIndices.Length][];
            var triangleOrderChanged = false;
            for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Length; subMeshIndex++)
            {
                var optimizedIndices = OptimizeTriangleOrderForVertexCache(
                    subMeshIndices[subMeshIndex],
                    sourceVertexCount);
                reorderedSubMeshes[subMeshIndex] = optimizedIndices;
                triangleOrderChanged |= !IndicesEqual(subMeshIndices[subMeshIndex], optimizedIndices);
            }

            var selectedSubMeshes = subMeshIndices;
            var afterCacheMisses = beforeCacheMisses;
            if (triangleOrderChanged)
            {
                var reorderedCacheMisses = ComputeVertexCacheMissCount(reorderedSubMeshes, sourceVertexCount, OutputOptimizationCacheSize);
                if (reorderedCacheMisses <= beforeCacheMisses)
                {
                    selectedSubMeshes = reorderedSubMeshes;
                    afterCacheMisses = reorderedCacheMisses;
                }
            }

            var remap = BuildVertexRemap(selectedSubMeshes, sourceVertexCount, out var remappedVertexCount, out var remappedVertices);
            var vertexOrderChanged = remappedVertexCount != sourceVertexCount || remappedVertices > 0;

            var optimized = source;
            if (vertexOrderChanged)
            {
                optimizedSubMeshIndices = ApplyVertexRemap(selectedSubMeshes, remap);
                optimized = RemapDecodedMeshData(source, remap, remappedVertexCount);
            }
            else
            {
                optimizedSubMeshIndices = ReferenceEquals(selectedSubMeshes, subMeshIndices)
                    ? subMeshIndices
                    : reorderedSubMeshes;
            }

            optimizeStopwatch.Stop();

            logger.LogDebug(
                "Mesh output optimize phase hash {Hash} mesh {MeshIndex}: elapsed {ElapsedMs:0.###}ms cacheSize {CacheSize} beforeVertices {BeforeVertices} afterVertices {AfterVertices} triangles {TriangleCount} beforeMisses {BeforeCacheMisses} afterMisses {AfterCacheMisses} beforeAcmr {BeforeAcmr:0.###} afterAcmr {AfterAcmr:0.###} beforeAtvr {BeforeAtvr:0.###} afterAtvr {AfterAtvr:0.###} remappedVertices {RemappedVertices}",
                modelHash,
                meshIndex,
                optimizeStopwatch.Elapsed.TotalMilliseconds,
                OutputOptimizationCacheSize,
                sourceVertexCount,
                optimized.Positions.Length,
                triangleCount,
                beforeCacheMisses,
                afterCacheMisses,
                beforeCacheMisses / (double)triangleCount,
                afterCacheMisses / (double)triangleCount,
                beforeCacheMisses / (double)sourceVertexCount,
                afterCacheMisses / (double)Math.Max(1, optimized.Positions.Length),
                remappedVertices);

            return optimized;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Mesh output optimization skipped hash {Hash} mesh {MeshIndex}", modelHash, meshIndex);
            optimizedSubMeshIndices = subMeshIndices;
            return source;
        }
    }

    private static bool AreIndicesInRange(IReadOnlyList<int[]> subMeshIndices, int vertexCount)
    {
        for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Count; subMeshIndex++)
        {
            var indices = subMeshIndices[subMeshIndex];
            if ((indices.Length % 3) != 0)
            {
                return false;
            }

            for (var i = 0; i < indices.Length; i++)
            {
                if ((uint)indices[i] >= (uint)vertexCount)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static int ComputeVertexCacheMissCount(IReadOnlyList<int[]> subMeshIndices, int vertexCount, int cacheSize)
    {
        var misses = 0;
        for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Count; subMeshIndex++)
        {
            misses += ComputeVertexCacheMissCount(subMeshIndices[subMeshIndex], vertexCount, cacheSize);
        }

        return misses;
    }

    private static int ComputeVertexCacheMissCount(ReadOnlySpan<int> indices, int vertexCount, int cacheSize)
    {
        if (cacheSize <= 0 || vertexCount <= 0 || indices.Length == 0)
        {
            return 0;
        }

        Span<int> cache = cacheSize <= 64
            ? stackalloc int[cacheSize]
            : new int[cacheSize];
        var positions = new int[vertexCount];
        Array.Fill(positions, -1);
        var cacheCount = 0;
        var misses = 0;
        for (var i = 0; i < indices.Length; i++)
        {
            var vertexIndex = indices[i];
            var cacheIndex = positions[vertexIndex];
            if (cacheIndex < 0)
            {
                misses++;

                if (cacheCount == cacheSize)
                {
                    positions[cache[cacheSize - 1]] = -1;
                }

                var lastIndex = Math.Min(cacheCount, cacheSize - 1);
                for (var moveIndex = lastIndex; moveIndex > 0; moveIndex--)
                {
                    var movedVertexIndex = cache[moveIndex - 1];
                    cache[moveIndex] = movedVertexIndex;
                    positions[movedVertexIndex] = moveIndex;
                }

                cache[0] = vertexIndex;
                positions[vertexIndex] = 0;
                if (cacheCount < cacheSize)
                {
                    cacheCount++;
                }

                continue;
            }

            var cachedVertex = cache[cacheIndex];
            for (var moveIndex = cacheIndex; moveIndex > 0; moveIndex--)
            {
                var movedVertexIndex = cache[moveIndex - 1];
                cache[moveIndex] = movedVertexIndex;
                positions[movedVertexIndex] = moveIndex;
            }

            cache[0] = cachedVertex;
            positions[cachedVertex] = 0;
        }

        return misses;
    }

    private static int[] OptimizeTriangleOrderForVertexCache(int[] indices, int vertexCount)
    {
        if (indices.Length <= 3)
        {
            return [.. indices];
        }

        var optimizedIndices = MeshoptimizerAlgorithms.OptimizeVertexCache(indices, vertexCount);
        if (IndicesEqual(indices, optimizedIndices))
        {
            return [.. indices];
        }

        return optimizedIndices;
    }

    private static int[] BuildVertexRemap(IReadOnlyList<int[]> subMeshIndices, int vertexCount, out int remappedVertexCount, out int remappedVertices)
    {
        var remap = MeshoptimizerAlgorithms.OptimizeVertexFetchRemap(subMeshIndices, vertexCount, out remappedVertexCount);
        if (remappedVertexCount == 0)
        {
            remappedVertices = vertexCount;
            return remap;
        }

        remappedVertices = 0;
        for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
        {
            var remappedIndex = remap[vertexIndex];
            if (remappedIndex < 0)
            {
                remappedVertices++;
                continue;
            }

            if ((uint)remappedIndex >= (uint)remappedVertexCount)
            {
                throw new InvalidOperationException("Meshoptimizer returned an out-of-range vertex remap.");
            }

            if (remappedIndex != vertexIndex)
            {
                remappedVertices++;
            }
        }

        return remap;
    }

    private static int[][] ApplyVertexRemap(IReadOnlyList<int[]> subMeshIndices, int[] remap)
    {
        var remapped = new int[subMeshIndices.Count][];
        for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Count; subMeshIndex++)
        {
            var source = subMeshIndices[subMeshIndex];
            var target = new int[source.Length];
            for (var i = 0; i < source.Length; i++)
            {
                target[i] = remap[source[i]];
            }

            remapped[subMeshIndex] = target;
        }

        return remapped;
    }

    private static DecodedMeshData RemapDecodedMeshData(DecodedMeshData source, int[] remap, int vertexCount)
    {
        var normals = source.Normals != null ? RemapArray(source.Normals, remap, vertexCount) : null;
        var tangents = source.Tangents != null ? RemapArray(source.Tangents, remap, vertexCount) : null;
        var tangents2 = source.Tangents2 != null ? RemapArray(source.Tangents2, remap, vertexCount) : null;
        var colorChannels = source.ColorChannels != null ? RemapChannels(source.ColorChannels, remap, vertexCount) : null;
        var boneWeights = source.BoneWeights != null ? RemapArray(source.BoneWeights, remap, vertexCount) : null;
        var uvChannels = source.UvChannels != null ? RemapChannels(source.UvChannels, remap, vertexCount) : null;
        var positionWs = source.PositionWs != null ? RemapArray(source.PositionWs, remap, vertexCount) : null;
        var normalWs = source.NormalWs != null ? RemapArray(source.NormalWs, remap, vertexCount) : null;

        return new DecodedMeshData(
            RemapArray(source.Positions, remap, vertexCount),
            normals,
            tangents,
            tangents2,
            colorChannels,
            boneWeights,
            uvChannels,
            positionWs,
            normalWs,
            source.BlendWeightEncoding);
    }

    private static T[] RemapArray<T>(T[] source, int[] remap, int vertexCount)
    {
        var remapped = new T[vertexCount];
        for (var sourceIndex = 0; sourceIndex < remap.Length; sourceIndex++)
        {
            var targetIndex = remap[sourceIndex];
            if (targetIndex >= 0)
            {
                remapped[targetIndex] = source[sourceIndex];
            }
        }

        return remapped;
    }

    private static T[][] RemapChannels<T>(T[][] source, int[] remap, int vertexCount)
    {
        var remapped = new T[source.Length][];
        for (var channel = 0; channel < source.Length; channel++)
        {
            remapped[channel] = RemapArray(source[channel], remap, vertexCount);
        }

        return remapped;
    }

    private static bool IndicesEqual(IReadOnlyList<int> left, IReadOnlyList<int> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

}
