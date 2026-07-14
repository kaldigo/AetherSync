using System.Numerics;
using LightlessSync.Services.ModelDecimation.Engine;

namespace LightlessSync.Services.ModelDecimation;

internal static class MeshProximityProtection
{
    public const float MinimumDistance = 0.0001f;
    public const float CoincidentDistance = 1e-6f;

    public static float[] CalculateVertexEdgeScales(MeshDecimationInput input)
    {
        var edgeLengths = new double[input.Positions.Length];
        var edgeCounts = new int[input.Positions.Length];
        foreach (var indices in input.SubMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                AddEdge(indices[offset], indices[offset + 1]);
                AddEdge(indices[offset + 1], indices[offset + 2]);
                AddEdge(indices[offset + 2], indices[offset]);
            }
        }

        var scales = new float[input.Positions.Length];
        for (var vertex = 0; vertex < scales.Length; vertex++)
        {
            scales[vertex] = edgeCounts[vertex] == 0
                ? MinimumDistance
                : MathF.Max((float)(edgeLengths[vertex] / edgeCounts[vertex]), MinimumDistance);
        }

        return scales;

        void AddEdge(int left, int right)
        {
            var length = Vector3.Distance(input.Positions[left], input.Positions[right]);
            if (!float.IsFinite(length) || length <= float.Epsilon)
            {
                return;
            }

            edgeLengths[left] += length;
            edgeLengths[right] += length;
            edgeCounts[left]++;
            edgeCounts[right]++;
        }
    }

    public static bool[] ExpandOneRing(bool[] vertices, IReadOnlyList<int[]> subMeshIndices)
    {
        var expanded = vertices.ToArray();
        foreach (var indices in subMeshIndices)
        {
            for (var offset = 0; offset < indices.Length; offset += 3)
            {
                var a = indices[offset];
                var b = indices[offset + 1];
                var c = indices[offset + 2];
                if (!vertices[a] && !vertices[b] && !vertices[c])
                {
                    continue;
                }

                expanded[a] = true;
                expanded[b] = true;
                expanded[c] = true;
            }
        }

        return expanded;
    }
}
