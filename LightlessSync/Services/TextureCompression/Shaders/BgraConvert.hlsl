cbuffer ConversionConstants : register(b0)
{
    uint SourceWidth;
    uint SourceHeight;
    uint SwizzleMode;
    uint AlphaOptions;
};

StructuredBuffer<uint> SourcePixels : register(t0);
RWStructuredBuffer<uint> DestinationPixels : register(u0);

static const uint SWIZZLE_RGBA_TO_BGRA = 0u;
static const uint SWIZZLE_RGBA_TO_B4G4R4A4 = 1u;
static const uint SWIZZLE_RGBA_TO_B5G5R5A1 = 2u;
static const uint SWIZZLE_RGBA_TO_R8 = 3u;
static const uint SWIZZLE_RGBA_TO_A8 = 4u;
static const uint SWIZZLE_FORCE_ALPHA_FLAG = 0x100u;
static const uint SWIZZLE_OUTPUT_PACKING_SHIFT = 9u;
static const uint SWIZZLE_OUTPUT_PACKING_MASK = 0x3u << SWIZZLE_OUTPUT_PACKING_SHIFT;
static const uint SWIZZLE_OUTPUT_PACKING_NONE = 0u;
static const uint SWIZZLE_OUTPUT_PACKING_16X2 = 1u;
static const uint SWIZZLE_OUTPUT_PACKING_8X4 = 2u;

uint QuantizeChannel(float value, uint levelsMinusOne)
{
    return (uint)round(saturate(value) * levelsMinusOne);
}

uint GetOutputPackingMode()
{
    return (AlphaOptions & SWIZZLE_OUTPUT_PACKING_MASK) >> SWIZZLE_OUTPUT_PACKING_SHIFT;
}

uint ConvertPixel(uint rgba)
{
    uint r = rgba & 0xFF;
    uint g = (rgba >> 8) & 0xFF;
    uint b = (rgba >> 16) & 0xFF;
    uint a = (rgba >> 24) & 0xFF;

    if ((AlphaOptions & SWIZZLE_FORCE_ALPHA_FLAG) != 0u)
    {
        a = AlphaOptions & 0xFFu;
    }

    float rf = (float)r / 255.0f;
    float gf = (float)g / 255.0f;
    float bf = (float)b / 255.0f;

    if (SwizzleMode == SWIZZLE_RGBA_TO_BGRA)
    {
        return b | (g << 8) | (r << 16) | (a << 24);
    }

    if (SwizzleMode == SWIZZLE_RGBA_TO_B4G4R4A4)
    {
        uint b4 = QuantizeChannel(bf, 15u);
        uint g4 = QuantizeChannel(gf, 15u);
        uint r4 = QuantizeChannel(rf, 15u);
        uint a4 = (a * 15u + 127u) / 255u;
        return b4 | (g4 << 4) | (r4 << 8) | (a4 << 12);
    }

    if (SwizzleMode == SWIZZLE_RGBA_TO_B5G5R5A1)
    {
        uint b5 = QuantizeChannel(bf, 31u);
        uint g5 = QuantizeChannel(gf, 31u);
        uint r5 = QuantizeChannel(rf, 31u);
        uint a1 = a >= 128u ? 1u : 0u;
        return b5 | (g5 << 5) | (r5 << 10) | (a1 << 15);
    }

    if (SwizzleMode == SWIZZLE_RGBA_TO_R8)
    {
        return QuantizeChannel(rf, 255u);
    }

    if (SwizzleMode == SWIZZLE_RGBA_TO_A8)
    {
        return a;
    }

    return r | (g << 8) | (b << 16) | (a << 24);
}

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint pixelCount = SourceWidth * SourceHeight;
    if (pixelCount == 0u)
    {
        return;
    }

    uint workIndex = dispatchThreadId.x;
    uint outputPackingMode = GetOutputPackingMode();

    if (outputPackingMode == SWIZZLE_OUTPUT_PACKING_16X2)
    {
        uint outputWordCount = (pixelCount + 1u) >> 1u;
        if (workIndex >= outputWordCount)
        {
            return;
        }

        uint linearIndex = workIndex << 1u;
        uint packed0 = ConvertPixel(SourcePixels[linearIndex]) & 0xFFFFu;
        uint packed1 = packed0;
        uint nextIndex = linearIndex + 1u;
        if (nextIndex < pixelCount)
        {
            packed1 = ConvertPixel(SourcePixels[nextIndex]) & 0xFFFFu;
        }

        DestinationPixels[workIndex] = packed0 | (packed1 << 16);
        return;
    }

    if (outputPackingMode == SWIZZLE_OUTPUT_PACKING_8X4)
    {
        uint outputWordCount = (pixelCount + 3u) >> 2u;
        if (workIndex >= outputWordCount)
        {
            return;
        }

        uint linearIndex = workIndex << 2u;
        uint lastIndex = pixelCount - 1u;
        uint i1 = min(linearIndex + 1u, lastIndex);
        uint i2 = min(linearIndex + 2u, lastIndex);
        uint i3 = min(linearIndex + 3u, lastIndex);
        uint b0 = ConvertPixel(SourcePixels[linearIndex]) & 0xFFu;
        uint b1 = ConvertPixel(SourcePixels[i1]) & 0xFFu;
        uint b2 = ConvertPixel(SourcePixels[i2]) & 0xFFu;
        uint b3 = ConvertPixel(SourcePixels[i3]) & 0xFFu;
        DestinationPixels[workIndex] = b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        return;
    }

    if (workIndex >= pixelCount)
    {
        return;
    }

    DestinationPixels[workIndex] = ConvertPixel(SourcePixels[workIndex]);
}
