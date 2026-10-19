using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Lumina.Data.Parsing;
using Penumbra.GameData.Files.ModelStructs;

namespace LightlessSync.FileFormats
{
    internal readonly ref struct MdlRuntimeTables(
        ReadOnlySpan<byte> strings, ModelHeader header, MdlStructs.LodStruct lod,
        ReadOnlySpan<MeshStruct> meshes, ReadOnlySpan<uint> attributeOffsets,
        ReadOnlySpan<MdlStructs.SubmeshStruct> parts, MdlRuntimeTables.Layout layout)
    {
        internal readonly ReadOnlySpan<byte> Strings = strings;
        internal readonly ModelHeader Header = header;
        internal readonly MdlStructs.LodStruct Lod = lod;
        internal readonly ReadOnlySpan<MeshStruct> Meshes = meshes;
        internal readonly ReadOnlySpan<uint> AttributeOffsets = attributeOffsets;
        internal readonly ReadOnlySpan<MdlStructs.SubmeshStruct> Parts = parts;
        internal readonly Layout TableLayout = layout;

        internal readonly record struct Layout(int ModelHeader, int Lods, int Meshes, int SubMeshes, int End);

        internal static bool TryRead(ReadOnlySpan<byte> data, out MdlRuntimeTables tables)
        {
            tables = default;
            if (data.Length < 8)
                return false;

            uint stringBytes = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            if (stringBytes > data.Length - 8)
                return false;

            ReadOnlySpan<byte> strings = data.Slice(8, (int)stringBytes);
            int offset = 8 + (int)stringBytes;
            int headerOffset = offset;
            if (!TryReadTable(data, ref offset, 1, out ReadOnlySpan<ModelHeader> headers))
                return false;

            ModelHeader header = headers[0];
            if (header.LodCount is < 1 or > 3 || header.AttributeCount > 32
                || !TrySkip(data, ref offset, header.ElementIdCount * 32))
                return false;
            int lodOffset = offset;
            if (!TryReadTable(data, ref offset, 3, out ReadOnlySpan<MdlStructs.LodStruct> lods))
                return false;

            if ((header.Flags2 & MdlStructs.ModelFlags2.ExtraLodEnabled) != 0
                && !TryReadTable(data, ref offset, 3, out ReadOnlySpan<MdlStructs.ExtraLodStruct> _))
                return false;

            int meshOffset = offset;
            if (!TryReadTable(data, ref offset, header.MeshCount, out ReadOnlySpan<MeshStruct> meshes)
                || !TryReadTable(data, ref offset, header.AttributeCount, out ReadOnlySpan<uint> attributeOffsets)
                || !TryReadTable(data, ref offset, header.TerrainShadowMeshCount, out ReadOnlySpan<MdlStructs.TerrainShadowMeshStruct> _))
                return false;
            int subMeshOffset = offset;
            if (!TryReadTable(data, ref offset, header.SubmeshCount, out ReadOnlySpan<MdlStructs.SubmeshStruct> parts))
                return false;

            tables = new MdlRuntimeTables(strings, header, lods[0], meshes, attributeOffsets, parts,
                new Layout(headerOffset, lodOffset, meshOffset, subMeshOffset, offset));
            return true;
        }

        internal static bool TryReadName(ReadOnlySpan<byte> strings, uint offset, out ReadOnlySpan<byte> name)
        {
            name = default;
            if (offset >= strings.Length)
                return false;
            ReadOnlySpan<byte> remaining = strings[(int)offset..];
            int end = remaining.IndexOf((byte)0);
            if (end < 0)
                return false;
            name = remaining[..end];
            return true;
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
