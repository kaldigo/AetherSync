using LightlessSync.LightlessConfiguration.Configurations;
using Microsoft.Extensions.Logging;
using Nano = Nanomesh;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using Vector2 = Nanomesh.Vector2F;
using Vector3 = Nanomesh.Vector3F;
using Vector3d = Nanomesh.Vector3;
using Vector4 = Nanomesh.Vector4F;
using BoneWeight = Nanomesh.BoneWeight;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const int LargeComponentTriangleThreshold = 20000;
    private const int LargeComponentVertexThreshold = 12000;
    private const int LargeComponentMaxRegionTriangles = 12000;
    private const int LargeComponentMaxPartitionDepth = 3;
    private const int LargeComponentMaxInitialRegionCount = 512;
    private const int LargeComponentMinNormalCutSupport = 2;
    private const int LargeComponentMinSeedRegionTriangles = 64;
    private const float LargeComponentMaxInitialRegionRatio = 0.05f;
    private const float LargeComponentMinSeedRegionRatio = 0.0025f;
    private const float LargeComponentNormalCutDegrees = 40f;

    private readonly record struct TriangleAdjacency(int NeighborTriangle, bool ConstraintCut, bool NormalCut);

    private sealed class TriangleRegionUnionFind
    {
        private readonly int[] _parents;
        private readonly byte[] _ranks;

        public TriangleRegionUnionFind(int count)
        {
            _parents = new int[count];
            _ranks = new byte[count];
            RegionCount = count;

            for (var i = 0; i < count; i++)
            {
                _parents[i] = i;
            }
        }

        public int RegionCount { get; private set; }

        public void Union(int left, int right)
        {
            var rootLeft = Find(left);
            var rootRight = Find(right);
            if (rootLeft == rootRight)
            {
                return;
            }

            var leftRank = _ranks[rootLeft];
            var rightRank = _ranks[rootRight];
            if (leftRank < rightRank)
            {
                _parents[rootLeft] = rootRight;
            }
            else if (leftRank > rightRank)
            {
                _parents[rootRight] = rootLeft;
            }
            else
            {
                _parents[rootRight] = rootLeft;
                _ranks[rootLeft]++;
            }

            RegionCount--;
        }

        public List<List<int>> BuildRegions()
        {
            var regionsByRoot = new Dictionary<int, List<int>>();
            for (var triangle = 0; triangle < _parents.Length; triangle++)
            {
                var root = Find(triangle);
                if (!regionsByRoot.TryGetValue(root, out var region))
                {
                    region = [];
                    regionsByRoot.Add(root, region);
                }

                region.Add(triangle);
            }

            return [.. regionsByRoot.Values];
        }

        private int Find(int value)
        {
            var parent = _parents[value];
            if (parent == value)
            {
                return value;
            }

            parent = Find(parent);
            _parents[value] = parent;
            return parent;
        }
    }

    private sealed class RegionDecimationResult(DecodedMeshData decimated, int[] indices, Nano.DecimationStats stats)
    {
        public DecodedMeshData Decimated { get; } = decimated;
        public int[] Indices { get; } = indices;
        public Nano.DecimationStats Stats { get; } = stats;
    }

    private static bool ShouldUseLargeComponentMode(DecodedMeshData componentDecoded, int[] componentIndices)
    {
        var componentTriangles = componentIndices.Length / 3;
        return componentTriangles >= LargeComponentTriangleThreshold
            && componentDecoded.Positions.Length >= LargeComponentVertexThreshold;
    }

    private static bool TryDecimateLargeComponent(
        in ComponentDecimationRequest request,
        out DecodedMeshData decimated,
        out int[] decimatedIndices,
        out Nano.DecimationStats decimatorStats,
        out string? reason)
    {
        decimated = default!;
        decimatedIndices = [];
        decimatorStats = default;
        reason = null;

        var componentDecoded = request.ComponentDecoded;
        var format = request.Format;
        var componentIndices = request.ComponentIndices;
        var componentPlanIndex = request.ComponentPlanIndex;
        var averageEdgeLength = request.PrecomputedAverageEdgeLength.GetValueOrDefault();
        var targetTriangles = request.TargetTriangles;
        var blendWeightEncoding = request.BlendWeightEncoding;
        var tuning = request.Tuning;
        var bodyCollision = request.BodyCollision;
        var bodyDistanceFieldCache = request.BodyDistanceFieldCache;
        var gpuContext = request.GpuContext;
        var attributeProtectedVertices = request.AttributeProtectedVertices;
        var logger = request.Logger;
        var modelHash = request.ModelHash;
        var meshIndex = request.MeshIndex;
        var subMeshIndex = request.SubMeshIndex;
        var componentIndex = request.ComponentIndex;
        var parallelExecutionContext = request.ParallelExecutionContext;
        var largeComponentDepth = request.LargeComponentDepth;
        var requestCopy = request;

        var bodyNearVertices = BuildLargeComponentBodyNearVertices(
            componentDecoded,
            componentPlanIndex,
            averageEdgeLength,
            tuning,
            bodyCollision,
            bodyDistanceFieldCache,
            gpuContext,
            logger,
            parallelExecutionContext);

        var regions = BuildLargeComponentRegions(
            componentDecoded,
            componentIndices,
            tuning,
            attributeProtectedVertices,
            bodyNearVertices);
        if (regions.Count <= 1)
        {
            reason = "Large component partition produced no usable split.";
            return false;
        }

        logger.LogInformation(
            "Large component mode hash {Hash} mesh {MeshIndex} submesh {SubMeshIndex} component {ComponentIndex}: triangles {TriangleCount}, vertices {VertexCount}, regions {RegionCount}",
            modelHash,
            meshIndex,
            subMeshIndex,
            componentIndex,
            componentIndices.Length / 3,
            componentDecoded.Positions.Length,
            regions.Count);

        var regionPlans = new List<DecimationComponentPlan>(regions.Count);
        for (var regionIndex = 0; regionIndex < regions.Count; regionIndex++)
        {
            var regionIndices = regions[regionIndex];
            var regionTriangles = regionIndices.Length / 3;
            if (regionTriangles <= 0)
            {
                continue;
            }

            regionPlans.Add(new DecimationComponentPlan(subMeshIndex, regionIndex, regionIndices, regionTriangles));
        }

        if (regionPlans.Count <= 1)
        {
            reason = "Large component partition collapsed to one region.";
            return false;
        }

        var regionTargets = AllocateGlobalComponentTargets(componentDecoded.Positions, regionPlans, targetTriangles, tuning.MinComponentTriangles);
        var regionResults = new RegionDecimationResult?[regionPlans.Count];
        var executeFailure = false;
        string? executeFailureReason = null;
        var executeFailureSync = new System.Threading.Lock();
        var canParallelizeRegions = regionPlans.Count > 1 && Environment.ProcessorCount > 1;

        bool TryExecuteRegion(int regionPlanIndex, out RegionDecimationResult? regionResult, out string? executeReason)
        {
            regionResult = null;
            executeReason = null;
            var regionPlan = regionPlans[regionPlanIndex];
            if (!TryBuildComponentDecoded(
                    componentDecoded,
                    format,
                    regionPlan.Indices,
                    out var regionDecoded,
                    out var regionLocalIndices,
                    out var regionGlobalVertexIndices,
                    out executeReason,
                    includeGlobalVertexIndices: true))
            {
                return false;
            }

            var regionProtectedVertices = MapProtectedVertices(attributeProtectedVertices, regionGlobalVertexIndices);
            var regionTargetTriangles = regionTargets[regionPlanIndex];
            if (regionTargetTriangles >= regionPlan.SourceTriangles)
            {
                regionResult = new RegionDecimationResult(regionDecoded, regionLocalIndices, default);
                return true;
            }

            var regionRequest = requestCopy with
            {
                ComponentDecoded = regionDecoded,
                ComponentIndices = regionLocalIndices,
                ComponentPlanIndex = componentPlanIndex,
                PrecomputedAverageEdgeLength = null,
                TargetTriangles = regionTargetTriangles,
                BodyDistanceFieldCache = null,
                GpuInputCache = null,
                AttributeProtectedVertices = regionProtectedVertices,
                LargeComponentDepth = largeComponentDepth + 1,
            };
            if (!TryDecimateComponent(
                    regionRequest,
                    out var regionDecimated,
                    out var regionDecimatedIndices,
                    out var regionStats,
                    out executeReason))
            {
                return false;
            }

            regionResult = new RegionDecimationResult(regionDecimated, regionDecimatedIndices, regionStats);
            return true;
        }

        if (canParallelizeRegions)
        {
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1),
            };

            Parallel.For(0, regionPlans.Count, parallelOptions, (regionPlanIndex, state) =>
            {
                lock (executeFailureSync)
                {
                    if (executeFailure)
                    {
                        state.Stop();
                        return;
                    }
                }

                if (!TryExecuteRegion(regionPlanIndex, out var regionResult, out var localReason))
                {
                    lock (executeFailureSync)
                    {
                        if (!executeFailure)
                        {
                            executeFailure = true;
                            executeFailureReason = localReason;
                        }
                    }

                    state.Stop();
                    return;
                }

                regionResults[regionPlanIndex] = regionResult;
            });

            if (executeFailure)
            {
                reason = executeFailureReason;
                return false;
            }
        }
        else
        {
            for (var regionPlanIndex = 0; regionPlanIndex < regionPlans.Count; regionPlanIndex++)
            {
                if (!TryExecuteRegion(regionPlanIndex, out var regionResult, out reason))
                {
                    return false;
                }

                regionResults[regionPlanIndex] = regionResult;
            }
        }

        var positions = new List<Vector3d>();
        var normals = format.HasNormals ? new List<Vector3>() : null;
        var tangents = format.HasTangent1 ? new List<Vector4>() : null;
        var tangents2 = format.HasTangent2 ? new List<Vector4>() : null;
        List<Vector4>[]? colorChannels = null;
        if (format.ColorChannelCount > 0)
        {
            colorChannels = new List<Vector4>[format.ColorChannelCount];
            for (var channel = 0; channel < format.ColorChannelCount; channel++)
            {
                colorChannels[channel] = new List<Vector4>();
            }
        }
        var boneWeights = format.HasSkinning ? new List<BoneWeight>() : null;
        var positionWs = format.HasPositionW ? new List<float>() : null;
        var normalWs = format.HasNormalW ? new List<float>() : null;
        List<Vector2>[]? uvChannels = null;
        if (format.UvChannelCount > 0)
        {
            uvChannels = new List<Vector2>[format.UvChannelCount];
            for (var channel = 0; channel < format.UvChannelCount; channel++)
            {
                uvChannels[channel] = new List<Vector2>();
            }
        }

        var outputIndices = new List<int>();
        var evaluatedEdges = 0;
        var collapsedEdges = 0;
        var rejectedBoneWeights = 0;
        var rejectedTopology = 0;
        var rejectedInversion = 0;
        var rejectedDegenerate = 0;
        var rejectedArea = 0;
        var rejectedFlip = 0;
        var rejectedBodyCollision = 0;

        for (var regionPlanIndex = 0; regionPlanIndex < regionResults.Length; regionPlanIndex++)
        {
            var regionResult = regionResults[regionPlanIndex];
            if (regionResult == null)
            {
                continue;
            }

            if (!AppendComponentData(
                    regionResult.Decimated,
                    regionResult.Indices,
                    positions,
                    normals,
                    tangents,
                    tangents2,
                    colorChannels,
                    boneWeights,
                    uvChannels,
                    positionWs,
                    normalWs,
                    outputIndices,
                    out reason))
            {
                return false;
            }

            var stats = regionResult.Stats;
            evaluatedEdges += stats.EvaluatedEdges;
            collapsedEdges += stats.CollapsedEdges;
            rejectedBoneWeights += stats.RejectedBoneWeights;
            rejectedTopology += stats.RejectedTopology;
            rejectedInversion += stats.RejectedInversion;
            rejectedDegenerate += stats.RejectedDegenerate;
            rejectedArea += stats.RejectedArea;
            rejectedFlip += stats.RejectedFlip;
            rejectedBodyCollision += stats.RejectedBodyCollision;
        }

        decimated = new DecodedMeshData(
            positions.ToArray(),
            normals?.ToArray(),
            tangents?.ToArray(),
            tangents2?.ToArray(),
            colorChannels?.Select(channel => channel.ToArray()).ToArray(),
            boneWeights?.ToArray(),
            uvChannels?.Select(channel => channel.ToArray()).ToArray(),
            positionWs?.ToArray(),
            normalWs?.ToArray(),
            blendWeightEncoding);
        decimatedIndices = outputIndices.ToArray();
        decimatorStats = new Nano.DecimationStats(
            evaluatedEdges,
            collapsedEdges,
            rejectedBoneWeights,
            rejectedTopology,
            rejectedInversion,
            rejectedDegenerate,
            rejectedArea,
            rejectedFlip,
            rejectedBodyCollision);
        return true;
    }

    private static bool[]? MapProtectedVertices(bool[]? sourceProtectedVertices, int[] regionGlobalVertexIndices)
    {
        if (sourceProtectedVertices == null || regionGlobalVertexIndices.Length == 0)
        {
            return null;
        }

        var mapped = new bool[regionGlobalVertexIndices.Length];
        var anyProtected = false;
        for (var i = 0; i < regionGlobalVertexIndices.Length; i++)
        {
            var sourceIndex = regionGlobalVertexIndices[i];
            if ((uint)sourceIndex >= (uint)sourceProtectedVertices.Length)
            {
                continue;
            }

            mapped[i] = sourceProtectedVertices[sourceIndex];
            anyProtected |= mapped[i];
        }

        return anyProtected ? mapped : null;
    }

    private static bool[]? BuildLargeComponentBodyNearVertices(
        DecodedMeshData componentDecoded,
        int componentPlanIndex,
        float averageEdgeLength,
        ModelDecimationAdvancedSettings tuning,
        BodyCollisionData? bodyCollision,
        MeshBodyDistanceFieldCache? bodyDistanceFieldCache,
        DecimationGpuContext? gpuContext,
        MsLogger logger,
        ParallelDecimationExecutionContext? parallelExecutionContext)
    {
        if (bodyCollision == null || averageEdgeLength <= 0f)
        {
            return null;
        }

        var threshold = ComputeBodyCollisionThreshold(averageEdgeLength, tuning, tuning.BodyCollisionDistanceFactor);
        var thresholdSq = threshold * threshold;
        var queryDistance = ComputeBodyProtectionDistanceQuery(threshold, tuning);
        if (queryDistance <= 0f)
        {
            return null;
        }

        float[]? bodyDistanceSq = null;
        if (bodyDistanceFieldCache != null)
        {
            bodyDistanceSq = bodyDistanceFieldCache.BuildComponentDistances(componentPlanIndex, componentDecoded.Positions, queryDistance);
        }

        if (bodyDistanceSq == null)
        {
            if (parallelExecutionContext == null || gpuContext == null)
            {
                bodyDistanceSq = bodyCollision.ComputeDistanceSq(componentDecoded.Positions, queryDistance, gpuContext, logger);
            }
            else
            {
                lock (parallelExecutionContext.GpuStepSync)
                {
                    bodyDistanceSq = bodyCollision.ComputeDistanceSq(componentDecoded.Positions, queryDistance, gpuContext, logger);
                }
            }
        }

        if (bodyDistanceSq == null)
        {
            return null;
        }

        var nearBodyVertices = new bool[componentDecoded.Positions.Length];
        var anyNear = false;
        for (var i = 0; i < bodyDistanceSq.Length && i < nearBodyVertices.Length; i++)
        {
            var isNear = !float.IsNaN(bodyDistanceSq[i]) && bodyDistanceSq[i] <= thresholdSq;
            nearBodyVertices[i] = isNear;
            anyNear |= isNear;
        }

        return anyNear ? nearBodyVertices : null;
    }

    private static List<int[]> BuildLargeComponentRegions(
        DecodedMeshData componentDecoded,
        int[] componentIndices,
        ModelDecimationAdvancedSettings tuning,
        bool[]? attributeProtectedVertices,
        bool[]? bodyNearVertices)
    {
        var triangleCount = componentIndices.Length / 3;
        if (triangleCount <= 1)
        {
            return [componentIndices];
        }

        var adjacency = new List<TriangleAdjacency>[triangleCount];
        var faceNormals = new Vector3d[triangleCount];
        var centroids = new Vector3d[triangleCount];
        var triangleProtected = new bool[triangleCount];
        var triangleNearBody = new bool[triangleCount];
        for (var triangleIndex = 0; triangleIndex < triangleCount; triangleIndex++)
        {
            adjacency[triangleIndex] = [];

            var baseIndex = triangleIndex * 3;
            var indexA = componentIndices[baseIndex];
            var indexB = componentIndices[baseIndex + 1];
            var indexC = componentIndices[baseIndex + 2];
            var positionA = componentDecoded.Positions[indexA];
            var positionB = componentDecoded.Positions[indexB];
            var positionC = componentDecoded.Positions[indexC];
            faceNormals[triangleIndex] = Vector3d.Cross(positionB - positionA, positionC - positionA);
            centroids[triangleIndex] = new Vector3d(
                (positionA.x + positionB.x + positionC.x) / 3d,
                (positionA.y + positionB.y + positionC.y) / 3d,
                (positionA.z + positionB.z + positionC.z) / 3d);
            triangleProtected[triangleIndex] =
                IsMarkedVertex(attributeProtectedVertices, indexA)
                || IsMarkedVertex(attributeProtectedVertices, indexB)
                || IsMarkedVertex(attributeProtectedVertices, indexC);
            triangleNearBody[triangleIndex] =
                IsMarkedVertex(bodyNearVertices, indexA)
                || IsMarkedVertex(bodyNearVertices, indexB)
                || IsMarkedVertex(bodyNearVertices, indexC);
        }

        var normalCutCos = Math.Cos(MathF.Min(tuning.NormalSimilarityThresholdDegrees, LargeComponentNormalCutDegrees) * MathF.PI / 180f);
        var edgeMap = new Dictionary<ulong, int>();
        for (var triangleIndex = 0; triangleIndex < triangleCount; triangleIndex++)
        {
            var baseIndex = triangleIndex * 3;
            AddTriangleEdge(triangleIndex, componentIndices[baseIndex], componentIndices[baseIndex + 1]);
            AddTriangleEdge(triangleIndex, componentIndices[baseIndex + 1], componentIndices[baseIndex + 2]);
            AddTriangleEdge(triangleIndex, componentIndices[baseIndex + 2], componentIndices[baseIndex]);
        }

        var supportedNormalCuts = BuildSupportedNormalCutEdges(adjacency);
        var strictSeedRegions = BuildSeedRegionUnionFind(adjacency, supportedNormalCuts, includeConstraintCuts: true);
        var relaxedSeedRegions = BuildSeedRegionUnionFind(adjacency, supportedNormalCuts, includeConstraintCuts: false);
        var useRelaxedSeedRegions = ShouldRelaxLargeComponentSeedRegions(triangleCount, strictSeedRegions.RegionCount);
        var includeConstraintCuts = !useRelaxedSeedRegions;
        var allowedNeighbors = BuildAllowedTriangleNeighbors(adjacency, supportedNormalCuts, includeConstraintCuts);
        var regions = (useRelaxedSeedRegions ? relaxedSeedRegions : strictSeedRegions).BuildRegions();
        MergeSmallSeedRegions(regions, adjacency, triangleCount);

        var finalRegions = new List<int[]>();
        foreach (var region in regions)
        {
            if (region.Count == 0)
            {
                continue;
            }

            SplitLargeTriangleRegion(
                region,
                allowedNeighbors,
                centroids,
                componentIndices,
                finalRegions,
                0);
        }

        return finalRegions;

        void AddTriangleEdge(int triangleIndex, int vertexA, int vertexB)
        {
            var edgeKey = BuildUndirectedPairKey(vertexA, vertexB);
            if (!edgeMap.TryGetValue(edgeKey, out var otherTriangle))
            {
                edgeMap[edgeKey] = triangleIndex;
                return;
            }

            var constraintCut = triangleProtected[triangleIndex] != triangleProtected[otherTriangle]
                || triangleNearBody[triangleIndex] != triangleNearBody[otherTriangle];
            var normalCut = Vector3d.Dot(faceNormals[triangleIndex].Normalized, faceNormals[otherTriangle].Normalized) < normalCutCos;
            adjacency[triangleIndex].Add(new TriangleAdjacency(otherTriangle, constraintCut, normalCut));
            adjacency[otherTriangle].Add(new TriangleAdjacency(triangleIndex, constraintCut, normalCut));
        }
    }

    private static bool ShouldRelaxLargeComponentSeedRegions(int triangleCount, int regionCount)
    {
        var maxRegionCount = Math.Max(LargeComponentMaxInitialRegionCount, (int)Math.Ceiling(triangleCount * LargeComponentMaxInitialRegionRatio));
        return regionCount > maxRegionCount;
    }

    private static TriangleRegionUnionFind BuildSeedRegionUnionFind(
        List<TriangleAdjacency>[] adjacency,
        HashSet<ulong> supportedNormalCuts,
        bool includeConstraintCuts)
    {
        var unionFind = new TriangleRegionUnionFind(adjacency.Length);
        for (var triangleIndex = 0; triangleIndex < adjacency.Length; triangleIndex++)
        {
            foreach (var adjacent in adjacency[triangleIndex])
            {
                if (triangleIndex >= adjacent.NeighborTriangle)
                {
                    continue;
                }

                if (ShouldBlockSeedEdge(triangleIndex, adjacent, supportedNormalCuts, includeConstraintCuts))
                {
                    continue;
                }

                unionFind.Union(triangleIndex, adjacent.NeighborTriangle);
            }
        }

        return unionFind;
    }

    private static HashSet<ulong> BuildSupportedNormalCutEdges(List<TriangleAdjacency>[] adjacency)
    {
        var normalCutCounts = new int[adjacency.Length];
        for (var triangleIndex = 0; triangleIndex < adjacency.Length; triangleIndex++)
        {
            foreach (var adjacent in adjacency[triangleIndex])
            {
                if (adjacent.NormalCut)
                {
                    normalCutCounts[triangleIndex]++;
                }
            }
        }

        var supportedCuts = new HashSet<ulong>();
        for (var triangleIndex = 0; triangleIndex < adjacency.Length; triangleIndex++)
        {
            foreach (var adjacent in adjacency[triangleIndex])
            {
                if (!adjacent.NormalCut || triangleIndex >= adjacent.NeighborTriangle)
                {
                    continue;
                }

                if (normalCutCounts[triangleIndex] >= LargeComponentMinNormalCutSupport
                    && normalCutCounts[adjacent.NeighborTriangle] >= LargeComponentMinNormalCutSupport)
                {
                    supportedCuts.Add(BuildUndirectedPairKey(triangleIndex, adjacent.NeighborTriangle));
                }
            }
        }

        return supportedCuts;
    }

    private static List<int>[] BuildAllowedTriangleNeighbors(
        List<TriangleAdjacency>[] adjacency,
        HashSet<ulong> supportedNormalCuts,
        bool includeConstraintCuts)
    {
        var allowedNeighbors = new List<int>[adjacency.Length];
        for (var triangleIndex = 0; triangleIndex < adjacency.Length; triangleIndex++)
        {
            allowedNeighbors[triangleIndex] = [];
            foreach (var adjacent in adjacency[triangleIndex])
            {
                if (ShouldBlockSeedEdge(triangleIndex, adjacent, supportedNormalCuts, includeConstraintCuts))
                {
                    continue;
                }

                allowedNeighbors[triangleIndex].Add(adjacent.NeighborTriangle);
            }
        }

        return allowedNeighbors;
    }

    private static bool ShouldBlockSeedEdge(
        int triangleIndex,
        TriangleAdjacency adjacent,
        HashSet<ulong> supportedNormalCuts,
        bool includeConstraintCuts)
    {
        if (includeConstraintCuts && adjacent.ConstraintCut)
        {
            return true;
        }

        if (!adjacent.NormalCut)
        {
            return false;
        }

        return supportedNormalCuts.Contains(BuildUndirectedPairKey(triangleIndex, adjacent.NeighborTriangle));
    }

    private static void MergeSmallSeedRegions(
        List<List<int>> regions,
        List<TriangleAdjacency>[] adjacency,
        int triangleCount)
    {
        if (regions.Count <= 1)
        {
            return;
        }

        var minRegionTriangles = Math.Max(LargeComponentMinSeedRegionTriangles, (int)Math.Ceiling(triangleCount * LargeComponentMinSeedRegionRatio));
        var regionByTriangle = new int[triangleCount];
        Array.Fill(regionByTriangle, -1);
        for (var regionIndex = 0; regionIndex < regions.Count; regionIndex++)
        {
            foreach (var triangle in regions[regionIndex])
            {
                regionByTriangle[triangle] = regionIndex;
            }
        }

        for (var regionIndex = 0; regionIndex < regions.Count; regionIndex++)
        {
            var region = regions[regionIndex];
            if (region.Count == 0 || region.Count >= minRegionTriangles)
            {
                continue;
            }

            var bestNeighbor = -1;
            var bestSharedEdgeCount = 0;
            foreach (var triangle in region)
            {
                foreach (var adjacent in adjacency[triangle])
                {
                    if (adjacent.ConstraintCut)
                    {
                        continue;
                    }

                    var neighborRegion = regionByTriangle[adjacent.NeighborTriangle];
                    if (neighborRegion < 0 || neighborRegion == regionIndex || regions[neighborRegion].Count == 0)
                    {
                        continue;
                    }

                    var sharedEdgeCount = 1;
                    for (var i = 0; i < adjacency[triangle].Count; i++)
                    {
                        if (regionByTriangle[adjacency[triangle][i].NeighborTriangle] == neighborRegion)
                        {
                            sharedEdgeCount++;
                        }
                    }

                    if (sharedEdgeCount > bestSharedEdgeCount
                        || (sharedEdgeCount == bestSharedEdgeCount
                            && bestNeighbor >= 0
                            && regions[neighborRegion].Count > regions[bestNeighbor].Count))
                    {
                        bestNeighbor = neighborRegion;
                        bestSharedEdgeCount = sharedEdgeCount;
                    }
                }
            }

            if (bestNeighbor < 0)
            {
                continue;
            }

            foreach (var triangle in region)
            {
                regionByTriangle[triangle] = bestNeighbor;
            }

            regions[bestNeighbor].AddRange(region);
            region.Clear();
        }
    }

    private static void SplitLargeTriangleRegion(
        List<int> regionTriangles,
        List<int>[] allowedNeighbors,
        Vector3d[] centroids,
        int[] componentIndices,
        List<int[]> outputRegions,
        int depth)
    {
        if (regionTriangles.Count <= LargeComponentMaxRegionTriangles || depth >= LargeComponentMaxPartitionDepth)
        {
            outputRegions.Add(BuildTriangleIndexSlice(regionTriangles, componentIndices));
            return;
        }

        var axis = SelectLongestCentroidAxis(regionTriangles, centroids);
        regionTriangles.Sort((left, right) => GetCentroidAxis(centroids[left], axis).CompareTo(GetCentroidAxis(centroids[right], axis)));
        var splitIndex = regionTriangles.Count / 2;
        if (splitIndex <= 0 || splitIndex >= regionTriangles.Count)
        {
            outputRegions.Add(BuildTriangleIndexSlice(regionTriangles, componentIndices));
            return;
        }

        var membership = new HashSet<int>();
        for (var triangleIndex = 0; triangleIndex < splitIndex; triangleIndex++)
        {
            membership.Add(regionTriangles[triangleIndex]);
        }

        var leftRegions = BuildRestrictedTriangleRegions(regionTriangles, membership, allowedNeighbors, true);
        var rightRegions = BuildRestrictedTriangleRegions(regionTriangles, membership, allowedNeighbors, false);
        if (leftRegions.Count == 0 || rightRegions.Count == 0)
        {
            outputRegions.Add(BuildTriangleIndexSlice(regionTriangles, componentIndices));
            return;
        }

        foreach (var leftRegion in leftRegions)
        {
            SplitLargeTriangleRegion(leftRegion, allowedNeighbors, centroids, componentIndices, outputRegions, depth + 1);
        }

        foreach (var rightRegion in rightRegions)
        {
            SplitLargeTriangleRegion(rightRegion, allowedNeighbors, centroids, componentIndices, outputRegions, depth + 1);
        }
    }

    private static List<List<int>> BuildRestrictedTriangleRegions(
        List<int> regionTriangles,
        HashSet<int> membership,
        List<int>[] allowedNeighbors,
        bool includeMarked)
    {
        var regionSet = new HashSet<int>(regionTriangles);
        var visited = new HashSet<int>();
        var output = new List<List<int>>();
        foreach (var triangle in regionTriangles)
        {
            if (visited.Contains(triangle) || membership.Contains(triangle) != includeMarked)
            {
                continue;
            }

            var queue = new Queue<int>();
            var region = new List<int>();
            queue.Enqueue(triangle);
            visited.Add(triangle);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                region.Add(current);
                foreach (var neighbor in allowedNeighbors[current])
                {
                    if (!regionSet.Contains(neighbor)
                        || visited.Contains(neighbor)
                        || membership.Contains(neighbor) != includeMarked)
                    {
                        continue;
                    }

                    visited.Add(neighbor);
                    queue.Enqueue(neighbor);
                }
            }

            if (region.Count > 0)
            {
                output.Add(region);
            }
        }

        return output;
    }

    private static int[] BuildTriangleIndexSlice(List<int> triangles, int[] componentIndices)
    {
        var slice = new int[triangles.Count * 3];
        var cursor = 0;
        foreach (var triangle in triangles)
        {
            Array.Copy(componentIndices, triangle * 3, slice, cursor, 3);
            cursor += 3;
        }

        return slice;
    }

    private static int SelectLongestCentroidAxis(List<int> triangles, Vector3d[] centroids)
    {
        var min = new Vector3d(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
        var max = new Vector3d(double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity);
        foreach (var triangle in triangles)
        {
            var centroid = centroids[triangle];
            min = new Vector3d(
                Math.Min(min.x, centroid.x),
                Math.Min(min.y, centroid.y),
                Math.Min(min.z, centroid.z));
            max = new Vector3d(
                Math.Max(max.x, centroid.x),
                Math.Max(max.y, centroid.y),
                Math.Max(max.z, centroid.z));
        }

        var extentX = max.x - min.x;
        var extentY = max.y - min.y;
        var extentZ = max.z - min.z;
        if (extentX >= extentY && extentX >= extentZ)
        {
            return 0;
        }

        return extentY >= extentZ ? 1 : 2;
    }

    private static double GetCentroidAxis(in Vector3d centroid, int axis)
    {
        return axis switch
        {
            0 => centroid.x,
            1 => centroid.y,
            _ => centroid.z,
        };
    }

    private static bool IsMarkedVertex(bool[]? marks, int index)
    {
        return marks != null && (uint)index < (uint)marks.Length && marks[index];
    }

    private static ulong BuildUndirectedPairKey(int left, int right)
    {
        var min = left < right ? (uint)left : (uint)right;
        var max = left < right ? (uint)right : (uint)left;
        return ((ulong)min << 32) | max;
    }
}
