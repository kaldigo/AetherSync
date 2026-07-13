using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop;
using LightlessSync.Services.CharaData.Models;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.Services.CharaData;

/// <summary> owns overworld marker rendering for remote /gpose lobby users </summary>
internal sealed class GposeLobbyMarkerService
{
    private readonly DalamudUtilService _dalamud;
    private readonly ILogger<GposeLobbyMarkerService> _logger;
    private readonly VfxSpawnManager _vfx;

    public GposeLobbyMarkerService(ILogger<GposeLobbyMarkerService> logger,
        DalamudUtilService dalamud, VfxSpawnManager vfx)
    {
        _logger = logger;
        _dalamud = dalamud;
        _vfx = vfx;
    }

    internal async Task UpdateAsync(GposeLobbySession session, WorldData localWorld, bool isInGpose)
    {
        if (isInGpose)
            return;

        foreach (var user in session.GetUsers())
        {
            if (!user.TryGetPendingWorldData(out var remoteWorld))
                continue;

            try
            {
                await UpdateAsync(session, user, localWorld, remoteWorld).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update GPose lobby marker for {user}", user.UserData.UID);
            }
        }
    }

    internal void MoveActive(IReadOnlyList<GposeLobbyUserData> users, DateTime now)
    {
        foreach (var user in users)
        {
            if (user.TryGetMarkerPosition(now, out var markerId, out var position))
                _vfx.MoveObject(markerId, position);
        }
    }

    internal void Release(Guid? markerId)
    {
        if (markerId is { } id)
            _ = ReleaseAsync(id);
    }

    private async Task UpdateAsync(GposeLobbySession session, GposeLobbyUserData user,
        WorldData localWorld, WorldData remoteWorld)
    {
        if (!NeedsMarker(localWorld, remoteWorld))
        {
            if (user.TakeMarker() is { } existingMarkerId)
                await DespawnAsync(existingMarkerId).ConfigureAwait(false);
            return;
        }

        var position = new Vector3(remoteWorld.PositionX, remoteWorld.PositionY, remoteWorld.PositionZ);
        if (!user.TryBeginMarkerSpawn(out var revision))
        {
            user.UpdateMarkerTarget(position, DateTime.UtcNow);
            return;
        }

        var markerId = await _dalamud.RunOnFrameworkThread(() => _vfx.SpawnObject(position,
            Quaternion.Identity, Vector3.One, 0.5f, 0.1f, 0.5f, 0.9f)).ConfigureAwait(false);
        if (!session.TryCommitMarker(user, markerId, position, revision) && markerId is { } staleMarkerId)
            await DespawnAsync(staleMarkerId).ConfigureAwait(false);
    }

    private async Task ReleaseAsync(Guid markerId)
    {
        try
        {
            await DespawnAsync(markerId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to despawn GPose lobby marker");
        }
    }

    private Task DespawnAsync(Guid markerId)
        => _dalamud.RunOnFrameworkThread(() => _vfx.DespawnObject(markerId));

    internal static bool NeedsMarker(WorldData local, WorldData remote)
        => local.LocationInfo.MapId == remote.LocationInfo.MapId
            && local.LocationInfo.DivisionId == remote.LocationInfo.DivisionId
            && (local.LocationInfo.HouseId != remote.LocationInfo.HouseId
                || local.LocationInfo.WardId != remote.LocationInfo.WardId
                || local.LocationInfo.RoomId != remote.LocationInfo.RoomId
                || local.LocationInfo.InstanceId != remote.LocationInfo.InstanceId
                || local.LocationInfo.ServerId != remote.LocationInfo.ServerId);
}
