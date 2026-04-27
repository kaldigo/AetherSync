cbuffer AverageEdgeLengthReduceConstants : register(b0)
{
    uint InputCount;
    uint Padding0;
    uint Padding1;
    uint Padding2;
};

StructuredBuffer<float> InputEdgeSums : register(t0);
StructuredBuffer<uint> InputEdgeCounts : register(t1);
RWStructuredBuffer<uint> OutputReduceData : register(u0);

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
        OutputReduceData[0] = asuint(SharedSums[0]);
        OutputReduceData[1] = SharedCounts[0];
    }
}
