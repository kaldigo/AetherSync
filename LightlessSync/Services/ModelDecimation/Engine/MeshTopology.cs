using System.Numerics;
using System.Runtime.InteropServices;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal sealed class MeshTopology
{
    private readonly MeshDecimationInput _input;

    private MeshTopology(
        MeshDecimationInput input,
        TopologyNode[] nodes,
        TopologyTriangle[] triangles,
        int[] vertexNodes,
        int sourceTriangleCount,
        int activeTriangleCount,
        float averageEdgeLength,
        float scale,
        int nonManifoldEdges,
        bool[]? requiredProtectedVertices)
    {
        _input = input;
        Nodes = nodes;
        Triangles = triangles;
        VertexNodes = vertexNodes;
        SourceTriangleCount = sourceTriangleCount;
        ActiveTriangleCount = activeTriangleCount;
        AverageEdgeLength = averageEdgeLength;
        Scale = scale;
        AreaEpsilon = MathF.Max(scale * scale * 1e-12f, 1e-16f);
        NonManifoldEdges = nonManifoldEdges;
        RequiredProtectedVertices = requiredProtectedVertices;
    }

    public TopologyNode[] Nodes { get; }
    public TopologyTriangle[] Triangles { get; }
    public int[] VertexNodes { get; }
    public int SourceTriangleCount { get; }
    public int ActiveTriangleCount { get; set; }
    public float AverageEdgeLength { get; }
    public float Scale { get; }
    public float AreaEpsilon { get; }
    public int LockedComponents { get; private set; }
    public int NonManifoldEdges { get; }
    public bool[]? RequiredProtectedVertices { get; }
    public TopologyComponent[] Components { get; private set; } = [];
    public MeshDecimationInput Input => _input;

    public static bool TryCreate(MeshDecimationInput input, out MeshTopology topology, out string? reason)
    {
        topology = null!;
        reason = null;

        if (!TryValidateInput(input, out reason))
        {
            return false;
        }

        var positions = input.Positions;
        var nodeLookup = new Dictionary<PositionKey, int>(positions.Length);
        var nodeWedges = new List<List<int>>();
        var nodePositions = new List<Vector3>();
        var vertexNodes = new int[positions.Length];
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
            if (!nodeLookup.TryGetValue(key, out var node))
            {
                node = nodeWedges.Count;
                nodeLookup.Add(key, node);
                nodeWedges.Add([]);
                nodePositions.Add(position);
            }

            nodeWedges[node].Add(vertex);
            vertexNodes[vertex] = node;
        }

        var nodes = new TopologyNode[nodeWedges.Count];
        for (var node = 0; node < nodes.Length; node++)
        {
            var protectedNode = false;
            if (input.ProtectedVertices != null)
            {
                foreach (var wedge in nodeWedges[node])
                {
                    protectedNode |= input.ProtectedVertices[wedge];
                }
            }

            var topologyLocked = nodeWedges[node].Count > MeshDecimationPolicy.MaxWedgesPerPosition;
            nodes[node] = new TopologyNode(node, nodePositions[node], nodeWedges[node].ToArray())
            {
                Protected = protectedNode,
                SourceLocked = protectedNode || topologyLocked,
            };
        }

        var scale = (max - min).Length();
        if (!float.IsFinite(scale) || scale <= float.Epsilon)
        {
            scale = 1f;
        }

        var areaEpsilon = MathF.Max(scale * scale * 1e-12f, 1e-16f);
        var triangles = new List<TopologyTriangle>(input.SubMeshIndices.Sum(static indices => indices.Length / 3));
        var sourceTriangleCount = 0;
        for (var subMesh = 0; subMesh < input.SubMeshIndices.Length; subMesh++)
        {
            var indices = input.SubMeshIndices[subMesh];
            sourceTriangleCount += indices.Length / 3;
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var render0 = indices[offset];
                var render1 = indices[offset + 1];
                var render2 = indices[offset + 2];
                var node0 = vertexNodes[render0];
                var node1 = vertexNodes[render1];
                var node2 = vertexNodes[render2];
                var triangle = new TopologyTriangle(
                    triangles.Count,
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
                    if (input.TextureCoordinates != null)
                    {
                        var uvArea = SignedUvArea(
                            input.TextureCoordinates[render0],
                            input.TextureCoordinates[render1],
                            input.TextureCoordinates[render2]);
                        triangle.ReferenceUvArea = uvArea;
                        triangle.CurrentUvArea = uvArea;
                    }
                }

                triangles.Add(triangle);
            }
        }

        var triangleArray = triangles.ToArray();
        var activeTriangles = 0;
        var requiredProtectedVertices = input.ProtectedVertices == null ? null : new bool[positions.Length];
        foreach (var triangle in triangleArray)
        {
            if (!triangle.Active)
            {
                continue;
            }

            activeTriangles++;
            nodes[triangle.Node0].Triangles.Add(triangle.Id);
            nodes[triangle.Node1].Triangles.Add(triangle.Id);
            nodes[triangle.Node2].Triangles.Add(triangle.Id);
            if (requiredProtectedVertices != null)
            {
                requiredProtectedVertices[triangle.Render0] = input.ProtectedVertices![triangle.Render0];
                requiredProtectedVertices[triangle.Render1] = input.ProtectedVertices[triangle.Render1];
                requiredProtectedVertices[triangle.Render2] = input.ProtectedVertices[triangle.Render2];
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

        if (input.ProtectedVertices is { } protectedVertices && HasDenseProtection(protectedVertices))
        {
            ReserveSharpFeatureSources(nodes, triangleArray);
        }

        var edges = BuildEdges(triangleArray);
        var totalEdgeLength = 0d;
        var measuredEdges = 0;
        var nonManifoldEdges = 0;
        var nodeEdgeLengths = new double[nodes.Length];
        var nodeEdgeCounts = new int[nodes.Length];
        foreach (var (edge, info) in edges)
        {
            var left = nodes[edge.Low];
            var right = nodes[edge.High];
            var edgeVector = right.Position - left.Position;
            var edgeLength = edgeVector.Length();
            if (!float.IsFinite(edgeLength) || edgeLength <= float.Epsilon)
            {
                left.LockCollapses();
                right.LockCollapses();
                continue;
            }

            totalEdgeLength += edgeLength;
            measuredEdges++;
            nodeEdgeLengths[edge.Low] += edgeLength;
            nodeEdgeLengths[edge.High] += edgeLength;
            nodeEdgeCounts[edge.Low]++;
            nodeEdgeCounts[edge.High]++;
            if (info.Incidence.IsNonManifold)
            {
                nonManifoldEdges++;
                left.SourceLocked = true;
                right.SourceLocked = true;
                continue;
            }

            var weight = info.Incidence.HasBoundary
                ? MeshDecimationPolicy.BoundaryQuadricWeight
                : info.MaterialBoundary
                    ? MeshDecimationPolicy.MaterialBoundaryQuadricWeight
                    : info.AttributeSeam && !info.Incidence.HasCoincidentLayers
                        ? MeshDecimationPolicy.AttributeSeamQuadricWeight
                        : 0d;
            if (weight <= 0d)
            {
                continue;
            }

            var edgeDirection = edgeVector / edgeLength;
            var boundaryNormal = Vector3.Cross(edgeDirection, info.ReferenceNormal);
            if (boundaryNormal.LengthSquared() <= float.Epsilon)
            {
                continue;
            }

            boundaryNormal = Vector3.Normalize(boundaryNormal);
            var edgeQuadric = SymmetricQuadric.FromPlane(
                boundaryNormal,
                -Vector3.Dot(boundaryNormal, left.Position),
                edgeLength * weight);
            left.Quadric += edgeQuadric;
            right.Quadric += edgeQuadric;
        }

        for (var node = 0; node < nodes.Length; node++)
        {
            var pointWeight = nodes[node].SurfaceArea * MeshDecimationPolicy.PointRegularizationWeight;
            if (pointWeight > 0d)
            {
                nodes[node].Quadric += SymmetricQuadric.FromPoint(nodes[node].Position, pointWeight);
            }
        }

        var averageEdgeLength = measuredEdges == 0 ? scale : (float)(totalEdgeLength / measuredEdges);
        averageEdgeLength = MathF.Max(averageEdgeLength, scale * 1e-6f);
        for (var node = 0; node < nodes.Length; node++)
        {
            nodes[node].ReferenceEdgeLength = nodeEdgeCounts[node] == 0
                ? averageEdgeLength
                : (float)(nodeEdgeLengths[node] / nodeEdgeCounts[node]);
        }

        topology = new MeshTopology(
            input,
            nodes,
            triangleArray,
            vertexNodes,
            sourceTriangleCount,
            activeTriangles,
            averageEdgeLength,
            scale,
            nonManifoldEdges,
            requiredProtectedVertices);

        topology.RebuildMetadata(Enumerable.Range(0, nodes.Length));
        topology.Components = topology.BuildComponents(out var lockedComponents);
        topology.LockedComponents = lockedComponents;
        return true;
    }

    public int[][] BuildOutputIndices()
    {
        var output = new List<int>[_input.SubMeshIndices.Length];
        for (var subMesh = 0; subMesh < output.Length; subMesh++)
        {
            output[subMesh] = new List<int>();
        }

        foreach (var triangle in Triangles)
        {
            if (!triangle.Active)
            {
                continue;
            }

            output[triangle.SubMesh].Add(triangle.Render0);
            output[triangle.SubMesh].Add(triangle.Render1);
            output[triangle.SubMesh].Add(triangle.Render2);
        }

        return Array.ConvertAll(output, static indices => indices.ToArray());
    }

    public int CountOutputVertices()
    {
        var vertices = new HashSet<int>();
        foreach (var triangle in Triangles)
        {
            if (!triangle.Active)
            {
                continue;
            }

            vertices.Add(triangle.Render0);
            vertices.Add(triangle.Render1);
            vertices.Add(triangle.Render2);
        }

        return vertices.Count;
    }

    public int CountEdgeTriangles(int left, int right)
        => Nodes[left].Edges.GetValueOrDefault(right).TriangleCount;

    public bool PreservesMergedEdgeIncidence(int sourceId, int targetId, in WedgeMap wedgeMap)
    {
        var source = Nodes[sourceId];
        var target = Nodes[targetId];
        var mergedEdges = new Dictionary<int, EdgeIncidence>();
        foreach (var triangleId in target.Triangles)
        {
            var triangle = Triangles[triangleId];
            if (triangle.Active && !triangle.ContainsNode(sourceId))
            {
                triangle.AddOtherEdges(targetId, mergedEdges);
            }
        }

        foreach (var triangleId in source.Triangles)
        {
            var triangle = Triangles[triangleId];
            if (triangle.Active && !triangle.ContainsNode(targetId))
            {
                triangle.AddOtherEdges(sourceId, wedgeMap, mergedEdges);
            }
        }

        return mergedEdges.Values.All(static edge => !edge.IsNonManifold);
    }

    public void RebuildMetadata(IEnumerable<int> nodeIds)
    {
        foreach (var nodeId in nodeIds)
        {
            var node = Nodes[nodeId];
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
                var triangle = Triangles[triangleId];
                if (!triangle.Active || !triangle.ContainsNode(nodeId))
                {
                    continue;
                }

                node.SubMeshes.Add(triangle.SubMesh);
                triangle.AddOtherEdges(nodeId, node.Edges);
                triangle.AddRendersForNode(nodeId, node.ActiveWedges);
            }

            foreach (var edge in node.Edges.Values)
            {
                if (edge.HasBoundary)
                {
                    node.IsBoundary = true;
                    break;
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

    private static Dictionary<EdgeKey, EdgeInfo> BuildEdges(IEnumerable<TopologyTriangle> triangles)
    {
        var edges = new Dictionary<EdgeKey, EdgeInfo>();
        foreach (var triangle in triangles)
        {
            if (!triangle.Active)
            {
                continue;
            }

            AddEdge(triangle.Node0, triangle.Node1, triangle.Render0, triangle.Render1, triangle.Node2, triangle);
            AddEdge(triangle.Node1, triangle.Node2, triangle.Render1, triangle.Render2, triangle.Node0, triangle);
            AddEdge(triangle.Node2, triangle.Node0, triangle.Render2, triangle.Render0, triangle.Node1, triangle);
        }

        return edges;

        void AddEdge(int node0, int node1, int render0, int render1, int oppositeNode, TopologyTriangle triangle)
        {
            var key = new EdgeKey(node0, node1);
            var lowRender = node0 <= node1 ? render0 : render1;
            var highRender = node0 <= node1 ? render1 : render0;
            if (!edges.TryGetValue(key, out var info))
            {
                edges.Add(key, new EdgeInfo(lowRender, highRender, oppositeNode, triangle.SubMesh, triangle.CurrentNormal));
                return;
            }

            info.Add(lowRender, highRender, oppositeNode, triangle.SubMesh);
        }
    }

    private static void ReserveSharpFeatureSources(TopologyNode[] nodes, IReadOnlyList<TopologyTriangle> triangles)
    {
        foreach (var node in nodes)
        {
            node.ReferenceNormalSimilarity = MeasureMinimumReferenceNormalSimilarity(node, triangles);
            if (node.ReferenceNormalSimilarity < MeshDecimationPolicy.SharpReferenceNormalSimilarity)
            {
                node.SourceLocked = true;
            }
        }
    }

    private static float MeasureMinimumReferenceNormalSimilarity(TopologyNode node, IReadOnlyList<TopologyTriangle> triangles)
    {
        var minimumSimilarity = 1f;
        foreach (var wedge in node.Wedges)
        {
            foreach (var leftId in node.Triangles)
            {
                var left = triangles[leftId];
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

                    var right = triangles[rightId];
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
        var componentTriangles = new HashSet<int>();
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
            componentTriangles.Clear();
            var componentId = components.Count;
            while (queue.TryDequeue(out var nodeId))
            {
                var node = Nodes[nodeId];
                node.ComponentId = componentId;
                componentNodes.Add(nodeId);
                componentTriangles.UnionWith(node.Triangles);
                foreach (var neighbor in node.Edges.Keys)
                {
                    if (!visited[neighbor] && Nodes[neighbor].Active)
                    {
                        visited[neighbor] = true;
                        queue.Enqueue(neighbor);
                    }
                }
            }

            var locked = componentTriangles.Count <= MeshDecimationPolicy.MinComponentTriangles;
            components.Add(new TopologyComponent(componentTriangles.Count, locked));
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

    private sealed class EdgeInfo(
        int lowRender,
        int highRender,
        int oppositeNode,
        int subMesh,
        Vector3 referenceNormal)
    {
        private readonly int _lowRender = lowRender;
        private readonly int _highRender = highRender;
        private readonly int _subMesh = subMesh;
        private EdgeIncidence _incidence = EdgeIncidence.Create(lowRender, highRender, oppositeNode);

        public EdgeIncidence Incidence => _incidence;
        public bool AttributeSeam { get; private set; }
        public bool MaterialBoundary { get; private set; }
        public Vector3 ReferenceNormal { get; } = referenceNormal;

        public void Add(int nextLowRender, int nextHighRender, int oppositeNode, int nextSubMesh)
        {
            _incidence.Add(nextLowRender, nextHighRender, oppositeNode);
            AttributeSeam |= nextLowRender != _lowRender || nextHighRender != _highRender;
            MaterialBoundary |= nextSubMesh != _subMesh;
        }
    }
}

internal struct EdgeIncidence
{
    private ulong _pair0;
    private ulong _pair1;
    private int _opposite0;
    private int _opposite1;
    private int _pair0Count;
    private int _pair1Count;
    private int _pairCount;
    private int _oppositeCount;

    public int TriangleCount { get; private set; }
    public bool IsNonManifold { get; private set; }
    public bool HasBoundary => !IsNonManifold && _oppositeCount == 1;
    public bool HasCoincidentLayers => TriangleCount > _oppositeCount;

    public static EdgeIncidence Create(int render, int otherRender, int oppositeNode)
    {
        var edge = new EdgeIncidence();
        edge.Add(render, otherRender, oppositeNode);
        return edge;
    }

    public void Add(int render, int otherRender, int oppositeNode)
    {
        TriangleCount++;
        var pair = ((ulong)(uint)render << 32) | (uint)otherRender;
        if (_pairCount == 0)
        {
            _pair0 = pair;
            _pair0Count = 1;
            _pairCount = 1;
        }
        else if (_pair0 == pair)
        {
            IsNonManifold |= ++_pair0Count > 2;
        }
        else if (_pairCount == 1)
        {
            _pair1 = pair;
            _pair1Count = 1;
            _pairCount = 2;
        }
        else if (_pair1 == pair)
        {
            IsNonManifold |= ++_pair1Count > 2;
        }
        else
        {
            IsNonManifold = true;
        }

        if (_oppositeCount == 0)
        {
            _opposite0 = oppositeNode;
            _oppositeCount = 1;
        }
        else if (_opposite0 == oppositeNode || (_oppositeCount == 2 && _opposite1 == oppositeNode))
        {
            return;
        }
        else if (_oppositeCount == 1)
        {
            _opposite1 = oppositeNode;
            _oppositeCount = 2;
        }
        else
        {
            IsNonManifold = true;
        }
    }
}

internal sealed class TopologyNode(int id, Vector3 position, int[] wedges)
{
    public int Id { get; } = id;
    public Vector3 Position { get; } = position;
    public int[] Wedges { get; } = wedges;
    public HashSet<int> Triangles { get; } = [];
    public Dictionary<int, EdgeIncidence> Edges { get; } = [];
    public HashSet<int> SubMeshes { get; } = [];
    public HashSet<int> ActiveWedges { get; } = [];
    public SymmetricQuadric Quadric;
    public double SurfaceArea;
    public float ReferenceEdgeLength { get; set; }
    public int ComponentId { get; set; } = -1;
    public bool Active { get; set; } = true;
    public bool IsBoundary { get; set; }
    public float ReferenceNormalSimilarity { get; set; } = 1f;
    public bool Protected { get; init; }
    public bool SourceLocked { get; set; }
    public bool TargetLocked { get; set; }
    public int Revision { get; set; }

    public void LockCollapses()
    {
        SourceLocked = true;
        TargetLocked = true;
    }
}

internal readonly record struct TopologyComponent(int SourceTriangles, bool Locked);

internal sealed class TopologyTriangle(
    int id,
    int subMesh,
    int render0,
    int render1,
    int render2,
    int node0,
    int node1,
    int node2)
{
    public int Id { get; } = id;
    public int SubMesh { get; } = subMesh;
    public int Render0 { get; set; } = render0;
    public int Render1 { get; set; } = render1;
    public int Render2 { get; set; } = render2;
    public int Node0 { get; set; } = node0;
    public int Node1 { get; set; } = node1;
    public int Node2 { get; set; } = node2;
    public bool Active { get; set; } = true;
    public Vector3 ReferenceNormal { get; set; }
    public Vector3 CurrentNormal { get; set; }
    public float CurrentArea { get; set; }
    public float ReferenceUvArea { get; set; }
    public float CurrentUvArea { get; set; }

    public bool ContainsNode(int node)
        => Node0 == node || Node1 == node || Node2 == node;

    public bool ContainsRender(int render)
        => Render0 == render || Render1 == render || Render2 == render;

    public int GetRenderForNode(int node)
        => Node0 == node ? Render0 : Node1 == node ? Render1 : Node2 == node ? Render2 : -1;

    public void AddOtherEdges(int node, Dictionary<int, EdgeIncidence> output)
        => AddOtherEdges(node, false, default, output);

    public void AddOtherEdges(int node, in WedgeMap wedgeMap, Dictionary<int, EdgeIncidence> output)
        => AddOtherEdges(node, true, wedgeMap, output);

    private void AddOtherEdges(
        int node,
        bool mapRender,
        in WedgeMap wedgeMap,
        Dictionary<int, EdgeIncidence> output)
    {
        if (Node0 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render0) : Render0;
            AddEdge(Node1, render, Render1, Node2, output);
            AddEdge(Node2, render, Render2, Node1, output);
            return;
        }
        if (Node1 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render1) : Render1;
            AddEdge(Node0, render, Render0, Node2, output);
            AddEdge(Node2, render, Render2, Node0, output);
            return;
        }

        if (Node2 == node)
        {
            var render = mapRender ? wedgeMap.Map(Render2) : Render2;
            AddEdge(Node0, render, Render0, Node1, output);
            AddEdge(Node1, render, Render1, Node0, output);
        }
    }

    private static void AddEdge(
        int node,
        int render,
        int otherRender,
        int oppositeNode,
        Dictionary<int, EdgeIncidence> output)
    {
        ref var edge = ref CollectionsMarshal.GetValueRefOrAddDefault(output, node, out var exists);
        if (!exists)
        {
            edge = EdgeIncidence.Create(render, otherRender, oppositeNode);
            return;
        }

        edge.Add(render, otherRender, oppositeNode);
    }

    public void AddRendersForNode(int node, HashSet<int> output)
    {
        if (Node0 == node)
        {
            output.Add(Render0);
        }
        if (Node1 == node)
        {
            output.Add(Render1);
        }
        if (Node2 == node)
        {
            output.Add(Render2);
        }
    }

    public void ReplaceNode(int source, int target, in WedgeMap wedgeMap)
    {
        if (Node0 == source)
        {
            Node0 = target;
            Render0 = wedgeMap.Map(Render0);
        }
        if (Node1 == source)
        {
            Node1 = target;
            Render1 = wedgeMap.Map(Render1);
        }
        if (Node2 == source)
        {
            Node2 = target;
            Render2 = wedgeMap.Map(Render2);
        }
    }
}

internal readonly record struct WedgeMap(int Source0, int Target0, int Source1 = -1, int Target1 = -1)
{
    public int Count => Source1 < 0 ? 1 : 2;

    public int Map(int source)
        => source == Source0
            ? Target0
            : source == Source1
                ? Target1
                : throw new InvalidOperationException($"Render vertex {source} is not part of the collapse wedge map.");

    public int TargetFor(int source)
        => source == Source0 ? Target0 : source == Source1 ? Target1 : -1;
}
