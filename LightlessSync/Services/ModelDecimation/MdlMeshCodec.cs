using LightlessSync.Services.ModelDecimation.Engine;
using LightlessSync.ThirdParty.Meshoptimizer;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files.Models;
using System.Buffers.Binary;
using System.Numerics;
using MdlFile = Penumbra.GameData.Files.Models.MdlFile;

namespace LightlessSync.Services.ModelDecimation;

internal static class MdlMeshCodec
{
    private const int MaxStreams = 3;
    private const float OverdrawCacheThreshold = 1f;

    public static bool TryBuildPassThrough(
        MdlFile mdl,
        int lodIndex,
        int meshIndex,
        out MdlMeshOutput output,
        out string? reason)
    {
        output = null!;
        reason = null;
        if ((uint)lodIndex >= (uint)mdl.LodCount || (uint)meshIndex >= (uint)mdl.Meshes.Length)
        {
            reason = "Mesh metadata index is out of range.";
            return false;
        }

        var mesh = mdl.Meshes[meshIndex];
        var subMeshStart = mesh.SubMeshIndex;
        var subMeshEnd = subMeshStart + mesh.SubMeshCount;
        if (subMeshEnd > mdl.SubMeshes.Length
            || !TryReadVertexStreams(mdl, lodIndex, mesh, out var streams, out reason)
            || !TryReadMeshIndices(mdl, lodIndex, mesh, out var indices, out reason))
        {
            return false;
        }

        var sourceSubMeshes = mdl.SubMeshes.AsSpan(subMeshStart, mesh.SubMeshCount);
        var subMeshes = new MdlStructs.SubmeshStruct[sourceSubMeshes.Length];
        for (var i = 0; i < subMeshes.Length; i++)
        {
            if (sourceSubMeshes[i].IndexOffset < mesh.StartIndex)
            {
                reason = $"Submesh {i} starts before its parent mesh.";
                return false;
            }

            subMeshes[i] = sourceSubMeshes[i] with
            {
                IndexOffset = sourceSubMeshes[i].IndexOffset - mesh.StartIndex,
            };
        }

        output = new MdlMeshOutput(mesh, subMeshes, streams, indices, null);
        return true;
    }

    public static bool TryRead(
        MdlFile mdl,
        int lodIndex,
        int meshIndex,
        out MdlMeshSource source,
        out string? reason)
    {
        source = null!;
        reason = null;
        if ((uint)lodIndex >= (uint)mdl.LodCount
            || (uint)meshIndex >= (uint)mdl.Meshes.Length
            || (uint)meshIndex >= (uint)mdl.VertexDeclarations.Length)
        {
            reason = "Mesh metadata index is out of range.";
            return false;
        }

        var mesh = mdl.Meshes[meshIndex];
        if (mesh.VertexCount == 0 || mesh.IndexCount == 0 || mesh.SubMeshCount == 0)
        {
            reason = "Mesh does not contain indexed submesh geometry.";
            return false;
        }

        var subMeshStart = mesh.SubMeshIndex;
        var subMeshEnd = subMeshStart + mesh.SubMeshCount;
        if (subMeshEnd > mdl.SubMeshes.Length)
        {
            reason = "Mesh submesh range is out of bounds.";
            return false;
        }

        var subMeshes = mdl.SubMeshes.AsSpan(subMeshStart, mesh.SubMeshCount).ToArray();
        if (!MdlVertexLayout.TryCreate(mdl.VertexDeclarations[meshIndex], mesh, out var layout, out reason)
            || !TryReadVertexStreams(mdl, lodIndex, mesh, out var streams, out reason)
            || !TryReadMeshIndices(mdl, lodIndex, mesh, out var meshIndices, out reason)
            || !TrySplitSubMeshIndices(mesh, subMeshes, meshIndices, out var subMeshIndices, out reason)
            || !TryDecodeFeatures(layout, mesh, streams, out var positions, out var normals, out var textureCoordinates, out var skinning, out reason))
        {
            return false;
        }

        source = new MdlMeshSource(
            mesh,
            subMeshes,
            streams,
            new MeshDecimationInput(positions, normals, textureCoordinates, skinning, subMeshIndices));
        return true;
    }

    public static bool TryBuildDecimated(
        MdlMeshSource source,
        MeshDecimationOutput decimated,
        out MdlMeshOutput output,
        out string? reason)
    {
        output = null!;
        reason = null;
        if (decimated.SubMeshIndices.Length != source.SubMeshes.Length)
        {
            reason = "Decimation changed the submesh count.";
            return false;
        }

        var vertexCount = source.Mesh.VertexCount;
        var optimizedIndices = new int[decimated.SubMeshIndices.Length][];
        for (var subMesh = 0; subMesh < optimizedIndices.Length; subMesh++)
        {
            var indices = decimated.SubMeshIndices[subMesh];
            if (indices.Length % 3 != 0 || indices.Any(index => (uint)index >= vertexCount))
            {
                reason = $"Submesh {subMesh} has invalid decimated indices.";
                return false;
            }

            var cacheOptimized = MeshoptimizerAlgorithms.OptimizeVertexCache(indices, vertexCount);
            optimizedIndices[subMesh] = MeshoptimizerAlgorithms.OptimizeOverdraw(
                cacheOptimized,
                source.DecimationInput.Positions,
                OverdrawCacheThreshold);
        }

        var vertexRemap = MeshoptimizerAlgorithms.OptimizeVertexFetchRemap(optimizedIndices, vertexCount, out var outputVertexCount);
        if (outputVertexCount is <= 0 or > ushort.MaxValue)
        {
            reason = "Decimated vertex count is outside the MDL index range.";
            return false;
        }

        var outputStreams = new byte[MaxStreams][];
        for (var stream = 0; stream < MaxStreams; stream++)
        {
            var stride = source.Mesh.VertexBufferStride(stream);
            if (stride == 0)
            {
                outputStreams[stream] = [];
                continue;
            }

            var streamData = new byte[checked(outputVertexCount * stride)];
            for (var oldVertex = 0; oldVertex < vertexRemap.Length; oldVertex++)
            {
                var newVertex = vertexRemap[oldVertex];
                if (newVertex < 0)
                {
                    continue;
                }

                source.VertexStreams[stream].AsSpan(oldVertex * stride, stride)
                    .CopyTo(streamData.AsSpan(newVertex * stride, stride));
            }

            outputStreams[stream] = streamData;
        }

        var outputSubMeshes = new MdlStructs.SubmeshStruct[source.SubMeshes.Length];
        var flattenedIndices = new int[optimizedIndices.Sum(static indices => indices.Length)];
        var indexOffset = 0;
        for (var subMesh = 0; subMesh < optimizedIndices.Length; subMesh++)
        {
            var indices = optimizedIndices[subMesh];
            var subMeshOffset = indexOffset;
            foreach (var oldVertex in indices)
            {
                var newVertex = vertexRemap[oldVertex];
                if (newVertex < 0)
                {
                    reason = "Vertex fetch remap omitted a referenced vertex.";
                    return false;
                }

                flattenedIndices[indexOffset++] = newVertex;
            }

            outputSubMeshes[subMesh] = source.SubMeshes[subMesh] with
            {
                IndexOffset = (uint)subMeshOffset,
                IndexCount = (uint)indices.Length,
            };
        }

        var mesh = source.Mesh;
        mesh.VertexCount = (ushort)outputVertexCount;
        mesh.IndexCount = (uint)flattenedIndices.Length;
        output = new MdlMeshOutput(mesh, outputSubMeshes, outputStreams, flattenedIndices, decimated.Stats);
        return true;
    }

    private static bool TryReadVertexStreams(
        MdlFile mdl,
        int lodIndex,
        MeshStruct mesh,
        out byte[][] streams,
        out string? reason)
    {
        streams = new byte[MaxStreams][];
        reason = null;
        for (var stream = 0; stream < MaxStreams; stream++)
        {
            var stride = mesh.VertexBufferStride(stream);
            if (stride == 0)
            {
                streams[stream] = [];
                continue;
            }

            var size = checked(stride * mesh.VertexCount);
            var offset = (long)mdl.VertexOffset[lodIndex] + mesh.VertexBufferOffset(stream);
            if (offset < 0 || offset > mdl.RemainingData.Length - size)
            {
                reason = $"Vertex stream {stream} is out of bounds.";
                return false;
            }

            streams[stream] = mdl.RemainingData.AsSpan((int)offset, size).ToArray();
        }

        return true;
    }

    private static bool TryReadMeshIndices(
        MdlFile mdl,
        int lodIndex,
        MeshStruct mesh,
        out int[] indices,
        out string? reason)
    {
        indices = [];
        reason = null;
        if (mesh.IndexCount > int.MaxValue)
        {
            reason = "Mesh index count exceeds the supported range.";
            return false;
        }

        var byteCount = checked((int)mesh.IndexCount * sizeof(ushort));
        var byteOffset = (long)mdl.IndexOffset[lodIndex] + ((long)mesh.StartIndex * sizeof(ushort));
        if (byteOffset < 0 || byteOffset > mdl.RemainingData.Length - byteCount)
        {
            reason = "Mesh index buffer is out of bounds.";
            return false;
        }

        var source = mdl.RemainingData.AsSpan((int)byteOffset, byteCount);
        indices = new int[(int)mesh.IndexCount];
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(i * sizeof(ushort), sizeof(ushort)));
        }

        return true;
    }

    private static bool TrySplitSubMeshIndices(
        MeshStruct mesh,
        IReadOnlyList<MdlStructs.SubmeshStruct> subMeshes,
        int[] meshIndices,
        out int[][] subMeshIndices,
        out string? reason)
    {
        subMeshIndices = new int[subMeshes.Count][];
        reason = null;
        var covered = new bool[meshIndices.Length];
        for (var subMesh = 0; subMesh < subMeshes.Count; subMesh++)
        {
            var metadata = subMeshes[subMesh];
            var relativeOffsetLong = (long)metadata.IndexOffset - mesh.StartIndex;
            if (relativeOffsetLong < 0
                || metadata.IndexCount > int.MaxValue
                || relativeOffsetLong > meshIndices.Length - (long)metadata.IndexCount)
            {
                reason = $"Submesh {subMesh} index range is out of bounds.";
                return false;
            }

            var relativeOffset = (int)relativeOffsetLong;
            var count = (int)metadata.IndexCount;
            if (count % 3 != 0)
            {
                reason = $"Submesh {subMesh} index count is not divisible by three.";
                return false;
            }

            var indices = meshIndices.AsSpan(relativeOffset, count).ToArray();
            for (var i = 0; i < count; i++)
            {
                if (covered[relativeOffset + i])
                {
                    reason = $"Submesh {subMesh} overlaps another submesh index range.";
                    return false;
                }

                covered[relativeOffset + i] = true;
            }

            subMeshIndices[subMesh] = indices;
        }

        if (covered.Any(static value => !value))
        {
            reason = "Submesh ranges do not cover the complete mesh index buffer.";
            return false;
        }

        return true;
    }

    private static bool TryDecodeFeatures(
        MdlVertexLayout layout,
        MeshStruct mesh,
        byte[][] streams,
        out Vector3[] positions,
        out Vector3[]? normals,
        out Vector2[]? textureCoordinates,
        out SkinningData[]? skinning,
        out string? reason)
    {
        reason = null;
        positions = new Vector3[mesh.VertexCount];
        normals = layout.Normal.HasValue ? new Vector3[mesh.VertexCount] : null;
        textureCoordinates = layout.TextureCoordinate.HasValue ? new Vector2[mesh.VertexCount] : null;
        skinning = layout.BlendIndices.HasValue ? new SkinningData[mesh.VertexCount] : null;

        for (var vertex = 0; vertex < mesh.VertexCount; vertex++)
        {
            if (!TryReadPosition(layout.Position, mesh, streams, vertex, out positions[vertex]))
            {
                reason = $"Vertex {vertex} position could not be decoded.";
                return false;
            }

            if (normals != null && !TryReadNormal(layout.Normal!.Value, mesh, streams, vertex, out normals[vertex]))
            {
                normals = null;
            }

            if (textureCoordinates != null
                && !TryReadTextureCoordinate(layout.TextureCoordinate!.Value, mesh, streams, vertex, out textureCoordinates[vertex]))
            {
                textureCoordinates = null;
            }

            if (skinning != null
                && !TryReadSkinning(layout.BlendIndices!.Value, layout.BlendWeights!.Value, mesh, streams, vertex, out skinning[vertex]))
            {
                reason = $"Vertex {vertex} uses an unsupported skinning encoding.";
                return false;
            }
        }

        return true;
    }

    private static bool TryReadPosition(
        MdlStructs.VertexElement element,
        MeshStruct mesh,
        byte[][] streams,
        int vertex,
        out Vector3 value)
    {
        var data = VertexElementSpan(element, mesh, streams, vertex);
        switch ((MdlFile.VertexType)element.Type)
        {
            case MdlFile.VertexType.Single3:
            case MdlFile.VertexType.Single4:
                value = new Vector3(
                    BinaryPrimitives.ReadSingleLittleEndian(data),
                    BinaryPrimitives.ReadSingleLittleEndian(data[4..]),
                    BinaryPrimitives.ReadSingleLittleEndian(data[8..]));
                return IsFinite(value);
            default:
                value = default;
                return false;
        }
    }

    private static bool TryReadNormal(
        MdlStructs.VertexElement element,
        MeshStruct mesh,
        byte[][] streams,
        int vertex,
        out Vector3 value)
    {
        var data = VertexElementSpan(element, mesh, streams, vertex);
        switch ((MdlFile.VertexType)element.Type)
        {
            case MdlFile.VertexType.Single3:
            case MdlFile.VertexType.Single4:
                value = new Vector3(
                    BinaryPrimitives.ReadSingleLittleEndian(data),
                    BinaryPrimitives.ReadSingleLittleEndian(data[4..]),
                    BinaryPrimitives.ReadSingleLittleEndian(data[8..]));
                break;
            case MdlFile.VertexType.NByte4:
                value = new Vector3(ToSignedNormalized(data[0]), ToSignedNormalized(data[1]), ToSignedNormalized(data[2]));
                break;
            case MdlFile.VertexType.NShort4:
                value = new Vector3(
                    ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(data)),
                    ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(data[2..])),
                    ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(data[4..])));
                break;
            default:
                value = default;
                return false;
        }

        return IsFinite(value);
    }

    private static bool TryReadTextureCoordinate(
        MdlStructs.VertexElement element,
        MeshStruct mesh,
        byte[][] streams,
        int vertex,
        out Vector2 value)
    {
        var data = VertexElementSpan(element, mesh, streams, vertex);
        switch ((MdlFile.VertexType)element.Type)
        {
            case MdlFile.VertexType.Single1:
                value = new Vector2(BinaryPrimitives.ReadSingleLittleEndian(data), 0f);
                break;
            case MdlFile.VertexType.Single2:
            case MdlFile.VertexType.Single4:
                value = new Vector2(
                    BinaryPrimitives.ReadSingleLittleEndian(data),
                    BinaryPrimitives.ReadSingleLittleEndian(data[4..]));
                break;
            case MdlFile.VertexType.Half2:
            case MdlFile.VertexType.Half4:
                value = new Vector2(ReadHalf(data), ReadHalf(data[2..]));
                break;
            case MdlFile.VertexType.Short2:
            case MdlFile.VertexType.Short4:
                value = new Vector2(
                    BinaryPrimitives.ReadInt16LittleEndian(data),
                    BinaryPrimitives.ReadInt16LittleEndian(data[2..]));
                break;
            case MdlFile.VertexType.NShort2:
            case MdlFile.VertexType.NShort4:
                value = new Vector2(
                    ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(data)),
                    ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(data[2..])));
                break;
            case MdlFile.VertexType.UShort2:
            case MdlFile.VertexType.UShort4:
                value = new Vector2(
                    BinaryPrimitives.ReadUInt16LittleEndian(data),
                    BinaryPrimitives.ReadUInt16LittleEndian(data[2..]));
                break;
            default:
                value = default;
                return false;
        }

        return float.IsFinite(value.X) && float.IsFinite(value.Y);
    }

    private static bool TryReadSkinning(
        MdlStructs.VertexElement indexElement,
        MdlStructs.VertexElement weightElement,
        MeshStruct mesh,
        byte[][] streams,
        int vertex,
        out SkinningData value)
    {
        var indices = VertexElementSpan(indexElement, mesh, streams, vertex);
        var weights = VertexElementSpan(weightElement, mesh, streams, vertex);
        var indexType = (MdlFile.VertexType)indexElement.Type;
        var weightType = (MdlFile.VertexType)weightElement.Type;
        if (indexType == MdlFile.VertexType.UShort4 && weightType == MdlFile.VertexType.UShort4)
        {
            value = SkinningData.FromEightBytes(indices, weights);
            return true;
        }

        if (indexType != MdlFile.VertexType.UByte4)
        {
            value = default;
            return false;
        }

        Span<float> decodedWeights = stackalloc float[4];
        switch (weightType)
        {
            case MdlFile.VertexType.UByte4:
            case MdlFile.VertexType.NByte4:
                for (var i = 0; i < 4; i++)
                {
                    decodedWeights[i] = weights[i];
                }
                break;
            case MdlFile.VertexType.Single4:
                for (var i = 0; i < 4; i++)
                {
                    decodedWeights[i] = BinaryPrimitives.ReadSingleLittleEndian(weights[(i * sizeof(float))..]);
                }
                break;
            case MdlFile.VertexType.NShort4:
                for (var i = 0; i < 4; i++)
                {
                    decodedWeights[i] = MathF.Max(0f, ToSignedNormalized(BinaryPrimitives.ReadInt16LittleEndian(weights[(i * sizeof(short))..])));
                }
                break;
            default:
                value = default;
                return false;
        }

        value = new SkinningData(
            indices[0],
            indices[1],
            indices[2],
            indices[3],
            decodedWeights[0],
            decodedWeights[1],
            decodedWeights[2],
            decodedWeights[3]);
        return true;
    }

    private static ReadOnlySpan<byte> VertexElementSpan(
        MdlStructs.VertexElement element,
        MeshStruct mesh,
        byte[][] streams,
        int vertex)
    {
        var stride = mesh.VertexBufferStride(element.Stream);
        var size = MdlVertexLayout.GetElementSize((MdlFile.VertexType)element.Type);
        return streams[element.Stream].AsSpan((vertex * stride) + element.Offset, size);
    }

    private static float ReadHalf(ReadOnlySpan<byte> data)
        => (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(data));

    private static float ToSignedNormalized(byte value)
        => (value / 255f * 2f) - 1f;

    private static float ToSignedNormalized(short value)
        => MathF.Max(-1f, value / (float)short.MaxValue);

    private static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
