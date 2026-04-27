using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using SharpDX.Direct3D11;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Vector3d = Nanomesh.Vector3;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const string GpuBodyDistanceShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.BodyDistance.hlsl";
    private const int GpuBodyDistanceThreadGroupSize = 64;
    private const long GpuBodyDistanceMaxPairCount = 250_000_000;
    private const int MinGpuBodyDistanceQueryCount = 256;
    private const int MinGpuBodyDistanceTriangleCount = 256;
    private const long MinGpuBodyDistanceWorkItems = 3_000_000;
    private const int MinGpuProtectedWorkItems = 4_096;
    private const int MinGpuAttributeVertexCount = 2_048;
    private const long MinGpuAttributeCandidatePairCount = 1_024;
    private const int MinGpuAverageEdgeTriangleCount = 2_048;

    private static readonly Lazy<byte[]> GpuBodyDistanceShaderBytecode = new(CreateGpuBodyDistanceShaderBytecode);
    private static readonly ConcurrentDictionary<int, GpuInt4[]> GpuBodyCellOffsetsByRadius = new();

    private static bool TryComputeDistanceSqWithGpu(
        BodyCollisionData bodyCollision,
        Vector3d[] queryPositions,
        float maxDistance,
        DecimationGpuContext gpuContext,
        MsLogger logger,
        out float[]? distances)
    {
        distances = null;
        if (queryPositions.Length == 0 || maxDistance <= 0f)
        {
            return false;
        }

        var triangleCount = bodyCollision.TriangleCount;
        if (triangleCount <= 0)
        {
            return false;
        }

        var computedDistances = default(float[]?);
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();
                gpuContext.ClearLastBodyDistanceResult();

                var cellRadius = bodyCollision.ComputeCellRadius(maxDistance);
                var gpuCellOffsets = GetGpuBodyCellOffsets(cellRadius);
                if (gpuCellOffsets.Length == 0)
                {
                    return false;
                }

                var gpuJob = gpuContext.GpuJobContext;
                var shader = gpuContext.GetBodyDistanceShader();
                var operationTelemetry = default(GpuTelemetryData);
                var totalStart = GpuTelemetry.BeginStage();
                var uploadStart = GpuTelemetry.BeginStage();
                var staticCache = gpuContext.GetOrCreateBodyDistanceStaticCache(bodyCollision);
                var cellOffsetBuffer = gpuContext.GetOrCreateBodyDistanceOffsetBuffer(cellRadius, gpuCellOffsets);
                var triangleView = staticCache.TriangleBuffer.ShaderResourceView
                    ?? throw new InvalidOperationException("Cached GPU body distance triangle buffer missing shader resource view.");
                var cellTableView = staticCache.CellTableBuffer.ShaderResourceView
                    ?? throw new InvalidOperationException("Cached GPU body distance cell table buffer missing shader resource view.");
                var cellTriangleView = staticCache.CellTriangleBuffer.ShaderResourceView
                    ?? throw new InvalidOperationException("Cached GPU body distance cell triangle buffer missing shader resource view.");
                var cellOffsetView = cellOffsetBuffer.ShaderResourceView
                    ?? throw new InvalidOperationException("Cached GPU body distance cell offset buffer missing shader resource view.");
                GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Upload, uploadStart);

                var maxBatchQueries = ComputeGpuBodyDistanceBatchSize((int)staticCache.TriangleCount, queryPositions.Length);
                if (maxBatchQueries <= 0)
                {
                    return false;
                }

                var maxDistanceSq = maxDistance * maxDistance;
                var outputWorkspace = gpuContext.GetOrCreateBodyDistanceOutputWorkspace();
                outputWorkspace.EnsureCapacity(gpuJob.Device, queryPositions.Length);
                var queryOffset = 0;
                while (queryOffset < queryPositions.Length)
                {
                    gpuJob.ThrowIfCancellationRequested();

                    var queryBatchCount = Math.Min(maxBatchQueries, queryPositions.Length - queryOffset);
                    if (!TryRunGpuBodyDistanceBatch(
                            gpuContext,
                            gpuJob.Device,
                            gpuJob.Context,
                            shader,
                            triangleView,
                            cellTableView,
                            cellTriangleView,
                            cellOffsetView,
                            queryPositions,
                            queryOffset,
                            queryBatchCount,
                            staticCache.TriangleCount,
                            cellRadius,
                            staticCache.CellTableMask,
                            maxDistanceSq,
                            staticCache.CellSizeInv,
                            staticCache.TriangleIndexCount,
                            (uint)gpuCellOffsets.Length,
                            queryOffset,
                            ref operationTelemetry))
                    {
                        return false;
                    }

                    queryOffset += queryBatchCount;
                }

                var readbackStart = GpuTelemetry.BeginStage();
                var localDistances = ReadBackDistances(gpuJob.Device, gpuJob.Context, outputWorkspace.Buffer, queryPositions.Length, gpuJob.ResourcePool);
                GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Readback, readbackStart);
                NormalizeGpuDistances(localDistances);
                computedDistances = localDistances;
                gpuContext.StoreLastBodyDistanceResult(localDistances, queryPositions.Length);
                GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Total, totalStart);
                GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "body distance", operationTelemetry);
                return true;
            },
            gpuContext.GpuProcessingService,
            logger,
            gpuContext.CancellationToken,
            "GPU body distance compute failed; using CPU fallback.");

        distances = computedDistances;
        return success && distances is not null;
    }

    private static bool TryRunGpuBodyDistanceBatch(
        DecimationGpuContext gpuContext,
        Device device,
        DeviceContext context,
        ComputeShader shader,
        ShaderResourceView triangleView,
        ShaderResourceView cellTableView,
        ShaderResourceView cellTriangleView,
        ShaderResourceView cellOffsetView,
        Vector3d[] queryPositions,
        int queryOffset,
        int queryCount,
        uint triangleCount,
        uint cellRadius,
        uint cellTableMask,
        float maxDistanceSq,
        float cellSizeInv,
        uint triangleIndexCount,
        uint cellOffsetCount,
        int outputStartIndex,
        ref GpuTelemetryData telemetry)
    {
        if (queryCount <= 0)
        {
            return false;
        }

        var gpuQueries = BuildGpuQueries(queryPositions, queryOffset, queryCount);
        GCHandle constantsHandle = default;
        var constantsPinned = false;
        try
        {
            var uploadStart = GpuTelemetry.BeginStage();
            var queryWorkspace = gpuContext.GetOrCreateBodyDistanceQueryWorkspace();
            queryWorkspace.EnsureCapacity(device, queryCount);
            queryWorkspace.Upload(context, gpuQueries, queryCount);
            var outputWorkspace = gpuContext.GetOrCreateBodyDistanceOutputWorkspace();
            outputWorkspace.EnsureCapacity(device, checked(outputStartIndex + queryCount));
            var queryView = queryWorkspace.ShaderResourceView
                ?? throw new InvalidOperationException("Body distance query workspace missing shader resource view.");
            var outputView = outputWorkspace.UnorderedAccessView
                ?? throw new InvalidOperationException("Body distance output workspace missing unordered access view.");

            var constants =
                new[]
                {
                    new GpuBodyDistanceConstants(
                        (uint)queryCount,
                        cellRadius,
                        cellTableMask,
                        triangleCount,
                        maxDistanceSq,
                        cellSizeInv,
                        triangleIndexCount,
                        cellOffsetCount,
                        (uint)outputStartIndex,
                        0u,
                        0u,
                        0u),
                };
            _ = constants[0].TriangleCount;
            using var constantsBuffer = CreateConstantBuffer(device, constants, out constantsHandle);
            constantsPinned = true;
            GpuTelemetry.EndStage(ref telemetry, GpuTelemetryStage.Upload, uploadStart);

            var dispatchStart = GpuTelemetry.BeginStage();
            var groupsX = (queryCount + GpuBodyDistanceThreadGroupSize - 1) / GpuBodyDistanceThreadGroupSize;
            using (var dispatch = new GpuDispatchBindingScope(context, shader))
            {
                dispatch.SetConstantBuffer(0, constantsBuffer);
                dispatch.SetShaderResource(0, triangleView);
                dispatch.SetShaderResource(1, queryView);
                dispatch.SetShaderResource(2, cellTableView);
                dispatch.SetShaderResource(3, cellTriangleView);
                dispatch.SetShaderResource(4, cellOffsetView);
                dispatch.SetUnorderedAccessView(0, outputView);
                dispatch.Dispatch(groupsX, 1, 1);
            }
            GpuTelemetry.EndStage(ref telemetry, GpuTelemetryStage.Dispatch, dispatchStart);
            return true;
        }
        finally
        {
            if (constantsPinned)
            {
                constantsHandle.Free();
            }
        }
    }

    private static int ComputeGpuBodyDistanceBatchSize(int triangleCount, int queryCount)
    {
        if (triangleCount <= 0 || queryCount <= 0)
        {
            return 0;
        }

        if ((long)triangleCount * queryCount <= GpuBodyDistanceMaxPairCount)
        {
            return queryCount;
        }

        var limited = GpuBodyDistanceMaxPairCount / triangleCount;
        if (limited <= 0L)
        {
            return 1;
        }

        return Math.Max(1, Math.Min(queryCount, (int)limited));
    }

    private static GpuInt4[] GetGpuBodyCellOffsets(uint radius)
        => GpuBodyCellOffsetsByRadius.GetOrAdd((int)Math.Max(0u, radius), BuildGpuBodyCellOffsets);

    private static GpuInt4[] BuildGpuBodyCellOffsets(int radius)
    {
        if (radius < 0)
        {
            return [];
        }

        var offsets = new List<GpuBodyCellOffsetSortEntry>();
        for (var x = -radius; x <= radius; x++)
        {
            for (var y = -radius; y <= radius; y++)
            {
                for (var z = -radius; z <= radius; z++)
                {
                    var shell = Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), Math.Abs(z));
                    if (shell > radius)
                    {
                        continue;
                    }

                    var gapX = Math.Max(0, Math.Abs(x) - 1);
                    var gapY = Math.Max(0, Math.Abs(y) - 1);
                    var gapZ = Math.Max(0, Math.Abs(z) - 1);
                    var lowerBoundSq = gapX * gapX + gapY * gapY + gapZ * gapZ;
                    var centerDistanceSq = x * x + y * y + z * z;
                    offsets.Add(new GpuBodyCellOffsetSortEntry(x, y, z, shell, centerDistanceSq, lowerBoundSq));
                }
            }
        }

        offsets.Sort(static (left, right) =>
        {
            var compare = left.LowerBoundSq.CompareTo(right.LowerBoundSq);
            if (compare != 0)
            {
                return compare;
            }

            compare = left.CenterDistanceSq.CompareTo(right.CenterDistanceSq);
            if (compare != 0)
            {
                return compare;
            }

            compare = left.Shell.CompareTo(right.Shell);
            if (compare != 0)
            {
                return compare;
            }

            compare = left.X.CompareTo(right.X);
            if (compare != 0)
            {
                return compare;
            }

            compare = left.Y.CompareTo(right.Y);
            if (compare != 0)
            {
                return compare;
            }

            return left.Z.CompareTo(right.Z);
        });

        var output = new GpuInt4[offsets.Count];
        for (var i = 0; i < offsets.Count; i++)
        {
            var entry = offsets[i];
            output[i] = new GpuInt4(entry.X, entry.Y, entry.Z, entry.LowerBoundSq);
        }

        return output;
    }

    private static D3D11Buffer CreateConstantBuffer<T>(Device device, T[] constants, out GCHandle constantsHandle)
        where T : unmanaged
        => GpuComputeBufferUtils.CreateConstantBuffer(device, constants, out constantsHandle);

    private static float[] ReadBackDistances(
        Device device,
        DeviceContext context,
        D3D11Buffer sourceBuffer,
        int elementCount,
        GpuResourcePoolService? resourcePool = null)
        => GpuComputeBufferUtils.ReadBackFloats(device, context, sourceBuffer, elementCount, resourcePool);

    private static uint[] ReadBackUInts(
        Device device,
        DeviceContext context,
        D3D11Buffer sourceBuffer,
        int elementCount,
        GpuResourcePoolService? resourcePool = null)
        => GpuComputeBufferUtils.ReadBackUInts(device, context, sourceBuffer, elementCount, resourcePool);

    private static void NormalizeGpuDistances(float[] distances)
    {
        var infThreshold = float.MaxValue * 0.5f;
        for (var i = 0; i < distances.Length; i++)
        {
            if (!float.IsFinite(distances[i]) || distances[i] >= infThreshold)
            {
                distances[i] = float.PositiveInfinity;
            }
        }
    }

    private static GpuFloat3[] BuildGpuQueries(Vector3d[] queryPositions, int offset, int count)
    {
        var output = new GpuFloat3[count];
        for (var i = 0; i < count; i++)
        {
            var sourceIndex = offset + i;
            output[i] = new GpuFloat3(
                (float)queryPositions[sourceIndex].x,
                (float)queryPositions[sourceIndex].y,
                (float)queryPositions[sourceIndex].z);
        }

        return output;
    }

    private static byte[] CreateGpuBodyDistanceShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuBodyDistanceShaderResourceName, "gpu body distance shader");

    private static bool ShouldUseGpuForBodyDistance(DecimationGpuContext? gpuContext, int queryCount, int triangleCount)
    {
        if (gpuContext == null || queryCount < MinGpuBodyDistanceQueryCount || triangleCount < MinGpuBodyDistanceTriangleCount)
        {
            return false;
        }

        return (long)queryCount * triangleCount >= MinGpuBodyDistanceWorkItems;
    }

    private static bool ShouldUseGpuForProtectedVertices(DecimationGpuContext? gpuContext, int vertexCount, int indexCount, bool expand)
    {
        if (gpuContext == null)
        {
            return false;
        }

        var triangleCount = indexCount / 3;
        var workItems = expand ? vertexCount + triangleCount : vertexCount;
        return workItems >= MinGpuProtectedWorkItems;
    }

    private static bool ShouldUseGpuForAttributeProtection(
        DecimationGpuContext? gpuContext,
        int vertexCount,
        in AttributeProtectionShape attributeShape)
        => gpuContext != null
            && vertexCount >= MinGpuAttributeVertexCount
            && attributeShape.CandidatePairCount >= MinGpuAttributeCandidatePairCount;

    private static bool ShouldUseGpuForAverageEdgeLength(DecimationGpuContext? gpuContext, int triangleCount)
        => gpuContext != null && triangleCount >= MinGpuAverageEdgeTriangleCount;

    private static byte[] CreateGpuComputeShaderBytecode(string resourceName, string shaderName, string entryPoint = "CSMain")
        => GpuShaderCompileService.CreateComputeShaderBytecode(typeof(MdlDecimator), resourceName, shaderName, entryPoint);

    private static uint HashCell(int x, int y, int z)
    {
        unchecked
        {
            var hash = (uint)(x * 73856093);
            hash ^= (uint)(y * 19349663);
            hash ^= (uint)(z * 83492791);
            return hash;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuBodyDistanceConstants(
        uint queryCount,
        uint radius,
        uint cellTableMask,
        uint triangleCount,
        float maxDistanceSq,
        float cellSizeInv,
        uint triangleIndexCount,
        uint cellOffsetCount,
        uint outputStartIndex,
        uint padding0,
        uint padding1,
        uint padding2)
    {
        public readonly uint QueryCount = queryCount;
        public readonly uint Radius = radius;
        public readonly uint CellTableMask = cellTableMask;
        public readonly uint TriangleCount = triangleCount;
        public readonly float MaxDistanceSq = maxDistanceSq;
        public readonly float CellSizeInv = cellSizeInv;
        public readonly uint TriangleIndexCount = triangleIndexCount;
        public readonly uint CellOffsetCount = cellOffsetCount;
        public readonly uint OutputStartIndex = outputStartIndex;
        public readonly uint Padding0 = padding0;
        public readonly uint Padding1 = padding1;
        public readonly uint Padding2 = padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuFloat3(float x, float y, float z)
    {
        public readonly float X = x;
        public readonly float Y = y;
        public readonly float Z = z;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuTriangle(GpuFloat3 a, GpuFloat3 b, GpuFloat3 c, GpuFloat3 min, GpuFloat3 max)
    {
        public readonly GpuFloat3 A = a;
        public readonly GpuFloat3 B = b;
        public readonly GpuFloat3 C = c;
        public readonly GpuFloat3 Min = min;
        public readonly GpuFloat3 Max = max;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuInt4(int x, int y, int z, int w)
    {
        public readonly int X = x;
        public readonly int Y = y;
        public readonly int Z = z;
        public readonly int W = w;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuBodyCellEntry(int x, int y, int z, uint start, uint count, uint occupied, uint padding0, uint padding1)
    {
        public readonly int X = x;
        public readonly int Y = y;
        public readonly int Z = z;
        public readonly uint Start = start;
        public readonly uint Count = count;
        public readonly uint Occupied = occupied;
        public readonly uint Padding0 = padding0;
        public readonly uint Padding1 = padding1;
    }

    private readonly record struct GpuBodyCellBucket(int X, int Y, int Z, uint Start, uint Count);
    private readonly record struct GpuBodyCellOffsetSortEntry(int X, int Y, int Z, int Shell, int CenterDistanceSq, int LowerBoundSq);

    private sealed record GpuBodyCellLookupCache(
        GpuBodyCellEntry[] TableEntries,
        uint[] TriangleIndices,
        uint TableMask);

    private sealed record GpuBodyDistanceStaticCache(
        BodyCollisionData BodyCollision,
        PooledStructuredBuffer TriangleBuffer,
        PooledStructuredBuffer CellTableBuffer,
        PooledStructuredBuffer CellTriangleBuffer,
        uint CellTableMask,
        float CellSizeInv,
        uint TriangleCount,
        uint TriangleIndexCount);

    private sealed partial class BodyCollisionData
    {
        private readonly object _gpuCellLookupSync = new();
        private GpuBodyCellLookupCache? _gpuCellLookup;
        private GpuTriangle[]? _gpuTriangles;

        public int TriangleCount => _triangles.Length;

        public uint ComputeCellRadius(float maxDistance)
        {
            if (maxDistance <= 0f || _cellSize <= 0f)
            {
                return 1u;
            }

            return (uint)Math.Max(1, (int)MathF.Ceiling(maxDistance / _cellSize));
        }

        public bool TryBuildGpuCellLookup(
            out GpuBodyCellEntry[] tableEntries,
            out uint[] triangleIndices,
            out uint tableMask,
            out float cellSizeInv)
        {
            lock (_gpuCellLookupSync)
            {
                if (_gpuCellLookup is null)
                {
                    _gpuCellLookup = BuildGpuCellLookup();
                }

                if (_gpuCellLookup is null)
                {
                    tableEntries = [];
                    triangleIndices = [];
                    tableMask = 0u;
                    cellSizeInv = _cellSizeInv;
                    return false;
                }

                tableEntries = _gpuCellLookup.TableEntries;
                triangleIndices = _gpuCellLookup.TriangleIndices;
                tableMask = _gpuCellLookup.TableMask;
                cellSizeInv = _cellSizeInv;
                return tableEntries.Length > 0 && triangleIndices.Length > 0;
            }
        }

        private GpuBodyCellLookupCache? BuildGpuCellLookup()
        {
            if (_triangleCells.Count == 0 || _triangles.Length == 0)
            {
                return null;
            }

            var bucketList = new List<GpuBodyCellBucket>(_triangleCells.Count);
            var flatTriangleIndices = new List<uint>(_triangles.Length);
            foreach (var kvp in _triangleCells)
            {
                var start = (uint)flatTriangleIndices.Count;
                var indices = kvp.Value;
                for (var i = 0; i < indices.Count; i++)
                {
                    var triangleIndex = indices[i];
                    if ((uint)triangleIndex >= _triangles.Length)
                    {
                        continue;
                    }

                    flatTriangleIndices.Add((uint)triangleIndex);
                }

                var count = (uint)flatTriangleIndices.Count - start;
                if (count > 0)
                {
                    bucketList.Add(new GpuBodyCellBucket(kvp.Key.X, kvp.Key.Y, kvp.Key.Z, start, count));
                }
            }

            if (bucketList.Count == 0 || flatTriangleIndices.Count == 0)
            {
                return null;
            }

            var tableSize = NextPowerOfTwo(Math.Max(2, bucketList.Count * 2));
            var tableMask = (uint)(tableSize - 1);
            var tableEntries = new GpuBodyCellEntry[tableSize];
            foreach (var bucket in bucketList)
            {
                var slot = HashCell(bucket.X, bucket.Y, bucket.Z) & tableMask;
                var inserted = false;
                for (var probe = 0; probe < tableSize; probe++)
                {
                    if (tableEntries[slot].Occupied == 0u)
                    {
                        tableEntries[slot] = new GpuBodyCellEntry(
                            bucket.X,
                            bucket.Y,
                            bucket.Z,
                            bucket.Start,
                            bucket.Count,
                            1u,
                            0u,
                            0u);
                        inserted = true;
                        break;
                    }

                    slot = (slot + 1u) & tableMask;
                }

                if (!inserted)
                {
                    return null;
                }
            }

            return new GpuBodyCellLookupCache(tableEntries, [.. flatTriangleIndices], tableMask);
        }

        private static int NextPowerOfTwo(int value)
        {
            if (value <= 1)
            {
                return 1;
            }

            value--;
            value |= value >> 1;
            value |= value >> 2;
            value |= value >> 4;
            value |= value >> 8;
            value |= value >> 16;
            return value + 1;
        }

        public GpuTriangle[] GetOrCreateGpuTriangles()
        {
            lock (_gpuCellLookupSync)
            {
                _gpuTriangles ??= BuildGpuTriangles();
                return _gpuTriangles;
            }
        }

        private GpuTriangle[] BuildGpuTriangles()
        {
            var output = new GpuTriangle[_triangles.Length];
            for (var i = 0; i < _triangles.Length; i++)
            {
                var tri = _triangles[i];
                output[i] = new GpuTriangle(
                    new GpuFloat3((float)_positions[tri.A].x, (float)_positions[tri.A].y, (float)_positions[tri.A].z),
                    new GpuFloat3((float)_positions[tri.B].x, (float)_positions[tri.B].y, (float)_positions[tri.B].z),
                    new GpuFloat3((float)_positions[tri.C].x, (float)_positions[tri.C].y, (float)_positions[tri.C].z),
                    new GpuFloat3((float)tri.Min.x, (float)tri.Min.y, (float)tri.Min.z),
                    new GpuFloat3((float)tri.Max.x, (float)tri.Max.y, (float)tri.Max.z));
            }

            return output;
        }
    }
}
