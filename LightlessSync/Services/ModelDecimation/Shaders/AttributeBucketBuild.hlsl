cbuffer AttributeBucketBuildConstants : register(b0)
{
    uint VertexCount;
    uint BucketMask;
    float PositionScale;
    uint InvalidIndex;
};

StructuredBuffer<float3> Positions : register(t0);
RWStructuredBuffer<uint> BucketHeads : register(u0);
RWStructuredBuffer<uint> BucketNext : register(u1);

int3 QuantizePosition(float3 position)
{
    return int3(round(position * PositionScale));
}

uint HashPositionKey(int3 key)
{
    uint x = asuint(key.x * 73856093);
    uint y = asuint(key.y * 19349663);
    uint z = asuint(key.z * 83492791);
    return (x ^ y ^ z) & BucketMask;
}

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint vertexIndex = dispatchThreadId.x;
    if (vertexIndex >= VertexCount)
    {
        return;
    }

    int3 key = QuantizePosition(Positions[vertexIndex]);
    uint bucketIndex = HashPositionKey(key);
    uint previousHead = InvalidIndex;
    InterlockedExchange(BucketHeads[bucketIndex], vertexIndex, previousHead);
    BucketNext[vertexIndex] = previousHead;
}
