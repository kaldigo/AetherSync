using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LightlessSync.Services.Animation;

internal static class QuantizedPayloadValidator
{
    internal static AnimationRejection? Validate(ReadOnlySpan<byte> data, ref long remainingValues)
    {
        if (data.Length < QuantizedAnimationHeader.Size) return Bad("Quantized header is truncated");

        QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);
        int headerSize = header.HeaderSize, bones = header.SerializedTransformMaskCount, floats = header.SerializedFloatMaskCount;
        int frames = header.FrameCount, stride = header.FrameSize;

        if (frames < 1 || (header.HasDynamicFrames && frames < 2)) return Bad("Quantized frame count cannot supply the sampled frames");

        if (headerSize < QuantizedAnimationHeader.Size || headerSize > data.Length || (long)headerSize + (long)frames * stride > data.Length)
            return Bad("Quantized frame span leaves the data array");

        long flagsEnd = Math.Max((long)QuantizedAnimationHeader.Size + Math.Max(4, (bones + 3) & ~3),
            (long)QuantizedAnimationHeader.Size + bones + Math.Max(4, (floats + 3) & ~3));

        if (flagsEnd > data.Length) return Bad("Quantized flag reads leave the data array");

        int staticScalars = header.StaticTransformCount;
        int dynamicScalars = header.DynamicTransformCount;
        int staticRotationIndices = header.StaticRotationIndicesOffset;
        int dynamicRotationIndices = header.DynamicRotationIndicesOffset;
        int staticRotationValues = header.StaticRotationValuesOffset;
        int staticFloatIndices = header.StaticFloatIndicesOffset;
        int staticFloatValues = header.StaticFloatValuesOffset;

        if (!RotationExtent(data, staticRotationIndices, header.StaticRotationCount, bones * 3, out int staticRotationBytes)
            || !RotationExtent(data, dynamicRotationIndices, header.DynamicRotationCount, bones * 3, out int dynamicRotationBytes))
            return Bad("Quantized quaternion indices are truncated or a batch can write outside its pose");

        if (!SpanFits(data, staticRotationValues, staticRotationBytes))
            return Bad("Quantized static quaternion payload is truncated");

        if (!StaticScalarsFit(data, header.StaticIndicesOffset, header.StaticValuesOffset, staticScalars, bones * 12)
            || !StaticScalarsFit(data, staticFloatIndices, staticFloatValues, header.StaticFloatCount, floats))
            return Bad("Quantized static scalar payload is truncated");

        int dynamicFloats = header.DynamicFloatCount;
        int dynamicIndices = header.DynamicIndicesOffset;
        int offsets = header.DynamicOffsetsOffset, scales = header.DynamicScalesOffset;

        if (!DynamicScalarsFit(data, dynamicIndices, scales, offsets, dynamicScalars, bones * 12)
            || !DynamicScalarsFit(data, header.DynamicFloatIndicesOffset,
                header.DynamicFloatScalesOffset, header.DynamicFloatOffsetsOffset, dynamicFloats, floats))
            return Bad("Quantized scalar decoder reads outside its arrays or writes outside its pose");

        int lastFrame = headerSize + (frames - 1) * stride;

        if (!SpanFits(data, lastFrame, 2L * dynamicScalars)
            || !SpanFits(data, lastFrame + 2 * dynamicScalars + 6 * header.DynamicRotationCount, 2L * dynamicFloats)
            || !SpanFits(data, lastFrame + 2 * dynamicScalars, dynamicRotationBytes))
            return Bad("Quantized frame decoder payload is truncated");

        if (!RotationBatchesFinite(data, staticRotationIndices, staticRotationValues, header.StaticRotationCount, bones * 3))
            return Bad("Quantized static quaternion batch produces a nonfinite component");

        if (!StaticScalarsFinite(data, header.StaticIndicesOffset, header.StaticValuesOffset, staticScalars, bones * 12)
            || !StaticScalarsFinite(data, staticFloatIndices, staticFloatValues, header.StaticFloatCount, floats))
            return Bad("Quantized static scalar copies a nonfinite value");

        long values = (long)frames * (dynamicScalars + dynamicFloats + header.DynamicRotationCount)
            + staticScalars + header.StaticFloatCount + header.StaticRotationCount;

        if (values > remainingValues)
            return new(AnimationRejectionKind.LimitExceeded, "Quantized decoded values exceed the validation work budget");

        remainingValues -= values;

        if (dynamicScalars + dynamicFloats != 0)
            for (int frame = 0; frame < frames; ++frame)
                if (!DynamicScalarsFinite(data, headerSize + frame * stride, offsets, scales, dynamicScalars)
                    || !DynamicScalarsFinite(data, headerSize + frame * stride + 2 * dynamicScalars + 6 * header.DynamicRotationCount,
                        header.DynamicFloatOffsetsOffset, header.DynamicFloatScalesOffset, dynamicFloats))
                    return Bad($"Quantized frame {frame} scalar decodes to a nonfinite value");

        if (dynamicRotationBytes != 0)
            for (int frame = 0; frame < frames; ++frame)
                if (!RotationBatchesFinite(data, dynamicRotationIndices, headerSize + frame * stride + 2 * dynamicScalars,
                    header.DynamicRotationCount, bones * 3))
                    return Bad($"Quantized frame {frame} quaternion batch produces a nonfinite component");

        return null;
    }

    private static bool RotationBatchesFinite(ReadOnlySpan<byte> data, int indices, int values, int count, int limit)
    {
        Vector128<float> scale = Vector128.Create(BitConverter.Int32BitsToSingle(0x383507C7));
        Vector128<float> offset = Vector128.Create(BitConverter.Int32BitsToSingle(unchecked((int)0xBF3504F3)));

        for (int i = 0; i < (count & ~3) - 4; i += 4)
        {
            if (Word(data, indices + 2 * (i + 3)) >= limit) break;

            for (int lane = 0; lane < 4; ++lane)
            {
                int at = values + 6 * (i + lane);
                Vector128<float> packed = Vector128.Create((float)(Word(data, at) & 0x7FFF),
                    Word(data, at + 2) & 0x7FFF, Word(data, at + 4) & 0x7FFF, 0);
                Vector128<float> decoded = Sse.Add(Sse.Multiply(packed, scale), offset);
                float x = decoded.GetElement(0), y = decoded.GetElement(1), z = decoded.GetElement(2);
                float residual = 1f - ((y * y + x * x) + z * z);

                if (!(residual > 0)) return false;
            }
        }

        return true;
    }

    private static bool DynamicScalarsFit(ReadOnlySpan<byte> data, int indices, int scales, int offsets, int count, int limit)
    {
        if (count == 0) return true;

        if (!SpanFits(data, indices, 2L * count) || !SpanFits(data, scales, 4L * count)
            || !SpanFits(data, offsets, 4L * count)) return false;

        for (int i = 0; i < count; ++i)
            if (Word(data, indices + 2 * i) >= limit) return false;

        return true;
    }

    private static bool StaticScalarsFinite(ReadOnlySpan<byte> data, int indices, int values, int count, int limit)
    {
        for (int i = 0; i < count; ++i)
        {
            if (Word(data, indices + 2 * i) >= limit) break;

            if (!float.IsFinite(BinaryPrimitives.ReadSingleLittleEndian(data[(values + 4 * i)..]))) return false;
        }

        return true;
    }

    private static bool DynamicScalarsFinite(ReadOnlySpan<byte> data, int values, int offsets, int scales, int count)
    {
        for (int i = 0; i < count; ++i)
        {
            Vector128<float> value = Vector128.CreateScalar((float)Word(data, values + 2 * i));
            Vector128<float> scale = Vector128.CreateScalar(BinaryPrimitives.ReadSingleLittleEndian(data[(scales + 4 * i)..]));
            Vector128<float> offset = Vector128.CreateScalar(BinaryPrimitives.ReadSingleLittleEndian(data[(offsets + 4 * i)..]));
            float decoded = Sse.AddScalar(Sse.MultiplyScalar(value, scale), offset).ToScalar();

            if (!float.IsFinite(decoded)) return false;
        }

        return true;
    }

    private static bool StaticScalarsFit(ReadOnlySpan<byte> data, int indices, int values, int count, int limit)
    {
        for (int i = 0; i < count; ++i)
        {
            if (!SpanFits(data, indices + 2 * i, 2)) return false;

            if (Word(data, indices + 2 * i) >= limit) return true;

            if (!SpanFits(data, values + 4 * i, 4)) return false;
        }

        return true;
    }

    private static bool SpanFits(ReadOnlySpan<byte> data, int offset, long length)
        => length == 0 || (offset >= 0 && offset <= data.Length && length <= data.Length - offset);

    private static bool RotationExtent(ReadOnlySpan<byte> data, int offset, int count, int limit, out int bytes)
    {
        bytes = 0;
        if (count == 0) return true;

        if (offset < 0 || offset > data.Length || count > (data.Length - offset) / 2) return false;

        int i = 0;
        for (; i < (count & ~3) - 4; i += 4)
        {
            if (Word(data, offset + 2 * (i + 3)) >= limit) break;
            for (int lane = 0; lane < 3; ++lane)
                if (Word(data, offset + 2 * (i + lane)) >= limit) return false;
            bytes = 6 * i + 28;
        }

        for (; i < count; ++i)
        {
            if (Word(data, offset + 2 * i) >= limit) break;
            bytes = Math.Max(bytes, 6 * i + 6);
        }

        return true;
    }

    private static int Word(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
    private static AnimationRejection Bad(string reason) => new(AnimationRejectionKind.Malformed, reason);
}
