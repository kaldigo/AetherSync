using Lumina.Data.Parsing;
using Penumbra.GameData.Files.ModelStructs;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MdlFile = Penumbra.GameData.Files.MdlFile;

namespace LightlessSync.FileFormats
{
    internal static class ModelTriangleReader
    {
        private const int MaxMetadataBytes = 16 * 1024 * 1024;

        internal static bool TryReadFile(Stream stream, out ModelTriangleData? result)
        {
            result = null;
            Span<byte> header = stackalloc byte[(int)MdlFile.FileHeaderSize];
            if (stream.Length < header.Length)
                return false;

            stream.ReadExactly(header);
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(header);
            uint stackSize = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            uint runtimeSize = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            ushort declarations = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]);
            long declarationBytes = declarations * MdlFile.NumVertices * 8L;
            if (version is not (MdlFile.V5 or MdlFile.V6) || stackSize != declarationBytes
                || runtimeSize is 0 or > MaxMetadataBytes
                || header.Length + declarationBytes + runtimeSize > stream.Length)
                return false;

            // skip vertex declarations and never read the vertex or index buffers
            stream.Position = header.Length + declarationBytes;
            byte[] metadata = new byte[(int)runtimeSize];
            stream.ReadExactly(metadata);
            return TryReadRuntime(metadata, out result);
        }

        internal static bool TryReadRuntime(ReadOnlySpan<byte> data, out ModelTriangleData? result)
        {
            result = null;
            if (!TryReadTables(data, out RuntimeTables tables, out _))
                return false;

            ModelHeader header = tables.Header;
            MdlStructs.LodStruct lod = tables.Lod;
            if (lod.MeshIndex + lod.MeshCount > tables.Meshes.Length)
                return false;

            uint validMask = header.AttributeCount == 32 ? uint.MaxValue : (1u << header.AttributeCount) - 1;
            Dictionary<uint, long> triangles = [];
            foreach (MeshStruct mesh in tables.Meshes.Slice(lod.MeshIndex, lod.MeshCount))
            {
                if (mesh.IndexCount % 3 != 0 || mesh.SubMeshIndex + mesh.SubMeshCount > tables.Parts.Length)
                    return false;

                ulong end = (ulong)mesh.StartIndex + mesh.IndexCount;
                if (end > uint.MaxValue)
                    return false;

                ulong previousEnd = mesh.StartIndex;
                long assignedIndices = 0;
                foreach (MdlStructs.SubmeshStruct part in tables.Parts.Slice(mesh.SubMeshIndex, mesh.SubMeshCount))
                {
                    if (part.IndexCount % 3 != 0 || (part.AttributeIndexMask & ~validMask) != 0)
                        return false;

                    if (part.IndexCount == 0)
                        continue;

                    ulong partEnd = (ulong)part.IndexOffset + part.IndexCount;
                    if (part.IndexOffset < previousEnd || partEnd > end)
                        return false;

                    previousEnd = partEnd;
                    assignedIndices += part.IndexCount;
                    AddTriangles(triangles, part.AttributeIndexMask, part.IndexCount / 3);
                }

                AddTriangles(triangles, 0, (mesh.IndexCount - assignedIndices) / 3);
            }

            ImmutableArray<string>.Builder attributes = ImmutableArray.CreateBuilder<string>(tables.AttributeOffsets.Length);
            foreach (uint offset in tables.AttributeOffsets)
            {
                if (offset >= tables.Strings.Length)
                    return false;

                ReadOnlySpan<byte> name = tables.Strings[(int)offset..];
                int end = name.IndexOf((byte)0);
                if (end < 0)
                    return false;

                attributes.Add(Encoding.UTF8.GetString(name[..end]));
            }

            result = new ModelTriangleData(attributes.MoveToImmutable(), triangles
                .OrderBy(static entry => entry.Key)
                .Select(static entry => new ModelTrianglePart(entry.Key, entry.Value)).ToImmutableArray());
            return true;
        }

        internal static bool TryGetRuntimeMetadataLength(ReadOnlySpan<byte> data, out int metadataLength)
        {
            return TryReadTables(data, out _, out metadataLength);
        }

        private readonly ref struct RuntimeTables(ReadOnlySpan<byte> strings, ModelHeader header, MdlStructs.LodStruct lod,
            ReadOnlySpan<MeshStruct> meshes, ReadOnlySpan<uint> attributeOffsets, ReadOnlySpan<MdlStructs.SubmeshStruct> parts)
        {
            internal readonly ReadOnlySpan<byte> Strings = strings;
            internal readonly ModelHeader Header = header;
            internal readonly MdlStructs.LodStruct Lod = lod;
            internal readonly ReadOnlySpan<MeshStruct> Meshes = meshes;
            internal readonly ReadOnlySpan<uint> AttributeOffsets = attributeOffsets;
            internal readonly ReadOnlySpan<MdlStructs.SubmeshStruct> Parts = parts;
        }

        private static bool TryReadTables(ReadOnlySpan<byte> data, out RuntimeTables tables, out int metadataLength)
        {
            tables = default;
            metadataLength = 0;
            if (data.Length < 8)
                return false;

            uint stringBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (stringBytes > data.Length - 8)
                return false;

            ReadOnlySpan<byte> strings = data.Slice(8, (int)stringBytes);
            int offset = 8 + (int)stringBytes;
            if (!TryReadTable(data, ref offset, 1, out ReadOnlySpan<ModelHeader> headers))
                return false;

            ModelHeader header = headers[0];
            if (header.LodCount is < 1 or > 3 || header.AttributeCount > 32
                || !TrySkip(data, ref offset, header.ElementIdCount * 32)
                || !TryReadTable(data, ref offset, 3, out ReadOnlySpan<MdlStructs.LodStruct> lods))
                return false;

            if ((header.Flags2 & MdlStructs.ModelFlags2.ExtraLodEnabled) != 0
                && !TryReadTable(data, ref offset, 3, out ReadOnlySpan<MdlStructs.ExtraLodStruct> _))
                return false;

            if (!TryReadTable(data, ref offset, header.MeshCount, out ReadOnlySpan<MeshStruct> meshes)
                || !TryReadTable(data, ref offset, header.AttributeCount, out ReadOnlySpan<uint> attributeOffsets)
                || !TryReadTable(data, ref offset, header.TerrainShadowMeshCount, out ReadOnlySpan<MdlStructs.TerrainShadowMeshStruct> _)
                || !TryReadTable(data, ref offset, header.SubmeshCount, out ReadOnlySpan<MdlStructs.SubmeshStruct> parts))
                return false;

            tables = new RuntimeTables(strings, header, lods[0], meshes, attributeOffsets, parts);
            metadataLength = offset;
            return true;
        }

        private static void AddTriangles(Dictionary<uint, long> counts, uint mask, long triangles)
        {
            if (triangles > 0)
                counts[mask] = counts.GetValueOrDefault(mask) + triangles;
        }

        private static bool TrySkip(ReadOnlySpan<byte> data, ref int offset, int length)
        {
            if (length > data.Length - offset)
                return false;

            offset += length;
            return true;
        }

        private static bool TryReadTable<T>(ReadOnlySpan<byte> data, scoped ref int offset, int count, out ReadOnlySpan<T> table)
            where T : unmanaged
        {
            int size = Unsafe.SizeOf<T>();
            if (count > (data.Length - offset) / size)
            {
                table = default;
                return false;
            }

            int length = count * size;
            table = MemoryMarshal.Cast<byte, T>(data.Slice(offset, length));
            offset += length;
            return true;
        }
    }
}
