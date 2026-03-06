using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using Vector2 = Nanomesh.Vector2F;
using Vector3 = Nanomesh.Vector3F;
using Vector3d = Nanomesh.Vector3;
using BoneWeight = Nanomesh.BoneWeight;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const string GpuProtectedSeedShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.ProtectedSeed.hlsl";
    private const string GpuProtectedExpandShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.ProtectedExpand.hlsl";
    private const string GpuAttributeProtectionShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AttributeProtection.hlsl";
    private const string GpuAverageEdgeLengthShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AverageEdgeLength.hlsl";
    private const string GpuAverageEdgeLengthReduceShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AverageEdgeLengthReduce.hlsl";

    private const int GpuProtectedThreadGroupSize = 64;
    private const int GpuAttributeThreadGroupSize = 64;
    private const int GpuAverageEdgeLengthThreadGroupSize = 128;

    private static readonly Lazy<byte[]> GpuProtectedSeedShaderBytecode = new(CreateGpuProtectedSeedShaderBytecode);
    private static readonly Lazy<byte[]> GpuProtectedExpandShaderBytecode = new(CreateGpuProtectedExpandShaderBytecode);
    private static readonly Lazy<byte[]> GpuAttributeProtectionShaderBytecode = new(CreateGpuAttributeProtectionShaderBytecode);
    private static readonly Lazy<byte[]> GpuAverageEdgeLengthShaderBytecode = new(CreateGpuAverageEdgeLengthShaderBytecode);
    private static readonly Lazy<byte[]> GpuAverageEdgeLengthReduceShaderBytecode = new(CreateGpuAverageEdgeLengthReduceShaderBytecode);

    private static bool TryBuildProtectedVerticesWithGpu(
        int vertexCount,
        int[] indices,
        float[] distanceSq,
        float thresholdSq,
        bool expand,
        DecimationGpuContext gpuContext,
        MsLogger logger,
        out bool[]? protectedVertices)
    {
        protectedVertices = null;
        if (vertexCount <= 0 || distanceSq.Length == 0 || thresholdSq <= 0f)
        {
            return false;
        }

        var gpuDistances = new float[vertexCount];
        Array.Fill(gpuDistances, float.PositiveInfinity);
        Array.Copy(distanceSq, 0, gpuDistances, 0, Math.Min(vertexCount, distanceSq.Length));
        var gpuIndices = BuildUnsignedIndexBuffer(indices);

        bool[]? computedProtectedVertices = null;
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();

                var gpuJob = gpuContext.GpuJobContext;
                var seedShader = gpuContext.GetProtectedSeedShader();
                var expandShader = gpuContext.GetProtectedExpandShader();
                var totalStart = GpuTelemetry.BeginStage();
                GCHandle seedConstantsHandle = default;
                GCHandle expandConstantsHandle = default;
                var seedConstantsPinned = false;
                var expandConstantsPinned = false;
                PooledStructuredBuffer? distanceBuffer = null;
                PooledStructuredBuffer? seedMaskBuffer = null;
                PooledStructuredBuffer? expandMaskBuffer = null;
                PooledStructuredBuffer? indexBuffer = null;
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    distanceBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuDistances);
                    var distanceView = distanceBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    seedMaskBuffer = RentStructuredReadWriteBuffer<uint>(gpuJob.ResourcePool, gpuJob.Device, vertexCount, includeShaderResource: true);
                    var seedMaskView = seedMaskBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");
                    var seedMaskReadView = seedMaskBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing shader resource view.");

                    var seedConstants =
                        new[]
                        {
                            new GpuProtectedSeedConstants(
                                (uint)vertexCount,
                                thresholdSq,
                                0u,
                                0u),
                        };
                    using var seedConstantsBuffer = CreateConstantBuffer(gpuJob.Device, seedConstants, out seedConstantsHandle);
                    seedConstantsPinned = true;
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Upload, uploadStart);

                    var dispatchStart = GpuTelemetry.BeginStage();
                    var seedGroupCount = (vertexCount + GpuProtectedThreadGroupSize - 1) / GpuProtectedThreadGroupSize;
                    using (var dispatch = new GpuDispatchBindingScope(gpuJob.Context, seedShader))
                    {
                        gpuJob.Context.ClearUnorderedAccessView(seedMaskView, new RawInt4());
                        dispatch.SetConstantBuffer(0, seedConstantsBuffer);
                        dispatch.SetShaderResource(0, distanceView);
                        dispatch.SetUnorderedAccessView(0, seedMaskView);
                        dispatch.Dispatch(seedGroupCount, 1, 1);
                    }

                    D3D11Buffer finalMaskBuffer = seedMaskBuffer.Buffer;
                    if (expand && gpuIndices.Length >= 3)
                    {
                        var triangleCount = gpuIndices.Length / 3;
                        if (triangleCount > 0)
                        {
                            expandMaskBuffer = RentStructuredReadWriteBuffer<uint>(gpuJob.ResourcePool, gpuJob.Device, vertexCount);
                            gpuJob.Context.CopyResource(seedMaskBuffer.Buffer, expandMaskBuffer.Buffer);
                            var expandMaskView = expandMaskBuffer.UnorderedAccessView
                                ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");

                            indexBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuIndices);
                            var indexView = indexBuffer.ShaderResourceView
                                ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");

                            var expandConstants =
                                new[]
                                {
                                    new GpuProtectedExpandConstants(
                                        (uint)vertexCount,
                                        (uint)triangleCount,
                                        0u,
                                        0u),
                                };
                            _ = expandConstants[0].TriangleCount;
                            using var expandConstantsBuffer = CreateConstantBuffer(gpuJob.Device, expandConstants, out expandConstantsHandle);
                            expandConstantsPinned = true;

                            var expandGroupCount = (triangleCount + GpuProtectedThreadGroupSize - 1) / GpuProtectedThreadGroupSize;
                            using (var expandDispatch = new GpuDispatchBindingScope(gpuJob.Context, expandShader))
                            {
                                expandDispatch.SetConstantBuffer(0, expandConstantsBuffer);
                                expandDispatch.SetShaderResource(0, seedMaskReadView);
                                expandDispatch.SetShaderResource(1, indexView);
                                expandDispatch.SetUnorderedAccessView(0, expandMaskView);
                                expandDispatch.Dispatch(expandGroupCount, 1, 1);
                            }

                            GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                            var readbackStart = GpuTelemetry.BeginStage();
                            var expandMask = ReadBackUInts(gpuJob.Device, gpuJob.Context, expandMaskBuffer.Buffer, vertexCount, gpuJob.ResourcePool);
                            GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Readback, readbackStart);
                            computedProtectedVertices = ConvertMaskToBoolArray(expandMask, vertexCount);
                            GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Total, totalStart);
                            GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "protected vertices", gpuJob.Telemetry);
                            return true;
                        }
                    }

                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    var seedReadbackStart = GpuTelemetry.BeginStage();
                    var seedMask = ReadBackUInts(gpuJob.Device, gpuJob.Context, finalMaskBuffer, vertexCount, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Readback, seedReadbackStart);
                    computedProtectedVertices = ConvertMaskToBoolArray(seedMask, vertexCount);
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "protected vertices", gpuJob.Telemetry);
                    return true;
                }
                finally
                {
                    if (expandConstantsPinned)
                    {
                        expandConstantsHandle.Free();
                    }

                    if (seedConstantsPinned)
                    {
                        seedConstantsHandle.Free();
                    }

                    ReturnStructuredBuffer(gpuJob.ResourcePool, indexBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, expandMaskBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, seedMaskBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, distanceBuffer);
                }
            },
            gpuContext.GpuProcessingService,
            logger,
            gpuContext.CancellationToken,
            "GPU protected-vertex mask build failed; using CPU fallback.");

        protectedVertices = computedProtectedVertices;
        return success;
    }

    private static bool TryBuildAttributeProtectedVerticesWithGpu(
        DecodedMeshData decoded,
        VertexFormat format,
        ModelDecimationAdvancedSettings tuning,
        AttributePair[] pairs,
        DecimationGpuContext gpuContext,
        MsLogger logger,
        out bool[]? protectedVertices)
    {
        protectedVertices = null;
        var vertexCount = decoded.Positions.Length;
        if (vertexCount == 0 || pairs.Length == 0)
        {
            return false;
        }

        var uvChannels = decoded.UvChannels;
        var hasUv = format.UvChannelCount > 0
            && uvChannels != null
            && uvChannels.Length > 0
            && tuning.UvSimilarityThreshold >= 0f;
        var normals = decoded.Normals;
        var hasNormals = format.HasNormals
            && normals != null
            && normals.Length == vertexCount;
        var boneWeights = decoded.BoneWeights;
        var hasBones = format.HasSkinning
            && boneWeights != null
            && boneWeights.Length == vertexCount
            && tuning.BoneWeightSimilarityThreshold > 0f;
        if (!hasUv && !hasBones && !hasNormals)
        {
            return false;
        }

        var gpuPairs = BuildGpuAttributePairs(pairs);
        if (gpuPairs.Length == 0)
        {
            return false;
        }

        var uvChannelCount = Math.Min(Math.Min(format.UvChannelCount, 4), uvChannels?.Length ?? 0);
        var uvScalarMask = BuildGpuUvScalarMask(format, uvChannelCount);
        var gpuUv01 = BuildGpuUvPack01(vertexCount, uvChannels, uvChannelCount);
        var gpuUv23 = BuildGpuUvPack23(vertexCount, uvChannels, uvChannelCount);
        var gpuNormals = BuildGpuNormals(vertexCount, normals, hasNormals);
        var gpuBoneWeights = BuildGpuBoneWeights(vertexCount, boneWeights, hasBones);

        bool[]? computedProtectedVertices = null;
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();

                var gpuJob = gpuContext.GpuJobContext;
                var shader = gpuContext.GetAttributeProtectionShader();
                var totalStart = GpuTelemetry.BeginStage();
                GCHandle constantsHandle = default;
                var constantsPinned = false;
                PooledStructuredBuffer? pairBuffer = null;
                PooledStructuredBuffer? uv01Buffer = null;
                PooledStructuredBuffer? uv23Buffer = null;
                PooledStructuredBuffer? normalBuffer = null;
                PooledStructuredBuffer? boneBuffer = null;
                PooledStructuredBuffer? outputBuffer = null;
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    pairBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuPairs);
                    uv01Buffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuUv01);
                    uv23Buffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuUv23);
                    normalBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuNormals);
                    boneBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuBoneWeights);
                    outputBuffer = RentStructuredReadWriteBuffer<uint>(gpuJob.ResourcePool, gpuJob.Device, vertexCount);
                    var pairView = pairBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var uv01View = uv01Buffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var uv23View = uv23Buffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var normalView = normalBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var boneView = boneBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var outputView = outputBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");
                    gpuJob.Context.ClearUnorderedAccessView(outputView, new RawInt4());

                    uint flags = 0u;
                    if (hasUv)
                    {
                        flags |= 1u;
                    }

                    if (hasBones)
                    {
                        flags |= 2u;
                    }

                    if (hasNormals)
                    {
                        flags |= 4u;
                    }

                    var constants =
                        new[]
                        {
                            new GpuAttributeProtectionConstants(
                                (uint)gpuPairs.Length,
                                (uint)vertexCount,
                                (uint)uvChannelCount,
                                flags,
                                tuning.UvSimilarityThreshold * tuning.UvSimilarityThreshold,
                                tuning.BoneWeightSimilarityThreshold,
                                MathF.Cos(MathF.Max(0f, tuning.NormalSimilarityThresholdDegrees) * (MathF.PI / 180f)),
                                uvScalarMask),
                        };
                    _ = constants[0].Flags;
                    using var constantsBuffer = CreateConstantBuffer(gpuJob.Device, constants, out constantsHandle);
                    constantsPinned = true;
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Upload, uploadStart);

                    var dispatchStart = GpuTelemetry.BeginStage();
                    var groupCount = (gpuPairs.Length + GpuAttributeThreadGroupSize - 1) / GpuAttributeThreadGroupSize;
                    using (var dispatch = new GpuDispatchBindingScope(gpuJob.Context, shader))
                    {
                        dispatch.SetConstantBuffer(0, constantsBuffer);
                        dispatch.SetShaderResource(0, pairView);
                        dispatch.SetShaderResource(1, uv01View);
                        dispatch.SetShaderResource(2, uv23View);
                        dispatch.SetShaderResource(3, boneView);
                        dispatch.SetShaderResource(4, normalView);
                        dispatch.SetUnorderedAccessView(0, outputView);
                        dispatch.Dispatch(groupCount, 1, 1);
                    }

                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    var readbackStart = GpuTelemetry.BeginStage();
                    var outputMask = ReadBackUInts(gpuJob.Device, gpuJob.Context, outputBuffer.Buffer, vertexCount, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Readback, readbackStart);
                    computedProtectedVertices = ConvertMaskToBoolArray(outputMask, vertexCount);
                    GpuTelemetry.EndStage(ref gpuJob.Telemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "attribute protected vertices", gpuJob.Telemetry);
                    return true;
                }
                finally
                {
                    if (constantsPinned)
                    {
                        constantsHandle.Free();
                    }

                    ReturnStructuredBuffer(gpuJob.ResourcePool, outputBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, boneBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, normalBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, uv23Buffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, uv01Buffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, pairBuffer);
                }
            },
            gpuContext.GpuProcessingService,
            logger,
            gpuContext.CancellationToken,
            "GPU attribute protected-vertex mask build failed; using CPU fallback.");

        protectedVertices = computedProtectedVertices;
        return success;
    }

    private static bool TryComputeAverageEdgeLengthWithGpu(
        Vector3d[] positions,
        int[] indices,
        DecimationGpuContext gpuContext,
        MsLogger logger,
        out float averageEdgeLength)
    {
        averageEdgeLength = 0f;
        if (positions.Length == 0 || indices.Length < 3)
        {
            return false;
        }

        var triangleCount = indices.Length / 3;
        if (triangleCount <= 0)
        {
            return false;
        }

        var gpuPositions = BuildGpuPositions(positions);
        var gpuIndices = BuildUnsignedIndexBuffer(indices);
        if (gpuPositions.Length == 0 || gpuIndices.Length < 3)
        {
            return false;
        }

        var computedAverage = 0f;
        var operationTelemetry = default(GpuTelemetryData);
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();

                var gpuJob = gpuContext.GpuJobContext;
                var shader = gpuContext.GetAverageEdgeLengthShader();
                var reduceShader = gpuContext.GetAverageEdgeLengthReduceShader();
                var totalStart = GpuTelemetry.BeginStage();
                var groupCount = (triangleCount + GpuAverageEdgeLengthThreadGroupSize - 1) / GpuAverageEdgeLengthThreadGroupSize;
                if (groupCount <= 0)
                {
                    return false;
                }

                GCHandle constantsHandle = default;
                GCHandle reduceConstantsHandle = default;
                var constantsPinned = false;
                var reduceConstantsPinned = false;
                PooledStructuredBuffer? positionsBuffer = null;
                PooledStructuredBuffer? indicesBuffer = null;
                PooledStructuredBuffer? groupSumBuffer = null;
                PooledStructuredBuffer? groupCountBuffer = null;
                PooledStructuredBuffer? reducedSumBuffer = null;
                PooledStructuredBuffer? reducedCountBuffer = null;
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    positionsBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuPositions);
                    indicesBuffer = RentStructuredReadBuffer(gpuJob.ResourcePool, gpuJob.Device, gpuJob.Context, gpuIndices);
                    groupSumBuffer = RentStructuredReadWriteBuffer<float>(gpuJob.ResourcePool, gpuJob.Device, groupCount, includeShaderResource: true);
                    groupCountBuffer = RentStructuredReadWriteBuffer<uint>(gpuJob.ResourcePool, gpuJob.Device, groupCount, includeShaderResource: true);
                    var positionsView = positionsBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var indicesView = indicesBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read buffer missing shader resource view.");
                    var groupSumWriteView = groupSumBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");
                    var groupSumReadView = groupSumBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing shader resource view.");
                    var groupCountWriteView = groupCountBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");
                    var groupCountReadView = groupCountBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing shader resource view.");

                    var constants =
                        new[]
                        {
                            new GpuAverageEdgeLengthConstants(
                                (uint)triangleCount,
                                (uint)gpuPositions.Length,
                                (uint)groupCount,
                                0u),
                        };
                    _ = constants[0].TriangleCount;
                    using var constantsBuffer = CreateConstantBuffer(gpuJob.Device, constants, out constantsHandle);
                    constantsPinned = true;
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Upload, uploadStart);

                    var dispatchStart = GpuTelemetry.BeginStage();
                    using (var dispatch = new GpuDispatchBindingScope(gpuJob.Context, shader))
                    {
                        dispatch.SetConstantBuffer(0, constantsBuffer);
                        dispatch.SetShaderResource(0, positionsView);
                        dispatch.SetShaderResource(1, indicesView);
                        dispatch.SetUnorderedAccessView(0, groupSumWriteView);
                        dispatch.SetUnorderedAccessView(1, groupCountWriteView);
                        dispatch.Dispatch(groupCount, 1, 1);
                    }

                    reducedSumBuffer = RentStructuredReadWriteBuffer<float>(gpuJob.ResourcePool, gpuJob.Device, 1);
                    var reducedSumView = reducedSumBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");
                    reducedCountBuffer = RentStructuredReadWriteBuffer<uint>(gpuJob.ResourcePool, gpuJob.Device, 1);
                    var reducedCountView = reducedCountBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU read/write buffer missing unordered access view.");

                    var reduceConstants =
                        new[]
                        {
                            new GpuAverageEdgeLengthReduceConstants(
                                (uint)groupCount,
                                0u,
                                0u,
                                0u),
                        };
                    using var reduceConstantsBuffer = CreateConstantBuffer(gpuJob.Device, reduceConstants, out reduceConstantsHandle);
                    reduceConstantsPinned = true;

                    using (var reduceDispatch = new GpuDispatchBindingScope(gpuJob.Context, reduceShader))
                    {
                        reduceDispatch.SetConstantBuffer(0, reduceConstantsBuffer);
                        reduceDispatch.SetShaderResource(0, groupSumReadView);
                        reduceDispatch.SetShaderResource(1, groupCountReadView);
                        reduceDispatch.SetUnorderedAccessView(0, reducedSumView);
                        reduceDispatch.SetUnorderedAccessView(1, reducedCountView);
                        reduceDispatch.Dispatch(1, 1, 1);
                    }

                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    var readbackStart = GpuTelemetry.BeginStage();
                    var totalSum = ReadBackDistances(gpuJob.Device, gpuJob.Context, reducedSumBuffer.Buffer, 1, gpuJob.ResourcePool);
                    var totalCount = ReadBackUInts(gpuJob.Device, gpuJob.Context, reducedCountBuffer.Buffer, 1, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Readback, readbackStart);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "average edge length", operationTelemetry);
                    if (totalSum.Length == 0 || totalCount.Length == 0 || totalCount[0] == 0u)
                    {
                        return false;
                    }

                    computedAverage = totalSum[0] / totalCount[0];
                    return float.IsFinite(computedAverage) && computedAverage > 0f;
                }
                finally
                {
                    if (reduceConstantsPinned)
                    {
                        reduceConstantsHandle.Free();
                    }

                    if (constantsPinned)
                    {
                        constantsHandle.Free();
                    }

                    ReturnStructuredBuffer(gpuJob.ResourcePool, reducedCountBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, reducedSumBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, groupCountBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, groupSumBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, indicesBuffer);
                    ReturnStructuredBuffer(gpuJob.ResourcePool, positionsBuffer);
                }
            },
            gpuContext.GpuProcessingService,
            logger,
            gpuContext.CancellationToken,
            "GPU average edge length compute failed; using CPU fallback.");

        averageEdgeLength = computedAverage;
        return success;
    }

    private static bool[]? ConvertMaskToBoolArray(uint[] mask, int length)
    {
        var any = false;
        var output = new bool[length];
        var limit = Math.Min(length, mask.Length);
        for (var i = 0; i < limit; i++)
        {
            if (mask[i] == 0u)
            {
                continue;
            }

            output[i] = true;
            any = true;
        }

        return any ? output : null;
    }

    private static uint[] BuildUnsignedIndexBuffer(int[] indices)
    {
        var output = new uint[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            output[i] = indices[i] >= 0 ? (uint)indices[i] : uint.MaxValue;
        }

        return output;
    }

    private static GpuFloat3[] BuildGpuPositions(Vector3d[] positions)
    {
        var output = new GpuFloat3[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            output[i] = new GpuFloat3(
                (float)positions[i].x,
                (float)positions[i].y,
                (float)positions[i].z);
        }

        return output;
    }

    private static GpuUInt2[] BuildGpuAttributePairs(AttributePair[] pairs)
    {
        var output = new GpuUInt2[pairs.Length];
        for (var i = 0; i < pairs.Length; i++)
        {
            output[i] = new GpuUInt2((uint)pairs[i].First, (uint)pairs[i].Current);
        }

        return output;
    }

    private static GpuFloat4[] BuildGpuUvPack01(int vertexCount, Vector2[][]? uvChannels, int uvChannelCount)
    {
        var output = new GpuFloat4[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            var uv0 = ReadUv(uvChannels, uvChannelCount, 0, i);
            var uv1 = ReadUv(uvChannels, uvChannelCount, 1, i);
            output[i] = new GpuFloat4(uv0.x, uv0.y, uv1.x, uv1.y);
        }

        return output;
    }

    private static GpuFloat4[] BuildGpuUvPack23(int vertexCount, Vector2[][]? uvChannels, int uvChannelCount)
    {
        var output = new GpuFloat4[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            var uv2 = ReadUv(uvChannels, uvChannelCount, 2, i);
            var uv3 = ReadUv(uvChannels, uvChannelCount, 3, i);
            output[i] = new GpuFloat4(uv2.x, uv2.y, uv3.x, uv3.y);
        }

        return output;
    }

    private static uint BuildGpuUvScalarMask(VertexFormat format, int uvChannelCount)
    {
        var mask = 0u;
        var channels = Math.Min(uvChannelCount, format.UvChannelDimensions.Length);
        for (var channel = 0; channel < channels; channel++)
        {
            if (format.UvChannelDimensions[channel] <= 1)
            {
                mask |= 1u << channel;
            }
        }

        return mask;
    }

    private static GpuFloat4[] BuildGpuNormals(int vertexCount, Vector3[]? normals, bool hasNormals)
    {
        var output = new GpuFloat4[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            if (!hasNormals || normals == null || i >= normals.Length)
            {
                output[i] = new GpuFloat4(0f, 0f, 0f, 0f);
                continue;
            }

            var normal = normals[i];
            output[i] = new GpuFloat4(normal.x, normal.y, normal.z, 0f);
        }

        return output;
    }

    private static Vector2 ReadUv(Vector2[][]? uvChannels, int uvChannelCount, int channel, int index)
    {
        if (uvChannels == null
            || channel >= uvChannelCount
            || channel < 0
            || channel >= uvChannels.Length
            || uvChannels[channel] == null
            || (uint)index >= (uint)uvChannels[channel].Length)
        {
            return default;
        }

        return uvChannels[channel][index];
    }

    private static GpuBoneWeight[] BuildGpuBoneWeights(int vertexCount, BoneWeight[]? boneWeights, bool hasBones)
    {
        var output = new GpuBoneWeight[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            output[i] = hasBones && boneWeights != null && i < boneWeights.Length
                ? ConvertBoneWeight(boneWeights[i])
                : GpuBoneWeight.Empty;
        }

        return output;
    }

    private static GpuBoneWeight ConvertBoneWeight(in BoneWeight boneWeight)
    {
        static uint ReadIndex(in BoneWeight source, int slot)
        {
            var index = source.GetIndex(slot);
            return index >= 0 ? (uint)index : uint.MaxValue;
        }

        static float ReadWeight(in BoneWeight source, int slot)
        {
            var weight = source.GetWeight(slot);
            return weight > 0f ? weight : 0f;
        }

        return new GpuBoneWeight(
            ReadIndex(boneWeight, 0),
            ReadIndex(boneWeight, 1),
            ReadIndex(boneWeight, 2),
            ReadIndex(boneWeight, 3),
            ReadWeight(boneWeight, 0),
            ReadWeight(boneWeight, 1),
            ReadWeight(boneWeight, 2),
            ReadWeight(boneWeight, 3));
    }

    private static byte[] CreateGpuProtectedSeedShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuProtectedSeedShaderResourceName, "gpu protected seed shader");

    private static byte[] CreateGpuProtectedExpandShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuProtectedExpandShaderResourceName, "gpu protected expand shader");

    private static byte[] CreateGpuAttributeProtectionShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAttributeProtectionShaderResourceName, "gpu attribute protection shader", entryPoint: "CSMain");

    private static byte[] CreateGpuAverageEdgeLengthShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAverageEdgeLengthShaderResourceName, "gpu average edge length shader");

    private static byte[] CreateGpuAverageEdgeLengthReduceShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAverageEdgeLengthReduceShaderResourceName, "gpu average edge length reduce shader");

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuProtectedSeedConstants(uint vertexCount, float thresholdSq, uint padding0, uint padding1)
    {
        public readonly uint VertexCount = vertexCount;
        public readonly float ThresholdSq = thresholdSq;
        public readonly uint Padding0 = padding0;
        public readonly uint Padding1 = padding1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuProtectedExpandConstants(uint vertexCount, uint triangleCount, uint padding0, uint padding1)
    {
        public readonly uint VertexCount = vertexCount;
        public readonly uint TriangleCount = triangleCount;
        public readonly uint Padding0 = padding0;
        public readonly uint Padding1 = padding1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAttributeProtectionConstants(
        uint pairCount,
        uint vertexCount,
        uint uvChannelCount,
        uint flags,
        float uvThresholdSq,
        float boneThreshold,
        float normalThresholdCos,
        uint uvScalarMask)
    {
        public readonly uint PairCount = pairCount;
        public readonly uint VertexCount = vertexCount;
        public readonly uint UvChannelCount = uvChannelCount;
        public readonly uint Flags = flags;
        public readonly float UvThresholdSq = uvThresholdSq;
        public readonly float BoneThreshold = boneThreshold;
        public readonly float NormalThresholdCos = normalThresholdCos;
        public readonly uint UvScalarMask = uvScalarMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAverageEdgeLengthConstants(uint triangleCount, uint vertexCount, uint groupCount, uint padding)
    {
        public readonly uint TriangleCount = triangleCount;
        public readonly uint VertexCount = vertexCount;
        public readonly uint GroupCount = groupCount;
        public readonly uint Padding = padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAverageEdgeLengthReduceConstants(uint inputCount, uint padding0, uint padding1, uint padding2)
    {
        public readonly uint InputCount = inputCount;
        public readonly uint Padding0 = padding0;
        public readonly uint Padding1 = padding1;
        public readonly uint Padding2 = padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuUInt2(uint x, uint y)
    {
        public readonly uint X = x;
        public readonly uint Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuFloat4(float x, float y, float z, float w)
    {
        public readonly float X = x;
        public readonly float Y = y;
        public readonly float Z = z;
        public readonly float W = w;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuBoneWeight(
        uint index0,
        uint index1,
        uint index2,
        uint index3,
        float weight0,
        float weight1,
        float weight2,
        float weight3)
    {
        public static readonly GpuBoneWeight Empty = new(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, 0f, 0f, 0f, 0f);

        public readonly uint Index0 = index0;
        public readonly uint Index1 = index1;
        public readonly uint Index2 = index2;
        public readonly uint Index3 = index3;
        public readonly float Weight0 = weight0;
        public readonly float Weight1 = weight1;
        public readonly float Weight2 = weight2;
        public readonly float Weight3 = weight3;
    }
}
