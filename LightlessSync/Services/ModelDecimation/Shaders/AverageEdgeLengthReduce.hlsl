cbuffer AverageEdgeLengthReduceConstants : register(b0)
{
    uint InputCount;
    uint Padding0;
    uint Padding1;
    uint Padding2;
};

StructuredBuffer<float> InputEdgeSums : register(t0);
StructuredBuffer<uint> InputEdgeCounts : register(t1);
RWStructuredBuffer<float> OutputEdgeSums : register(u0);
RWStructuredBuffer<uint> OutputEdgeCounts : register(u1);

groupshared float SharedSums[128];
groupshared uint SharedCounts[128];

[numthreads(128, 1, 1)]
void CSMain(uint3 groupThreadId : SV_GroupThreadID)
{
    uint localIndex = groupThreadId.x;

    float edgeSum = 0.0f;
    uint edgeCount = 0u;
    [loop]
    for (uint sourceIndex = localIndex; sourceIndex < InputCount; sourceIndex += 128u)
    {
        edgeSum += InputEdgeSums[sourceIndex];
        edgeCount += InputEdgeCounts[sourceIndex];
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

    if (localIndex == 0u)
    {
        OutputEdgeSums[0] = SharedSums[0];
        OutputEdgeCounts[0] = SharedCounts[0];
    }
}
