namespace LightlessSync.Services.ModelDecimation;

internal static partial class MdlDecimator
{
    private sealed class GpuComponentInputCache(DecodedMeshData decoded, VertexFormat format, int[] localIndices)
    {
        private readonly DecodedMeshData _decoded = decoded;
        private readonly int[] _localIndices = localIndices;
        private readonly int _vertexCount = decoded.Positions.Length;

        private AttributeProtectionShape? _attributeProtectionShape;
        private uint[]? _indices;
        private GpuFloat3[]? _positions;
        private GpuFloat4[]? _uv01;
        private GpuFloat4[]? _uv23;
        private GpuFloat4[]? _normals;
        private GpuBoneWeight[]? _boneWeights;

        public int UvChannelCount { get; } = Math.Min(Math.Min(format.UvChannelCount, 4), decoded.UvChannels?.Length ?? 0);
        public uint UvScalarMask { get; } = BuildGpuUvScalarMask(format, Math.Min(Math.Min(format.UvChannelCount, 4), decoded.UvChannels?.Length ?? 0));
        public bool HasNormals { get; } = format.HasNormals
            && decoded.Normals != null
            && decoded.Normals.Length == decoded.Positions.Length;
        public bool HasBones { get; } = format.HasSkinning
            && decoded.BoneWeights != null
            && decoded.BoneWeights.Length == decoded.Positions.Length;

        public AttributeProtectionShape GetAttributeProtectionShape()
            => _attributeProtectionShape ??= AnalyzeAttributeProtectionShape(_decoded.Positions);

        public uint[] GetIndices()
            => _indices ??= BuildUnsignedIndexBuffer(_localIndices);

        public GpuFloat3[] GetPositions()
            => _positions ??= BuildGpuPositions(_decoded.Positions);

        public GpuFloat4[] GetUvPack01()
            => _uv01 ??= BuildGpuUvPack01(_vertexCount, _decoded.UvChannels, UvChannelCount);

        public GpuFloat4[] GetUvPack23()
            => _uv23 ??= BuildGpuUvPack23(_vertexCount, _decoded.UvChannels, UvChannelCount);

        public GpuFloat4[] GetNormals()
            => _normals ??= BuildGpuNormals(_vertexCount, _decoded.Normals, HasNormals);

        public GpuBoneWeight[] GetBoneWeights()
            => _boneWeights ??= BuildGpuBoneWeights(_vertexCount, _decoded.BoneWeights, HasBones);
    }
}