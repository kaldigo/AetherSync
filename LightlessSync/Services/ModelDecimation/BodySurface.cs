using LightlessSync.Services.ModelDecimation.Engine;

namespace LightlessSync.Services.ModelDecimation;

internal sealed class BodySurface(TriangleProximityIndex proximityIndex)
{
    private const float CollisionDistanceFactor = 0.75f;
    private const float ProtectionDistanceFactor = 1.5f;
    private const float CollisionInflation = 0.0005f;

    public static bool TryCreate(
        IReadOnlyList<MdlMeshSource?> sources,
        IReadOnlyList<bool> bodyMeshes,
        out BodySurface surface)
    {
        surface = null!;
        if (sources.Count != bodyMeshes.Count)
        {
            return false;
        }

        var triangles = new List<ProximityTriangle>();
        for (var meshIndex = 0; meshIndex < sources.Count; meshIndex++)
        {
            if (!bodyMeshes[meshIndex] || sources[meshIndex] is not { } source)
            {
                continue;
            }

            var input = source.DecimationInput;
            foreach (var indices in input.SubMeshIndices)
            {
                for (var offset = 0; offset < indices.Length; offset += 3)
                {
                    if (ProximityTriangle.TryCreate(
                            input.Positions[indices[offset]],
                            input.Positions[indices[offset + 1]],
                            input.Positions[indices[offset + 2]],
                            0,
                            out var triangle))
                    {
                        triangles.Add(triangle);
                    }
                }
            }
        }

        if (triangles.Count == 0)
        {
            return false;
        }

        surface = new BodySurface(new TriangleProximityIndex(triangles.ToArray()));
        return true;
    }

    public MeshDecimationInput Protect(MeshDecimationInput input)
    {
        var edgeScales = MeshProximityProtection.CalculateVertexEdgeScales(input);
        var protectedVertices = input.ProtectedVertices?.ToArray() ?? new bool[input.Positions.Length];
        var changed = false;

        for (var vertex = 0; vertex < input.Positions.Length; vertex++)
        {
            var distance = MathF.Max(
                edgeScales[vertex] * CollisionDistanceFactor + CollisionInflation,
                MeshProximityProtection.MinimumDistance) * ProtectionDistanceFactor;
            if (protectedVertices[vertex]
                || !proximityIndex.IsNear(input.Positions[vertex], distance * distance))
            {
                continue;
            }

            protectedVertices[vertex] = true;
            changed = true;
        }

        if (!changed)
        {
            return input;
        }

        return input.WithProtectedVertices(
            MeshProximityProtection.ExpandOneRing(protectedVertices, input.SubMeshIndices));
    }
}
