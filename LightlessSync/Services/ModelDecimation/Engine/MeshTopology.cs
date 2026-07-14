using System.Numerics;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal sealed class MeshTopology
{
    private readonly Dictionary<int, EdgeIncidence> _edgeIncidences = [];
    private readonly Dictionary<int, EdgeIncidence> _mergedEdges = [];
    private readonly Dictionary<(int SubMesh, TopologyTriangleKey Geometry), int> _mergedTriangles = [];

    private MeshTopology(
        MeshDecimationInput input,
        TopologyNode[] nodes,
        TopologyTriangle[] triangles,
        Vector3[]? currentUvEdgeLengths,
        int[] vertexNodes,
        int sourceTriangleCount,
        int activeTriangleCount,
        float scale,
        int nonManifoldEdges,
        bool[]? requiredVertices)
    {
        Input = input;
        Nodes = nodes;
        Triangles = triangles;
        CurrentUvEdgeLengths = currentUvEdgeLengths;
        VertexNodes = vertexNodes;
        SourceTriangleCount = sourceTriangleCount;
        ActiveTriangleCount = activeTriangleCount;
        Scale = scale;
        AreaEpsilon = MathF.Max(scale * scale * 1e-12f, 1e-16f);
        NonManifoldEdges = nonManifoldEdges;
        RequiredVertices = requiredVertices;
    }

    public TopologyNode[] Nodes { get; }
    public TopologyTriangle[] Triangles { get; }
    public Vector3[]? CurrentUvEdgeLengths { get; }
    public int[] VertexNodes { get; }
    public int SourceTriangleCount { get; }
    public int ActiveTriangleCount { get; set; }
    public float Scale { get; }
    public float AreaEpsilon { get; }
    public int LockedComponents { get; private set; }
    public int NonManifoldEdges { get; }
    public bool[]? RequiredVertices { get; }
    public TopologyComponent[] Components { get; private set; } = [];
    public MeshDecimationInput Input { get; }

    public static bool TryCreate(MeshDecimationInput input, out MeshTopology topology, out string? reason)
    {
        topology = null!;
        reason = null;

        if (!TryValidateInput(input, out reason))
        {
            return false;
        }

        var positions = input.Positions;
        var protectedVertices = input.ProtectedVertices;
        var nodeLookup = new Dictionary<PositionKey, int>(positions.Length);
        var nodeFirstWedges = new int[positions.Length];
        var nodeWedgeCounts = new int[positions.Length];
        var nextWedges = new int[positions.Length];
        var nodePositions = new Vector3[positions.Length];
        var vertexNodes = new int[positions.Length];
        var nodeCount = 0;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);

        for (var vertex = 0; vertex < positions.Length; vertex++)
        {
            var position = positions[vertex];
            if (!IsFinite(position))
            {
                reason = $"Vertex {vertex} has a non-finite position.";
                return false;
            }

            min = Vector3.Min(min, position);
            max = Vector3.Max(max, position);
            var key = new PositionKey(position.X, position.Y, position.Z);
            ref var node = ref CollectionsMarshal.GetValueRefOrAddDefault(nodeLookup, key, out var exists);
            if (!exists)
            {
                node = nodeCount++;
                nodeFirstWedges[node] = -1;
                nodePositions[node] = position;
            }

            nextWedges[vertex] = nodeFirstWedges[node];
            nodeFirstWedges[node] = vertex;
            nodeWedgeCounts[node]++;
            vertexNodes[vertex] = node;
        }

        var nodes = new TopologyNode[nodeCount];
        for (var node = 0; node < nodes.Length; node++)
        {
            var protectedNode = false;
            if (protectedVertices != null)
            {
                for (var render = nodeFirstWedges[node]; render >= 0; render = nextWedges[render])
                {
                    protectedNode |= protectedVertices[render];
                }
            }

            nodes[node] = new TopologyNode(node, nodePositions[node])
            {
                Protected = protectedNode,
                SourceLocked = protectedNode,
            };
        }

        var scale = (max - min).Length();
        if (!float.IsFinite(scale) || scale <= float.Epsilon)
        {
            scale = 1f;
        }

        var areaEpsilon = MathF.Max(scale * scale * 1e-12f, 1e-16f);
        var sourceTriangleCount = 0;
        foreach (var indices in input.SubMeshIndices)
        {
            sourceTriangleCount += indices.Length / 3;
        }
        var triangleArray = new TopologyTriangle[sourceTriangleCount];
        var currentUvEdgeLengths = input.TextureCoordinates == null ? null : new Vector3[sourceTriangleCount];
        var nodeTriangleCounts = new int[nodes.Length];
        var triangleId = 0;
        for (var subMesh = 0; subMesh < input.SubMeshIndices.Length; subMesh++)
        {
            var indices = input.SubMeshIndices[subMesh];
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var render0 = indices[offset];
                var render1 = indices[offset + 1];
                var render2 = indices[offset + 2];
                var node0 = vertexNodes[render0];
                var node1 = vertexNodes[render1];
                var node2 = vertexNodes[render2];
                var triangle = new TopologyTriangle(
                    triangleId,
                    subMesh,
                    render0,
                    render1,
                    render2,
                    node0,
                    node1,
                    node2);

                if (node0 == node1 || node1 == node2 || node2 == node0
                    || !TryCalculateFace(nodes[node0].Position, nodes[node1].Position, nodes[node2].Position, areaEpsilon, out var normal, out var area))
                {
                    triangle.Active = false;
                }
                else
                {
                    triangle.ReferenceNormal = normal;
                    triangle.CurrentNormal = normal;
                    triangle.CurrentArea = area;
                    nodeTriangleCounts[node0]++;
                    nodeTriangleCounts[node1]++;
                    nodeTriangleCounts[node2]++;
                    if (input.TextureCoordinates != null)
                    {
                        var uv0 = input.TextureCoordinates[render0];
                        var uv1 = input.TextureCoordinates[render1];
                        var uv2 = input.TextureCoordinates[render2];
                        var uvArea = SignedUvArea(uv0, uv1, uv2);
                        triangle.ReferenceUvArea = uvArea;
                        triangle.CurrentUvArea = uvArea;
                        currentUvEdgeLengths![triangleId] = CalculateUvEdgeLengths(uv0, uv1, uv2);
                    }
                }

                triangleArray[triangleId++] = triangle;
            }
        }

        var activeTriangles = 0;
        var requiredVertices = protectedVertices == null ? null : new bool[positions.Length];
        for (var node = 0; node < nodes.Length; node++)
        {
            nodes[node].Triangles.EnsureCapacity(nodeTriangleCounts[node]);
        }

        foreach (ref readonly var triangle in triangleArray.AsSpan())
        {
            if (!triangle.Active)
            {
                continue;
            }

            activeTriangles++;
            nodes[triangle.Node0].Triangles.Add(triangle.Id);
            nodes[triangle.Node1].Triangles.Add(triangle.Id);
            nodes[triangle.Node2].Triangles.Add(triangle.Id);
            if (requiredVertices != null)
            {
                requiredVertices[triangle.Render0] = protectedVertices![triangle.Render0];
                requiredVertices[triangle.Render1] = protectedVertices[triangle.Render1];
                requiredVertices[triangle.Render2] = protectedVertices[triangle.Render2];
            }

            var p0 = nodes[triangle.Node0].Position;
            var plane = SymmetricQuadric.FromPlane(
                triangle.CurrentNormal,
                -Vector3.Dot(triangle.CurrentNormal, p0),
                triangle.CurrentArea);
            AddQuadric(nodes[triangle.Node0], plane, triangle.CurrentArea / 3f);
            AddQuadric(nodes[triangle.Node1], plane, triangle.CurrentArea / 3f);
            AddQuadric(nodes[triangle.Node2], plane, triangle.CurrentArea / 3f);
        }

        if (protectedVertices != null && HasDenseProtection(protectedVertices))
        {
            ReserveSharpFeatureSources(nodes, triangleArray, nodeFirstWedges, nextWedges);
        }

        BuildInitialMetadata(
            nodes,
            triangleArray,
            nodeTriangleCounts,
            nodeWedgeCounts,
            input.SubMeshIndices.Length,
            scale,
            out var nonManifoldEdges);

        topology = new MeshTopology(
            input,
            nodes,
            triangleArray,
            currentUvEdgeLengths,
            vertexNodes,
            sourceTriangleCount,
            activeTriangles,
            scale,
            nonManifoldEdges,
            requiredVertices);

        topology.Components = topology.BuildComponents(out var lockedComponents);
        topology.LockedComponents = lockedComponents;
        return true;
    }

    public int[][] BuildOutputIndices(out int triangleCount, out int vertexCount)
    {
        var indexCounts = new int[Input.SubMeshIndices.Length];
        var referencedVertices = new bool[Input.Positions.Length];
        triangleCount = 0;
        var referencedVertexCount = 0;

        foreach (ref readonly var triangle in Triangles.AsSpan())
        {
            if (!triangle.Active)
            {
                continue;
            }

            indexCounts[triangle.SubMesh] += 3;
            triangleCount++;
            CountVertex(triangle.Render0);
            CountVertex(triangle.Render1);
            CountVertex(triangle.Render2);
        }

        var output = Array.ConvertAll(indexCounts, static count => new int[count]);
        Array.Clear(indexCounts);
        foreach (ref readonly var triangle in Triangles.AsSpan())
        {
            if (!triangle.Active)
            {
                continue;
            }

            var offset = indexCounts[triangle.SubMesh];
            output[triangle.SubMesh][offset] = triangle.Render0;
            output[triangle.SubMesh][offset + 1] = triangle.Render1;
            output[triangle.SubMesh][offset + 2] = triangle.Render2;
            indexCounts[triangle.SubMesh] += 3;
        }

        vertexCount = referencedVertexCount;
        return output;

        void CountVertex(int render)
        {
            if (referencedVertices[render])
            {
                return;
            }

            referencedVertices[render] = true;
            referencedVertexCount++;
        }
    }

    public int CountEdgeTriangles(int left, int right)
        => Nodes[left].Edges.GetValueOrDefault(right).TriangleCount;

    public bool PreservesMergedTopology(
        int sourceId,
        int targetId,
        in WedgeMap wedgeMap,
        MeshDecimationOutputValidator.SourceSnapshot sourceSnapshot)
    {
        var source = Nodes[sourceId];
        var target = Nodes[targetId];
        var mergedEdges = _mergedEdges;
        var mergedTriangles = _mergedTriangles;
        mergedEdges.Clear();
        mergedTriangles.Clear();
        foreach (var triangleId in target.Triangles)
        {
            ref readonly var triangle = ref Triangles[triangleId];
            if (triangle.Active && !triangle.ContainsNode(sourceId))
            {
                triangle.AddOtherEdges(targetId, mergedEdges);
                AddMergedTriangle(triangle.SubMesh, triangle.Node0, triangle.Node1, triangle.Node2, mergedTriangles);
            }
        }

        foreach (var triangleId in source.Triangles)
        {
            ref readonly var triangle = ref Triangles[triangleId];
            if (triangle.Active && !triangle.ContainsNode(targetId))
            {
                triangle.AddOtherEdges(sourceId, wedgeMap, mergedEdges);
                AddMergedTriangle(
                    triangle.SubMesh,
                    triangle.Node0 == sourceId ? targetId : triangle.Node0,
                    triangle.Node1 == sourceId ? targetId : triangle.Node1,
                    triangle.Node2 == sourceId ? targetId : triangle.Node2,
                    mergedTriangles);
            }
        }

        foreach (var (neighborId, edge) in mergedEdges)
        {
            var edgeKey = new MeshDecimationOutputValidator.EdgeKey(targetId, neighborId);
            var edgeLimit = sourceSnapshot.EdgeLimits.GetValueOrDefault(
                edgeKey,
                sourceSnapshot.EdgeFallbackLimits[edgeKey.Low]);
            if (edge.IsNonManifold || edge.TriangleCount > edgeLimit)
            {
                return false;
            }
        }

        foreach (var ((subMesh, geometry), count) in mergedTriangles)
        {
            var component = sourceSnapshot.NodeComponents[geometry.Low];
            var layerLimit = sourceSnapshot.SubMeshLayerLimits.GetValueOrDefault((subMesh, component), 1);
            if (count > layerLimit)
            {
                return false;
            }
        }

        return true;
    }

    private static void AddMergedTriangle(
        int subMesh,
        int node0,
        int node1,
        int node2,
        Dictionary<(int SubMesh, TopologyTriangleKey Geometry), int> output)
    {
        var key = (subMesh, new TopologyTriangleKey(node0, node1, node2));
        ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(output, key, out _);
        count++;
    }

    public void RebuildMetadata(IEnumerable<int> nodeIds)
    {
        var edgeIncidences = _edgeIncidences;
        foreach (var nodeId in nodeIds)
        {
            var node = Nodes[nodeId];
            edgeIncidences.Clear();
            node.Edges.Clear();
            node.SubMeshes.Clear();
            node.ActiveWedges.Clear();
            node.IsBoundary = false;
            if (!node.Active)
            {
                continue;
            }

            foreach (var triangleId in node.Triangles)
            {
                ref readonly var triangle = ref Triangles[triangleId];
                if (!triangle.Active || !triangle.ContainsNode(nodeId))
                {
                    continue;
                }

                node.SubMeshes.Add(triangle.SubMesh);
                triangle.AddOtherEdges(nodeId, edgeIncidences);
                triangle.AddRendersForNode(nodeId, ref node.ActiveWedges);
            }

            foreach (var (neighbor, incidence) in edgeIncidences)
            {
                var edge = new TopologyEdge(incidence);
                node.Edges.Add(neighbor, edge);
                if (edge.HasBoundary)
                {
                    node.IsBoundary = true;
                }
            }
        }
    }

    public static bool TryCalculateFace(Vector3 p0, Vector3 p1, Vector3 p2, float areaEpsilon, out Vector3 normal, out float area)
    {
        var cross = Vector3.Cross(p1 - p0, p2 - p0);
        var twiceArea = cross.Length();
        if (!float.IsFinite(twiceArea) || twiceArea <= areaEpsilon)
        {
            normal = default;
            area = 0f;
            return false;
        }

        normal = cross / twiceArea;
        area = twiceArea * 0.5f;
        return true;
    }

    public static float AspectRatio(Vector3 p0, Vector3 p1, Vector3 p2, float area)
    {
        if (area <= float.Epsilon)
        {
            return float.PositiveInfinity;
        }

        var maxEdgeSquared = MathF.Max(
            Vector3.DistanceSquared(p0, p1),
            MathF.Max(Vector3.DistanceSquared(p1, p2), Vector3.DistanceSquared(p2, p0)));
        return maxEdgeSquared / (area * 2f);
    }

    public static float SignedUvArea(Vector2 p0, Vector2 p1, Vector2 p2)
        => ((p1.X - p0.X) * (p2.Y - p0.Y) - (p1.Y - p0.Y) * (p2.X - p0.X)) * 0.5f;

    public static Vector3 CalculateUvEdgeLengths(Vector2 p0, Vector2 p1, Vector2 p2)
        => new(Vector2.Distance(p0, p1), Vector2.Distance(p1, p2), Vector2.Distance(p2, p0));

    private static bool TryValidateInput(MeshDecimationInput input, out string? reason)
    {
        reason = null;
        var vertexCount = input.Positions.Length;
        if (vertexCount == 0)
        {
            reason = "Mesh does not contain vertices.";
            return false;
        }

        if (input.Normals != null && input.Normals.Length != vertexCount
            || input.TextureCoordinates != null && input.TextureCoordinates.Length != vertexCount
            || input.Skinning != null && input.Skinning.Length != vertexCount
            || input.ProtectedVertices != null && input.ProtectedVertices.Length != vertexCount)
        {
            reason = "Mesh vertex attribute counts do not match.";
            return false;
        }

        if (input.SubMeshIndices.Length == 0)
        {
            reason = "Mesh does not contain submeshes.";
            return false;
        }

        for (var subMesh = 0; subMesh < input.SubMeshIndices.Length; subMesh++)
        {
            var indices = input.SubMeshIndices[subMesh];
            if (indices.Length % 3 != 0)
            {
                reason = $"Submesh {subMesh} index count is not divisible by three.";
                return false;
            }

            foreach (var index in indices)
            {
                if ((uint)index >= (uint)vertexCount)
                {
                    reason = $"Submesh {subMesh} contains an out-of-range vertex index.";
                    return false;
                }
            }
        }

        return true;
    }

    private static void BuildInitialMetadata(
        TopologyNode[] nodes,
        TopologyTriangle[] triangles,
        int[] nodeTriangleCounts,
        int[] nodeWedgeCounts,
        int subMeshCount,
        float scale,
        out int nonManifoldEdges)
    {
        var edgeInfos = new Dictionary<int, EdgeInfo>();
        var edgeQuadrics = new List<EdgeQuadricSource>(nodes.Length);
        var nodeEdgeLengths = new double[nodes.Length];
        var nodeEdgeCounts = new int[nodes.Length];
        var totalEdgeLength = 0d;
        var measuredEdges = 0;
        nonManifoldEdges = 0;

        for (var nodeId = 0; nodeId < nodes.Length; nodeId++)
        {
            var node = nodes[nodeId];
            edgeInfos.Clear();
            node.SubMeshes.EnsureCapacity(Math.Min(nodeTriangleCounts[nodeId], subMeshCount));
            node.ActiveWedges.EnsureCapacity(nodeWedgeCounts[nodeId]);
            foreach (var triangleId in node.Triangles)
            {
                ref readonly var triangle = ref triangles[triangleId];
                if (!triangle.Active)
                {
                    continue;
                }

                node.SubMeshes.Add(triangle.SubMesh);
                AddInitialEdges(nodeId, triangle, edgeInfos);
                triangle.AddRendersForNode(nodeId, ref node.ActiveWedges);
            }

            node.Edges.EnsureCapacity(node.Edges.Count + edgeInfos.Count);
            foreach (var (neighborId, info) in edgeInfos)
            {
                var edge = new TopologyEdge(info.Incidence);
                node.Edges.Add(neighborId, edge);
                var neighbor = nodes[neighborId];
                neighbor.Edges.Add(nodeId, edge);
                node.IsBoundary |= edge.HasBoundary;
                neighbor.IsBoundary |= edge.HasBoundary;
                var edgeVector = neighbor.Position - node.Position;
                var edgeLength = edgeVector.Length();
                if (!float.IsFinite(edgeLength) || edgeLength <= float.Epsilon)
                {
                    node.LockCollapses();
                    neighbor.LockCollapses();
                    continue;
                }

                totalEdgeLength += edgeLength;
                measuredEdges++;
                nodeEdgeLengths[nodeId] += edgeLength;
                nodeEdgeLengths[neighborId] += edgeLength;
                nodeEdgeCounts[nodeId]++;
                nodeEdgeCounts[neighborId]++;
                if (edge.IsNonManifold)
                {
                    nonManifoldEdges++;
                    node.SourceLocked = true;
                    neighbor.SourceLocked = true;
                    continue;
                }

                var weight = edge.HasBoundary
                    ? MeshDecimationPolicy.BoundaryQuadricWeight
                    : info.MaterialBoundary
                        ? MeshDecimationPolicy.MaterialBoundaryQuadricWeight
                        : info.AttributeSeam && !edge.HasCoincidentLayers
                            ? MeshDecimationPolicy.AttributeSeamQuadricWeight
                            : 0d;
                if (weight <= 0d)
                {
                    continue;
                }

                edgeQuadrics.Add(new EdgeQuadricSource(
                    info.FirstOrdinal,
                    nodeId,
                    neighborId,
                    info.ReferenceNormal,
                    weight));
            }
        }

        edgeQuadrics.Sort(static (left, right) => left.Ordinal.CompareTo(right.Ordinal));
        foreach (var source in edgeQuadrics)
        {
            var left = nodes[source.Left];
            var right = nodes[source.Right];
            var edgeVector = right.Position - left.Position;
            var edgeLength = edgeVector.Length();
            var boundaryNormal = Vector3.Cross(edgeVector / edgeLength, source.ReferenceNormal);
            if (boundaryNormal.LengthSquared() <= float.Epsilon)
            {
                continue;
            }

            boundaryNormal = Vector3.Normalize(boundaryNormal);
            var edgeQuadric = SymmetricQuadric.FromPlane(
                boundaryNormal,
                -Vector3.Dot(boundaryNormal, left.Position),
                edgeLength * source.Weight);
            left.Quadric += edgeQuadric;
            right.Quadric += edgeQuadric;
        }

        var averageEdgeLength = measuredEdges == 0 ? scale : (float)(totalEdgeLength / measuredEdges);
        averageEdgeLength = MathF.Max(averageEdgeLength, scale * 1e-6f);
        for (var node = 0; node < nodes.Length; node++)
        {
            nodes[node].ReferenceEdgeLength = nodeEdgeCounts[node] == 0
                ? averageEdgeLength
                : (float)(nodeEdgeLengths[node] / nodeEdgeCounts[node]);
            var pointWeight = nodes[node].SurfaceArea * MeshDecimationPolicy.PointRegularizationWeight;
            if (pointWeight > 0d)
            {
                nodes[node].Quadric += SymmetricQuadric.FromPoint(nodes[node].Position, pointWeight);
            }
        }
    }

    private static void AddInitialEdges(
        int node,
        in TopologyTriangle triangle,
        Dictionary<int, EdgeInfo> output)
    {
        if (triangle.Node0 == node)
        {
            AddInitialEdge(node, triangle.Node1, triangle.Render0, triangle.Render1, triangle.Node2, 0, triangle, output);
            AddInitialEdge(node, triangle.Node2, triangle.Render0, triangle.Render2, triangle.Node1, 2, triangle, output);
            return;
        }
        if (triangle.Node1 == node)
        {
            AddInitialEdge(node, triangle.Node0, triangle.Render1, triangle.Render0, triangle.Node2, 0, triangle, output);
            AddInitialEdge(node, triangle.Node2, triangle.Render1, triangle.Render2, triangle.Node0, 1, triangle, output);
            return;
        }

        AddInitialEdge(node, triangle.Node0, triangle.Render2, triangle.Render0, triangle.Node1, 2, triangle, output);
        AddInitialEdge(node, triangle.Node1, triangle.Render2, triangle.Render1, triangle.Node0, 1, triangle, output);
    }

    private static void AddInitialEdge(
        int node,
        int neighbor,
        int render,
        int neighborRender,
        int oppositeNode,
        int edgeOrdinal,
        in TopologyTriangle triangle,
        Dictionary<int, EdgeInfo> output)
    {
        if (neighbor <= node)
        {
            return;
        }

        var ordinal = triangle.Id * 3 + edgeOrdinal;
        ref var info = ref CollectionsMarshal.GetValueRefOrAddDefault(output, neighbor, out var exists);
        if (!exists)
        {
            info = new EdgeInfo(
                render,
                neighborRender,
                oppositeNode,
                triangle.SubMesh,
                triangle.CurrentNormal,
                ordinal);
            return;
        }

        info.Add(
            render,
            neighborRender,
            oppositeNode,
            triangle.SubMesh,
            triangle.CurrentNormal,
            ordinal);
    }

    private static void ReserveSharpFeatureSources(
        TopologyNode[] nodes,
        TopologyTriangle[] triangles,
        int[] nodeFirstWedges,
        int[] nextWedges)
    {
        foreach (var node in nodes)
        {
            node.ReferenceNormalSimilarity = MeasureMinimumReferenceNormalSimilarity(
                node,
                triangles,
                nodeFirstWedges[node.Id],
                nextWedges);
            if (node.ReferenceNormalSimilarity < MeshDecimationPolicy.SharpReferenceNormalSimilarity)
            {
                node.SourceLocked = true;
            }
        }
    }

    private static float MeasureMinimumReferenceNormalSimilarity(
        TopologyNode node,
        TopologyTriangle[] triangles,
        int firstWedge,
        int[] nextWedges)
    {
        var minimumSimilarity = 1f;
        for (var wedge = firstWedge; wedge >= 0; wedge = nextWedges[wedge])
        {
            foreach (var leftId in node.Triangles)
            {
                ref readonly var left = ref triangles[leftId];
                if (left.GetRenderForNode(node.Id) != wedge)
                {
                    continue;
                }

                foreach (var rightId in node.Triangles)
                {
                    if (rightId <= leftId)
                    {
                        continue;
                    }

                    ref readonly var right = ref triangles[rightId];
                    if (right.GetRenderForNode(node.Id) != wedge)
                    {
                        continue;
                    }

                    var similarity = Vector3.Dot(left.ReferenceNormal, right.ReferenceNormal);
                    if (similarity < minimumSimilarity)
                    {
                        minimumSimilarity = similarity;
                    }
                }
            }
        }

        return minimumSimilarity;
    }

    private static bool HasDenseProtection(IReadOnlyList<bool> protectedVertices)
    {
        var protectedCount = 0;
        foreach (var protectedVertex in protectedVertices)
        {
            protectedCount += protectedVertex ? 1 : 0;
        }

        return protectedVertices.Count > 0
            && protectedCount / (float)protectedVertices.Count >= MeshDecimationPolicy.DenseProtectionRatio;
    }

    private static void AddQuadric(TopologyNode node, SymmetricQuadric quadric, float area)
    {
        node.Quadric += quadric;
        node.SurfaceArea += area;
    }

    private TopologyComponent[] BuildComponents(out int lockedCount)
    {
        var visited = new bool[Nodes.Length];
        var queue = new Queue<int>();
        var componentNodes = new List<int>();
        var components = new List<TopologyComponent>();
        lockedCount = 0;

        for (var start = 0; start < Nodes.Length; start++)
        {
            if (visited[start] || !Nodes[start].Active || Nodes[start].Triangles.Count == 0)
            {
                continue;
            }

            queue.Enqueue(start);
            visited[start] = true;
            componentNodes.Clear();
            var componentId = components.Count;
            var componentTriangleCount = 0;
            while (queue.TryDequeue(out var nodeId))
            {
                var node = Nodes[nodeId];
                node.ComponentId = componentId;
                componentNodes.Add(nodeId);
                // every triangle is registered on all three nodes; count it at node0
                foreach (var triangleId in node.Triangles)
                {
                    componentTriangleCount += Triangles[triangleId].Node0 == nodeId ? 1 : 0;
                }
                foreach (var neighbor in node.Edges.Keys)
                {
                    if (!visited[neighbor] && Nodes[neighbor].Active)
                    {
                        visited[neighbor] = true;
                        queue.Enqueue(neighbor);
                    }
                }
            }

            var locked = componentTriangleCount <= MeshDecimationPolicy.MinComponentTriangles;
            components.Add(new TopologyComponent(componentTriangleCount, locked));
            if (!locked)
            {
                continue;
            }

            lockedCount++;
            foreach (var nodeId in componentNodes)
            {
                Nodes[nodeId].LockCollapses();
            }
        }

        return components.ToArray();
    }

    private static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private readonly record struct PositionKey(float X, float Y, float Z);

    private struct EdgeInfo
    {
        private int _lowRender;
        private int _highRender;
        private int _subMesh;
        private EdgeIncidence _incidence;

        public EdgeInfo(
            int lowRender,
            int highRender,
            int oppositeNode,
            int subMesh,
            Vector3 referenceNormal,
            int ordinal)
        {
            _lowRender = lowRender;
            _highRender = highRender;
            _subMesh = subMesh;
            _incidence = EdgeIncidence.Create(lowRender, highRender, oppositeNode);
            ReferenceNormal = referenceNormal;
            FirstOrdinal = ordinal;
        }

        public EdgeIncidence Incidence => _incidence;
        public bool AttributeSeam { get; private set; }
        public bool MaterialBoundary { get; private set; }
        public Vector3 ReferenceNormal { get; private set; }
        public int FirstOrdinal { get; private set; }

        public void Add(
            int nextLowRender,
            int nextHighRender,
            int oppositeNode,
            int nextSubMesh,
            Vector3 referenceNormal,
            int ordinal)
        {
            _incidence.Add(nextLowRender, nextHighRender, oppositeNode);
            AttributeSeam |= nextLowRender != _lowRender || nextHighRender != _highRender;
            MaterialBoundary |= nextSubMesh != _subMesh;
            if (ordinal >= FirstOrdinal)
            {
                return;
            }

            _lowRender = nextLowRender;
            _highRender = nextHighRender;
            _subMesh = nextSubMesh;
            ReferenceNormal = referenceNormal;
            FirstOrdinal = ordinal;
        }
    }

    private readonly record struct EdgeQuadricSource(
        int Ordinal,
        int Left,
        int Right,
        Vector3 ReferenceNormal,
        double Weight);
}
