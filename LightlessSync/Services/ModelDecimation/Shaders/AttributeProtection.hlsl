struct BoneWeightData
{
    uint4 Indices;
    float4 Weights;
};

cbuffer AttributeProtectionConstants : register(b0)
{
    uint VertexCount;
    uint BucketMask;
    uint UvChannelCount;
    uint Flags;
    float UvThresholdSq;
    float BoneThreshold;
    float NormalThresholdCos;
    float PositionScale;
    uint UvScalarMask;
    uint Padding0;
    uint Padding1;
    uint Padding2;
};

StructuredBuffer<float3> Positions : register(t0);
StructuredBuffer<uint> BucketHeads : register(t1);
StructuredBuffer<uint> BucketNext : register(t2);
StructuredBuffer<float4> Uv01 : register(t3);
StructuredBuffer<float4> Uv23 : register(t4);
StructuredBuffer<BoneWeightData> BoneWeights : register(t5);
StructuredBuffer<float4> Normals : register(t6);
RWStructuredBuffer<uint> OutputMask : register(u0);

static const uint InvalidBoneIndex = 0xFFFFFFFFu;
static const uint InvalidVertexIndex = 0xFFFFFFFFu;
static const uint AttributeProtectionUv = 1u;
static const uint AttributeProtectionBones = 2u;
static const uint AttributeProtectionNormals = 4u;

float2 GetUvFromPair(float4 uv01, float4 uv23, uint channel)
{
    if (channel == 0u) return uv01.xy;
    if (channel == 1u) return uv01.zw;
    if (channel == 2u) return uv23.xy;
    return uv23.zw;
}

uint GetBoneIndex(BoneWeightData bone, uint slot)
{
    if (slot == 0u) return bone.Indices.x;
    if (slot == 1u) return bone.Indices.y;
    if (slot == 2u) return bone.Indices.z;
    return bone.Indices.w;
}

float GetBoneWeight(BoneWeightData bone, uint slot)
{
    if (slot == 0u) return bone.Weights.x;
    if (slot == 1u) return bone.Weights.y;
    if (slot == 2u) return bone.Weights.z;
    return bone.Weights.w;
}

bool AreUvsSimilar(uint firstVertex, uint currentVertex)
{
    float4 uvA01 = Uv01[firstVertex];
    float4 uvA23 = Uv23[firstVertex];
    float4 uvB01 = Uv01[currentVertex];
    float4 uvB23 = Uv23[currentVertex];

    [loop]
    for (uint channel = 0u; channel < UvChannelCount; channel++)
    {
        float2 uvA = GetUvFromPair(uvA01, uvA23, channel);
        float2 uvB = GetUvFromPair(uvB01, uvB23, channel);
        float deltaX = uvA.x - uvB.x;
        float distanceSq = deltaX * deltaX;
        if ((UvScalarMask & (1u << channel)) == 0u)
        {
            float deltaY = uvA.y - uvB.y;
            distanceSq += deltaY * deltaY;
        }

        if (distanceSq > UvThresholdSq)
        {
            return false;
        }
    }

    return true;
}

bool AreBoneWeightsSimilar(uint firstVertex, uint currentVertex)
{
    if (BoneThreshold <= 0.0f)
    {
        return true;
    }

    BoneWeightData firstBone = BoneWeights[firstVertex];
    BoneWeightData currentBone = BoneWeights[currentVertex];

    float sumA = firstBone.Weights.x + firstBone.Weights.y + firstBone.Weights.z + firstBone.Weights.w;
    float sumB = currentBone.Weights.x + currentBone.Weights.y + currentBone.Weights.z + currentBone.Weights.w;
    float denom = max(sumA, sumB);
    if (denom <= 1e-6f)
    {
        return true;
    }

    float overlap = 0.0f;
    [loop]
    for (uint i = 0u; i < 4u; i++)
    {
        uint index = GetBoneIndex(firstBone, i);
        float weightA = GetBoneWeight(firstBone, i);
        if (index == InvalidBoneIndex || weightA <= 0.0f)
        {
            continue;
        }

        [loop]
        for (uint j = 0u; j < 4u; j++)
        {
            if (GetBoneIndex(currentBone, j) == index)
            {
                float weightB = GetBoneWeight(currentBone, j);
                if (weightB > 0.0f)
                {
                    overlap += min(weightA, weightB);
                }
                break;
            }
        }
    }

    return (overlap / denom) >= BoneThreshold;
}

bool AreNormalsSimilar(uint firstVertex, uint currentVertex)
{
    float3 normalA = Normals[firstVertex].xyz;
    float3 normalB = Normals[currentVertex].xyz;

    float lengthSqA = dot(normalA, normalA);
    float lengthSqB = dot(normalB, normalB);
    if (lengthSqA <= 1e-10f || lengthSqB <= 1e-10f)
    {
        return true;
    }

    normalA *= rsqrt(lengthSqA);
    normalB *= rsqrt(lengthSqB);
    return dot(normalA, normalB) >= NormalThresholdCos;
}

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

bool ArePositionKeysEqual(int3 left, int3 right)
{
    return left.x == right.x
        && left.y == right.y
        && left.z == right.z;
}

[numthreads(64, 1, 1)]
void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint vertexIndex = dispatchThreadId.x;
    if (vertexIndex >= VertexCount)
    {
        return;
    }

    int3 positionKey = QuantizePosition(Positions[vertexIndex]);
    uint otherIndex = BucketHeads[HashPositionKey(positionKey)];
    [loop]
    while (otherIndex != InvalidVertexIndex && otherIndex < VertexCount)
    {
        if (otherIndex > vertexIndex)
        {
            int3 otherKey = QuantizePosition(Positions[otherIndex]);
            if (ArePositionKeysEqual(positionKey, otherKey))
            {
                bool protect = false;
                if ((Flags & AttributeProtectionUv) != 0u)
                {
                    protect = !AreUvsSimilar(vertexIndex, otherIndex);
                }
                if (!protect && (Flags & AttributeProtectionNormals) != 0u)
                {
                    protect = !AreNormalsSimilar(vertexIndex, otherIndex);
                }
                if (!protect && (Flags & AttributeProtectionBones) != 0u)
                {
                    protect = !AreBoneWeightsSimilar(vertexIndex, otherIndex);
                }

                if (protect)
                {
                    OutputMask[vertexIndex] = 1u;
                    OutputMask[otherIndex] = 1u;
                }
            }
        }

        otherIndex = BucketNext[otherIndex];
    }
}
