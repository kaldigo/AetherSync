cbuffer ProtectedSeedConstants : register(b0)
{
    uint VertexCount;
    float ThresholdSq;
    uint Padding0;
    uint Padding1;
};

StructuredBuffer<float> DistanceSq : register(t0);
RWStructuredBuffer<uint> OutputMask : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint vertexIndex = dispatchThreadId.x;
    if (vertexIndex >= VertexCount)
    {
        return;
    }

    float distanceSq = DistanceSq[vertexIndex];
    OutputMask[vertexIndex] = distanceSq <= ThresholdSq ? 1u : 0u;
}
