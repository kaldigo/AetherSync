using LightlessSync.LightlessConfiguration.Configurations;
using Microsoft.Extensions.Logging;
using MsLogger = Microsoft.Extensions.Logging.ILogger;
using Vector3d = Nanomesh.Vector3;

namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private const int HardMaxDecimationComponentsPerSubMesh = 256;
    private const int PackedComponentSplitReserve = 32;
    private const float ReductionCapacityCoverageSlack = 1.15f;
    private const int MinimumActiveReductionCandidates = 4;
    private const float PackedComponentTargetSlack = 1.35f;
    private const int FragmentedSubMeshMinComponents = 12;
    private const int FragmentedSubMeshSmallComponentTriangleFloor = 64;
    private const int FragmentedSubMeshSmallComponentTriangleScale = 16;
    private const float FragmentedSubMeshSmallComponentRatioThreshold = 0.75f;
    private const float FragmentedSubMeshLargestComponentShareThreshold = 0.35f;

    private readonly record struct DecimationComponentPlan(
        int SubMeshIndex,
        int ComponentIndex,
        int[] Indices,
        int SourceTriangles);

    private readonly record struct ComponentPackingMetadata(
        int SourceTriangles,
        double CentroidX,
        double CentroidY,
        double CentroidZ,
        double MinX,
        double MinY,
        double MinZ,
        double MaxX,
        double MaxY,
        double MaxZ);

    private readonly record struct PositionEdgeKey(PositionKey A, PositionKey B);

    private readonly record struct ComponentReductionMetrics(
        float BoundaryRatio,
        float DuplicateRatio);

    private sealed class PreparedDecimationComponent(
        DecodedMeshData decoded,
        int[] localIndices,
        GpuComponentInputCache gpuInputCache,
        float averageEdgeLength)
    {
        public DecodedMeshData Decoded { get; } = decoded;
        public int[] LocalIndices { get; } = localIndices;
        public GpuComponentInputCache GpuInputCache { get; } = gpuInputCache;
        public float AverageEdgeLength { get; } = averageEdgeLength;
    }

    private sealed class MutablePackedComponentCluster(int componentIndex, in ComponentPackingMetadata metadata)
    {
        public List<int> ComponentIndices { get; } = [componentIndex];
        public int SourceTriangles { get; private set; } = metadata.SourceTriangles;
        public double CentroidX { get; private set; } = metadata.CentroidX;
        public double CentroidY { get; private set; } = metadata.CentroidY;
        public double CentroidZ { get; private set; } = metadata.CentroidZ;
        public double MinX { get; private set; } = metadata.MinX;
        public double MinY { get; private set; } = metadata.MinY;
        public double MinZ { get; private set; } = metadata.MinZ;
        public double MaxX { get; private set; } = metadata.MaxX;
        public double MaxY { get; private set; } = metadata.MaxY;
        public double MaxZ { get; private set; } = metadata.MaxZ;
        public bool Active { get; private set; } = true;
        public double BoundsDiagonalSq => ComputeBoundsDiagonalSq(MinX, MinY, MinZ, MaxX, MaxY, MaxZ);

        public void MergeFrom(MutablePackedComponentCluster other)
        {
            if (!other.Active || ReferenceEquals(this, other))
            {
                return;
            }

            var combinedTriangles = Math.Max(1, SourceTriangles + other.SourceTriangles);
            CentroidX = ((CentroidX * SourceTriangles) + (other.CentroidX * other.SourceTriangles)) / combinedTriangles;
            CentroidY = ((CentroidY * SourceTriangles) + (other.CentroidY * other.SourceTriangles)) / combinedTriangles;
            CentroidZ = ((CentroidZ * SourceTriangles) + (other.CentroidZ * other.SourceTriangles)) / combinedTriangles;
            MinX = Math.Min(MinX, other.MinX);
            MinY = Math.Min(MinY, other.MinY);
            MinZ = Math.Min(MinZ, other.MinZ);
            MaxX = Math.Max(MaxX, other.MaxX);
            MaxY = Math.Max(MaxY, other.MaxY);
            MaxZ = Math.Max(MaxZ, other.MaxZ);
            SourceTriangles += other.SourceTriangles;
            ComponentIndices.AddRange(other.ComponentIndices);
            other.Active = false;
            other.ComponentIndices.Clear();
        }
    }

    private static List<DecimationComponentPlan> BuildDecimationComponentPlans(
        DecodedMeshData decoded,
        VertexFormat format,
        int[][] subMeshIndices,
        ModelDecimationAdvancedSettings tuning,
        int minComponentTriangles,
        string modelHash,
        int meshIndex,
        MsLogger logger)
    {
        var plans = new List<DecimationComponentPlan>();
        for (var subMeshIndex = 0; subMeshIndex < subMeshIndices.Length; subMeshIndex++)
        {
            var indices = subMeshIndices[subMeshIndex];
            if (indices.Length == 0)
            {
                continue;
            }

            var rawComponents = BuildComponentsForSubMesh(indices);
            var components = rawComponents;
            var subMeshTriangles = indices.Length / 3;
            if (rawComponents.Count > HardMaxDecimationComponentsPerSubMesh)
            {
                components = PackDecimationComponents(
                    decoded,
                    format,
                    rawComponents,
                    tuning,
                    modelHash,
                    meshIndex,
                    subMeshIndex,
                    logger);

                if (components.Count > HardMaxDecimationComponentsPerSubMesh)
                {
                    logger.LogInformation(
                        "Component count {ComponentCount} exceeds hard limit {Limit} for hash {Hash} mesh {MeshIndex} submesh {SubMeshIndex}; using whole submesh decimation.",
                        rawComponents.Count,
                        HardMaxDecimationComponentsPerSubMesh,
                        modelHash,
                        meshIndex,
                        subMeshIndex);

                    if (subMeshTriangles > 0)
                    {
                        plans.Add(new DecimationComponentPlan(subMeshIndex, 0, indices, subMeshTriangles));
                    }

                    continue;
                }
            }
            else if (rawComponents.Count <= MaxDecimationComponentsPerSubMesh
                     && ShouldUseWholeSubMeshFragmentationDecimation(
                         rawComponents,
                         subMeshTriangles,
                         minComponentTriangles,
                         modelHash,
                         meshIndex,
                         subMeshIndex,
                         logger))
            {
                if (subMeshTriangles > 0)
                {
                    plans.Add(new DecimationComponentPlan(subMeshIndex, 0, indices, subMeshTriangles));
                }

                continue;
            }

            for (var componentIndex = 0; componentIndex < components.Count; componentIndex++)
            {
                var componentIndices = components[componentIndex];
                if (componentIndices.Length == 0)
                {
                    continue;
                }

                var componentTriangles = componentIndices.Length / 3;
                if (componentTriangles <= 0)
                {
                    continue;
                }

                plans.Add(new DecimationComponentPlan(subMeshIndex, componentIndex, componentIndices, componentTriangles));
            }
        }

        return plans;
    }

    private static bool TryPrepareEligibleDecimationComponents(
        DecodedMeshData decoded,
        VertexFormat format,
        IReadOnlyList<DecimationComponentPlan> componentPlans,
        IReadOnlyList<int> componentTargets,
        ModelDecimationAdvancedSettings tuning,
        MeshBodyDistanceFieldCache? bodyDistanceFieldCache,
        DecimationGpuContext? gpuContext,
        MsLogger logger,
        out PreparedDecimationComponent?[] preparedComponents,
        out string? reason)
    {
        preparedComponents = new PreparedDecimationComponent?[componentPlans.Count];
        reason = null;

        for (var planIndex = 0; planIndex < componentPlans.Count; planIndex++)
        {
            var plan = componentPlans[planIndex];
            if (plan.SourceTriangles <= 0
                || componentTargets[planIndex] >= plan.SourceTriangles)
            {
                continue;
            }

            if (!TryBuildComponentDecoded(
                    decoded,
                    format,
                    plan.Indices,
                    out var componentDecoded,
                    out var componentLocalIndices,
                    out var componentGlobalVertexIndices,
                    out reason,
                    includeGlobalVertexIndices: true))
            {
                return false;
            }

            var prepared = CreatePreparedDecimationComponent(
                componentDecoded,
                format,
                componentLocalIndices,
                gpuContext,
                logger);
            if (bodyDistanceFieldCache != null)
            {
                var baseQueryDistance = ComputeBaseBodyDistanceQuery(prepared.AverageEdgeLength, tuning);
                bodyDistanceFieldCache.RegisterComponent(planIndex, componentGlobalVertexIndices, baseQueryDistance);
            }

            preparedComponents[planIndex] = prepared;
        }

        return true;
    }

    private static PreparedDecimationComponent CreatePreparedDecimationComponent(
        DecodedMeshData componentDecoded,
        VertexFormat format,
        int[] componentLocalIndices,
        DecimationGpuContext? gpuContext,
        MsLogger logger)
    {
        var gpuInputCache = new GpuComponentInputCache(componentDecoded, format, componentLocalIndices);
        var averageEdgeLength = ComputeAverageEdgeLength(
            componentDecoded.Positions,
            componentLocalIndices,
            gpuContext,
            logger,
            gpuInputCache);

        return new PreparedDecimationComponent(
            componentDecoded,
            componentLocalIndices,
            gpuInputCache,
            averageEdgeLength);
    }

    private static bool ShouldUseWholeSubMeshFragmentationDecimation(
        List<int[]> components,
        int subMeshTriangles,
        int minComponentTriangles,
        string modelHash,
        int meshIndex,
        int subMeshIndex,
        MsLogger logger)
    {
        if (components.Count < FragmentedSubMeshMinComponents || subMeshTriangles <= 0)
        {
            return false;
        }

        var smallThreshold = Math.Max(
            FragmentedSubMeshSmallComponentTriangleFloor,
            minComponentTriangles * FragmentedSubMeshSmallComponentTriangleScale);
        var smallCount = 0;
        var largestComponentTriangles = 0;
        for (var i = 0; i < components.Count; i++)
        {
            var componentTriangles = components[i].Length / 3;
            if (componentTriangles <= 0)
            {
                continue;
            }

            if (componentTriangles <= smallThreshold)
            {
                smallCount++;
            }

            largestComponentTriangles = Math.Max(largestComponentTriangles, componentTriangles);
        }

        if (largestComponentTriangles <= 0)
        {
            return false;
        }

        var smallRatio = smallCount / (float)components.Count;
        var largestShare = largestComponentTriangles / (float)subMeshTriangles;
        if (smallRatio < FragmentedSubMeshSmallComponentRatioThreshold
            || largestShare > FragmentedSubMeshLargestComponentShareThreshold)
        {
            return false;
        }

        logger.LogInformation(
            "Submesh fragmentation favors whole submesh decimation for hash {Hash} mesh {MeshIndex} submesh {SubMeshIndex} (components {ComponentCount}, small {SmallCount}/{ComponentCountTotal}, smallThreshold {SmallThreshold}, largestShare {LargestShare:0.###}).",
            modelHash,
            meshIndex,
            subMeshIndex,
            components.Count,
            smallCount,
            components.Count,
            smallThreshold,
            largestShare);
        return true;
    }

    private static List<int[]> PackDecimationComponents(
        DecodedMeshData decoded,
        VertexFormat format,
        List<int[]> components,
        ModelDecimationAdvancedSettings tuning,
        string modelHash,
        int meshIndex,
        int subMeshIndex,
        MsLogger logger)
    {
        if (components.Count <= HardMaxDecimationComponentsPerSubMesh)
        {
            return components;
        }

        var positionKeys = BuildPositionKeys(decoded.Positions);
        var componentMetadata = BuildComponentPackingMetadata(decoded.Positions, components);
        var componentAdjacency = BuildPackedComponentAdjacency(positionKeys, components);
        var initialPackedRegionLimit = Math.Max(
            MaxDecimationComponentsPerSubMesh,
            HardMaxDecimationComponentsPerSubMesh - PackedComponentSplitReserve);
        var clusters = PartitionPackedComponentClusters(componentAdjacency, componentMetadata, initialPackedRegionLimit);
        if (clusters.Count <= 0)
        {
            return components;
        }

        logger.LogInformation(
            "Packed over-limit components for hash {Hash} mesh {MeshIndex} submesh {SubMeshIndex}: rawComponents {RawComponentCount}, packedRegions {PackedRegionCount}, hardLimit {Limit}.",
            modelHash,
            meshIndex,
            subMeshIndex,
            components.Count,
            clusters.Count,
            HardMaxDecimationComponentsPerSubMesh);

        var packedComponents = new List<int[]>(clusters.Count);
        for (var clusterIndex = 0; clusterIndex < clusters.Count; clusterIndex++)
        {
            var cluster = clusters[clusterIndex];
            if (cluster.ComponentIndices.Count <= 0)
            {
                continue;
            }

            packedComponents.Add(BuildPackedComponentIndices(components, cluster.ComponentIndices));
        }

        if (packedComponents.Count <= 0)
        {
            return components;
        }

        var splitComponents = SplitOversizedPackedComponents(
            decoded,
            format,
            packedComponents,
            tuning,
            modelHash,
            meshIndex,
            subMeshIndex,
            logger);
        return splitComponents.Count > 0 ? splitComponents : packedComponents;
    }

    private static List<int[]> SplitOversizedPackedComponents(
        DecodedMeshData decoded,
        VertexFormat format,
        List<int[]> components,
        ModelDecimationAdvancedSettings tuning,
        string modelHash,
        int meshIndex,
        int subMeshIndex,
        MsLogger logger)
    {
        if (components.Count <= 0 || components.Count >= HardMaxDecimationComponentsPerSubMesh)
        {
            return components;
        }

        var remainingBudget = HardMaxDecimationComponentsPerSubMesh - components.Count;
        var output = new List<int[]>(components.Count);
        for (var componentIndex = 0; componentIndex < components.Count; componentIndex++)
        {
            var componentIndices = components[componentIndex];
            if (remainingBudget <= 0
                || componentIndices.Length == 0
                || componentIndices.Length / 3 < LargeComponentTriangleThreshold)
            {
                output.Add(componentIndices);
                continue;
            }

            if (!TryBuildComponentDecoded(
                    decoded,
                    format,
                    componentIndices,
                    out var componentDecoded,
                    out var componentLocalIndices,
                    out var componentGlobalVertexIndices,
                    out _,
                    includeGlobalVertexIndices: true)
                || !ShouldUseLargeComponentMode(componentDecoded, componentLocalIndices))
            {
                output.Add(componentIndices);
                continue;
            }

            var splitRegions = BuildLargeComponentRegions(
                componentDecoded,
                componentLocalIndices,
                tuning,
                null,
                null);
            if (splitRegions.Count <= 1)
            {
                output.Add(componentIndices);
                continue;
            }

            var allowedRegionCount = Math.Min(splitRegions.Count, remainingBudget + 1);
            if (allowedRegionCount < 2)
            {
                output.Add(componentIndices);
                continue;
            }

            var plannedRegions = splitRegions;
            if (splitRegions.Count > allowedRegionCount)
            {
                var localPositionKeys = BuildPositionKeys(componentDecoded.Positions);
                var localMetadata = BuildComponentPackingMetadata(componentDecoded.Positions, splitRegions);
                var localAdjacency = BuildPackedComponentAdjacency(localPositionKeys, splitRegions);
                var localClusters = PartitionPackedComponentClusters(localAdjacency, localMetadata, allowedRegionCount);
                plannedRegions = new List<int[]>(localClusters.Count);
                for (var clusterIndex = 0; clusterIndex < localClusters.Count; clusterIndex++)
                {
                    var cluster = localClusters[clusterIndex];
                    if (cluster.ComponentIndices.Count <= 0)
                    {
                        continue;
                    }

                    plannedRegions.Add(BuildPackedComponentIndices(splitRegions, cluster.ComponentIndices));
                }
            }

            if (plannedRegions.Count <= 1)
            {
                output.Add(componentIndices);
                continue;
            }

            var mappedRegionCount = 0;
            for (var regionIndex = 0; regionIndex < plannedRegions.Count; regionIndex++)
            {
                if (!TryMapComponentLocalIndicesToSourceIndices(plannedRegions[regionIndex], componentGlobalVertexIndices, out var mappedIndices))
                {
                    continue;
                }

                output.Add(mappedIndices);
                mappedRegionCount++;
            }

            if (mappedRegionCount <= 1)
            {
                if (mappedRegionCount == 1)
                {
                    output.RemoveAt(output.Count - 1);
                }

                output.Add(componentIndices);
                continue;
            }

            remainingBudget -= mappedRegionCount - 1;
            logger.LogInformation(
                "Split oversized packed region for hash {Hash} mesh {MeshIndex} submesh {SubMeshIndex}: packedTriangles {TriangleCount}, packedVertices {VertexCount}, outputRegions {RegionCount}, remainingPlannerBudget {RemainingBudget}.",
                modelHash,
                meshIndex,
                subMeshIndex,
                componentIndices.Length / 3,
                componentDecoded.Positions.Length,
                mappedRegionCount,
                remainingBudget);
        }

        return output.Count > 0 ? output : components;
    }

    private static bool TryMapComponentLocalIndicesToSourceIndices(
        int[] localIndices,
        int[] componentGlobalVertexIndices,
        out int[] mappedIndices)
    {
        mappedIndices = [];
        if (localIndices.Length == 0)
        {
            return false;
        }

        mappedIndices = new int[localIndices.Length];
        for (var index = 0; index < localIndices.Length; index++)
        {
            var localIndex = localIndices[index];
            if ((uint)localIndex >= (uint)componentGlobalVertexIndices.Length)
            {
                mappedIndices = [];
                return false;
            }

            mappedIndices[index] = componentGlobalVertexIndices[localIndex];
        }

        return true;
    }

    private static PositionKey[] BuildPositionKeys(Vector3d[] positions)
    {
        var keys = new PositionKey[positions.Length];
        for (var i = 0; i < positions.Length; i++)
        {
            keys[i] = CreatePositionKey(positions[i]);
        }

        return keys;
    }

    private static ComponentPackingMetadata[] BuildComponentPackingMetadata(Vector3d[] positions, List<int[]> components)
    {
        var metadata = new ComponentPackingMetadata[components.Count];
        for (var componentIndex = 0; componentIndex < components.Count; componentIndex++)
        {
            var componentIndices = components[componentIndex];
            var triangleCount = componentIndices.Length / 3;
            if (triangleCount <= 0)
            {
                continue;
            }

            double sumX = 0d;
            double sumY = 0d;
            double sumZ = 0d;
            var minX = double.PositiveInfinity;
            var minY = double.PositiveInfinity;
            var minZ = double.PositiveInfinity;
            var maxX = double.NegativeInfinity;
            var maxY = double.NegativeInfinity;
            var maxZ = double.NegativeInfinity;
            var sampledVertices = 0;
            for (var index = 0; index < componentIndices.Length; index++)
            {
                var vertexIndex = componentIndices[index];
                if ((uint)vertexIndex >= (uint)positions.Length)
                {
                    continue;
                }

                var position = positions[vertexIndex];
                sumX += position.x;
                sumY += position.y;
                sumZ += position.z;
                minX = Math.Min(minX, position.x);
                minY = Math.Min(minY, position.y);
                minZ = Math.Min(minZ, position.z);
                maxX = Math.Max(maxX, position.x);
                maxY = Math.Max(maxY, position.y);
                maxZ = Math.Max(maxZ, position.z);
                sampledVertices++;
            }

            if (sampledVertices <= 0)
            {
                metadata[componentIndex] = new ComponentPackingMetadata(
                    triangleCount,
                    0d,
                    0d,
                    0d,
                    0d,
                    0d,
                    0d,
                    0d,
                    0d,
                    0d);
                continue;
            }

            metadata[componentIndex] = new ComponentPackingMetadata(
                triangleCount,
                sumX / sampledVertices,
                sumY / sampledVertices,
                sumZ / sampledVertices,
                minX,
                minY,
                minZ,
                maxX,
                maxY,
                maxZ);
        }

        return metadata;
    }

    private static Dictionary<int, int>[] BuildPackedComponentAdjacency(PositionKey[] positionKeys, List<int[]> components)
    {
        var adjacency = new Dictionary<int, int>[components.Count];
        for (var componentIndex = 0; componentIndex < adjacency.Length; componentIndex++)
        {
            adjacency[componentIndex] = [];
        }

        var edgeOwners = new Dictionary<PositionEdgeKey, List<int>>();
        for (var componentIndex = 0; componentIndex < components.Count; componentIndex++)
        {
            var componentIndices = components[componentIndex];
            for (var triangleBase = 0; triangleBase + 2 < componentIndices.Length; triangleBase += 3)
            {
                AddComponentEdge(componentIndex, componentIndices[triangleBase], componentIndices[triangleBase + 1]);
                AddComponentEdge(componentIndex, componentIndices[triangleBase + 1], componentIndices[triangleBase + 2]);
                AddComponentEdge(componentIndex, componentIndices[triangleBase + 2], componentIndices[triangleBase]);
            }
        }

        return adjacency;

        void AddComponentEdge(int componentIndex, int leftVertex, int rightVertex)
        {
            if ((uint)leftVertex >= (uint)positionKeys.Length || (uint)rightVertex >= (uint)positionKeys.Length)
            {
                return;
            }

            var edgeKey = BuildPositionEdgeKey(positionKeys[leftVertex], positionKeys[rightVertex]);
            if (!edgeOwners.TryGetValue(edgeKey, out var owners))
            {
                edgeOwners.Add(edgeKey, [componentIndex]);
                return;
            }

            for (var ownerIndex = 0; ownerIndex < owners.Count; ownerIndex++)
            {
                var existingOwner = owners[ownerIndex];
                if (existingOwner == componentIndex)
                {
                    return;
                }

                IncrementAdjacencyWeight(adjacency[componentIndex], existingOwner, 1);
                IncrementAdjacencyWeight(adjacency[existingOwner], componentIndex, 1);
            }

            owners.Add(componentIndex);
        }
    }

    private static PositionEdgeKey BuildPositionEdgeKey(PositionKey left, PositionKey right)
    {
        return ComparePositionKeys(left, right) <= 0
            ? new PositionEdgeKey(left, right)
            : new PositionEdgeKey(right, left);
    }

    private static int ComparePositionKeys(PositionKey left, PositionKey right)
    {
        var compareX = left.X.CompareTo(right.X);
        if (compareX != 0)
        {
            return compareX;
        }

        var compareY = left.Y.CompareTo(right.Y);
        if (compareY != 0)
        {
            return compareY;
        }

        return left.Z.CompareTo(right.Z);
    }

    private static void IncrementAdjacencyWeight(Dictionary<int, int> adjacency, int neighborIndex, int weight)
    {
        if (!adjacency.TryGetValue(neighborIndex, out var currentWeight))
        {
            adjacency.Add(neighborIndex, weight);
            return;
        }

        adjacency[neighborIndex] = currentWeight + weight;
    }

    private static List<MutablePackedComponentCluster> PartitionPackedComponentClusters(
        Dictionary<int, int>[] adjacency,
        ComponentPackingMetadata[] metadata,
        int maxRegionCount)
    {
        if (metadata.Length <= maxRegionCount)
        {
            var passthrough = new List<MutablePackedComponentCluster>(metadata.Length);
            for (var componentIndex = 0; componentIndex < metadata.Length; componentIndex++)
            {
                passthrough.Add(new MutablePackedComponentCluster(componentIndex, metadata[componentIndex]));
            }

            return passthrough;
        }

        var clusters = new MutablePackedComponentCluster[metadata.Length];
        var totalTriangles = 0;
        for (var componentIndex = 0; componentIndex < metadata.Length; componentIndex++)
        {
            clusters[componentIndex] = new MutablePackedComponentCluster(componentIndex, metadata[componentIndex]);
            totalTriangles += Math.Max(1, metadata[componentIndex].SourceTriangles);
        }

        var activeCount = clusters.Length;
        var targetRegionTriangles = Math.Max(1d, totalTriangles / (double)maxRegionCount);
        var maxPreferredTriangles = Math.Max(targetRegionTriangles * PackedComponentTargetSlack, targetRegionTriangles + 128d);

        while (activeCount > maxRegionCount)
        {
            var sourceIndex = FindSmallestActivePackedCluster(clusters);
            if (sourceIndex < 0)
            {
                break;
            }

            var targetIndex = FindBestPackedClusterMergeTarget(sourceIndex, clusters, adjacency, maxPreferredTriangles);
            if (targetIndex < 0)
            {
                break;
            }

            MergePackedComponentClusters(sourceIndex, targetIndex, clusters, adjacency);
            activeCount--;
        }

        var output = new List<MutablePackedComponentCluster>(activeCount);
        for (var clusterIndex = 0; clusterIndex < clusters.Length; clusterIndex++)
        {
            if (clusters[clusterIndex].Active)
            {
                output.Add(clusters[clusterIndex]);
            }
        }

        return output;
    }

    private static int FindSmallestActivePackedCluster(MutablePackedComponentCluster[] clusters)
    {
        var bestIndex = -1;
        var bestTriangles = int.MaxValue;
        for (var clusterIndex = 0; clusterIndex < clusters.Length; clusterIndex++)
        {
            var cluster = clusters[clusterIndex];
            if (!cluster.Active)
            {
                continue;
            }

            if (cluster.SourceTriangles < bestTriangles)
            {
                bestTriangles = cluster.SourceTriangles;
                bestIndex = clusterIndex;
            }
        }

        return bestIndex;
    }

    private static int FindBestPackedClusterMergeTarget(
        int sourceIndex,
        MutablePackedComponentCluster[] clusters,
        Dictionary<int, int>[] adjacency,
        double maxPreferredTriangles)
    {
        var source = clusters[sourceIndex];
        var bestIndex = -1;
        var bestBoundaryAffinity = double.NegativeInfinity;
        var bestExpansionSq = double.PositiveInfinity;
        var bestNormalizedDistance = double.PositiveInfinity;
        var bestWeight = int.MinValue;
        var bestDistanceSq = double.PositiveInfinity;
        var bestCombinedTriangles = double.PositiveInfinity;
        var bestUnderBudget = false;

        foreach (var pair in adjacency[sourceIndex])
        {
            var candidateIndex = pair.Key;
            if ((uint)candidateIndex >= (uint)clusters.Length || candidateIndex == sourceIndex)
            {
                continue;
            }

            var candidate = clusters[candidateIndex];
            if (!candidate.Active)
            {
                continue;
            }

            var combinedTriangles = source.SourceTriangles + candidate.SourceTriangles;
            var underBudget = combinedTriangles <= maxPreferredTriangles;
            var distanceSq = ComputePackedClusterDistanceSq(source, candidate);
            var weight = pair.Value;
            var boundaryAffinity = ComputePackedClusterBoundaryAffinity(source, candidate, weight);
            var mergedBoundsDiagonalSq = ComputeMergedPackedClusterBoundsDiagonalSq(source, candidate);
            var expansionSq = ComputePackedClusterExpansionSq(source, candidate, mergedBoundsDiagonalSq);
            var normalizedDistance = ComputePackedClusterNormalizedDistance(distanceSq, mergedBoundsDiagonalSq);
            if (IsBetterPackedClusterCandidate(
                    underBudget,
                    boundaryAffinity,
                    expansionSq,
                    normalizedDistance,
                    weight,
                    distanceSq,
                    combinedTriangles,
                    bestUnderBudget,
                    bestBoundaryAffinity,
                    bestExpansionSq,
                    bestNormalizedDistance,
                    bestWeight,
                    bestDistanceSq,
                    bestCombinedTriangles))
            {
                bestIndex = candidateIndex;
                bestBoundaryAffinity = boundaryAffinity;
                bestExpansionSq = expansionSq;
                bestNormalizedDistance = normalizedDistance;
                bestWeight = weight;
                bestDistanceSq = distanceSq;
                bestCombinedTriangles = combinedTriangles;
                bestUnderBudget = underBudget;
            }
        }

        if (bestIndex >= 0)
        {
            return bestIndex;
        }

        for (var candidateIndex = 0; candidateIndex < clusters.Length; candidateIndex++)
        {
            if (candidateIndex == sourceIndex)
            {
                continue;
            }

            var candidate = clusters[candidateIndex];
            if (!candidate.Active)
            {
                continue;
            }

            var combinedTriangles = source.SourceTriangles + candidate.SourceTriangles;
            var underBudget = combinedTriangles <= maxPreferredTriangles;
            var distanceSq = ComputePackedClusterDistanceSq(source, candidate);
            var mergedBoundsDiagonalSq = ComputeMergedPackedClusterBoundsDiagonalSq(source, candidate);
            var expansionSq = ComputePackedClusterExpansionSq(source, candidate, mergedBoundsDiagonalSq);
            var normalizedDistance = ComputePackedClusterNormalizedDistance(distanceSq, mergedBoundsDiagonalSq);
            if (IsBetterPackedClusterCandidate(
                    underBudget,
                    0d,
                    expansionSq,
                    normalizedDistance,
                    0,
                    distanceSq,
                    combinedTriangles,
                    bestUnderBudget,
                    bestBoundaryAffinity,
                    bestExpansionSq,
                    bestNormalizedDistance,
                    bestWeight,
                    bestDistanceSq,
                    bestCombinedTriangles))
            {
                bestIndex = candidateIndex;
                bestBoundaryAffinity = 0d;
                bestExpansionSq = expansionSq;
                bestNormalizedDistance = normalizedDistance;
                bestWeight = 0;
                bestDistanceSq = distanceSq;
                bestCombinedTriangles = combinedTriangles;
                bestUnderBudget = underBudget;
            }
        }

        return bestIndex;
    }

    private static bool IsBetterPackedClusterCandidate(
        bool underBudget,
        double boundaryAffinity,
        double expansionSq,
        double normalizedDistance,
        int weight,
        double distanceSq,
        double combinedTriangles,
        bool bestUnderBudget,
        double bestBoundaryAffinity,
        double bestExpansionSq,
        double bestNormalizedDistance,
        int bestWeight,
        double bestDistanceSq,
        double bestCombinedTriangles)
    {
        if (underBudget != bestUnderBudget)
        {
            return underBudget;
        }

        if (!boundaryAffinity.Equals(bestBoundaryAffinity))
        {
            return boundaryAffinity > bestBoundaryAffinity;
        }

        if (!expansionSq.Equals(bestExpansionSq))
        {
            return expansionSq < bestExpansionSq;
        }

        if (!normalizedDistance.Equals(bestNormalizedDistance))
        {
            return normalizedDistance < bestNormalizedDistance;
        }

        if (weight != bestWeight)
        {
            return weight > bestWeight;
        }

        if (!distanceSq.Equals(bestDistanceSq))
        {
            return distanceSq < bestDistanceSq;
        }

        return combinedTriangles < bestCombinedTriangles;
    }

    private static double ComputePackedClusterDistanceSq(MutablePackedComponentCluster left, MutablePackedComponentCluster right)
    {
        var deltaX = left.CentroidX - right.CentroidX;
        var deltaY = left.CentroidY - right.CentroidY;
        var deltaZ = left.CentroidZ - right.CentroidZ;
        return (deltaX * deltaX) + (deltaY * deltaY) + (deltaZ * deltaZ);
    }

    private static double ComputePackedClusterBoundaryAffinity(
        MutablePackedComponentCluster left,
        MutablePackedComponentCluster right,
        int sharedBoundaryWeight)
    {
        if (sharedBoundaryWeight <= 0)
        {
            return 0d;
        }

        var normalizedTriangleCount = Math.Sqrt(Math.Max(1d, left.SourceTriangles) * Math.Max(1d, right.SourceTriangles));
        return sharedBoundaryWeight / normalizedTriangleCount;
    }

    private static double ComputeMergedPackedClusterBoundsDiagonalSq(
        MutablePackedComponentCluster left,
        MutablePackedComponentCluster right)
    {
        return ComputeBoundsDiagonalSq(
            Math.Min(left.MinX, right.MinX),
            Math.Min(left.MinY, right.MinY),
            Math.Min(left.MinZ, right.MinZ),
            Math.Max(left.MaxX, right.MaxX),
            Math.Max(left.MaxY, right.MaxY),
            Math.Max(left.MaxZ, right.MaxZ));
    }

    private static double ComputePackedClusterExpansionSq(
        MutablePackedComponentCluster left,
        MutablePackedComponentCluster right,
        double mergedBoundsDiagonalSq)
    {
        var currentBoundsDiagonalSq = Math.Max(left.BoundsDiagonalSq, right.BoundsDiagonalSq);
        return Math.Max(0d, mergedBoundsDiagonalSq - currentBoundsDiagonalSq);
    }

    private static double ComputePackedClusterNormalizedDistance(double distanceSq, double mergedBoundsDiagonalSq)
    {
        return distanceSq / Math.Max(1e-9d, mergedBoundsDiagonalSq);
    }

    private static double ComputeBoundsDiagonalSq(
        double minX,
        double minY,
        double minZ,
        double maxX,
        double maxY,
        double maxZ)
    {
        var deltaX = maxX - minX;
        var deltaY = maxY - minY;
        var deltaZ = maxZ - minZ;
        return (deltaX * deltaX) + (deltaY * deltaY) + (deltaZ * deltaZ);
    }

    private static void MergePackedComponentClusters(
        int sourceIndex,
        int targetIndex,
        MutablePackedComponentCluster[] clusters,
        Dictionary<int, int>[] adjacency)
    {
        var source = clusters[sourceIndex];
        var target = clusters[targetIndex];
        if (!source.Active || !target.Active || sourceIndex == targetIndex)
        {
            return;
        }

        var sourceAdjacency = adjacency[sourceIndex].ToArray();
        target.MergeFrom(source);

        foreach (var pair in sourceAdjacency)
        {
            var neighborIndex = pair.Key;
            if ((uint)neighborIndex >= (uint)clusters.Length
                || neighborIndex == targetIndex
                || !clusters[neighborIndex].Active)
            {
                continue;
            }

            IncrementAdjacencyWeight(adjacency[targetIndex], neighborIndex, pair.Value);
            IncrementAdjacencyWeight(adjacency[neighborIndex], targetIndex, pair.Value);
            adjacency[neighborIndex].Remove(sourceIndex);
        }

        adjacency[targetIndex].Remove(sourceIndex);
        adjacency[sourceIndex].Clear();
    }

    private static int[] BuildPackedComponentIndices(List<int[]> components, IEnumerable<int> componentIndices)
    {
        var totalIndexCount = 0;
        foreach (var componentIndex in componentIndices)
        {
            if ((uint)componentIndex >= (uint)components.Count)
            {
                continue;
            }

            totalIndexCount += components[componentIndex].Length;
        }

        var packed = new int[totalIndexCount];
        var cursor = 0;
        foreach (var componentIndex in componentIndices)
        {
            if ((uint)componentIndex >= (uint)components.Count)
            {
                continue;
            }

            var component = components[componentIndex];
            Array.Copy(component, 0, packed, cursor, component.Length);
            cursor += component.Length;
        }

        return packed;
    }

    private static int[] AllocateGlobalComponentTargets(
        Vector3d[] positions,
        IReadOnlyList<DecimationComponentPlan> componentPlans,
        int targetTriangles,
        int minComponentTriangles)
    {
        var count = componentPlans.Count;
        if (count == 0)
        {
            return [];
        }

        var sources = new int[count];
        var targets = new int[count];
        var floors = new int[count];
        var hardCapacities = new int[count];
        var softCapacities = new int[count];
        var softWeights = new float[count];
        var fallbackWeights = new float[count];
        var totalSourceTriangles = 0;
        var minTriangles = Math.Max(1, minComponentTriangles);
        var positionKeys = BuildPositionKeys(positions);
        for (var i = 0; i < count; i++)
        {
            var sourceTriangles = Math.Max(0, componentPlans[i].SourceTriangles);
            sources[i] = sourceTriangles;
            targets[i] = sourceTriangles;
            floors[i] = Math.Min(sourceTriangles, minTriangles);
            hardCapacities[i] = Math.Max(0, sourceTriangles - floors[i]);
            totalSourceTriangles += sourceTriangles;

            if (hardCapacities[i] <= 0)
            {
                continue;
            }

            var metrics = BuildComponentReductionMetrics(positionKeys, componentPlans[i].Indices);
            var reducibility = ComputeComponentReducibility(sourceTriangles, minTriangles, metrics);
            softCapacities[i] = Math.Min(hardCapacities[i], (int)MathF.Round(hardCapacities[i] * reducibility));
            if (softCapacities[i] > 0)
            {
                softWeights[i] = MathF.Sqrt(Math.Max(1, sourceTriangles)) * (0.35f + reducibility);
            }

            fallbackWeights[i] = MathF.Max(0.05f, reducibility) * MathF.Sqrt(Math.Max(1, sourceTriangles));
        }

        if (totalSourceTriangles <= 0)
        {
            return targets;
        }

        var clampedTarget = Math.Clamp(targetTriangles, 1, totalSourceTriangles);
        if (clampedTarget >= totalSourceTriangles)
        {
            return targets;
        }

        var reductions = new int[count];
        var requiredReduction = totalSourceTriangles - clampedTarget;
        var activeReductionMask = BuildActiveReductionMask(hardCapacities, fallbackWeights, requiredReduction);
        for (var i = 0; i < count; i++)
        {
            if (activeReductionMask[i])
            {
                continue;
            }

            softCapacities[i] = 0;
            softWeights[i] = 0f;
            fallbackWeights[i] = 0f;
        }

        var remainingReduction = requiredReduction;

        remainingReduction -= DistributeWeightedReductions(reductions, softCapacities, softWeights, remainingReduction);
        if (remainingReduction > 0)
        {
            var residualCapacities = new int[count];
            for (var i = 0; i < count; i++)
            {
                residualCapacities[i] = Math.Max(0, hardCapacities[i] - reductions[i]);
            }

            remainingReduction -= DistributeWeightedReductions(reductions, residualCapacities, fallbackWeights, remainingReduction);
            if (remainingReduction > 0)
            {
                RebalanceGlobalReductions(hardCapacities, fallbackWeights, reductions, remainingReduction);
            }
        }

        for (var i = 0; i < count; i++)
        {
            targets[i] = Math.Max(floors[i], sources[i] - reductions[i]);
        }

        return targets;
    }

    private static bool[] BuildActiveReductionMask(
        int[] hardCapacities,
        float[] fallbackWeights,
        int requestedReduction)
    {
        var active = new bool[hardCapacities.Length];
        if (requestedReduction <= 0)
        {
            return active;
        }

        var totalCapacity = 0;
        for (var i = 0; i < hardCapacities.Length; i++)
        {
            totalCapacity += Math.Max(0, hardCapacities[i]);
        }

        if (totalCapacity <= 0)
        {
            return active;
        }

        var order = Enumerable.Range(0, hardCapacities.Length)
            .Where(i => hardCapacities[i] > 0 && fallbackWeights[i] > 0f)
            .OrderByDescending(i => fallbackWeights[i] * MathF.Sqrt(Math.Max(1, hardCapacities[i])))
            .ThenByDescending(i => hardCapacities[i])
            .ToArray();
        if (order.Length <= 0)
        {
            return active;
        }

        var requiredCapacity = Math.Min(
            totalCapacity,
            (int)Math.Ceiling(requestedReduction * ReductionCapacityCoverageSlack));
        var minimumCandidateCount = Math.Min(order.Length, MinimumActiveReductionCandidates);
        var coveredCapacity = 0;
        var activeCount = 0;
        for (var orderIndex = 0; orderIndex < order.Length; orderIndex++)
        {
            var index = order[orderIndex];
            active[index] = true;
            coveredCapacity += hardCapacities[index];
            activeCount++;
            if (coveredCapacity >= requiredCapacity && activeCount >= minimumCandidateCount)
            {
                break;
            }
        }

        return active;
    }

    private static ComponentReductionMetrics BuildComponentReductionMetrics(PositionKey[] positionKeys, int[] indices)
    {
        var uniqueVertices = new HashSet<int>();
        var uniquePositions = new HashSet<PositionKey>();
        var edgeCounts = new Dictionary<PositionEdgeKey, int>();
        for (var index = 0; index < indices.Length; index++)
        {
            var vertexIndex = indices[index];
            if ((uint)vertexIndex >= (uint)positionKeys.Length)
            {
                continue;
            }

            uniqueVertices.Add(vertexIndex);
            uniquePositions.Add(positionKeys[vertexIndex]);
        }

        for (var triangleBase = 0; triangleBase + 2 < indices.Length; triangleBase += 3)
        {
            AddEdge(indices[triangleBase], indices[triangleBase + 1]);
            AddEdge(indices[triangleBase + 1], indices[triangleBase + 2]);
            AddEdge(indices[triangleBase + 2], indices[triangleBase]);
        }

        var boundaryEdges = 0;
        foreach (var count in edgeCounts.Values)
        {
            if (count == 1)
            {
                boundaryEdges++;
            }
        }

        var totalEdges = edgeCounts.Count;
        var boundaryRatio = totalEdges > 0
            ? boundaryEdges / (float)totalEdges
            : 0f;
        var duplicateRatio = uniqueVertices.Count > 0
            ? 1f - (uniquePositions.Count / (float)uniqueVertices.Count)
            : 0f;

        return new ComponentReductionMetrics(boundaryRatio, duplicateRatio);

        void AddEdge(int leftVertex, int rightVertex)
        {
            if ((uint)leftVertex >= (uint)positionKeys.Length || (uint)rightVertex >= (uint)positionKeys.Length)
            {
                return;
            }

            var edgeKey = BuildPositionEdgeKey(positionKeys[leftVertex], positionKeys[rightVertex]);
            if (!edgeCounts.TryGetValue(edgeKey, out var count))
            {
                edgeCounts.Add(edgeKey, 1);
                return;
            }

            edgeCounts[edgeKey] = count + 1;
        }
    }

    private static float ComputeComponentReducibility(
        int sourceTriangles,
        int minTriangles,
        in ComponentReductionMetrics metrics)
    {
        if (sourceTriangles <= minTriangles)
        {
            return 0f;
        }

        var sizeFactor = sourceTriangles <= minTriangles * 2
            ? 0.5f
            : 1f;
        var boundaryFactor = 1.15f - (metrics.BoundaryRatio * 0.85f);
        var duplicateFactor = 1.05f - (metrics.DuplicateRatio * 0.65f);
        return Math.Clamp(boundaryFactor * duplicateFactor * sizeFactor, 0f, 1f);
    }

    private static int DistributeWeightedReductions(
        int[] reductions,
        int[] capacities,
        float[] weights,
        int requestedReduction)
    {
        if (requestedReduction <= 0)
        {
            return 0;
        }

        var totalWeight = 0d;
        var totalCapacity = 0;
        for (var i = 0; i < capacities.Length; i++)
        {
            var capacity = Math.Max(0, capacities[i]);
            if (capacity <= 0)
            {
                continue;
            }

            totalCapacity += capacity;
            totalWeight += Math.Max(0.0001f, weights[i]);
        }

        if (totalCapacity <= 0 || totalWeight <= 0d)
        {
            return 0;
        }

        var reductionBudget = Math.Min(requestedReduction, totalCapacity);
        var allocated = 0;
        var fractionalRemainders = new double[capacities.Length];
        for (var i = 0; i < capacities.Length; i++)
        {
            var capacity = Math.Max(0, capacities[i]);
            if (capacity <= 0)
            {
                continue;
            }

            var exactShare = reductionBudget * (Math.Max(0.0001f, weights[i]) / totalWeight);
            var share = Math.Min(capacity, (int)Math.Floor(exactShare));
            reductions[i] += share;
            capacities[i] -= share;
            allocated += share;
            fractionalRemainders[i] = exactShare - share;
        }

        var leftovers = reductionBudget - allocated;
        if (leftovers <= 0)
        {
            return allocated;
        }

        var order = Enumerable.Range(0, capacities.Length)
            .OrderByDescending(i => fractionalRemainders[i])
            .ThenByDescending(i => weights[i])
            .ThenByDescending(i => capacities[i])
            .ToArray();
        while (leftovers > 0)
        {
            var changed = false;
            for (var orderIndex = 0; orderIndex < order.Length && leftovers > 0; orderIndex++)
            {
                var index = order[orderIndex];
                if (capacities[index] <= 0)
                {
                    continue;
                }

                reductions[index]++;
                capacities[index]--;
                leftovers--;
                changed = true;
            }

            if (!changed)
            {
                break;
            }
        }

        return reductionBudget - leftovers;
    }

    private static void RebalanceGlobalReductions(
        int[] hardCapacities,
        float[] fallbackWeights,
        int[] reductions,
        int remainingReduction)
    {
        if (remainingReduction <= 0)
        {
            return;
        }

        var residualCapacities = new int[hardCapacities.Length];
        for (var i = 0; i < hardCapacities.Length; i++)
        {
            residualCapacities[i] = Math.Max(0, hardCapacities[i] - reductions[i]);
        }

        var order = Enumerable.Range(0, residualCapacities.Length)
            .OrderByDescending(i => fallbackWeights[i])
            .ThenByDescending(i => residualCapacities[i])
            .ToArray();
        while (remainingReduction > 0)
        {
            var changed = false;
            for (var orderIndex = 0; orderIndex < order.Length && remainingReduction > 0; orderIndex++)
            {
                var index = order[orderIndex];
                if (residualCapacities[index] <= 0)
                {
                    continue;
                }

                reductions[index]++;
                residualCapacities[index]--;
                remainingReduction--;
                changed = true;
            }

            if (!changed)
            {
                break;
            }
        }
    }

    private static int CountTriangles(IReadOnlyList<int[]> subMeshIndices)
    {
        if (subMeshIndices.Count == 0)
        {
            return 0;
        }

        var total = 0;
        for (var i = 0; i < subMeshIndices.Count; i++)
        {
            var subMesh = subMeshIndices[i];
            if (subMesh == null)
            {
                continue;
            }

            total += subMesh.Length / 3;
        }

        return total;
    }
}