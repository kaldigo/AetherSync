using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LightlessSync.Services.Animation;

internal static partial class QuantizedPayloadValidator
{
    internal static AnimationRejection? Validate(ReadOnlySpan<byte> data, ref long remainingValues)
    {
        if (data.Length < QuantizedAnimationHeader.Size) return Bad("Quantized header is truncated");

        QuantizedAnimationHeader header = MemoryMarshal.Read<QuantizedAnimationHeader>(data);
        int headerSize = header.HeaderSize, bones = header.SerializedTransformMaskCount, floats = header.SerializedFloatMaskCount;
        int frames = header.FrameCount, stride = header.FrameSize;

        if (!TryValidateLayout(data, bones, floats, out int dynamicRotationBytes, out SkeletonMappingValidationFailure failure))
            return Bad(failure.Reason);

        int staticScalars = header.StaticTransformCount, dynamicScalars = header.DynamicTransformCount;
        int staticRotationIndices = header.StaticRotationIndicesOffset, dynamicRotationIndices = header.DynamicRotationIndicesOffset;
        int staticRotationValues = header.StaticRotationValuesOffset;
        int staticFloatIndices = header.StaticFloatIndicesOffset, staticFloatValues = header.StaticFloatValuesOffset;
        int dynamicFloats = header.DynamicFloatCount;
        int offsets = header.DynamicOffsetsOffset, scales = header.DynamicScalesOffset;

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

    private static int Word(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);
    private static AnimationRejection Bad(string reason) => new(AnimationRejectionKind.Malformed, reason);
}
