using LightlessSync.API.Dto.CharaData;
using System.Globalization;
using System.Text.Json.Nodes;

namespace LightlessSync.Services.CharaData;

/// <summary> converts Brio's pose JSON to the /gpose lobby transport format </summary>
internal static class GposePoseCodec
{
    internal static string ToBrioJson(PoseData? poseData)
    {
        if (poseData == null) return "{}";

        var node = new JsonObject
        {
            ["Bones"] = CreateBoneObject(poseData.Value.Bones),
            ["MainHand"] = CreateBoneObject(poseData.Value.MainHand),
            ["OffHand"] = CreateBoneObject(poseData.Value.OffHand),
        };
        return node.ToJsonString();
    }

    internal static PoseData FromBrioJson(string json, PoseData? fullPoseData = null)
    {
        var node = JsonNode.Parse(json) ?? throw new InvalidDataException("Brio pose JSON was empty");
        var output = new PoseData
        {
            Bones = ReadBones(node, "Bones", fullPoseData?.Bones),
            MainHand = ReadBones(node, "MainHand", fullPoseData?.MainHand),
            OffHand = ReadBones(node, "OffHand", fullPoseData?.OffHand),
            IsDelta = fullPoseData != null,
        };
        return output;
    }

    internal static bool DeltaEquals(PoseData left, PoseData right)
        => BoneSetsEqual(left.Bones, right.Bones)
            && BoneSetsEqual(left.MainHand, right.MainHand)
            && BoneSetsEqual(left.OffHand, right.OffHand);

    internal static bool ShouldSend(PoseData pose, PoseData? previousDelta, bool force)
    {
        if (force) return true;

        var hasBoneData = pose.Bones.Count != 0 || pose.MainHand.Count != 0 || pose.OffHand.Count != 0;
        if (!pose.IsDelta) return hasBoneData;
        return previousDelta is { } previous ? !DeltaEquals(pose, previous) : hasBoneData;
    }

    private static JsonObject CreateBoneObject(IReadOnlyDictionary<string, BoneData> bones)
    {
        var output = new JsonObject();
        foreach (var (name, bone) in bones)
        {
            output[name] = new JsonObject
            {
                ["Position"] = Format(bone.PositionX, bone.PositionY, bone.PositionZ),
                ["Scale"] = Format(bone.ScaleX, bone.ScaleY, bone.ScaleZ),
                ["Rotation"] = Format(bone.RotationX, bone.RotationY, bone.RotationZ, bone.RotationW),
            };
        }
        return output;
    }

    private static Dictionary<string, BoneData> ReadBones(JsonNode root, string property,
        IReadOnlyDictionary<string, BoneData>? baseline)
    {
        var output = new Dictionary<string, BoneData>(StringComparer.Ordinal);
        var bones = root[property]?.AsObject()
            ?? throw new InvalidDataException($"Brio pose JSON has no {property} object");
        foreach (var (name, value) in bones)
        {
            if (value == null) continue;
            var bone = ReadBone(value);
            if (baseline == null || !baseline.TryGetValue(name, out var previous) || previous != bone)
                output[name] = bone;
        }

        if (baseline != null)
        {
            foreach (var name in baseline.Keys)
            {
                if (!bones.ContainsKey(name))
                    output[name] = new BoneData { Exists = false };
            }
        }
        return output;
    }

    private static BoneData ReadBone(JsonNode node)
    {
        var position = ReadVector(node, "Position", 3);
        var scale = ReadVector(node, "Scale", 3);
        var rotation = ReadVector(node, "Rotation", 4);
        return new BoneData
        {
            Exists = true,
            PositionX = position[0],
            PositionY = position[1],
            PositionZ = position[2],
            ScaleX = scale[0],
            ScaleY = scale[1],
            ScaleZ = scale[2],
            RotationX = rotation[0],
            RotationY = rotation[1],
            RotationZ = rotation[2],
            RotationW = rotation[3],
        };
    }

    private static float[] ReadVector(JsonNode node, string property, int expectedCount)
    {
        var parts = (node[property]?.GetValue<string>()
            ?? throw new InvalidDataException($"Brio pose bone has no {property}"))
            .Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != expectedCount)
            throw new InvalidDataException($"Brio pose {property} has {parts.Length} values instead of {expectedCount}");

        var values = new float[expectedCount];
        for (var i = 0; i < values.Length; i++)
        {
            var value = float.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            if (!float.IsFinite(value))
                throw new InvalidDataException($"Brio pose {property} contains a non-finite value");

            values[i] = float.Round(value, 5);
        }
        return values;
    }

    private static bool BoneSetsEqual(IReadOnlyDictionary<string, BoneData> left,
        IReadOnlyDictionary<string, BoneData> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var (name, bone) in left)
        {
            if (!right.TryGetValue(name, out var other) || bone != other)
                return false;
        }
        return true;
    }

    private static string Format(params float[] values)
        => string.Join(", ", values.Select(static value => value.ToString(CultureInfo.InvariantCulture)));
}
