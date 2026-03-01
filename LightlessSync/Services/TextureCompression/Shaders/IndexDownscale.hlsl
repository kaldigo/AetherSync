cbuffer DownscaleConstants : register(b0)
{
    uint SrcWidth;
    uint SrcHeight;
    uint DstWidth;
    uint DstHeight;
};

StructuredBuffer<uint> SrcPixels : register(t0);
RWStructuredBuffer<uint> DstPixels : register(u0);

float GetRed(uint color)
{
    return (float)(color & 0xFFu) / 255.0f;
}

uint GetChannel(uint color, uint shift)
{
    return (color >> shift) & 0xFFu;
}

float Quantize(float value)
{
    float clamped = saturate(value);
    return (round(clamped * 16.0f) + 0.5f) / 16.0f;
}

float4 QuantizeSymbols(float4 channel)
{
    return float4(
        Quantize(channel.x),
        Quantize(channel.y),
        Quantize(channel.z),
        Quantize(channel.w));
}

bool AreEqual(float a, float b)
{
    return abs(a - b) <= 1e-5f;
}

float2 ComputeShiftedUv(float2 uv)
{
    float2 shifted = frac(uv);
    shifted.x -= 0.5f;
    if (shifted.x < 0.0f)
    {
        shifted.x += 1.0f;
    }

    shifted.y -= 0.5f;
    if (shifted.y < 0.0f)
    {
        shifted.y += 1.0f;
    }

    return shifted;
}

void ApplySymmetry(inout float4 symbols, inout float2 cellUv, inout int4 order)
{
    if (cellUv.x >= 0.5f)
    {
        symbols = symbols.yxwz;
        order = int4(order.y, order.x, order.w, order.z);
        cellUv.x = 1.0f - cellUv.x;
    }

    if (cellUv.y >= 0.5f)
    {
        symbols = symbols.wzyx;
        order = int4(order.w, order.z, order.y, order.x);
        cellUv.y = 1.0f - cellUv.y;
    }
}

float4 BuildEquality(float4 symbols, float reference)
{
    return float4(
        AreEqual(symbols.x, reference) ? 1.0f : 0.0f,
        AreEqual(symbols.y, reference) ? 1.0f : 0.0f,
        AreEqual(symbols.z, reference) ? 1.0f : 0.0f,
        AreEqual(symbols.w, reference) ? 1.0f : 0.0f);
}

uint BuildSelector(float4 equality, float4 symbols, float2 cellUv)
{
    uint selector = 0u;
    if (equality.x > 0.5f) selector |= 4u;
    if (equality.y > 0.5f) selector |= 8u;
    if (equality.z > 0.5f) selector |= 16u;
    if (AreEqual(symbols.x, symbols.z)) selector |= 2u;
    if (cellUv.x + cellUv.y >= 0.5f) selector |= 1u;
    return selector;
}

float ComputeWeight(float4 equality, float2 cellUv)
{
    return equality.w * (1.0f - cellUv.x) * (1.0f - cellUv.y)
        + equality.x * (1.0f - cellUv.x) * cellUv.y
        + equality.z * cellUv.x * (1.0f - cellUv.y)
        + equality.y * cellUv.x * cellUv.y;
}

bool TryAccumulateSampleWeights(uint colors[4], float2 sampleUv, inout float weights[4])
{
    float4 red = float4(
        GetRed(colors[0]),
        GetRed(colors[1]),
        GetRed(colors[2]),
        GetRed(colors[3]));

    float4 symbols = QuantizeSymbols(red);
    float2 cellUv = ComputeShiftedUv(sampleUv);
    int4 order = int4(0, 1, 2, 3);

    ApplySymmetry(symbols, cellUv, order);

    float4 equality = BuildEquality(symbols, symbols.w);
    uint selector = BuildSelector(equality, symbols, cellUv);

    const uint lut = 0x00000C07u;
    if (((lut >> selector) & 1u) != 0u)
    {
        weights[order.w] += 1.0f;
        return true;
    }

    if (selector == 3u)
    {
        equality = BuildEquality(symbols, symbols.z);
    }

    float weight = ComputeWeight(equality, cellUv);
    if (weight <= 1e-6f)
    {
        return false;
    }

    float factor = 1.0f / weight;
    float wW = equality.w * (1.0f - cellUv.x) * (1.0f - cellUv.y) * factor;
    float wX = equality.x * (1.0f - cellUv.x) * cellUv.y * factor;
    float wZ = equality.z * cellUv.x * (1.0f - cellUv.y) * factor;
    float wY = equality.y * cellUv.x * cellUv.y * factor;

    bool contributed = false;
    if (wW > 0.0f)
    {
        weights[order.w] += wW;
        contributed = true;
    }

    if (wX > 0.0f)
    {
        weights[order.x] += wX;
        contributed = true;
    }

    if (wZ > 0.0f)
    {
        weights[order.z] += wZ;
        contributed = true;
    }

    if (wY > 0.0f)
    {
        weights[order.y] += wY;
        contributed = true;
    }

    return contributed;
}

int IndexOfMax(float values[4])
{
    int bestIndex = -1;
    float bestValue = 0.0f;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        if (values[i] > bestValue)
        {
            bestValue = values[i];
            bestIndex = i;
        }
    }

    return bestIndex;
}

bool IsHigherPriority(uint left, uint right)
{
    uint leftA = GetChannel(left, 24u);
    uint rightA = GetChannel(right, 24u);
    if (leftA != rightA) return leftA > rightA;

    uint leftR = GetChannel(left, 0u);
    uint rightR = GetChannel(right, 0u);
    if (leftR != rightR) return leftR > rightR;

    uint leftG = GetChannel(left, 8u);
    uint rightG = GetChannel(right, 8u);
    if (leftG != rightG) return leftG > rightG;

    uint leftB = GetChannel(left, 16u);
    uint rightB = GetChannel(right, 16u);
    return leftB > rightB;
}

uint PickMajorityColor(uint colors[4])
{
    int counts[4] = { 0, 0, 0, 0 };
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        [unroll]
        for (int j = 0; j < 4; j++)
        {
            if (colors[i] == colors[j])
            {
                counts[i]++;
            }
        }
    }

    int bestIndex = 0;
    [unroll]
    for (int i = 1; i < 4; i++)
    {
        if (counts[i] > counts[bestIndex]
            || (counts[i] == counts[bestIndex] && IsHigherPriority(colors[i], colors[bestIndex])))
        {
            bestIndex = i;
        }
    }

    return colors[bestIndex];
}

groupshared uint SharedSourceTile[16u * 16u];

uint LoadSourcePixel(uint x, uint y)
{
    uint clampedX = min(x, SrcWidth - 1u);
    uint clampedY = min(y, SrcHeight - 1u);
    return SrcPixels[clampedY * SrcWidth + clampedX];
}

void StoreTilePixel(uint localX, uint localY, uint color)
{
    SharedSourceTile[localY * 16u + localX] = color;
}

uint ReadTilePixel(uint localX, uint localY)
{
    return SharedSourceTile[localY * 16u + localX];
}

[numthreads(8, 8, 1)]
void CSMain(
    uint3 dispatchThreadId : SV_DispatchThreadID,
    uint3 groupThreadId : SV_GroupThreadID,
    uint3 groupId : SV_GroupID)
{
    uint tileOriginX = groupId.x * 16u;
    uint tileOriginY = groupId.y * 16u;
    uint tileX = groupThreadId.x * 2u;
    uint tileY = groupThreadId.y * 2u;

    uint sourceX0 = tileOriginX + tileX;
    uint sourceY0 = tileOriginY + tileY;
    StoreTilePixel(tileX, tileY, LoadSourcePixel(sourceX0, sourceY0));
    StoreTilePixel(tileX + 1u, tileY, LoadSourcePixel(sourceX0 + 1u, sourceY0));
    StoreTilePixel(tileX, tileY + 1u, LoadSourcePixel(sourceX0, sourceY0 + 1u));
    StoreTilePixel(tileX + 1u, tileY + 1u, LoadSourcePixel(sourceX0 + 1u, sourceY0 + 1u));
    GroupMemoryBarrierWithGroupSync();

    if (dispatchThreadId.x >= DstWidth || dispatchThreadId.y >= DstHeight)
    {
        return;
    }

    uint topLeft = ReadTilePixel(tileX, tileY);
    uint topRight = ReadTilePixel(tileX + 1u, tileY);
    uint bottomLeft = ReadTilePixel(tileX, tileY + 1u);
    uint bottomRight = ReadTilePixel(tileX + 1u, tileY + 1u);
    uint outputIndex = dispatchThreadId.y * DstWidth + dispatchThreadId.x;

    if (topLeft == topRight
        && topLeft == bottomLeft
        && topLeft == bottomRight)
    {
        DstPixels[outputIndex] = topLeft;
        return;
    }

    uint ordered[4] = { bottomLeft, bottomRight, topRight, topLeft };
    float weights[4] = { 0.0f, 0.0f, 0.0f, 0.0f };
    bool hasContribution = false;

    hasContribution = TryAccumulateSampleWeights(ordered, float2(0.25f, 0.25f), weights) || hasContribution;
    hasContribution = TryAccumulateSampleWeights(ordered, float2(0.75f, 0.25f), weights) || hasContribution;
    hasContribution = TryAccumulateSampleWeights(ordered, float2(0.25f, 0.75f), weights) || hasContribution;
    hasContribution = TryAccumulateSampleWeights(ordered, float2(0.75f, 0.75f), weights) || hasContribution;

    uint outputColor;
    if (hasContribution)
    {
        int bestIndex = IndexOfMax(weights);
        if (bestIndex >= 0 && weights[bestIndex] > 0.0f)
        {
            outputColor = ordered[bestIndex];
        }
        else
        {
            uint fallback[4] = { topLeft, topRight, bottomLeft, bottomRight };
            outputColor = PickMajorityColor(fallback);
        }
    }
    else
    {
        uint fallback[4] = { topLeft, topRight, bottomLeft, bottomRight };
        outputColor = PickMajorityColor(fallback);
    }

    DstPixels[outputIndex] = outputColor;
}
