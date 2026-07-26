using System.Numerics;

namespace LightlessSync.ThirdParty.Meshoptimizer
{
    internal static partial class MeshoptimizerAlgorithms
    {
        private const uint OverdrawCacheSize = 16;
        private const int OverdrawSortBits = 11;

        // ported from zeux/meshoptimizer v1.2 src/overdrawoptimizer.cpp
        public static int[] OptimizeOverdraw(
            ReadOnlySpan<int> indices,
            ReadOnlySpan<Vector3> positions,
            float threshold)
        {
            if ((indices.Length % 3) != 0)
            {
                throw new ArgumentException("Index buffer must contain complete triangles.", nameof(indices));
            }

            if (!float.IsFinite(threshold) || threshold < 1f)
            {
                throw new ArgumentOutOfRangeException(nameof(threshold));
            }

            if (indices.Length == 0)
            {
                return [.. indices];
            }

            if (positions.Length == 0)
            {
                throw new ArgumentException("Vertex positions must not be empty.", nameof(positions));
            }

            var cacheTimestamps = new uint[positions.Length];
            var hardClusters = GenerateHardBoundaries(indices, cacheTimestamps);
            var softClusters = GenerateSoftBoundaries(indices, hardClusters, threshold, cacheTimestamps);
            var sortData = CalculateSortData(indices, positions, softClusters);
            var sortOrder = CalculateSortOrder(sortData);
            var destination = new int[indices.Length];
            var offset = 0;
            foreach (var cluster in sortOrder)
            {
                var clusterBegin = softClusters[cluster] * 3;
                var clusterEnd = cluster + 1 < softClusters.Length
                    ? softClusters[cluster + 1] * 3
                    : indices.Length;
                indices[clusterBegin..clusterEnd].CopyTo(destination.AsSpan(offset));
                offset += clusterEnd - clusterBegin;
            }

            return destination;
        }

        private static int[] GenerateHardBoundaries(
            ReadOnlySpan<int> indices,
            Span<uint> cacheTimestamps)
        {
            cacheTimestamps.Clear();
            var timestamp = OverdrawCacheSize + 1;
            var faceCount = indices.Length / 3;
            var boundaries = new int[faceCount];
            var count = 0;
            for (var face = 0; face < faceCount; face++)
            {
                var indexOffset = face * 3;
                var misses = UpdateCache(
                    indices[indexOffset],
                    indices[indexOffset + 1],
                    indices[indexOffset + 2],
                    cacheTimestamps,
                    ref timestamp);
                if (face == 0 || misses == 3)
                {
                    boundaries[count++] = face;
                }
            }

            return boundaries[..count];
        }

        private static int[] GenerateSoftBoundaries(
            ReadOnlySpan<int> indices,
            ReadOnlySpan<int> hardClusters,
            float threshold,
            Span<uint> cacheTimestamps)
        {
            cacheTimestamps.Clear();
            var timestamp = 0u;
            var boundaries = new int[(indices.Length / 3) + 1];
            var boundaryCount = 0;
            for (var cluster = 0; cluster < hardClusters.Length; cluster++)
            {
                var start = hardClusters[cluster];
                var end = cluster + 1 < hardClusters.Length ? hardClusters[cluster + 1] : indices.Length / 3;
                timestamp += OverdrawCacheSize + 1;

                var clusterMisses = 0u;
                for (var face = start; face < end; face++)
                {
                    var indexOffset = face * 3;
                    clusterMisses += UpdateCache(
                        indices[indexOffset],
                        indices[indexOffset + 1],
                        indices[indexOffset + 2],
                        cacheTimestamps,
                        ref timestamp);
                }

                var clusterThreshold = threshold * (clusterMisses / (float)(end - start));
                boundaries[boundaryCount++] = start;
                timestamp += OverdrawCacheSize + 1;

                var runningMisses = 0u;
                var runningFaces = 0u;
                for (var face = start; face < end; face++)
                {
                    var indexOffset = face * 3;
                    runningMisses += UpdateCache(
                        indices[indexOffset],
                        indices[indexOffset + 1],
                        indices[indexOffset + 2],
                        cacheTimestamps,
                        ref timestamp);
                    runningFaces++;
                    if (runningMisses / (float)runningFaces <= clusterThreshold)
                    {
                        boundaries[boundaryCount++] = face + 1;
                        timestamp += OverdrawCacheSize + 1;
                        runningMisses = 0;
                        runningFaces = 0;
                    }
                }

                if (boundaries[boundaryCount - 1] != start)
                {
                    boundaryCount--;
                }
            }

            return boundaries[..boundaryCount];
        }

        private static uint UpdateCache(
            int a,
            int b,
            int c,
            Span<uint> cacheTimestamps,
            ref uint timestamp)
        {
            if ((uint)a >= (uint)cacheTimestamps.Length
                || (uint)b >= (uint)cacheTimestamps.Length
                || (uint)c >= (uint)cacheTimestamps.Length)
            {
                throw new ArgumentOutOfRangeException("indices", "Index buffer contains a vertex outside the available range.");
            }

            return UpdateCacheVertex(a, cacheTimestamps, ref timestamp)
                 + UpdateCacheVertex(b, cacheTimestamps, ref timestamp)
                 + UpdateCacheVertex(c, cacheTimestamps, ref timestamp);
        }

        private static uint UpdateCacheVertex(int vertex, Span<uint> cacheTimestamps, ref uint timestamp)
        {
            if (timestamp - cacheTimestamps[vertex] > OverdrawCacheSize)
            {
                cacheTimestamps[vertex] = timestamp++;
                return 1;
            }

            return 0;
        }

        private static float[] CalculateSortData(
            ReadOnlySpan<int> indices,
            ReadOnlySpan<Vector3> positions,
            ReadOnlySpan<int> clusters)
        {
            var meshCentroidX = 0f;
            var meshCentroidY = 0f;
            var meshCentroidZ = 0f;
            foreach (var position in positions)
            {
                meshCentroidX += position.X;
                meshCentroidY += position.Y;
                meshCentroidZ += position.Z;
            }

            meshCentroidX /= positions.Length;
            meshCentroidY /= positions.Length;
            meshCentroidZ /= positions.Length;

            var sortData = new float[clusters.Length];
            for (var cluster = 0; cluster < clusters.Length; cluster++)
            {
                var clusterBegin = clusters[cluster] * 3;
                var clusterEnd = cluster + 1 < clusters.Length ? clusters[cluster + 1] * 3 : indices.Length;
                var clusterArea = 0f;
                var clusterCentroidX = 0f;
                var clusterCentroidY = 0f;
                var clusterCentroidZ = 0f;
                var clusterNormalX = 0f;
                var clusterNormalY = 0f;
                var clusterNormalZ = 0f;

                for (var index = clusterBegin; index < clusterEnd; index += 3)
                {
                    var p0 = positions[indices[index]];
                    var p1 = positions[indices[index + 1]];
                    var p2 = positions[indices[index + 2]];
                    var p10X = p1.X - p0.X;
                    var p10Y = p1.Y - p0.Y;
                    var p10Z = p1.Z - p0.Z;
                    var p20X = p2.X - p0.X;
                    var p20Y = p2.Y - p0.Y;
                    var p20Z = p2.Z - p0.Z;
                    var normalX = (p10Y * p20Z) - (p10Z * p20Y);
                    var normalY = (p10Z * p20X) - (p10X * p20Z);
                    var normalZ = (p10X * p20Y) - (p10Y * p20X);
                    var area = MathF.Sqrt((normalX * normalX) + (normalY * normalY) + (normalZ * normalZ));
                    var areaThird = area / 3f;

                    clusterCentroidX += (p0.X + p1.X + p2.X) * areaThird;
                    clusterCentroidY += (p0.Y + p1.Y + p2.Y) * areaThird;
                    clusterCentroidZ += (p0.Z + p1.Z + p2.Z) * areaThird;
                    clusterNormalX += normalX;
                    clusterNormalY += normalY;
                    clusterNormalZ += normalZ;
                    clusterArea += area;
                }

                var inverseArea = clusterArea == 0f ? 0f : 1f / clusterArea;
                clusterCentroidX *= inverseArea;
                clusterCentroidY *= inverseArea;
                clusterCentroidZ *= inverseArea;
                var normalLength = MathF.Sqrt(
                    (clusterNormalX * clusterNormalX)
                  + (clusterNormalY * clusterNormalY)
                  + (clusterNormalZ * clusterNormalZ));
                var inverseNormalLength = normalLength == 0f ? 0f : 1f / normalLength;
                clusterNormalX *= inverseNormalLength;
                clusterNormalY *= inverseNormalLength;
                clusterNormalZ *= inverseNormalLength;
                sortData[cluster] = ((clusterCentroidX - meshCentroidX) * clusterNormalX)
                                  + ((clusterCentroidY - meshCentroidY) * clusterNormalY)
                                  + ((clusterCentroidZ - meshCentroidZ) * clusterNormalZ);
            }

            return sortData;
        }

        private static int[] CalculateSortOrder(ReadOnlySpan<float> sortData)
        {
            var sortDataMax = 1e-3f;
            foreach (var value in sortData)
            {
                sortDataMax = MathF.Max(sortDataMax, MathF.Abs(value));
            }

            const int keyCount = 1 << OverdrawSortBits;
            var sortKeys = new ushort[sortData.Length];
            var histogram = new int[keyCount];
            for (var index = 0; index < sortData.Length; index++)
            {
                var sortKey = 0.5f - (0.5f * (sortData[index] / sortDataMax));
                var key = Math.Clamp((int)((Math.Clamp(sortKey, 0f, 1f) * (keyCount - 1)) + 0.5f), 0, keyCount - 1);
                sortKeys[index] = (ushort)key;
                histogram[key]++;
            }

            var histogramSum = 0;
            for (var key = 0; key < histogram.Length; key++)
            {
                var count = histogram[key];
                histogram[key] = histogramSum;
                histogramSum += count;
            }

            var sortOrder = new int[sortData.Length];
            for (var index = 0; index < sortData.Length; index++)
            {
                var key = sortKeys[index];
                sortOrder[histogram[key]++] = index;
            }

            return sortOrder;
        }
    }
}
