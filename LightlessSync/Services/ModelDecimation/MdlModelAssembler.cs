using System.Buffers.Binary;
using Lumina.Data.Parsing;
using MdlFile = Penumbra.GameData.Files.MdlFile;

namespace LightlessSync.Services.ModelDecimation;

internal static class MdlModelAssembler
{
    private const int MaxStreams = 3;
    private const int MeshIndexAlignmentBytes = 16;

    public static bool TryAssemble(
        MdlFile mdl,
        IReadOnlyList<MdlMeshOutput> outputs,
        out byte[] data,
        out string? reason)
    {
        data = [];
        reason = null;
        if (mdl.LodCount != 1 || outputs.Count != mdl.Meshes.Length)
        {
            reason = "Model assembly requires one output for every mesh in a single-LOD model.";
            return false;
        }

        var meshes = new Penumbra.GameData.Files.ModelStructs.MeshStruct[outputs.Count];
        var subMeshes = new List<MdlStructs.SubmeshStruct>(mdl.SubMeshes.Length);
        var vertexBuffer = new List<byte>();
        var indexBuffer = new List<ushort>();

        for (var meshIndex = 0; meshIndex < outputs.Count; meshIndex++)
        {
            var output = outputs[meshIndex];
            if (!TryValidateMeshOutput(output, meshIndex, out reason))
            {
                return false;
            }

            var mesh = output.Mesh;
            var vertexBufferBase = vertexBuffer.Count;
            var stream0Size = checked(mesh.VertexBufferStride(0) * mesh.VertexCount);
            var stream1Size = checked(mesh.VertexBufferStride(1) * mesh.VertexCount);
            mesh.VertexBufferOffset1 = (uint)vertexBufferBase;
            mesh.VertexBufferOffset2 = (uint)(vertexBufferBase + stream0Size);
            mesh.VertexBufferOffset3 = (uint)(vertexBufferBase + stream0Size + stream1Size);
            for (var stream = 0; stream < MaxStreams; stream++)
            {
                vertexBuffer.AddRange(output.VertexStreams[stream]);
            }

            var meshIndexBase = indexBuffer.Count;
            mesh.StartIndex = (uint)meshIndexBase;
            mesh.IndexCount = (uint)output.Indices.Length;
            mesh.SubMeshIndex = checked((ushort)subMeshes.Count);
            mesh.SubMeshCount = checked((ushort)output.SubMeshes.Length);
            foreach (var subMesh in output.SubMeshes)
            {
                subMeshes.Add(subMesh with { IndexOffset = checked((uint)meshIndexBase + subMesh.IndexOffset) });
            }

            foreach (var index in output.Indices)
            {
                indexBuffer.Add(checked((ushort)index));
            }

            var indexByteCount = indexBuffer.Count * sizeof(ushort);
            var paddingBytes = (MeshIndexAlignmentBytes - (indexByteCount % MeshIndexAlignmentBytes)) % MeshIndexAlignmentBytes;
            for (var padding = 0; padding < paddingBytes / sizeof(ushort); padding++)
            {
                indexBuffer.Add(0);
            }

            meshes[meshIndex] = mesh;
        }

        var indexBytes = new byte[indexBuffer.Count * sizeof(ushort)];
        for (var i = 0; i < indexBuffer.Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(i * sizeof(ushort), sizeof(ushort)), indexBuffer[i]);
        }

        mdl.Meshes = meshes;
        mdl.SubMeshes = subMeshes.ToArray();
        mdl.VertexOffset[0] = 0;
        mdl.IndexOffset[0] = (uint)vertexBuffer.Count;
        mdl.VertexBufferSize[0] = (uint)vertexBuffer.Count;
        mdl.IndexBufferSize[0] = (uint)indexBytes.Length;
        mdl.Lods[0] = mdl.Lods[0] with
        {
            VertexDataOffset = 0,
            VertexBufferSize = (uint)vertexBuffer.Count,
            IndexDataOffset = (uint)vertexBuffer.Count,
            IndexBufferSize = (uint)indexBytes.Length,
        };
        for (var lod = 1; lod < mdl.VertexOffset.Length; lod++)
        {
            mdl.VertexOffset[lod] = 0;
            mdl.IndexOffset[lod] = 0;
            mdl.VertexBufferSize[lod] = 0;
            mdl.IndexBufferSize[lod] = 0;
            if (lod < mdl.Lods.Length)
            {
                mdl.Lods[lod] = mdl.Lods[lod] with
                {
                    VertexDataOffset = 0,
                    VertexBufferSize = 0,
                    IndexDataOffset = 0,
                    IndexBufferSize = 0,
                };
            }
        }

        mdl.RemainingData = [.. vertexBuffer, .. indexBytes];
        data = mdl.Write();
        return TryValidateRoundTrip(data, outputs, out reason);
    }

    private static bool TryValidateMeshOutput(MdlMeshOutput output, int meshIndex, out string? reason)
    {
        reason = null;
        if (output.VertexStreams.Length != MaxStreams)
        {
            reason = $"Mesh {meshIndex} does not contain three vertex stream slots.";
            return false;
        }

        for (var stream = 0; stream < MaxStreams; stream++)
        {
            var expectedSize = checked(output.Mesh.VertexBufferStride(stream) * output.Mesh.VertexCount);
            if (output.VertexStreams[stream].Length != expectedSize)
            {
                reason = $"Mesh {meshIndex} vertex stream {stream} size does not match its declaration.";
                return false;
            }
        }

        if (output.Indices.Length % 3 != 0
            || output.SubMeshes.Length != output.Mesh.SubMeshCount
            || output.Indices.Length != output.Mesh.IndexCount
            || output.Indices.Any(index => (uint)index >= output.Mesh.VertexCount))
        {
            reason = $"Mesh {meshIndex} index data is invalid.";
            return false;
        }

        long coveredIndices = 0;
        foreach (var subMesh in output.SubMeshes)
        {
            if (subMesh.IndexOffset > (uint)output.Indices.Length
                || subMesh.IndexCount > (uint)output.Indices.Length - subMesh.IndexOffset
                || subMesh.IndexCount % 3 != 0)
            {
                reason = $"Mesh {meshIndex} contains an invalid submesh range.";
                return false;
            }

            coveredIndices += subMesh.IndexCount;
        }

        if (coveredIndices != output.Indices.Length)
        {
            reason = $"Mesh {meshIndex} submesh ranges do not form a complete index partition.";
            return false;
        }

        return true;
    }

    private static bool TryValidateRoundTrip(
        byte[] data,
        IReadOnlyList<MdlMeshOutput> expected,
        out string? reason)
    {
        reason = null;
        MdlFile parsed;
        try
        {
            parsed = new MdlFile(data);
        }
        catch (Exception ex)
        {
            reason = $"Written model could not be parsed: {ex.Message}";
            return false;
        }

        if (!parsed.Valid || parsed.LodCount != 1 || parsed.Meshes.Length != expected.Count)
        {
            reason = "Written model metadata did not survive its round trip.";
            return false;
        }

        for (var meshIndex = 0; meshIndex < expected.Count; meshIndex++)
        {
            var output = expected[meshIndex];
            var parsedMesh = parsed.Meshes[meshIndex];
            if (parsedMesh.VertexCount != output.Mesh.VertexCount
                || parsedMesh.IndexCount != output.Mesh.IndexCount
                || parsedMesh.SubMeshCount != output.SubMeshes.Length)
            {
                reason = $"Written mesh {meshIndex} metadata does not match its assembled output.";
                return false;
            }

            var expectedSubMeshes = output.SubMeshes;
            var parsedSubMeshStart = parsedMesh.SubMeshIndex;
            if (parsedSubMeshStart + parsedMesh.SubMeshCount > parsed.SubMeshes.Length)
            {
                reason = $"Written mesh {meshIndex} submesh range is invalid.";
                return false;
            }

            for (var subMeshIndex = 0; subMeshIndex < expectedSubMeshes.Length; subMeshIndex++)
            {
                var expectedSubMesh = expectedSubMeshes[subMeshIndex] with
                {
                    IndexOffset = checked(parsedMesh.StartIndex + expectedSubMeshes[subMeshIndex].IndexOffset),
                };
                if (!parsed.SubMeshes[parsedSubMeshStart + subMeshIndex].Equals(expectedSubMesh))
                {
                    reason = $"Written mesh {meshIndex} submesh {subMeshIndex} changed during serialization.";
                    return false;
                }
            }

            if (!MdlMeshCodec.TryBuildPassThrough(parsed, 0, meshIndex, out var parsedOutput, out var parseReason))
            {
                reason = $"Written mesh {meshIndex} failed validation: {parseReason}";
                return false;
            }

            for (var stream = 0; stream < MaxStreams; stream++)
            {
                if (!parsedOutput.VertexStreams[stream].AsSpan().SequenceEqual(output.VertexStreams[stream]))
                {
                    reason = $"Written mesh {meshIndex} vertex stream {stream} changed during serialization.";
                    return false;
                }
            }

            if (!parsedOutput.Indices.AsSpan().SequenceEqual(output.Indices))
            {
                reason = $"Written mesh {meshIndex} indices changed during serialization.";
                return false;
            }
        }

        return true;
    }
}
