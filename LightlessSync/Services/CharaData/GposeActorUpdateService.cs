using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc;
using LightlessSync.Services.CharaData.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.CharaData;

/// <summary> applies received /gpose lobby pose and transform updates to assigned actors </summary>
internal sealed class GposeActorUpdateService
{
    private readonly GposeActorService _actors;
    private readonly IpcCallerBrio _brio;
    private readonly ILogger<GposeActorUpdateService> _logger;
    private int _running;

    public GposeActorUpdateService(ILogger<GposeActorUpdateService> logger,
        GposeActorService actors, IpcCallerBrio brio)
    {
        _logger = logger;
        _actors = actors;
        _brio = brio;
    }

    internal void ApplyPending(GposeLobbySession? session)
    {
        if (session == null || Interlocked.Exchange(ref _running, 1) != 0)
            return;

        var updates = Capture(session);
        if (updates.Count == 0)
        {
            Volatile.Write(ref _running, 0);
            return;
        }

        _ = ApplyAsync(updates, session.Token);
    }

    private IReadOnlyList<ActorUpdate> Capture(GposeLobbySession session)
    {
        List<ActorUpdate>? updates = null;
        foreach (var user in session.GetUsers())
        {
            try
            {
                if (user.AssignedActor is not { } actor)
                    continue;

                var address = _actors.ResolveAddress(actor);
                if (address != nint.Zero
                    && user.TryTakePendingActorUpdates(actor, out var pose, out var world))
                {
                    (updates ??= []).Add(new ActorUpdate(user.UserData.UID, address, pose, world));
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to capture GPose lobby actor update for {user}",
                    user.UserData.UID);
            }
        }

        return updates ?? [];
    }

    private async Task ApplyAsync(IReadOnlyList<ActorUpdate> updates, CancellationToken token)
    {
        try
        {
            foreach (var update in updates)
            {
                if (token.IsCancellationRequested)
                    break;

                try
                {
                    if (update.Pose != null)
                    {
                        await _brio.SetPoseAsync(update.Address,
                            GposePoseCodec.ToBrioJson(update.Pose)).ConfigureAwait(false);
                    }
                    if (update.World != null)
                        await _brio.ApplyTransformAsync(update.Address, update.World.Value).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to apply GPose lobby update for {user}", update.UID);
                }
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private readonly record struct ActorUpdate(string UID, nint Address, PoseData? Pose, WorldData? World);
}
