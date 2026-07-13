using LightlessSync.API.Dto.CharaData;

namespace LightlessSync.Services.CharaData;

/// <summary> validates /gpose lobby pose and transform payloads before local application </summary>
internal static class GposeTransportValidator
{
    internal static bool IsValid(PoseData data)
        => data.Bones != null
            && data.MainHand != null
            && data.OffHand != null
            && IsValid(data.Bones)
            && IsValid(data.MainHand)
            && IsValid(data.OffHand);

    internal static bool IsValid(WorldData data)
        => float.IsFinite(data.PositionX)
            && float.IsFinite(data.PositionY)
            && float.IsFinite(data.PositionZ)
            && float.IsFinite(data.RotationX)
            && float.IsFinite(data.RotationY)
            && float.IsFinite(data.RotationZ)
            && float.IsFinite(data.RotationW)
            && float.IsFinite(data.ScaleX)
            && float.IsFinite(data.ScaleY)
            && float.IsFinite(data.ScaleZ);

    private static bool IsValid(IReadOnlyDictionary<string, BoneData> bones)
    {
        foreach (var (name, bone) in bones)
        {
            if (string.IsNullOrEmpty(name) || !IsValid(bone))
                return false;
        }

        return true;
    }

    private static bool IsValid(BoneData bone)
        => !bone.Exists
            || float.IsFinite(bone.PositionX)
            && float.IsFinite(bone.PositionY)
            && float.IsFinite(bone.PositionZ)
            && float.IsFinite(bone.RotationX)
            && float.IsFinite(bone.RotationY)
            && float.IsFinite(bone.RotationZ)
            && float.IsFinite(bone.RotationW)
            && float.IsFinite(bone.ScaleX)
            && float.IsFinite(bone.ScaleY)
            && float.IsFinite(bone.ScaleZ);
}
