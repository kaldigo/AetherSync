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

        _ = Task.Run(() => ApplyAsync(updates, session.Token));
    }

    private IReadOnlyList<GposeActorUpdate> Capture(GposeLobbySession session)
    {
        List<GposeActorUpdate>? updates = null;
        foreach (var user in session.GetUsers())
        {
            try
            {
                if (user.AssignedActor is not { } actor)
                    continue;

                var address = _actors.ResolveAddress(actor);
                if (address != nint.Zero
                    && user.TryTakePendingActorUpdates(actor, out var update))
                {
                    (updates ??= []).Add(update);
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

    private async Task ApplyAsync(IReadOnlyList<GposeActorUpdate> updates, CancellationToken token)
    {
        try
        {
            foreach (var update in updates)
            {
                if (token.IsCancellationRequested)
                    break;

                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, update.AssignmentToken);
                var updateToken = cancellation.Token;
                try
                {
                    updateToken.ThrowIfCancellationRequested();
                    if (update.Pose != null)
                    {
                        await _brio.SetPoseAsync(update.Actor,
                            GposePoseCodec.ToBrioJson(update.Pose), updateToken).ConfigureAwait(false);
                    }
                    if (update.World != null)
                        await _brio.ApplyTransformAsync(update.Actor, update.World.Value, updateToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (updateToken.IsCancellationRequested)
                {
                    if (token.IsCancellationRequested)
                        break;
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
}
