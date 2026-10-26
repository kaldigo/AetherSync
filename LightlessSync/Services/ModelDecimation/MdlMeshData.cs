using LightlessSync.Services.ModelDecimation.Engine;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files.Models;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.Services.ModelDecimation;

internal sealed class MdlMeshSource(
    MeshStruct mesh,
    MdlStructs.SubmeshStruct[] subMeshes,
    byte[][] vertexStreams,
    MeshDecimationInput decimationInput)
{
    public MeshStruct Mesh { get; } = mesh;
    public MdlStructs.SubmeshStruct[] SubMeshes { get; } = subMeshes;
    public byte[][] VertexStreams { get; } = vertexStreams;
    public MeshDecimationInput DecimationInput { get; } = decimationInput;
}

internal sealed class MdlMeshOutput(
    MeshStruct mesh,
    MdlStructs.SubmeshStruct[] subMeshes,
    byte[][] vertexStreams,
    int[] indices,
    MeshDecimationStats? stats)
{
    public MeshStruct Mesh { get; } = mesh;
    public MdlStructs.SubmeshStruct[] SubMeshes { get; } = subMeshes;
    public byte[][] VertexStreams { get; } = vertexStreams;
    public int[] Indices { get; } = indices;
    public MeshDecimationStats? Stats { get; } = stats;
    public bool Decimated => Stats.HasValue;
}

internal sealed class MdlVertexLayout(
    MdlStructs.VertexElement position,
    MdlStructs.VertexElement? normal,
    MdlStructs.VertexElement? textureCoordinate,
    MdlStructs.VertexElement? blendIndices,
    MdlStructs.VertexElement? blendWeights)
{
    private const int MaxStreams = 3;

    public MdlStructs.VertexElement Position { get; } = position;
    public MdlStructs.VertexElement? Normal { get; } = normal;
    public MdlStructs.VertexElement? TextureCoordinate { get; } = textureCoordinate;
    public MdlStructs.VertexElement? BlendIndices { get; } = blendIndices;
    public MdlStructs.VertexElement? BlendWeights { get; } = blendWeights;

    public static bool TryCreate(
        MdlStructs.VertexDeclarationStruct declaration,
        MeshStruct mesh,
        out MdlVertexLayout layout,
        out string? reason)
    {
        layout = null!;
        reason = null;
        foreach (var element in declaration.VertexElements)
        {
            if (element.Stream >= MaxStreams)
            {
                reason = "Vertex declaration references an unsupported stream.";
                return false;
            }

            var stride = mesh.VertexBufferStride(element.Stream);
            if (!TryGetElementSize((MdlFile.VertexType)element.Type, out var size)
                || stride == 0
                || stride < size
                || element.Offset > stride - size)
            {
                reason = "Vertex declaration element exceeds its stream stride.";
                return false;
            }
        }

        var positions = FindElements(declaration, MdlFile.VertexUsage.Position);
        if (positions.Length != 1
            || (MdlFile.VertexType)positions[0].Type is not (MdlFile.VertexType.Single3 or MdlFile.VertexType.Single4))
        {
            reason = "Mesh position encoding is unsupported.";
            return false;
        }

        var normal = FindElements(declaration, MdlFile.VertexUsage.Normal)
            .OrderBy(static element => element.UsageIndex)
            .Cast<MdlStructs.VertexElement?>()
            .FirstOrDefault();
        if (normal.HasValue && !CanDecodeNormal((MdlFile.VertexType)normal.Value.Type))
        {
            normal = null;
        }

        var textureCoordinate = FindElements(declaration, MdlFile.VertexUsage.UV)
            .OrderBy(static element => element.UsageIndex)
            .Cast<MdlStructs.VertexElement?>()
            .FirstOrDefault();
        if (textureCoordinate.HasValue && !CanDecodeTextureCoordinate((MdlFile.VertexType)textureCoordinate.Value.Type))
        {
            textureCoordinate = null;
        }

        var blendIndices = FindElements(declaration, MdlFile.VertexUsage.BlendIndices);
        var blendWeights = FindElements(declaration, MdlFile.VertexUsage.BlendWeights);
        if (blendIndices.Length != blendWeights.Length || blendIndices.Length > 1)
        {
            reason = "Mesh skinning declaration is inconsistent.";
            return false;
        }

        layout = new MdlVertexLayout(
            positions[0],
            normal,
            textureCoordinate,
            blendIndices.Length == 1 ? blendIndices[0] : null,
            blendWeights.Length == 1 ? blendWeights[0] : null);
        return true;
    }

    public static int GetElementSize(MdlFile.VertexType type)
        => TryGetElementSize(type, out var size)
            ? size
            : throw new InvalidOperationException($"Unsupported vertex type {type}.");

    private static MdlStructs.VertexElement[] FindElements(
        MdlStructs.VertexDeclarationStruct declaration,
        MdlFile.VertexUsage usage)
        => declaration.VertexElements
            .Where(element => (MdlFile.VertexUsage)element.Usage == usage)
            .ToArray();

    private static bool CanDecodeNormal(MdlFile.VertexType type)
        => type is MdlFile.VertexType.Single3
            or MdlFile.VertexType.Single4
            or MdlFile.VertexType.NByte4
            or MdlFile.VertexType.NShort4;

    private static bool CanDecodeTextureCoordinate(MdlFile.VertexType type)
        => type is MdlFile.VertexType.Single1
            or MdlFile.VertexType.Single2
            or MdlFile.VertexType.Single4
            or MdlFile.VertexType.Half2
            or MdlFile.VertexType.Half4
            or MdlFile.VertexType.Short2
            or MdlFile.VertexType.Short4
            or MdlFile.VertexType.NShort2
            or MdlFile.VertexType.NShort4
            or MdlFile.VertexType.UShort2
            or MdlFile.VertexType.UShort4;

    private static bool TryGetElementSize(MdlFile.VertexType type, out int size)
    {
        size = type switch
        {
            MdlFile.VertexType.Single1 => 4,
            MdlFile.VertexType.Single2 => 8,
            MdlFile.VertexType.Single3 => 12,
            MdlFile.VertexType.Single4 => 16,
            MdlFile.VertexType.UByte4 => 4,
            MdlFile.VertexType.Short2 => 4,
            MdlFile.VertexType.Short4 => 8,
            MdlFile.VertexType.NByte4 => 4,
            MdlFile.VertexType.NShort2 => 4,
            MdlFile.VertexType.NShort4 => 8,
            MdlFile.VertexType.Half2 => 4,
            MdlFile.VertexType.Half4 => 8,
            MdlFile.VertexType.UShort2 => 4,
            MdlFile.VertexType.UShort4 => 8,
            _ => 0,
        };
        return size > 0;
    }
}
