using System.Numerics;
using LightlessSync.Services.ModelDecimation;

namespace LightlessSync.Services.ModelDecimation.Engine;

internal sealed class MeshDecimationInput(
    Vector3[] positions,
    Vector3[]? normals,
    Vector2[]? textureCoordinates,
    SkinningData[]? skinning,
    int[][] subMeshIndices,
    bool[]? protectedVertices = null,
    TriangleClearanceConstraint? clearanceConstraint = null)
{
    public Vector3[] Positions { get; } = positions;
    public Vector3[]? Normals { get; } = normals;
    public Vector2[]? TextureCoordinates { get; } = textureCoordinates;
    public SkinningData[]? Skinning { get; } = skinning;
    public int[][] SubMeshIndices { get; } = subMeshIndices;
    public bool[]? ProtectedVertices { get; } = protectedVertices;
    public TriangleClearanceConstraint? ClearanceConstraint { get; } = clearanceConstraint;

    public MeshDecimationInput WithProtectedVertices(bool[] vertices)
        => new(Positions, Normals, TextureCoordinates, Skinning, SubMeshIndices, vertices, ClearanceConstraint);

    public MeshDecimationInput WithClearanceConstraint(TriangleClearanceConstraint constraint)
        => new(Positions, Normals, TextureCoordinates, Skinning, SubMeshIndices, ProtectedVertices, constraint);
}

internal sealed class MeshDecimationOutput(int[][] subMeshIndices, MeshDecimationStats stats)
{
    public int[][] SubMeshIndices { get; } = subMeshIndices;
    public MeshDecimationStats Stats { get; } = stats;
}

internal readonly record struct MeshDecimationStats(
    int SourceTriangles,
    int OutputTriangles,
    int SourceVertices,
    int OutputVertices,
    int CollapsedEdges,
    int EstimatedEdges,
    int RefinedEdges,
    int EvaluatedEdges,
    int RejectedTopology,
    int RejectedGeometry,
    int RejectedAttributes,
    int RejectedSkinning,
    int LockedComponents,
    int NonManifoldEdges)
{
    public double TriangleRatio => SourceTriangles == 0 ? 1d : OutputTriangles / (double)SourceTriangles;
}

internal readonly struct SkinningData
{
    private readonly ulong _indices;
    private readonly Vector4 _weights0;
    private readonly Vector4 _weights1;

    public SkinningData(
        int index0,
        int index1,
        int index2,
        int index3,
        float weight0,
        float weight1,
        float weight2,
        float weight3)
        : this(
            PackIndices(index0, index1, index2, index3),
            new Vector4(weight0, weight1, weight2, weight3),
            Vector4.Zero,
            4)
    {
    }

    private SkinningData(ulong indices, Vector4 weights0, Vector4 weights1, int count)
    {
        _indices = indices;
        _weights0 = weights0;
        _weights1 = weights1;
        Count = count;
    }

    public int Count { get; }

    public static SkinningData FromEightBytes(ReadOnlySpan<byte> indices, ReadOnlySpan<byte> weights)
    {
        if (indices.Length < 8)
        {
            throw new ArgumentException("Eight-influence skinning requires eight indices.", nameof(indices));
        }

        if (weights.Length < 8)
        {
            throw new ArgumentException("Eight-influence skinning requires eight weights.", nameof(weights));
        }

        ulong packedIndices = 0;
        for (var i = 0; i < 8; i++)
        {
            packedIndices |= (ulong)indices[i] << (i * 8);
        }

        return new SkinningData(
            packedIndices,
            new Vector4(weights[0], weights[1], weights[2], weights[3]),
            new Vector4(weights[4], weights[5], weights[6], weights[7]),
            8);
    }

    public bool TryGetInfluence(int slot, out int boneIndex, out float weight)
    {
        if ((uint)slot >= (uint)Count)
        {
            boneIndex = 0;
            weight = 0f;
            return false;
        }

        boneIndex = IndexAt(slot);
        weight = Positive(WeightAt(slot));
        return true;
    }

    public float Similarity(in SkinningData other)
    {
        Span<int> indices = stackalloc int[16];
        Span<float> leftWeights = stackalloc float[16];
        Span<float> rightWeights = stackalloc float[16];
        leftWeights.Clear();
        rightWeights.Clear();
        var count = 0;
        var leftSum = 0f;
        for (var i = 0; i < Count; i++)
        {
            var weight = Positive(WeightAt(i));
            leftSum += weight;
            leftWeights[FindOrAdd(indices, ref count, IndexAt(i))] += weight;
        }

        var rightSum = 0f;
        for (var i = 0; i < other.Count; i++)
        {
            var weight = Positive(other.WeightAt(i));
            rightSum += weight;
            rightWeights[FindOrAdd(indices, ref count, other.IndexAt(i))] += weight;
        }

        if (leftSum <= float.Epsilon || rightSum <= float.Epsilon)
        {
            return leftSum <= float.Epsilon && rightSum <= float.Epsilon ? 1f : 0f;
        }

        var overlap = 0f;
        for (var i = 0; i < count; i++)
        {
            var left = leftWeights[i] / leftSum;
            var right = rightWeights[i] / rightSum;
            overlap += MathF.Min(left, right);
        }

        return Math.Clamp(overlap, 0f, 1f);
    }

    private static int FindOrAdd(Span<int> indices, ref int count, int index)
    {
        for (var i = 0; i < count; i++)
        {
            if (indices[i] == index)
            {
                return i;
            }
        }

        indices[count] = index;
        return count++;
    }

    private int IndexAt(int index)
        => (byte)(_indices >> (index * 8));

    private float WeightAt(int index)
        => index switch
        {
            0 => _weights0.X,
            1 => _weights0.Y,
            2 => _weights0.Z,
            3 => _weights0.W,
            4 => _weights1.X,
            5 => _weights1.Y,
            6 => _weights1.Z,
            7 => _weights1.W,
            _ => 0f,
        };

    private static ulong PackIndices(int index0, int index1, int index2, int index3)
        => (byte)index0
         | ((ulong)(byte)index1 << 8)
         | ((ulong)(byte)index2 << 16)
         | ((ulong)(byte)index3 << 24);

    private static float Positive(float value)
        => float.IsFinite(value) && value > 0f ? value : 0f;
}

internal static class MeshDecimationPolicy
{
    public const int MinComponentTriangles = 4;
    public const int MaxValence = 64;

    public const double BoundaryQuadricWeight = 16d;
    public const double MaterialBoundaryQuadricWeight = 24d;
    public const double AttributeSeamQuadricWeight = 4d;
    public const double PointRegularizationWeight = 0.0025d;

    public const float MinNormalSimilarity = 0.5f;
    // cosine of 30 degrees
    public const float MinLayerNormalSimilarity = 0.8660254f;
    public const float MinSkinningSimilarity = 0.7f;
    public const float DenseProtectionRatio = 0.9f;
    // cosine of 20 degrees
    public const float SharpReferenceNormalSimilarity = 0.9396926f;
    public const float MinCurrentFaceNormalSimilarity = 0.5f;
    public const float MinReferenceFaceNormalSimilarity = 0.25881904f;
    public const float MaxCollapseEdgeLengthFactor = 2.5f;
    public const float MaxTriangleAspectRatio = 50f;
    public const float MaxTriangleAspectGrowth = 4f;
    public const float MinUvAreaRatio = 0.05f;
    public const float MinUvEdgeRatio = 0.1f;
    public const float MaxUvEdgeRatio = 4f;

    public const double EdgeLengthPenalty = 0.0025d;
    public const double NormalPenalty = 0.5d;
    public const double SkinningPenalty = 8d;
    public const double UvPenalty = 0.25d;
    public const double LayerClearancePenalty = 8d;
}
