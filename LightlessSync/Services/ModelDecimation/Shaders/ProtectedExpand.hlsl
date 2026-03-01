cbuffer ProtectedExpandConstants : register(b0)
{
    uint VertexCount;
    uint TriangleCount;
    uint Padding0;
    uint Padding1;
};

StructuredBuffer<uint> SeedMask : register(t0);
StructuredBuffer<uint> TriangleIndices : register(t1);
RWStructuredBuffer<uint> OutputMask : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint triangleIndex = dispatchThreadId.x;
    if (triangleIndex >= TriangleCount)
    {
        return;
    }

    uint baseIndex = triangleIndex * 3u;
    uint a = TriangleIndices[baseIndex];
    uint b = TriangleIndices[baseIndex + 1u];
    uint c = TriangleIndices[baseIndex + 2u];
    if (a >= VertexCount || b >= VertexCount || c >= VertexCount)
    {
        return;
    }

    if (SeedMask[a] != 0u || SeedMask[b] != 0u || SeedMask[c] != 0u)
    {
        OutputMask[a] = 1u;
        OutputMask[b] = 1u;
        OutputMask[c] = 1u;
    }
}
