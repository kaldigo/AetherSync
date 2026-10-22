using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services.CharaData.Models;
using System.Numerics;

namespace LightlessSync.Services.CharaData;

internal readonly struct NearbyPoseSource(PoseEntryExtended pose, bool isOwnData, LocationInfo location)
{
    public readonly PoseEntryExtended Pose = pose;
    public readonly bool IsOwnData = isOwnData;
    public readonly uint TerritoryId = location.TerritoryId;
    public readonly uint MapId = location.MapId;
    public readonly uint ServerId = location.ServerId;
    public readonly uint WardId = location.WardId;
    public readonly uint DivisionId = location.DivisionId;
    public readonly uint HouseId = location.HouseId;
    public readonly uint RoomId = location.RoomId;
}

internal readonly record struct NearbyPoseView(LocationInfo Location, Vector3 PlayerPosition, Vector3 CameraPosition, Vector3 CameraLookAt);
internal readonly record struct NearbyPoseFilterSettings(bool ShowOwnData, bool IgnoreHousingLimits, bool OnlyCurrentServer, int Distance, string UserFilter);
internal readonly record struct NearbyPoseMatch(PoseEntryExtended Pose, float Direction, float Distance);

internal static class NearbyPoseFilter
{
    public static List<NearbyPoseMatch> Calculate(NearbyPoseSource[][] groups, NearbyPoseView view,
        NearbyPoseFilterSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        LocationInfo current = view.Location;
        Vector3 playerPosition = view.PlayerPosition;
        Vector3 cameraPosition = view.CameraPosition;
        int capacity = 0;
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            foreach (ref readonly var source in group.AsSpan())
            {
                if ((settings.ShowOwnData || !source.IsOwnData) && source.TerritoryId == current.TerritoryId)
                    ++capacity;
            }
        }
        List<NearbyPoseMatch> result = new(capacity);
        float cameraYaw = GetCameraYaw(cameraPosition, view.CameraLookAt);
        foreach (var group in groups)
        {
            foreach (ref readonly var source in group.AsSpan())
            {
                token.ThrowIfCancellationRequested();
                if ((!settings.ShowOwnData && source.IsOwnData) || source.TerritoryId != current.TerritoryId)
                    continue;

                Vector3 position = source.Pose.Position;
                float distance = Vector3.Distance(playerPosition, position);
                if (distance > settings.Distance)
                    continue;

                bool housing = source.WardId != 0;
                bool include = (!housing && source.MapId == current.MapId
                        && (!settings.OnlyCurrentServer || source.ServerId == current.ServerId))
                    || (housing
                        && (((settings.IgnoreHousingLimits && !settings.OnlyCurrentServer)
                                || (settings.IgnoreHousingLimits && settings.OnlyCurrentServer) && source.ServerId == current.ServerId)
                            || source.ServerId == current.ServerId)
                        && ((source.HouseId == 0 && source.DivisionId == current.DivisionId
                                && (settings.IgnoreHousingLimits || source.WardId == current.WardId))
                            || (source.HouseId > 0
                                && (settings.IgnoreHousingLimits || (source.HouseId == current.HouseId
                                    && source.WardId == current.WardId && source.DivisionId == current.DivisionId
                                    && source.RoomId == current.RoomId)))));
                if (include)
                    result.Add(new(source.Pose, GetAngleToTarget(cameraPosition, cameraYaw, position), distance));
            }
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static float CalculateYawDegrees(Vector3 direction)
    {
        float yaw = (float)Math.Atan2(-direction.X, direction.Z) * (180f / (float)Math.PI);
        return yaw < 0 ? yaw + 360f : yaw;
    }

    private static float GetCameraYaw(Vector3 position, Vector3 lookAt)
    {
        Vector3 direction = lookAt - position;
        Vector3 horizontal = new(direction.X, 0, direction.Z);
        horizontal = horizontal.LengthSquared() < 1e-10f ? new(0, 0, 1) : Vector3.Normalize(horizontal);
        return CalculateYawDegrees(horizontal);
    }

    private static float GetAngleToTarget(Vector3 cameraPosition, float cameraYaw, Vector3 target)
    {
        Vector3 direction = target - cameraPosition;
        Vector3 horizontal = new(direction.X, 0, direction.Z);
        if (horizontal.LengthSquared() < 1e-10f)
            return 0;
        float angle = CalculateYawDegrees(Vector3.Normalize(horizontal)) - cameraYaw;
        return angle < 0 ? angle + 360f : angle;
    }
}
