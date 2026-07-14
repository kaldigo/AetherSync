using System.Numerics;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal static class MeshDecimationOutputValidator
{
    private static readonly IComparer<EdgeKey> EdgeOrder = Comparer<EdgeKey>.Create(static (left, right) => left.Compare(right));
    private static readonly IComparer<TopologyTriangleKey> TriangleOrder = Comparer<TopologyTriangleKey>.Create(static (left, right) => left.Compare(right));
    private static readonly IComparer<LayerTriangle> LayerOrder = Comparer<LayerTriangle>.Create(static (left, right) => left.Compare(right));

    public static bool TryValidate(MeshDecimationInput input, IReadOnlyList<int[]> output, out string? reason)
    {
        if (!MeshTopology.TryCreate(input, out var sourceTopology, out reason))
        {
            return false;
        }

        return TryValidate(input, output, CaptureSource(sourceTopology), out reason);
    }

    public static SourceSnapshot CaptureSource(MeshTopology sourceTopology)
    {
        var nodeComponents = new int[sourceTopology.Nodes.Length];
        for (var node = 0; node < nodeComponents.Length; node++)
        {
            nodeComponents[node] = sourceTopology.Nodes[node].ComponentId;
        }

        var (subMeshLayerLimits, componentLayerLimits) = BuildLayerLimits(
            sourceTopology.Triangles,
            nodeComponents,
            sourceTopology.ActiveTriangleCount);
        var edgeFallbackLimits = new int[nodeComponents.Length];
        for (var node = 0; node < edgeFallbackLimits.Length; node++)
        {
            edgeFallbackLimits[node] = componentLayerLimits.GetValueOrDefault(nodeComponents[node], 1) * 2;
        }

        var edgeLimits = CaptureExceptionalEdgeCounts(sourceTopology.Nodes, edgeFallbackLimits);

        return new SourceSnapshot(
            sourceTopology.VertexNodes,
            edgeLimits,
            edgeFallbackLimits,
            nodeComponents,
            subMeshLayerLimits,
            sourceTopology.RequiredVertices,
            sourceTopology.AreaEpsilon);
    }

    public static bool TryValidate(
        MeshDecimationInput input,
        IReadOnlyList<int[]> output,
        SourceSnapshot source,
        out string? reason)
    {
        if (output.Count != input.SubMeshIndices.Length)
        {
            reason = "Decimation changed the submesh count.";
            return false;
        }

        var outputTriangleCount = 0;
        var maximumSubMeshTriangles = 0;
        foreach (var indices in output)
        {
            var triangleCount = indices.Length / 3;
            outputTriangleCount += triangleCount;
            maximumSubMeshTriangles = Math.Max(maximumSubMeshTriangles, triangleCount);
        }

        var outputEdges = new EdgeKey[outputTriangleCount * 3];
        var outputTriangles = new TopologyTriangleKey[maximumSubMeshTriangles];
        var edgeCount = 0;
        var requiredVertices = source.RequiredVertices;
        var referencedVertices = requiredVertices != null
            ? new bool[input.Positions.Length]
            : null;

        for (var subMesh = 0; subMesh < output.Count; subMesh++)
        {
            var indices = output[subMesh];
            var triangleCount = 0;
            if (indices.Length % 3 != 0)
            {
                reason = $"Output submesh {subMesh} is not triangulated.";
                return false;
            }

            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var render0 = indices[offset];
                var render1 = indices[offset + 1];
                var render2 = indices[offset + 2];
                if ((uint)render0 >= input.Positions.Length
                    || (uint)render1 >= input.Positions.Length
                    || (uint)render2 >= input.Positions.Length)
                {
                    reason = $"Output submesh {subMesh} contains an invalid vertex index.";
                    return false;
                }

                var node0 = source.VertexNodes[render0];
                var node1 = source.VertexNodes[render1];
                var node2 = source.VertexNodes[render2];
                if (node0 == node1 || node1 == node2 || node2 == node0
                    || !MeshTopology.TryCalculateFace(
                        input.Positions[render0],
                        input.Positions[render1],
                        input.Positions[render2],
                        source.AreaEpsilon,
                        out _,
                        out _))
                {
                    reason = $"Output submesh {subMesh} contains degenerate geometry.";
                    return false;
                }

                outputTriangles[triangleCount++] = new TopologyTriangleKey(node0, node1, node2);
                outputEdges[edgeCount++] = new EdgeKey(node0, node1);
                outputEdges[edgeCount++] = new EdgeKey(node1, node2);
                outputEdges[edgeCount++] = new EdgeKey(node2, node0);
                if (referencedVertices != null)
                {
                    referencedVertices[render0] = true;
                    referencedVertices[render1] = true;
                    referencedVertices[render2] = true;
                }
            }

            Array.Sort(outputTriangles, 0, triangleCount, TriangleOrder);
            for (var index = 0; index < triangleCount;)
            {
                var triangle = outputTriangles[index];
                var count = 0;
                do
                {
                    count++;
                    index++;
                } while (index < triangleCount && outputTriangles[index] == triangle);

                var component = source.NodeComponents[triangle.Low];
                var layerLimit = source.SubMeshLayerLimits.GetValueOrDefault((subMesh, component), 1);
                if (count > layerLimit)
                {
                    reason = $"Output submesh {subMesh} introduced duplicate geometry.";
                    return false;
                }
            }
        }

        Array.Sort(outputEdges, 0, edgeCount, EdgeOrder);
        for (var index = 0; index < edgeCount;)
        {
            var edge = outputEdges[index];
            var count = 0;
            do
            {
                count++;
                index++;
            } while (index < edgeCount && outputEdges[index] == edge);

            if (count > source.EdgeLimits.GetValueOrDefault(edge, source.EdgeFallbackLimits[edge.Low]))
            {
                reason = "Decimation introduced a nonmanifold edge.";
                return false;
            }
        }

        if (requiredVertices != null)
        {
            for (var vertex = 0; vertex < requiredVertices.Length; vertex++)
            {
                if (requiredVertices[vertex]
                    && !referencedVertices![vertex])
                {
                    reason = "Decimation removed a required vertex.";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    internal sealed class SourceSnapshot(
        int[] vertexNodes,
        Dictionary<EdgeKey, int> edgeLimits,
        int[] edgeFallbackLimits,
        int[] nodeComponents,
        Dictionary<(int SubMesh, int Component), int> subMeshLayerLimits,
        bool[]? requiredVertices,
        float areaEpsilon)
    {
        public int[] VertexNodes { get; } = vertexNodes;
        public Dictionary<EdgeKey, int> EdgeLimits { get; } = edgeLimits;
        public int[] EdgeFallbackLimits { get; } = edgeFallbackLimits;
        public int[] NodeComponents { get; } = nodeComponents;
        public Dictionary<(int SubMesh, int Component), int> SubMeshLayerLimits { get; } = subMeshLayerLimits;
        public bool[]? RequiredVertices { get; } = requiredVertices;
        public float AreaEpsilon { get; } = areaEpsilon;
    }

    private static Dictionary<EdgeKey, int> CaptureExceptionalEdgeCounts(
        IReadOnlyList<TopologyNode> nodes,
        IReadOnlyList<int> fallbackLimits)
    {
        var counts = new Dictionary<EdgeKey, int>();
        for (var low = 0; low < nodes.Count; low++)
        {
            foreach (var (high, incidence) in nodes[low].Edges)
            {
                if (low < high && incidence.TriangleCount > fallbackLimits[low])
                {
                    counts.Add(new EdgeKey(low, high), incidence.TriangleCount);
                }
            }
        }

        return counts;
    }

    private static (
        Dictionary<(int SubMesh, int Component), int> SubMeshes,
        Dictionary<int, int> Components) BuildLayerLimits(
        TopologyTriangle[] triangles,
        IReadOnlyList<int> nodeComponents,
        int triangleCount)
    {
        var subMeshes = new Dictionary<(int, int), int>();
        var components = new Dictionary<int, int>();
        var layerTriangles = new LayerTriangle[triangleCount];
        var count = 0;
        foreach (ref readonly var triangle in triangles.AsSpan())
        {
            if (!triangle.Active)
            {
                continue;
            }

            layerTriangles[count++] = new LayerTriangle(
                nodeComponents[triangle.Node0],
                triangle.SubMesh,
                triangle.Node0,
                triangle.Node1,
                triangle.Node2);
        }

        Array.Sort(layerTriangles, 0, count, LayerOrder);
        for (var index = 0; index < count;)
        {
            var geometry = layerTriangles[index];
            var componentCount = 0;
            while (index < count && layerTriangles[index].HasSameGeometry(geometry))
            {
                var subMesh = layerTriangles[index].SubMesh;
                var subMeshCount = 0;
                while (index < count
                    && layerTriangles[index].HasSameGeometry(geometry)
                    && layerTriangles[index].SubMesh == subMesh)
                {
                    subMeshCount++;
                    index++;
                }

                componentCount += subMeshCount;
                var key = (subMesh, geometry.Component);
                subMeshes[key] = Math.Max(subMeshes.GetValueOrDefault(key, 1), subMeshCount);
            }

            components[geometry.Component] = Math.Max(
                components.GetValueOrDefault(geometry.Component, 1),
                componentCount);
        }

        return (subMeshes, components);
    }

    internal readonly record struct EdgeKey
    {
        public EdgeKey(int left, int right)
        {
            Low = Math.Min(left, right);
            High = Math.Max(left, right);
        }

        public int Low { get; }
        public int High { get; }

        public int Compare(EdgeKey other)
        {
            var comparison = Low.CompareTo(other.Low);
            return comparison != 0 ? comparison : High.CompareTo(other.High);
        }
    }

    private readonly record struct LayerTriangle
    {
        public LayerTriangle(int component, int subMesh, int first, int second, int third)
        {
            Component = component;
            SubMesh = subMesh;
            Geometry = new TopologyTriangleKey(first, second, third);
        }

        public int Component { get; }
        public int SubMesh { get; }
        public TopologyTriangleKey Geometry { get; }

        public bool HasSameGeometry(LayerTriangle other)
            => Component == other.Component
            && Geometry == other.Geometry;

        public int Compare(LayerTriangle other)
        {
            var comparison = Component.CompareTo(other.Component);
            if (comparison != 0)
            {
                return comparison;
            }

            comparison = Geometry.Compare(other.Geometry);
            return comparison != 0 ? comparison : SubMesh.CompareTo(other.SubMesh);
        }
    }
}
