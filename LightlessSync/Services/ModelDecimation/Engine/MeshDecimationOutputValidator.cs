using System.Numerics;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal static class MeshDecimationOutputValidator
{
    public static bool TryValidate(MeshDecimationInput input, IReadOnlyList<int[]> output, out string? reason)
    {
        if (!MeshTopology.TryCreate(input, out var sourceTopology, out reason))
        {
            return false;
        }

        return TryValidate(input, output, sourceTopology, out reason);
    }

    private static bool TryValidate(
        MeshDecimationInput input,
        IReadOnlyList<int[]> output,
        MeshTopology sourceTopology,
        out string? reason)
    {
        if (output.Count != input.SubMeshIndices.Length)
        {
            reason = "Decimation changed the submesh count.";
            return false;
        }

        var vertexNodes = sourceTopology.VertexNodes;
        var sourceEdges = CountEdges(sourceTopology.Triangles);
        var nodeComponents = BuildNodeComponents(sourceTopology.Nodes.Length, sourceEdges.Keys);
        var (subMeshLayerLimits, componentLayerLimits) = BuildLayerLimits(sourceTopology.Triangles, nodeComponents);
        var outputEdges = new Dictionary<EdgeKey, int>();
        var outputTriangles = new Dictionary<SubMeshTriangleKey, int>();
        var requiredProtectedVertices = sourceTopology.RequiredProtectedVertices;
        var referencedVertices = requiredProtectedVertices != null ? new HashSet<int>() : null;

        for (var subMesh = 0; subMesh < output.Count; subMesh++)
        {
            var indices = output[subMesh];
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

                var node0 = vertexNodes[render0];
                var node1 = vertexNodes[render1];
                var node2 = vertexNodes[render2];
                if (node0 == node1 || node1 == node2 || node2 == node0
                    || !MeshTopology.TryCalculateFace(
                        input.Positions[render0],
                        input.Positions[render1],
                        input.Positions[render2],
                        sourceTopology.AreaEpsilon,
                        out _,
                        out _))
                {
                    reason = $"Output submesh {subMesh} contains degenerate geometry.";
                    return false;
                }

                var triangle = new SubMeshTriangleKey(subMesh, node0, node1, node2);
                var component = nodeComponents[triangle.Low];
                var layerLimit = subMeshLayerLimits.GetValueOrDefault((subMesh, component), 1);
                if (!IncrementWithinLimit(outputTriangles, triangle, layerLimit))
                {
                    reason = $"Output submesh {subMesh} introduced duplicate geometry.";
                    return false;
                }

                AddEdge(outputEdges, node0, node1);
                AddEdge(outputEdges, node1, node2);
                AddEdge(outputEdges, node2, node0);
                referencedVertices?.Add(render0);
                referencedVertices?.Add(render1);
                referencedVertices?.Add(render2);
            }
        }

        foreach (var (edge, count) in outputEdges)
        {
            sourceEdges.TryGetValue(edge, out var sourceCount);
            var layerLimit = componentLayerLimits.GetValueOrDefault(nodeComponents[edge.Low], 1);
            if (count > Math.Max(sourceCount, layerLimit * 2))
            {
                reason = "Decimation introduced a nonmanifold edge.";
                return false;
            }
        }

        if (requiredProtectedVertices != null)
        {
            for (var vertex = 0; vertex < requiredProtectedVertices.Length; vertex++)
            {
                if (requiredProtectedVertices[vertex]
                    && !referencedVertices!.Contains(vertex))
                {
                    reason = "Decimation removed a protected vertex.";
                    return false;
                }
            }
        }

        reason = null;
        return true;
    }

    private static Dictionary<EdgeKey, int> CountEdges(IEnumerable<TopologyTriangle> triangles)
    {
        var counts = new Dictionary<EdgeKey, int>();
        foreach (var triangle in triangles)
        {
            if (!triangle.Active)
            {
                continue;
            }

            AddEdge(counts, triangle.Node0, triangle.Node1);
            AddEdge(counts, triangle.Node1, triangle.Node2);
            AddEdge(counts, triangle.Node2, triangle.Node0);
        }

        return counts;
    }

    private static int[] BuildNodeComponents(int nodeCount, IEnumerable<EdgeKey> edges)
    {
        var parents = Enumerable.Range(0, nodeCount).ToArray();
        foreach (var edge in edges)
        {
            var left = Find(edge.Low);
            var right = Find(edge.High);
            if (left != right)
            {
                parents[right] = left;
            }
        }

        for (var node = 0; node < parents.Length; node++)
        {
            parents[node] = Find(node);
        }

        return parents;

        int Find(int node)
        {
            var root = node;
            while (parents[root] != root)
            {
                root = parents[root];
            }

            while (parents[node] != node)
            {
                var next = parents[node];
                parents[node] = root;
                node = next;
            }

            return root;
        }
    }

    private static (
        Dictionary<(int SubMesh, int Component), int> SubMeshes,
        Dictionary<int, int> Components) BuildLayerLimits(IEnumerable<TopologyTriangle> triangles, IReadOnlyList<int> nodeComponents)
    {
        var subMeshes = new Dictionary<(int, int), int>();
        var components = new Dictionary<int, int>();
        var subMeshTriangles = new Dictionary<SubMeshTriangleKey, int>();
        var componentTriangles = new Dictionary<(int Component, int Low, int Middle, int High), int>();
        foreach (var triangle in triangles)
        {
            if (!triangle.Active)
            {
                continue;
            }

            var triangleKey = new SubMeshTriangleKey(triangle.SubMesh, triangle.Node0, triangle.Node1, triangle.Node2);
            var subMeshTriangleCount = subMeshTriangles.GetValueOrDefault(triangleKey) + 1;
            subMeshTriangles[triangleKey] = subMeshTriangleCount;

            var component = nodeComponents[triangleKey.Low];
            var key = (triangle.SubMesh, component);
            subMeshes[key] = Math.Max(subMeshes.GetValueOrDefault(key, 1), subMeshTriangleCount);

            var componentTriangle = (component, triangleKey.Low, triangleKey.Middle, triangleKey.High);
            var componentCount = componentTriangles.GetValueOrDefault(componentTriangle) + 1;
            componentTriangles[componentTriangle] = componentCount;
            components[component] = Math.Max(components.GetValueOrDefault(component, 1), componentCount);
        }

        return (subMeshes, components);
    }

    private static void AddEdge(Dictionary<EdgeKey, int> counts, int left, int right)
    {
        var edge = new EdgeKey(left, right);
        counts.TryGetValue(edge, out var count);
        counts[edge] = count + 1;
    }

    private static bool IncrementWithinLimit<TKey>(
        Dictionary<TKey, int> output,
        TKey key,
        int limit)
        where TKey : notnull
    {
        output.TryGetValue(key, out var outputCount);
        output[key] = ++outputCount;
        return outputCount <= limit;
    }

    private readonly record struct EdgeKey
    {
        public EdgeKey(int left, int right)
        {
            Low = Math.Min(left, right);
            High = Math.Max(left, right);
        }

        public int Low { get; }
        public int High { get; }
    }

    private readonly record struct SubMeshTriangleKey
    {
        public SubMeshTriangleKey(int subMesh, int first, int second, int third)
        {
            Span<int> nodes = stackalloc[] { first, second, third };
            nodes.Sort();
            SubMesh = subMesh;
            Low = nodes[0];
            Middle = nodes[1];
            High = nodes[2];
        }

        public int SubMesh { get; }
        public int Low { get; }
        public int Middle { get; }
        public int High { get; }
    }
}
