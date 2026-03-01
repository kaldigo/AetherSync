cbuffer AverageEdgeLengthConstants : register(b0)
{
    uint TriangleCount;
    uint VertexCount;
    uint GroupCount;
    uint Padding;
};

StructuredBuffer<float3> Positions : register(t0);
StructuredBuffer<uint> Indices : register(t1);
RWStructuredBuffer<float> GroupEdgeSums : register(u0);
RWStructuredBuffer<uint> GroupEdgeCounts : register(u1);

groupshared float SharedSums[128];
groupshared uint SharedCounts[128];

[numthreads(128, 1, 1)]
void CSMain(
    uint3 dispatchThreadId : SV_DispatchThreadID,
    uint3 groupThreadId : SV_GroupThreadID,
    uint3 groupId : SV_GroupID)
{
    uint localIndex = groupThreadId.x;
    uint triangleIndex = dispatchThreadId.x;

    float edgeSum = 0.0f;
    uint edgeCount = 0u;

    if (triangleIndex < TriangleCount)
    {
        uint baseIndex = triangleIndex * 3u;
        uint i0 = Indices[baseIndex];
        uint i1 = Indices[baseIndex + 1u];
        uint i2 = Indices[baseIndex + 2u];

        if (i0 < VertexCount && i1 < VertexCount && i2 < VertexCount)
        {
            float3 p0 = Positions[i0];
            float3 p1 = Positions[i1];
            float3 p2 = Positions[i2];

            edgeSum = length(p0 - p1) + length(p1 - p2) + length(p2 - p0);
            edgeCount = 3u;
        }
    }

    SharedSums[localIndex] = edgeSum;
    SharedCounts[localIndex] = edgeCount;
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint stride = 64u; stride > 0u; stride >>= 1u)
    {
        if (localIndex < stride)
        {
            SharedSums[localIndex] += SharedSums[localIndex + stride];
            SharedCounts[localIndex] += SharedCounts[localIndex + stride];
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (localIndex == 0u && groupId.x < GroupCount)
    {
        GroupEdgeSums[groupId.x] = SharedSums[0];
        GroupEdgeCounts[groupId.x] = SharedCounts[0];
    }
}
