struct BodyTriangle
{
    float3 A;
    float3 B;
    float3 C;
    float3 Min;
    float3 Max;
};

struct BodyCellEntry
{
    int3 Key;
    uint Start;
    uint Count;
    uint Occupied;
    uint Padding0;
    uint Padding1;
};

StructuredBuffer<BodyTriangle> BodyTriangles : register(t0);
StructuredBuffer<float3> QueryPositions : register(t1);
StructuredBuffer<BodyCellEntry> BodyCellTable : register(t2);
StructuredBuffer<uint> BodyCellTriangleIndices : register(t3);
StructuredBuffer<int4> BodyCellOffsets : register(t4);
RWStructuredBuffer<float> OutputDistances : register(u0);

cbuffer BodyDistanceConstants : register(b0)
{
    uint QueryCount;
    uint Radius;
    uint CellTableMask;
    uint TriangleCount;
    float MaxDistanceSq;
    float CellSizeInv;
    uint TriangleIndexCount;
    uint CellOffsetCount;
    uint OutputStartIndex;
    uint Padding0;
    uint Padding1;
    uint Padding2;
};

float PointTriangleDistanceSq(float3 p, float3 a, float3 b, float3 c)
{
    float3 ab = b - a;
    float3 ac = c - a;
    float3 ap = p - a;
    float d1 = dot(ab, ap);
    float d2 = dot(ac, ap);
    if (d1 <= 0.0f && d2 <= 0.0f)
    {
        float3 diff = p - a;
        return dot(diff, diff);
    }

    float3 bp = p - b;
    float d3 = dot(ab, bp);
    float d4 = dot(ac, bp);
    if (d3 >= 0.0f && d4 <= d3)
    {
        float3 diff = p - b;
        return dot(diff, diff);
    }

    float vc = d1 * d4 - d3 * d2;
    if (vc <= 0.0f && d1 >= 0.0f && d3 <= 0.0f)
    {
        float v = d1 / (d1 - d3);
        float3 proj = a + v * ab;
        float3 diff = p - proj;
        return dot(diff, diff);
    }

    float3 cp = p - c;
    float d5 = dot(ab, cp);
    float d6 = dot(ac, cp);
    if (d6 >= 0.0f && d5 <= d6)
    {
        float3 diff = p - c;
        return dot(diff, diff);
    }

    float vb = d5 * d2 - d1 * d6;
    if (vb <= 0.0f && d2 >= 0.0f && d6 <= 0.0f)
    {
        float w = d2 / (d2 - d6);
        float3 proj = a + w * ac;
        float3 diff = p - proj;
        return dot(diff, diff);
    }

    float va = d3 * d6 - d5 * d4;
    if (va <= 0.0f && (d4 - d3) >= 0.0f && (d5 - d6) >= 0.0f)
    {
        float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
        float3 proj = b + w * (c - b);
        float3 diff = p - proj;
        return dot(diff, diff);
    }

    float denom = 1.0f / (va + vb + vc);
    float v2 = vb * denom;
    float w2 = vc * denom;
    float3 projPoint = a + ab * v2 + ac * w2;
    float3 delta = p - projPoint;
    return dot(delta, delta);
}

uint HashCell(int3 key)
{
    uint x = asuint(key.x * 73856093);
    uint y = asuint(key.y * 19349663);
    uint z = asuint(key.z * 83492791);
    return (x ^ y ^ z) & CellTableMask;
}

bool TryFindCell(int3 key, out BodyCellEntry entry)
{
    uint slot = HashCell(key);
    [loop]
    for (uint probe = 0; probe <= CellTableMask; probe++)
    {
        entry = BodyCellTable[slot];
        if (entry.Occupied == 0u)
        {
            return false;
        }

        if (entry.Key.x == key.x
            && entry.Key.y == key.y
            && entry.Key.z == key.z)
        {
            return true;
        }

        slot = (slot + 1u) & CellTableMask;
    }

    entry = BodyCellTable[0];
    return false;
}

float PointAabbDistanceSq(float3 samplePos, float3 aabbMin, float3 aabbMax)
{
    float3 zero = float3(0.0f, 0.0f, 0.0f);
    float3 below = max(aabbMin - samplePos, zero);
    float3 above = max(samplePos - aabbMax, zero);
    float3 delta = below + above;
    return dot(delta, delta);
}

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint queryIndex = dispatchThreadId.x;
    if (queryIndex >= QueryCount)
    {
        return;
    }

    float3 query = QueryPositions[queryIndex];
    float minDistanceSq = 3.402823466e+38f;
    int3 baseCell = int3(floor(query * CellSizeInv));
    bool done = false;
    float cellSize = rcp(max(CellSizeInv, 1e-6f));
    float cellSizeSq = cellSize * cellSize;

    [loop]
    for (uint offsetIndex = 0u; offsetIndex < CellOffsetCount && !done; offsetIndex++)
    {
        int4 offsetData = BodyCellOffsets[offsetIndex];
        float cellLowerBoundSq = (float)offsetData.w * cellSizeSq;
        if (cellLowerBoundSq > minDistanceSq)
        {
            break;
        }

        int3 cellKey = baseCell + offsetData.xyz;
        float3 cellMin = float3(cellKey) * cellSize;
        float3 cellMax = cellMin + cellSize;
        float cellDistanceSq = PointAabbDistanceSq(query, cellMin, cellMax);
        if (cellDistanceSq > minDistanceSq)
        {
            continue;
        }

        BodyCellEntry cell;
        if (!TryFindCell(cellKey, cell))
        {
            continue;
        }

        uint start = cell.Start;
        uint end = min(cell.Start + cell.Count, TriangleIndexCount);
        [loop]
        for (uint idx = start; idx < end; idx++)
        {
            uint triangleIndex = BodyCellTriangleIndices[idx];
            if (triangleIndex >= TriangleCount)
            {
                continue;
            }

            BodyTriangle tri = BodyTriangles[triangleIndex];
            if (PointAabbDistanceSq(query, tri.Min, tri.Max) > minDistanceSq)
            {
                continue;
            }

            float distanceSq = PointTriangleDistanceSq(query, tri.A, tri.B, tri.C);
            if (distanceSq < minDistanceSq)
            {
                minDistanceSq = distanceSq;
                if (minDistanceSq <= MaxDistanceSq)
                {
                    done = true;
                    break;
                }
            }
        }
    }

    OutputDistances[OutputStartIndex + queryIndex] = minDistanceSq;
}
