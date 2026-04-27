namespace LightlessSync.ThirdParty.Meshoptimizer
{
    // ported from zeux/meshoptimizer src/vcacheoptimizer.cpp and src/vfetchoptimizer.cpp
    // see LICENSE.md for attribution and license details
    internal static class MeshoptimizerAlgorithms
    {
        private const int CacheSize = 16;
        private const int CacheSizeMax = 16;
        private const int ValenceMax = 8;

        private static readonly VertexScoreTable DefaultVertexScoreTable = new(
            [
                0.0f, 0.779f, 0.791f, 0.789f, 0.981f, 0.843f, 0.726f, 0.847f, 0.882f,
                0.867f, 0.799f, 0.642f, 0.613f, 0.600f, 0.568f, 0.372f, 0.234f,
            ],
            [
                0.0f, 0.995f, 0.713f, 0.450f, 0.404f, 0.059f, 0.005f, 0.147f, 0.006f,
            ]);

        public static int[] OptimizeVertexCache(ReadOnlySpan<int> indices, int vertexCount)
        {
            if (indices.Length == 0 || vertexCount == 0)
            {
                return [.. indices];
            }

            if ((indices.Length % 3) != 0)
            {
                throw new ArgumentException("Index buffer must contain complete triangles.", nameof(indices));
            }

            var destination = new int[indices.Length];
            var faceCount = indices.Length / 3;

            var adjacency = BuildTriangleAdjacency(indices, vertexCount);
            var adjacencyCounts = adjacency.Counts;
            var adjacencyOffsets = adjacency.Offsets;
            var adjacencyData = adjacency.Data;
            var liveTriangles = adjacencyCounts;

            var emittedFlags = new bool[faceCount];
            var vertexScores = new float[vertexCount];
            for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
            {
                vertexScores[vertexIndex] = ComputeVertexScore(DefaultVertexScoreTable, -1, liveTriangles[vertexIndex]);
            }

            var triangleScores = new float[faceCount];
            for (var triangleIndex = 0; triangleIndex < faceCount; triangleIndex++)
            {
                var triangleBase = triangleIndex * 3;
                var a = indices[triangleBase + 0];
                var b = indices[triangleBase + 1];
                var c = indices[triangleBase + 2];
                triangleScores[triangleIndex] = vertexScores[a] + vertexScores[b] + vertexScores[c];
            }

            Span<int> cache = stackalloc int[CacheSizeMax + 4];
            Span<int> cacheNew = stackalloc int[CacheSizeMax + 4];
            var cacheCount = 0;
            var currentTriangle = 0;
            var inputCursor = 1;
            var outputTriangle = 0;

            while (currentTriangle >= 0)
            {
                var triangleBase = currentTriangle * 3;
                var a = indices[triangleBase + 0];
                var b = indices[triangleBase + 1];
                var c = indices[triangleBase + 2];
                var outputBase = outputTriangle * 3;

                destination[outputBase + 0] = a;
                destination[outputBase + 1] = b;
                destination[outputBase + 2] = c;
                outputTriangle++;

                emittedFlags[currentTriangle] = true;
                triangleScores[currentTriangle] = 0.0f;

                var cacheWrite = 0;
                cacheNew[cacheWrite++] = a;
                cacheNew[cacheWrite++] = b;
                cacheNew[cacheWrite++] = c;

                for (var cacheIndex = 0; cacheIndex < cacheCount; cacheIndex++)
                {
                    var cachedVertex = cache[cacheIndex];
                    if (cachedVertex != a && cachedVertex != b && cachedVertex != c)
                    {
                        cacheNew[cacheWrite++] = cachedVertex;
                    }
                }

                var cacheSwap = cache;
                cache = cacheNew;
                cacheNew = cacheSwap;
                cacheCount = Math.Min(cacheWrite, CacheSize);

                for (var corner = 0; corner < 3; corner++)
                {
                    var vertexIndex = indices[triangleBase + corner];
                    var neighborOffset = adjacencyOffsets[vertexIndex];
                    var neighborCount = adjacencyCounts[vertexIndex];
                    for (var neighborIndex = 0; neighborIndex < neighborCount; neighborIndex++)
                    {
                        var dataIndex = neighborOffset + neighborIndex;
                        if (adjacencyData[dataIndex] == currentTriangle)
                        {
                            adjacencyData[dataIndex] = adjacencyData[neighborOffset + neighborCount - 1];
                            adjacencyCounts[vertexIndex]--;
                            break;
                        }
                    }
                }

                var bestTriangle = -1;
                var bestScore = 0.0f;

                for (var cacheIndex = 0; cacheIndex < cacheWrite; cacheIndex++)
                {
                    var vertexIndex = cache[cacheIndex];
                    var vertexTriangleCount = adjacencyCounts[vertexIndex];
                    if (vertexTriangleCount == 0)
                    {
                        continue;
                    }

                    var cachePosition = cacheIndex >= CacheSize ? -1 : cacheIndex;
                    var score = ComputeVertexScore(DefaultVertexScoreTable, cachePosition, liveTriangles[vertexIndex]);
                    var scoreDiff = score - vertexScores[vertexIndex];
                    vertexScores[vertexIndex] = score;

                    var neighborStart = adjacencyOffsets[vertexIndex];
                    var neighborEnd = neighborStart + vertexTriangleCount;
                    for (var neighborIndex = neighborStart; neighborIndex < neighborEnd; neighborIndex++)
                    {
                        var triangleIndex = adjacencyData[neighborIndex];
                        var triangleScore = triangleScores[triangleIndex] + scoreDiff;
                        if (bestScore < triangleScore)
                        {
                            bestTriangle = triangleIndex;
                            bestScore = triangleScore;
                        }

                        triangleScores[triangleIndex] = triangleScore;
                    }
                }

                currentTriangle = bestTriangle >= 0
                    ? bestTriangle
                    : GetNextTriangleDeadEnd(ref inputCursor, emittedFlags);
            }

            return destination;
        }

        public static int[] OptimizeVertexFetchRemap(IReadOnlyList<int[]> subMeshIndices, int vertexCount, out int remappedVertexCount)
        {
            if (vertexCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(vertexCount));
            }

            var remap = new int[vertexCount];
            Array.Fill(remap, -1);

            remappedVertexCount = 0;
            for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Count; subMeshIndex++)
            {
                var indices = subMeshIndices[subMeshIndex];
                for (var indexPosition = 0; indexPosition < indices.Length; indexPosition++)
                {
                    var vertexIndex = indices[indexPosition];
                    if ((uint)vertexIndex >= (uint)vertexCount)
                    {
                        throw new ArgumentOutOfRangeException(nameof(subMeshIndices), "Index buffer contains a vertex outside the available range.");
                    }

                    if (remap[vertexIndex] < 0)
                    {
                        remap[vertexIndex] = remappedVertexCount++;
                    }
                }
            }

            return remap;
        }

        public static int[] OptimizeVertexFetchRemap(ReadOnlySpan<int> indices, int vertexCount, out int remappedVertexCount)
        {
            if (vertexCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(vertexCount));
            }

            var remap = new int[vertexCount];
            Array.Fill(remap, -1);

            remappedVertexCount = 0;
            for (var indexPosition = 0; indexPosition < indices.Length; indexPosition++)
            {
                var vertexIndex = indices[indexPosition];
                if ((uint)vertexIndex >= (uint)vertexCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(indices), "Index buffer contains a vertex outside the available range.");
                }

                if (remap[vertexIndex] < 0)
                {
                    remap[vertexIndex] = remappedVertexCount++;
                }
            }

            return remap;
        }

        private static TriangleAdjacency BuildTriangleAdjacency(ReadOnlySpan<int> indices, int vertexCount)
        {
            var counts = new int[vertexCount];
            var offsets = new int[vertexCount];
            var data = new int[indices.Length];

            for (var indexPosition = 0; indexPosition < indices.Length; indexPosition++)
            {
                var vertexIndex = indices[indexPosition];
                if ((uint)vertexIndex >= (uint)vertexCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(indices), "Index buffer contains a vertex outside the available range.");
                }

                counts[vertexIndex]++;
            }

            var offset = 0;
            for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
            {
                offsets[vertexIndex] = offset;
                offset += counts[vertexIndex];
            }

            var faceCount = indices.Length / 3;
            for (var triangleIndex = 0; triangleIndex < faceCount; triangleIndex++)
            {
                var triangleBase = triangleIndex * 3;
                var a = indices[triangleBase + 0];
                var b = indices[triangleBase + 1];
                var c = indices[triangleBase + 2];

                data[offsets[a]++] = triangleIndex;
                data[offsets[b]++] = triangleIndex;
                data[offsets[c]++] = triangleIndex;
            }

            for (var vertexIndex = 0; vertexIndex < vertexCount; vertexIndex++)
            {
                offsets[vertexIndex] -= counts[vertexIndex];
            }

            return new TriangleAdjacency(counts, offsets, data);
        }

        private static float ComputeVertexScore(VertexScoreTable table, int cachePosition, int liveTriangleCount)
        {
            var clampedLiveTriangleCount = liveTriangleCount < ValenceMax ? liveTriangleCount : ValenceMax;
            return table.Cache[1 + cachePosition] + table.Live[clampedLiveTriangleCount];
        }

        private static int GetNextTriangleDeadEnd(ref int inputCursor, IReadOnlyList<bool> emittedFlags)
        {
            while (inputCursor < emittedFlags.Count)
            {
                if (!emittedFlags[inputCursor])
                {
                    return inputCursor;
                }

                inputCursor++;
            }

            return -1;
        }

        private readonly struct VertexScoreTable(float[] cache, float[] live)
        {
            public float[] Cache { get; } = cache;
            public float[] Live { get; } = live;
        }

        private readonly struct TriangleAdjacency(int[] counts, int[] offsets, int[] data)
        {
            public int[] Counts { get; } = counts;
            public int[] Offsets { get; } = offsets;
            public int[] Data { get; } = data;
        }
    }
}
