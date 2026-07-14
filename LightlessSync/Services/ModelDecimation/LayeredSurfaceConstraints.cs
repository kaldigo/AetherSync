using System.Numerics;
using LightlessSync.Services.ModelDecimation.Engine;

namespace LightlessSync.Services.ModelDecimation;

internal sealed class LayeredSurfaceConstraints(
    TriangleProximityIndex proximityIndex,
    int[]?[] triangleIndicesByMesh)
{
    public static bool TryCreate(
        IReadOnlyList<MdlMeshSource?> sources,
        IReadOnlyList<bool> bodyMeshes,
        out LayeredSurfaceConstraints constraints)
    {
        constraints = null!;
        if (sources.Count != bodyMeshes.Count)
        {
            return false;
        }

        var triangles = new List<ProximityTriangle>();
        var triangleIndicesByMesh = new int[]?[sources.Count];
        var nextOwner = 0;
        for (var meshIndex = 0; meshIndex < sources.Count; meshIndex++)
        {
            if (sources[meshIndex] is not { } source || bodyMeshes[meshIndex])
            {
                continue;
            }

            var input = source.DecimationInput;
            var owners = BuildTriangleOwners(input.Positions, input.SubMeshIndices, ref nextOwner);
            var triangleIndices = new int[owners.Length];
            Array.Fill(triangleIndices, -1);
            var triangleId = 0;
            foreach (var indices in input.SubMeshIndices)
            {
                var triangleCount = indices.Length / 3;
                for (var triangle = 0; triangle < triangleCount; triangle++)
                {
                    var offset = triangle * 3;
                    if (ProximityTriangle.TryCreate(
                            input.Positions[indices[offset]],
                            input.Positions[indices[offset + 1]],
                            input.Positions[indices[offset + 2]],
                            owners[triangleId + triangle],
                            out var proximityTriangle))
                    {
                        triangleIndices[triangleId + triangle] = triangles.Count;
                        triangles.Add(proximityTriangle);
                    }
                }

                triangleId += triangleCount;
            }

            triangleIndicesByMesh[meshIndex] = triangleIndices;
        }

        if (nextOwner < 2 || triangles.Count == 0)
        {
            return false;
        }

        constraints = new LayeredSurfaceConstraints(new TriangleProximityIndex(triangles.ToArray()), triangleIndicesByMesh);
        return true;
    }

    public MeshDecimationInput Apply(int meshIndex, MeshDecimationInput input)
        => (uint)meshIndex < (uint)triangleIndicesByMesh.Length && triangleIndicesByMesh[meshIndex] is { } triangleIndices
            ? input.WithClearanceConstraint(new TriangleClearanceConstraint(proximityIndex, input, triangleIndices))
            : input;

    private static int[] BuildTriangleOwners(
        Vector3[] positions,
        IReadOnlyList<int[]> subMeshIndices,
        ref int nextOwner)
    {
        var renderNodes = new int[positions.Length];
        Array.Fill(renderNodes, -1);

        var nodesByPosition = new Dictionary<PositionKey, int>();
        foreach (var indices in subMeshIndices)
        {
            foreach (var render in indices)
            {
                if (renderNodes[render] >= 0)
                {
                    continue;
                }

                var position = positions[render];
                var key = new PositionKey(position.X, position.Y, position.Z);
                if (!nodesByPosition.TryGetValue(key, out var node))
                {
                    node = nodesByPosition.Count;
                    nodesByPosition.Add(key, node);
                }

                renderNodes[render] = node;
            }
        }

        var parents = new int[nodesByPosition.Count];
        for (var node = 0; node < parents.Length; node++)
        {
            parents[node] = node;
        }
        foreach (var indices in subMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var first = renderNodes[indices[offset]];
                Union(first, renderNodes[indices[offset + 1]]);
                Union(first, renderNodes[indices[offset + 2]]);
            }
        }

        var ownersByRoot = new Dictionary<int, int>();
        var owners = new int[subMeshIndices.Sum(static indices => indices.Length / 3)];
        var triangle = 0;
        foreach (var indices in subMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var root = Find(renderNodes[indices[offset]]);
                if (!ownersByRoot.TryGetValue(root, out var owner))
                {
                    owner = nextOwner++;
                    ownersByRoot.Add(root, owner);
                }

                owners[triangle++] = owner;
            }
        }

        return owners;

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

        void Union(int left, int right)
        {
            left = Find(left);
            right = Find(right);
            if (left != right)
            {
                parents[right] = left;
            }
        }
    }

    private readonly record struct PositionKey(float X, float Y, float Z);
}

internal sealed class TriangleClearanceConstraint
{
    private readonly TriangleProximityIndex _proximityIndex;
    private readonly int[] _sourceTriangleIndices;
    private readonly float[] _searchDistances;
    private readonly Vector4[] _separationPlanes;
    private readonly float[] _referenceProjections;
    private readonly ClearanceState[] _states;

    public TriangleClearanceConstraint(
        TriangleProximityIndex proximityIndex,
        MeshDecimationInput input,
        int[] sourceTriangleIndices)
    {
        _proximityIndex = proximityIndex;
        _sourceTriangleIndices = sourceTriangleIndices;
        _searchDistances = CalculateSearchDistances(input);
        _separationPlanes = new Vector4[sourceTriangleIndices.Length];
        _referenceProjections = new float[sourceTriangleIndices.Length];
        _states = new ClearanceState[sourceTriangleIndices.Length];
    }

    public bool TryEvaluate(
        int triangleId,
        Vector3 a,
        Vector3 b,
        Vector3 c,
        float area,
        out double penalty)
    {
        penalty = 0d;
        if ((uint)triangleId >= (uint)_separationPlanes.Length)
        {
            return false;
        }

        if (_states[triangleId] == ClearanceState.Unknown)
        {
            var sourceIndex = _sourceTriangleIndices[triangleId];
            if (sourceIndex < 0)
            {
                _states[triangleId] = ClearanceState.Clear;
                return true;
            }

            ref readonly var source = ref _proximityIndex.GetTriangle(sourceIndex);
            var referenceProjection = Vector3.Dot(source.A, source.Normal);
            var candidateMinimum = MathF.Min(
                Vector3.Dot(a, source.Normal),
                MathF.Min(Vector3.Dot(b, source.Normal), Vector3.Dot(c, source.Normal)));
            var candidateMaximum = MathF.Max(
                Vector3.Dot(a, source.Normal),
                MathF.Max(Vector3.Dot(b, source.Normal), Vector3.Dot(c, source.Normal)));
            if (candidateMinimum >= referenceProjection - MeshProximityProtection.MinimumDistance
                && candidateMaximum <= referenceProjection + MeshProximityProtection.MinimumDistance)
            {
                return true;
            }

            Classify(triangleId, source);
        }

        if (_states[triangleId] == ClearanceState.Clear)
        {
            return true;
        }

        var plane = _separationPlanes[triangleId];
        var normal = new Vector3(plane.X, plane.Y, plane.Z);
        var minimumProjection = MathF.Min(
            Vector3.Dot(a, normal),
            MathF.Min(Vector3.Dot(b, normal), Vector3.Dot(c, normal)));
        if (minimumProjection <= plane.W)
        {
            return false;
        }

        var clearanceLoss = MathF.Max(0f, _referenceProjections[triangleId] - minimumProjection);
        penalty = clearanceLoss
            * clearanceLoss
            * MathF.Max(area, 1e-12f)
            * MeshDecimationPolicy.LayerClearancePenalty;
        return true;
    }

    private void Classify(int triangleId, in ProximityTriangle triangle)
    {
        _states[triangleId] = ClearanceState.Clear;
        var centroid = triangle.Centroid;
        if (!_proximityIndex.TryFindNearestLayerAlongNormal(
                centroid,
                triangle.Normal,
                MeshDecimationPolicy.MinLayerNormalSimilarity,
                _searchDistances[triangleId],
                triangle.Owner,
                out var layer,
                out var closest))
        {
            return;
        }

        var normal = Vector3.Dot(centroid - closest, layer.Normal) < 0f
            ? -layer.Normal
            : layer.Normal;
        var layerProjection = Vector3.Dot(closest, normal);
        var sourceProjection = MathF.Min(
            Vector3.Dot(triangle.A, normal),
            MathF.Min(Vector3.Dot(triangle.B, normal), Vector3.Dot(triangle.C, normal)));
        var clearance = sourceProjection - layerProjection;
        if (clearance <= MeshProximityProtection.CoincidentDistance)
        {
            return;
        }

        var tolerance = MathF.Max(clearance * 1e-4f, MeshProximityProtection.CoincidentDistance);
        _separationPlanes[triangleId] = new Vector4(normal, layerProjection + tolerance);
        _referenceProjections[triangleId] = sourceProjection;
        _states[triangleId] = ClearanceState.Constrained;
    }

    private static float[] CalculateSearchDistances(MeshDecimationInput input)
    {
        var edgeScales = MeshProximityProtection.CalculateVertexEdgeScales(input);
        var distances = new float[input.SubMeshIndices.Sum(static indices => indices.Length / 3)];
        var triangleId = 0;
        foreach (var indices in input.SubMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                distances[triangleId++] = MathF.Max(
                    MathF.Max(edgeScales[indices[offset]], MathF.Max(edgeScales[indices[offset + 1]], edgeScales[indices[offset + 2]]))
                        * MeshDecimationPolicy.MaxCollapseEdgeLengthFactor,
                    MeshProximityProtection.MinimumDistance);
            }
        }

        return distances;
    }

    private enum ClearanceState : byte
    {
        Unknown,
        Clear,
        Constrained,
    }
}
