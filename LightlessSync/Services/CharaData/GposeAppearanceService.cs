using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services.CharaData.Models;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.CharaData;

/// <summary> applies /gpose lobby character data and owns its release lifecycle </summary>
internal sealed class GposeAppearanceService
{
    private readonly SemaphoreSlim _operationSemaphore = new(1, 1);
    private readonly CharaDataManager _charaDataManager;
    private readonly ILogger<GposeAppearanceService> _logger;

    public GposeAppearanceService(ILogger<GposeAppearanceService> logger,
        CharaDataManager charaDataManager)
    {
        _logger = logger;
        _charaDataManager = charaDataManager;
    }

    internal Task ApplyAsync(GposeLobbySession session, GposeLobbyUserData user)
    {
        if (!session.TryGetApplyRequest(user, out _))
            return Task.CompletedTask;

        return RunSerializedAsync(session, user, "apply", async () =>
        {
            if (!session.TryGetApplyRequest(user, out var request))
                return;

            var appearance = await ApplyCoreAsync(request.Data, request.Actor).ConfigureAwait(false);
            await CommitAsync(appearance, lease =>
            {
                var accepted = session.TryCommitAppliedAppearance(user, lease, request, out var replaced);
                return new AppearanceCommit(accepted, replaced);
            }).ConfigureAwait(false);
        });
    }

    internal Task SpawnAsync(GposeLobbySession session, GposeLobbyUserData user)
    {
        if (!session.TryGetSpawnRequest(user, out _))
            return Task.CompletedTask;

        return RunSerializedAsync(session, user, "spawn", async () =>
        {
            if (!session.TryGetSpawnRequest(user, out var request))
                return;

            var appearance = await SpawnCoreAsync(request.Data).ConfigureAwait(false);
            await CommitAsync(appearance, lease =>
            {
                var accepted = session.TryCommitSpawnedAppearance(user, lease, request, out var replaced);
                return new AppearanceCommit(accepted, replaced);
            }).ConfigureAwait(false);
        });
    }

    internal void Release(GposeAppearanceLease? appearance)
    {
        if (appearance != null)
            _ = ReleaseAsync(appearance);
    }

    private async Task RunSerializedAsync(GposeLobbySession session, GposeLobbyUserData user,
        string operation, Func<Task> action)
    {
        var token = session.Token;
        try
        {
            await _operationSemaphore.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to {operation} GPose lobby appearance for {user}",
                operation, user.UserData.UID);
        }
        finally
        {
            _operationSemaphore.Release();
        }
    }

    private async Task CommitAsync(GposeAppearanceLease? appearance,
        Func<GposeAppearanceLease, AppearanceCommit> commit)
    {
        if (appearance == null)
            return;

        var retained = false;
        try
        {
            var result = commit(appearance);
            if (!result.Accepted)
                return;

            retained = true;
            Release(result.Replaced);
        }
        finally
        {
            if (!retained)
                await ReleaseAsync(appearance).ConfigureAwait(false);
        }
    }

    private async Task<GposeAppearanceLease?> ApplyCoreAsync(CharaDataDownloadDto data, ActorIdentity actor)
    {
        var previous = _charaDataManager.GetHandledChara(actor);
        await _charaDataManager.ApplyCharaData(data, actor).ConfigureAwait(false);
        var handled = _charaDataManager.GetHandledChara(actor);
        return handled == null || ReferenceEquals(handled, previous) ? null : CreateLease(handled);
    }

    private async Task<GposeAppearanceLease?> SpawnCoreAsync(CharaDataDownloadDto data)
    {
        var handled = await _charaDataManager.SpawnAndApplyData(data).ConfigureAwait(false);
        return handled == null ? null : CreateLease(handled);
    }

    private GposeAppearanceLease CreateLease(HandledCharaDataEntry handled)
        => new(handled, _charaDataManager.ReleaseCharaAsync);

    private async Task ReleaseAsync(GposeAppearanceLease appearance)
    {
        try
        {
            await appearance.ReleaseAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release GPose appearance");
        }
    }

    private readonly record struct AppearanceCommit(bool Accepted, GposeAppearanceLease? Replaced);
}
