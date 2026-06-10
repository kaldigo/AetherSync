using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;
using System.Buffers.Binary;
using System.Globalization;

namespace LightlessSync.Objects.Resources;

/// <summary> validates object scoped model runtime data before xiv parses it </summary>
internal static unsafe class ObjectModelResourceLoadGuard
{
    private const byte NativeModelLoadFailure = 0xF6;

    private const uint ModelVersion3 = 0x01000003;
    private const uint ModelVersion4 = 0x01000004;
    private const uint ModelVersion5 = 0x01000005;
    private const uint ModelVersion6 = 0x01000006;

    // ModelResourceHandle parser reads the parsed mdl version from this field
    private const int ModelVersionOffset = 0xB0;
    private const int StringTableSizeOffset = 0x04;
    private const int StringTableHeaderSize = 0x08;
    private const int ModelHeaderSize = 0x38;

    private const int MeshCountOffset = 0x04;
    private const int AttributeCountOffset = 0x06;
    private const int SubmeshCountOffset = 0x08;
    private const int MaterialCountOffset = 0x0A;
    private const int BoneCountOffset = 0x0C;
    private const int BoneTableCountOffset = 0x0E;
    private const int ShapeCountOffset = 0x10;
    private const int ShapeMeshCountOffset = 0x12;
    private const int ShapeValueCountOffset = 0x14;
    private const int LodCountOffset = 0x16;
    private const int Flags2Offset = 0x1B;
    private const int ElementIdCountOffset = 0x18;
    private const int TerrainShadowMeshCountOffset = 0x1A;
    private const int TerrainShadowSubmeshCountOffset = 0x24;
    private const int NeckMorphCountOffset = 0x2B;
    private const int BoneTableArrayCountTotalOffset = 0x2C;
    private const int ExtendedTableCountOffset = 0x30;

    private const byte ExtraLodFlag = 0x10;

    public static byte FailureResult
        => NativeModelLoadFailure;

    public static ObjectModelResourceValidationResult Validate(ModelResourceHandle* handle)
    {
        if (handle == null)
        {
            return ObjectModelResourceValidationResult.Invalid("model handle is null");
        }

        var resourceHandle = (ResourceHandle*)handle;
        if (handle->ModelData == null)
        {
            return ObjectModelResourceValidationResult.Invalid("model data pointer is null");
        }

        if (!TryResolveModelDataLength(resourceHandle, out uint modelDataLength))
        {
            return ObjectModelResourceValidationResult.Invalid("model data length is zero");
        }

        if (modelDataLength > int.MaxValue)
        {
            return ObjectModelResourceValidationResult.Invalid(
                $"model data length {modelDataLength.ToString(CultureInfo.InvariantCulture)} exceeds managed span limit",
                modelDataLength,
                0);
        }

        var data = new ReadOnlySpan<byte>(handle->ModelData, (int)modelDataLength);
        uint version = *(uint*)((byte*)handle + ModelVersionOffset);
        if (version is < ModelVersion3 or > ModelVersion6)
        {
            return ObjectModelResourceValidationResult.Invalid(
                $"unsupported model version 0x{version.ToString("X8", CultureInfo.InvariantCulture)}",
                modelDataLength,
                version);
        }

        return Validate(data, version, modelDataLength);
    }

    private static ObjectModelResourceValidationResult Validate(ReadOnlySpan<byte> data, uint version, uint modelDataLength)
    {
        if (!TryReadUInt32(data, StringTableSizeOffset, out uint stringTableSize))
        {
            return ObjectModelResourceValidationResult.Invalid("model string table header is truncated", modelDataLength, version);
        }

        ulong modelHeaderOffset = StringTableHeaderSize + (ulong)stringTableSize;
        if (!TryValidateRange(modelHeaderOffset, ModelHeaderSize, (ulong)data.Length, "model header", out string reason))
        {
            return ObjectModelResourceValidationResult.Invalid(reason, modelDataLength, version);
        }

        ModelHeaderCounts counts = ReadHeaderCounts(data, (int)modelHeaderOffset);
        if (counts.LodCount > 3)
        {
            return ObjectModelResourceValidationResult.Invalid(
                $"model lod count {counts.LodCount.ToString(CultureInfo.InvariantCulture)} exceeds supported count 3",
                modelDataLength,
                version);
        }

        if (!TryValidateRuntimeData(data, modelHeaderOffset + ModelHeaderSize, counts, version, out reason))
        {
            return ObjectModelResourceValidationResult.Invalid(reason, modelDataLength, version);
        }

        return ObjectModelResourceValidationResult.Valid(modelDataLength, version);
    }

    private static bool TryValidateRuntimeData(
        ReadOnlySpan<byte> data,
        ulong offset,
        ModelHeaderCounts counts,
        uint version,
        out string reason)
    {
        reason = string.Empty;
        ulong length = (ulong)data.Length;

        if (!TrySkipSection(ref offset, 32ul * counts.ElementIdCount, length, "element ids", out reason)
            || !TrySkipSection(ref offset, (counts.Flags2 & ExtraLodFlag) != 0 ? 300ul : 180ul, length, "lod data", out reason)
            || !TrySkipSection(ref offset, 36ul * counts.MeshCount, length, "meshes", out reason)
            || !TrySkipSection(ref offset, 20ul * counts.TerrainShadowMeshCount, length, "terrain shadow meshes", out reason)
            || !TrySkipSection(ref offset, 4ul * counts.AttributeCount, length, "attribute offsets", out reason)
            || !TrySkipSection(ref offset, 16ul * counts.SubmeshCount, length, "submeshes", out reason)
            || !TrySkipSection(ref offset, 12ul * counts.TerrainShadowSubmeshCount, length, "terrain shadow submeshes", out reason)
            || !TrySkipSection(ref offset, 4ul * counts.MaterialCount, length, "material offsets", out reason)
            || !TrySkipSection(ref offset, 4ul * counts.BoneCount, length, "bone offsets", out reason)
            || !TrySkipSection(ref offset, ComputeBoneTableSize(counts, version), length, "bone tables", out reason)
            || !TrySkipSection(ref offset, 16ul * counts.ShapeCount, length, "shapes", out reason)
            || !TrySkipSection(ref offset, 12ul * counts.ShapeMeshCount, length, "shape meshes", out reason)
            || !TrySkipSection(ref offset, 4ul * counts.ShapeValueCount, length, "shape values", out reason))
        {
            return false;
        }

        if (!TryReadUInt32(data, offset, out uint submeshBoneMapSize))
        {
            reason = "model submesh bone map size is truncated";
            return false;
        }

        if (!TrySkipSection(ref offset, 4, length, "submesh bone map size", out reason)
            || !TrySkipSection(ref offset, submeshBoneMapSize, length, "submesh bone map", out reason)
            || !TrySkipSection(ref offset, 32ul * counts.NeckMorphCount, length, "neck morphs", out reason)
            || !TrySkipSection(ref offset, 16ul * counts.ExtendedTableCount, length, "extended tables", out reason))
        {
            return false;
        }

        if (!TryReadByte(data, offset, out byte boundingBoxPadding))
        {
            reason = "model bounding box padding byte is truncated";
            return false;
        }

        return TrySkipSection(ref offset, 1, length, "bounding box padding byte", out reason)
            && TrySkipSection(ref offset, boundingBoxPadding, length, "bounding box padding", out reason)
            && TrySkipSection(ref offset, ComputeBoundingBoxSize(counts, version), length, "bounding boxes", out reason);
    }

    private static ModelHeaderCounts ReadHeaderCounts(ReadOnlySpan<byte> data, int modelHeaderOffset)
        => new(
            ReadUInt16(data, modelHeaderOffset + MeshCountOffset),
            ReadUInt16(data, modelHeaderOffset + AttributeCountOffset),
            ReadUInt16(data, modelHeaderOffset + SubmeshCountOffset),
            ReadUInt16(data, modelHeaderOffset + MaterialCountOffset),
            ReadUInt16(data, modelHeaderOffset + BoneCountOffset),
            ReadUInt16(data, modelHeaderOffset + BoneTableCountOffset),
            ReadUInt16(data, modelHeaderOffset + ShapeCountOffset),
            ReadUInt16(data, modelHeaderOffset + ShapeMeshCountOffset),
            ReadUInt16(data, modelHeaderOffset + ShapeValueCountOffset),
            data[modelHeaderOffset + LodCountOffset],
            data[modelHeaderOffset + Flags2Offset],
            ReadUInt16(data, modelHeaderOffset + ElementIdCountOffset),
            data[modelHeaderOffset + TerrainShadowMeshCountOffset],
            ReadUInt16(data, modelHeaderOffset + TerrainShadowSubmeshCountOffset),
            data[modelHeaderOffset + NeckMorphCountOffset],
            ReadUInt16(data, modelHeaderOffset + BoneTableArrayCountTotalOffset),
            ReadUInt32(data, modelHeaderOffset + ExtendedTableCountOffset));

    private static bool TryReadUInt32(ReadOnlySpan<byte> data, ulong offset, out uint value)
    {
        value = 0;
        ulong length = (ulong)data.Length;
        if (offset > int.MaxValue || offset > length || sizeof(uint) > length - offset)
        {
            return false;
        }

        value = ReadUInt32(data, (int)offset);
        return true;
    }

    private static bool TryResolveModelDataLength(ResourceHandle* handle, out uint length)
    {
        uint fileSize = handle->FileSize;
        uint fullFileSize = handle->FileSize2;
        length = fileSize == 0 || fullFileSize == 0
            ? Math.Max(fileSize, fullFileSize)
            : Math.Min(fileSize, fullFileSize);
        return length > 0;
    }

    private static bool TryValidateRange(ulong offset, ulong size, ulong length, string section, out string reason)
    {
        reason = string.Empty;
        if (offset > length || size > length - offset)
        {
            reason = string.Create(
                CultureInfo.InvariantCulture,
                $"model {section} range 0x{offset:X}+0x{size:X} exceeds model data length 0x{length:X}");
            return false;
        }

        return true;
    }

    private static bool TryReadByte(ReadOnlySpan<byte> data, ulong offset, out byte value)
    {
        value = 0;
        if (offset > int.MaxValue || offset >= (ulong)data.Length)
        {
            return false;
        }

        value = data[(int)offset];
        return true;
    }

    private static bool TrySkipSection(ref ulong offset, ulong size, ulong length, string section, out string reason)
    {
        reason = string.Empty;
        if (ulong.MaxValue - offset < size)
        {
            reason = $"model {section} offset overflow";
            return false;
        }

        if (!TryValidateRange(offset, size, length, section, out reason))
        {
            return false;
        }

        offset += size;
        return true;
    }

    private static ulong ComputeBoneTableSize(ModelHeaderCounts counts, uint version)
        => ComputeBoneTableSize(counts.BoneTableCount, counts.BoneTableArrayCountTotal, version);

    private static ulong ComputeBoneTableSize(ushort boneTableCount, ushort boneTableArrayCountTotal, uint version)
        => version < ModelVersion6
            ? 132ul * boneTableCount
            : 4ul * boneTableCount + 2ul * boneTableArrayCountTotal;

    private static ulong ComputeBoundingBoxSize(ModelHeaderCounts counts, uint version)
    {
        ulong size = 32;
        if (version >= ModelVersion3)
        {
            size += 64;
        }

        if (version >= ModelVersion4)
        {
            size += 32;
        }

        if (version < ModelVersion5)
        {
            size += 32ul * counts.MeshCount;
        }

        return size + 32ul * counts.BoneCount;
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset)
        => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private readonly record struct ModelHeaderCounts(
        ushort MeshCount,
        ushort AttributeCount,
        ushort SubmeshCount,
        ushort MaterialCount,
        ushort BoneCount,
        ushort BoneTableCount,
        ushort ShapeCount,
        ushort ShapeMeshCount,
        ushort ShapeValueCount,
        byte LodCount,
        byte Flags2,
        ushort ElementIdCount,
        byte TerrainShadowMeshCount,
        ushort TerrainShadowSubmeshCount,
        byte NeckMorphCount,
        ushort BoneTableArrayCountTotal,
        uint ExtendedTableCount);
}

internal readonly record struct ObjectModelResourceValidationResult(bool IsValid, string Reason, uint Length, uint Version)
{
    public static ObjectModelResourceValidationResult Valid(uint length, uint version)
        => new(true, string.Empty, length, version);

    public static ObjectModelResourceValidationResult Invalid(string reason)
        => new(false, reason, 0, 0);

    public static ObjectModelResourceValidationResult Invalid(string reason, uint length, uint version)
        => new(false, reason, length, version);
}
