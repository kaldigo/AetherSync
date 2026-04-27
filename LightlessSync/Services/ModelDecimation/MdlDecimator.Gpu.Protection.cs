using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using SharpDX.Direct3D11;
using SharpDX.Mathematics.Interop;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using Vector2 = Nanomesh.Vector2F;
using Vector3 = Nanomesh.Vector3F;
using Vector3d = Nanomesh.Vector3;
using BoneWeight = Nanomesh.BoneWeight;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const string GpuAttributeBucketBuildShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AttributeBucketBuild.hlsl";
    private const string GpuProtectedSeedShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.ProtectedSeed.hlsl";
    private const string GpuProtectedExpandShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.ProtectedExpand.hlsl";
    private const string GpuAttributeProtectionShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AttributeProtection.hlsl";
    private const string GpuAverageEdgeLengthShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AverageEdgeLength.hlsl";
    private const string GpuAverageEdgeLengthReduceShaderResourceName = "LightlessSync.Services.ModelDecimation.Shaders.AverageEdgeLengthReduce.hlsl";

    private const int GpuProtectedThreadGroupSize = 64;
    private const int GpuAttributeThreadGroupSize = 64;
    private const int GpuAverageEdgeLengthThreadGroupSize = 128;

    private static readonly Lazy<byte[]> GpuAttributeBucketBuildShaderBytecode = new(CreateGpuAttributeBucketBuildShaderBytecode);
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
        GpuComponentInputCache? gpuInputCache,
        out bool[]? protectedVertices)
    {
        protectedVertices = null;
        if (vertexCount <= 0 || distanceSq.Length == 0 || thresholdSq <= 0f)
        {
            return false;
        }

        var gpuIndices = expand
            ? gpuInputCache?.GetIndices() ?? BuildUnsignedIndexBuffer(indices)
            : [];
        var reuseBodyDistance = gpuContext.TryGetLastBodyDistanceShaderResource(distanceSq, vertexCount, out var reusedDistanceView);
        float[]? gpuDistances = null;
        if (!reuseBodyDistance)
        {
            gpuDistances = new float[vertexCount];
            Array.Fill(gpuDistances, float.PositiveInfinity);
            Array.Copy(distanceSq, 0, gpuDistances, 0, Math.Min(vertexCount, distanceSq.Length));
        }

        bool[]? computedProtectedVertices = null;
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();

                var gpuJob = gpuContext.GpuJobContext;
                var seedShader = gpuContext.GetProtectedSeedShader();
                var expandShader = gpuContext.GetProtectedExpandShader();
                var operationTelemetry = default(GpuTelemetryData);
                var totalStart = GpuTelemetry.BeginStage();
                GCHandle seedConstantsHandle = default;
                GCHandle expandConstantsHandle = default;
                var seedConstantsPinned = false;
                var expandConstantsPinned = false;
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    ShaderResourceView distanceView;
                    if (reuseBodyDistance)
                    {
                        distanceView = reusedDistanceView
                            ?? throw new InvalidOperationException("GPU body distance workspace missing shader resource view.");
                    }
                    else
                    {
                        var distanceWorkspace = gpuContext.GetOrCreateProtectedDistanceWorkspace();
                        distanceWorkspace.EnsureCapacity(gpuJob.Device, vertexCount);
                        distanceWorkspace.Upload(gpuJob.Context, gpuDistances!, vertexCount);
                        distanceView = distanceWorkspace.ShaderResourceView
                            ?? throw new InvalidOperationException("Protected distance workspace missing shader resource view.");
                    }

                    D3D11Buffer outputBuffer;
                    UnorderedAccessView outputView;
                    ShaderResourceView? indexView = null;
                    if (expand)
                    {
                        var triangleCount = gpuIndices.Length / 3;
                        if (triangleCount <= 0)
                        {
                            return false;
                        }

                        var indexWorkspace = gpuContext.GetOrCreateSharedIndexWorkspace();
                        indexWorkspace.EnsureCapacity(gpuJob.Device, gpuIndices.Length);
                        indexWorkspace.Upload(gpuJob.Context, gpuIndices, gpuIndices.Length);
                        indexView = indexWorkspace.ShaderResourceView
                            ?? throw new InvalidOperationException("Shared GPU index workspace missing shader resource view.");

                        var expandMaskWorkspace = gpuContext.GetOrCreateProtectedExpandMaskWorkspace();
                        expandMaskWorkspace.EnsureCapacity(gpuJob.Device, vertexCount);
                        outputBuffer = expandMaskWorkspace.Buffer;
                        outputView = expandMaskWorkspace.UnorderedAccessView
                            ?? throw new InvalidOperationException("Protected expand mask workspace missing unordered access view.");

                        var expandConstants =
                            new[]
                            {
                                new GpuProtectedExpandConstants(
                                    (uint)vertexCount,
                                    (uint)triangleCount,
                                    thresholdSq,
                                    0u),
                            };
                        using var expandConstantsBuffer = CreateConstantBuffer(gpuJob.Device, expandConstants, out expandConstantsHandle);
                        expandConstantsPinned = true;
                        GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Upload, uploadStart);

                        var dispatchStart = GpuTelemetry.BeginStage();
                        using (var expandDispatch = new GpuDispatchBindingScope(gpuJob.Context, expandShader))
                        {
                            gpuJob.Context.ClearUnorderedAccessView(outputView, new RawInt4());
                            expandDispatch.SetConstantBuffer(0, expandConstantsBuffer);
                            expandDispatch.SetShaderResource(0, distanceView);
                            expandDispatch.SetShaderResource(1, indexView);
                            expandDispatch.SetUnorderedAccessView(0, outputView);
                            expandDispatch.Dispatch((triangleCount + GpuProtectedThreadGroupSize - 1) / GpuProtectedThreadGroupSize, 1, 1);
                        }

                        GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    }
                    else
                    {
                        var seedMaskWorkspace = gpuContext.GetOrCreateProtectedSeedMaskWorkspace();
                        seedMaskWorkspace.EnsureCapacity(gpuJob.Device, vertexCount);
                        outputBuffer = seedMaskWorkspace.Buffer;
                        outputView = seedMaskWorkspace.UnorderedAccessView
                            ?? throw new InvalidOperationException("Protected seed mask workspace missing unordered access view.");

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
                        GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Upload, uploadStart);

                        var dispatchStart = GpuTelemetry.BeginStage();
                        using (var dispatch = new GpuDispatchBindingScope(gpuJob.Context, seedShader))
                        {
                            gpuJob.Context.ClearUnorderedAccessView(outputView, new RawInt4());
                            dispatch.SetConstantBuffer(0, seedConstantsBuffer);
                            dispatch.SetShaderResource(0, distanceView);
                            dispatch.SetUnorderedAccessView(0, outputView);
                            dispatch.Dispatch((vertexCount + GpuProtectedThreadGroupSize - 1) / GpuProtectedThreadGroupSize, 1, 1);
                        }

                        GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    }

                    var readbackStart = GpuTelemetry.BeginStage();
                    var outputMask = ReadBackUInts(gpuJob.Device, gpuJob.Context, outputBuffer, vertexCount, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Readback, readbackStart);
                    computedProtectedVertices = ConvertMaskToBoolArray(outputMask, vertexCount);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "protected vertices", operationTelemetry);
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
        ModelDecimationAdvancedSettings tuning,
        DecimationGpuContext gpuContext,
        MsLogger logger,
        GpuComponentInputCache? gpuInputCache,
        AttributeProtectionContext context,
        out bool[]? protectedVertices)
    {
        protectedVertices = null;
        var vertexCount = context.VertexCount;
        var bucketCount = ComputeGpuAttributeBucketCount(vertexCount);
        if (bucketCount <= 0)
        {
            return false;
        }

        var telemetryNote =
            $"vertices={vertexCount} duplicateVertices={context.Shape.DuplicateVertexCount} candidatePairs={context.Shape.CandidatePairCount} largestBucket={context.Shape.LargestBucketSize}";

        bool[]? computedProtectedVertices = null;
        var success = GpuFallbackPolicy.TryRun(
            () =>
            {
                gpuContext.CancellationToken.ThrowIfCancellationRequested();

                var gpuJob = gpuContext.GpuJobContext;
                var buildShader = gpuContext.GetAttributeBucketBuildShader();
                var shader = gpuContext.GetAttributeProtectionShader();
                var operationTelemetry = default(GpuTelemetryData);
                var totalStart = GpuTelemetry.BeginStage();
                GCHandle buildConstantsHandle = default;
                GCHandle constantsHandle = default;
                var buildConstantsPinned = false;
                var constantsPinned = false;
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    var gpuPositions = gpuInputCache?.GetPositions() ?? BuildGpuPositions(decoded.Positions);
                    var gpuUv01 = gpuInputCache?.GetUvPack01() ?? BuildGpuUvPack01(vertexCount, decoded.UvChannels, context.UvChannelCount);
                    var gpuUv23 = gpuInputCache?.GetUvPack23() ?? BuildGpuUvPack23(vertexCount, decoded.UvChannels, context.UvChannelCount);
                    var gpuNormals = gpuInputCache?.GetNormals() ?? BuildGpuNormals(vertexCount, decoded.Normals, context.HasNormals);
                    var gpuBoneWeights = gpuInputCache?.GetBoneWeights() ?? BuildGpuBoneWeights(vertexCount, decoded.BoneWeights, context.HasBones);
                    var positionWorkspace = gpuContext.GetOrCreateSharedPositionWorkspace();
                    positionWorkspace.EnsureCapacity(gpuJob.Device, gpuPositions.Length);
                    positionWorkspace.Upload(gpuJob.Context, gpuPositions, gpuPositions.Length);
                    var uv01Workspace = gpuContext.GetOrCreateAttributeUv01Workspace();
                    uv01Workspace.EnsureCapacity(gpuJob.Device, gpuUv01.Length);
                    uv01Workspace.Upload(gpuJob.Context, gpuUv01, gpuUv01.Length);
                    var uv23Workspace = gpuContext.GetOrCreateAttributeUv23Workspace();
                    uv23Workspace.EnsureCapacity(gpuJob.Device, gpuUv23.Length);
                    uv23Workspace.Upload(gpuJob.Context, gpuUv23, gpuUv23.Length);
                    var normalWorkspace = gpuContext.GetOrCreateAttributeNormalWorkspace();
                    normalWorkspace.EnsureCapacity(gpuJob.Device, gpuNormals.Length);
                    normalWorkspace.Upload(gpuJob.Context, gpuNormals, gpuNormals.Length);
                    var boneWorkspace = gpuContext.GetOrCreateAttributeBoneWorkspace();
                    boneWorkspace.EnsureCapacity(gpuJob.Device, gpuBoneWeights.Length);
                    boneWorkspace.Upload(gpuJob.Context, gpuBoneWeights, gpuBoneWeights.Length);
                    var bucketHeadWorkspace = gpuContext.GetOrCreateAttributeBucketHeadWorkspace();
                    bucketHeadWorkspace.EnsureCapacity(gpuJob.Device, bucketCount);
                    var bucketNextWorkspace = gpuContext.GetOrCreateAttributeBucketNextWorkspace();
                    bucketNextWorkspace.EnsureCapacity(gpuJob.Device, vertexCount);
                    var outputWorkspace = gpuContext.GetOrCreateAttributeProtectionOutputWorkspace();
                    outputWorkspace.EnsureCapacity(gpuJob.Device, vertexCount);
                    var positionView = positionWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Shared position workspace missing shader resource view.");
                    var uv01View = uv01Workspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute uv01 workspace missing shader resource view.");
                    var uv23View = uv23Workspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute uv23 workspace missing shader resource view.");
                    var normalView = normalWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute normal workspace missing shader resource view.");
                    var boneView = boneWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute bone workspace missing shader resource view.");
                    var bucketHeadReadView = bucketHeadWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute bucket head workspace missing shader resource view.");
                    var bucketHeadWriteView = bucketHeadWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Attribute bucket head workspace missing unordered access view.");
                    var bucketNextReadView = bucketNextWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Attribute bucket next workspace missing shader resource view.");
                    var bucketNextWriteView = bucketNextWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Attribute bucket next workspace missing unordered access view.");
                    var outputView = outputWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Attribute protection output workspace missing unordered access view.");
                    gpuJob.Context.ClearUnorderedAccessView(bucketHeadWriteView, new RawInt4(-1, -1, -1, -1));
                    gpuJob.Context.ClearUnorderedAccessView(outputView, new RawInt4());

                    uint flags = 0u;
                    if (context.HasUv)
                    {
                        flags |= 1u;
                    }

                    if (context.HasBones)
                    {
                        flags |= 2u;
                    }

                    if (context.HasNormals)
                    {
                        flags |= 4u;
                    }

                    var positionScale = (float)ProtectedVertexPositionScale;
                    var buildConstants =
                        new[]
                        {
                            new GpuAttributeBucketBuildConstants(
                                (uint)vertexCount,
                                (uint)(bucketCount - 1),
                                positionScale,
                                uint.MaxValue),
                        };
                    using var buildConstantsBuffer = CreateConstantBuffer(gpuJob.Device, buildConstants, out buildConstantsHandle);
                    buildConstantsPinned = true;

                    var constants =
                        new[]
                        {
                            new GpuAttributeProtectionConstants(
                                (uint)vertexCount,
                                (uint)(bucketCount - 1),
                                (uint)context.UvChannelCount,
                                flags,
                                tuning.UvSimilarityThreshold * tuning.UvSimilarityThreshold,
                                tuning.BoneWeightSimilarityThreshold,
                                MathF.Cos(MathF.Max(0f, tuning.NormalSimilarityThresholdDegrees) * (MathF.PI / 180f)),
                                positionScale,
                                context.UvScalarMask,
                                0u,
                                0u,
                                0u),
                        };
                    _ = constants[0].Flags;
                    using var constantsBuffer = CreateConstantBuffer(gpuJob.Device, constants, out constantsHandle);
                    constantsPinned = true;
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Upload, uploadStart);

                    var dispatchStart = GpuTelemetry.BeginStage();
                    var groupCount = (vertexCount + GpuAttributeThreadGroupSize - 1) / GpuAttributeThreadGroupSize;
                    using (var buildDispatch = new GpuDispatchBindingScope(gpuJob.Context, buildShader))
                    {
                        buildDispatch.SetConstantBuffer(0, buildConstantsBuffer);
                        buildDispatch.SetShaderResource(0, positionView);
                        buildDispatch.SetUnorderedAccessView(0, bucketHeadWriteView);
                        buildDispatch.SetUnorderedAccessView(1, bucketNextWriteView);
                        buildDispatch.Dispatch(groupCount, 1, 1);
                    }

                    using (var dispatch = new GpuDispatchBindingScope(gpuJob.Context, shader))
                    {
                        dispatch.SetConstantBuffer(0, constantsBuffer);
                        dispatch.SetShaderResource(0, positionView);
                        dispatch.SetShaderResource(1, bucketHeadReadView);
                        dispatch.SetShaderResource(2, bucketNextReadView);
                        dispatch.SetShaderResource(3, uv01View);
                        dispatch.SetShaderResource(4, uv23View);
                        dispatch.SetShaderResource(5, boneView);
                        dispatch.SetShaderResource(6, normalView);
                        dispatch.SetUnorderedAccessView(0, outputView);
                        dispatch.Dispatch(groupCount, 1, 1);
                    }

                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    var readbackStart = GpuTelemetry.BeginStage();
                    var outputMask = ReadBackUInts(gpuJob.Device, gpuJob.Context, outputWorkspace.Buffer, vertexCount, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Readback, readbackStart);
                    computedProtectedVertices = ConvertMaskToBoolArray(outputMask, vertexCount);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "attribute protected vertices", operationTelemetry, telemetryNote);
                    return true;
                }
                finally
                {
                    if (buildConstantsPinned)
                    {
                        buildConstantsHandle.Free();
                    }

                    if (constantsPinned)
                    {
                        constantsHandle.Free();
                    }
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
        GpuComponentInputCache? gpuInputCache,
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

        var gpuPositions = gpuInputCache?.GetPositions() ?? BuildGpuPositions(positions);
        var gpuIndices = gpuInputCache?.GetIndices() ?? BuildUnsignedIndexBuffer(indices);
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
                try
                {
                    var uploadStart = GpuTelemetry.BeginStage();
                    var positionWorkspace = gpuContext.GetOrCreateSharedPositionWorkspace();
                    positionWorkspace.EnsureCapacity(gpuJob.Device, gpuPositions.Length);
                    positionWorkspace.Upload(gpuJob.Context, gpuPositions, gpuPositions.Length);
                    var indexWorkspace = gpuContext.GetOrCreateSharedIndexWorkspace();
                    indexWorkspace.EnsureCapacity(gpuJob.Device, gpuIndices.Length);
                    indexWorkspace.Upload(gpuJob.Context, gpuIndices, gpuIndices.Length);
                    var groupSumWorkspace = gpuContext.GetOrCreateAverageEdgeGroupSumWorkspace();
                    groupSumWorkspace.EnsureCapacity(gpuJob.Device, groupCount);
                    var groupCountWorkspace = gpuContext.GetOrCreateAverageEdgeGroupCountWorkspace();
                    groupCountWorkspace.EnsureCapacity(gpuJob.Device, groupCount);
                    var reducedPairWorkspace = gpuContext.GetOrCreateAverageEdgeReducedPairWorkspace();
                    reducedPairWorkspace.EnsureCapacity(gpuJob.Device, 2);
                    var positionsView = positionWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Average edge position workspace missing shader resource view.");
                    var indicesView = indexWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Shared GPU index workspace missing shader resource view.");
                    var groupSumWriteView = groupSumWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Average edge sum workspace missing unordered access view.");
                    var groupSumReadView = groupSumWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Average edge sum workspace missing shader resource view.");
                    var groupCountWriteView = groupCountWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Average edge count workspace missing unordered access view.");
                    var groupCountReadView = groupCountWorkspace.ShaderResourceView
                        ?? throw new InvalidOperationException("Average edge count workspace missing shader resource view.");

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

                    var reducedPairView = reducedPairWorkspace.UnorderedAccessView
                        ?? throw new InvalidOperationException("Average edge reduce workspace missing unordered access view.");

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
                        reduceDispatch.SetUnorderedAccessView(0, reducedPairView);
                        reduceDispatch.Dispatch(1, 1, 1);
                    }

                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Dispatch, dispatchStart);
                    var readbackStart = GpuTelemetry.BeginStage();
                    var reducedPair = ReadBackUInts(gpuJob.Device, gpuJob.Context, reducedPairWorkspace.Buffer, 2, gpuJob.ResourcePool);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Readback, readbackStart);
                    GpuTelemetry.EndStage(ref operationTelemetry, GpuTelemetryStage.Total, totalStart);
                    GpuTelemetry.Log(logger, LogLevel.Debug, "gpu", "average edge length", operationTelemetry);
                    if (reducedPair.Length < 2 || reducedPair[1] == 0u)
                    {
                        return false;
                    }

                    computedAverage = BitConverter.UInt32BitsToSingle(reducedPair[0]) / reducedPair[1];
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

    private static int ComputeGpuAttributeBucketCount(int vertexCount)
    {
        if (vertexCount <= 0)
        {
            return 0;
        }

        var required = Math.Max(64, checked(vertexCount * 4));
        var bucketCount = 1;
        while (bucketCount < required && bucketCount <= int.MaxValue / 2)
        {
            bucketCount <<= 1;
        }

        return bucketCount < required ? required : bucketCount;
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

    private static byte[] CreateGpuAttributeBucketBuildShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAttributeBucketBuildShaderResourceName, "gpu attribute bucket build shader");

    private static byte[] CreateGpuAttributeProtectionShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAttributeProtectionShaderResourceName, "gpu attribute protection shader", entryPoint: "CSMain");

    private static byte[] CreateGpuAverageEdgeLengthShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAverageEdgeLengthShaderResourceName, "gpu average edge length shader");

    private static byte[] CreateGpuAverageEdgeLengthReduceShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuAverageEdgeLengthReduceShaderResourceName, "gpu average edge length reduce shader");

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuProtectedSeedConstants
    {
        public GpuProtectedSeedConstants(uint vertexCount, float thresholdSq, uint padding0, uint padding1)
        {
            VertexCount = vertexCount;
            ThresholdSq = thresholdSq;
            Padding0 = padding0;
            Padding1 = padding1;
        }

        public readonly uint VertexCount;
        public readonly float ThresholdSq;
        public readonly uint Padding0;
        public readonly uint Padding1;
    }

    [SuppressMessage("Major Code Smell", "S4487", Justification = "used for D3D11 constant buffer upload layout")]
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuProtectedExpandConstants
    {
        public GpuProtectedExpandConstants(uint vertexCount, uint triangleCount, float thresholdSq, uint padding0)
        {
            VertexCount = vertexCount;
            TriangleCount = triangleCount;
            ThresholdSq = thresholdSq;
            Padding0 = padding0;
        }

        public readonly uint VertexCount;
        public readonly uint TriangleCount;
        public readonly float ThresholdSq;
        public readonly uint Padding0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAttributeBucketBuildConstants
    {
        public GpuAttributeBucketBuildConstants(uint vertexCount, uint bucketMask, float positionScale, uint invalidIndex)
        {
            VertexCount = vertexCount;
            BucketMask = bucketMask;
            PositionScale = positionScale;
            InvalidIndex = invalidIndex;
        }

        public readonly uint VertexCount;
        public readonly uint BucketMask;
        public readonly float PositionScale;
        public readonly uint InvalidIndex;
    }

    [SuppressMessage("Major Code Smell", "S4487", Justification = "used for D3D11 constant buffer upload layout")]
    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAttributeProtectionConstants
    {
        public GpuAttributeProtectionConstants(
            uint vertexCount,
            uint bucketMask,
            uint uvChannelCount,
            uint flags,
            float uvThresholdSq,
            float boneThreshold,
            float normalThresholdCos,
            float positionScale,
            uint uvScalarMask,
            uint padding0,
            uint padding1,
            uint padding2)
        {
            VertexCount = vertexCount;
            BucketMask = bucketMask;
            UvChannelCount = uvChannelCount;
            Flags = flags;
            UvThresholdSq = uvThresholdSq;
            BoneThreshold = boneThreshold;
            NormalThresholdCos = normalThresholdCos;
            PositionScale = positionScale;
            UvScalarMask = uvScalarMask;
            Padding0 = padding0;
            Padding1 = padding1;
            Padding2 = padding2;
        }

        public readonly uint VertexCount;
        public readonly uint BucketMask;
        public readonly uint UvChannelCount;
        public readonly uint Flags;
        public readonly float UvThresholdSq;
        public readonly float BoneThreshold;
        public readonly float NormalThresholdCos;
        public readonly float PositionScale;
        public readonly uint UvScalarMask;
        public readonly uint Padding0;
        public readonly uint Padding1;
        public readonly uint Padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct GpuAverageEdgeLengthConstants
    {
        public GpuAverageEdgeLengthConstants(uint triangleCount, uint vertexCount, uint groupCount, uint padding)
        {
            TriangleCount = triangleCount;
            VertexCount = vertexCount;
            GroupCount = groupCount;
            Padding = padding;
        }

        public readonly uint TriangleCount;
        public readonly uint VertexCount;
        public readonly uint GroupCount;
        public readonly uint Padding;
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
