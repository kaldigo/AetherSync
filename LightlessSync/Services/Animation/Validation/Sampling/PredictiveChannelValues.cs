using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace LightlessSync.Services.Animation;

internal static class PredictiveChannelValues
{
    internal static bool RangeIsFinite(float scale, float offset)
        => float.IsFinite(Dequantize(-8192, scale, offset)) && float.IsFinite(Dequantize(8191, scale, offset));

    internal static bool IsFinite(ReadOnlySpan<byte> data, int firstEnd, int secondEnd, int samples, float scale, float offset)
    {
        Span<short> values = stackalloc short[16];
        Decode(data, firstEnd, secondEnd, values);
        for (int i = 0; i < samples; ++i)
            if (!float.IsFinite(Dequantize(values[i], scale, offset))) return false;
        return true;
    }

    internal static void Decode(ReadOnlySpan<byte> data, int firstEnd, int secondEnd, Span<short> values)
    {
        DecodeHalf(data.Slice(firstEnd - 16, 16), values[..8]);
        DecodeHalf(data.Slice(secondEnd - 16, 16), values[8..16]);
        for (int pass = 0; pass < 3; ++pass)
            for (int i = 1; i < 16; ++i)
                values[i] = unchecked((short)(values[i] + values[i - 1]));
        for (int i = 0; i < 16; ++i)
            values[i] = (short)(values[i] >> 2);
    }

    private static void DecodeHalf(ReadOnlySpan<byte> bytes, Span<short> values)
    {
        UInt128 bits = BinaryPrimitives.ReadUInt128BigEndian(bytes);
        for (int i = 0; i < 8; i += 2)
        {
            int width = (int)(bits & 15) + 2;
            int shift = (16 - width) & 31;
            values[i] = (short)(unchecked((short)((int)((bits >> 2) & 0xFFFC) << shift)) >> shift);
            ushort second = unchecked((ushort)((uint)(bits >> (width + 2)) << 2));
            values[i + 1] = (short)(unchecked((short)(second << shift)) >> shift);
            bits >>= 2 * width;
        }
    }

    private static float Dequantize(short value, float scale, float offset)
        => Sse.AddScalar(Sse.MultiplyScalar(Vector128.CreateScalar((float)value), Vector128.CreateScalar(scale)),
            Vector128.CreateScalar(offset)).ToScalar();
}
