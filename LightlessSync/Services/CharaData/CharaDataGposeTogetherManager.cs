using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.CharaData;

internal sealed class CharaDataGposeTogetherManager : DisposableMediatorSubscriberBase
{
    private readonly GposeActorUpdateService  _actorUpdates;
    private readonly GposeAppearanceService   _appearance;
    private readonly DalamudUtilService       _dalamud;
    private readonly GposeLobbyMarkerService  _markers;
    private readonly GposeLobbyPublisher      _publisher;
    private readonly GposeLobbyTransport      _transport;

    private readonly SemaphoreSlim _lifecycleSemaphore = new(1, 1);
    private readonly Lock _sessionLock = new();
    private GposeLobbySession? _session;
    private int _disposed;
    private int _lobbyRevision;

    public CharaDataGposeTogetherManager(ILogger<CharaDataGposeTogetherManager> logger,
        LightlessMediator mediator, GposeActorUpdateService actorUpdates,
        GposeAppearanceService appearance, DalamudUtilService dalamud,
        GposeLobbyMarkerService markers, GposeLobbyPublisher publisher,
        GposeLobbyTransport transport) : base(logger, mediator)
    {
        _actorUpdates = actorUpdates;
        _appearance   = appearance;
        _dalamud      = dalamud;
        _markers      = markers;
        _publisher    = publisher;
        _transport    = transport;

        Mediator.Subscribe<GposeLobbyUserJoin>(this, msg => OnUserJoinLobby(msg.UserData));
        Mediator.Subscribe<GPoseLobbyUserLeave>(this, msg => OnUserLeaveLobby(msg.UserData));
        Mediator.Subscribe<GPoseLobbyReceiveCharaData>(this, msg => OnReceiveCharaData(msg.CharaDataDownloadDto));
        Mediator.Subscribe<GPoseLobbyReceivePoseData>(this, msg => OnReceivePoseData(msg.UserData, msg.PoseData));
        Mediator.Subscribe<GPoseLobbyReceiveWorldData>(this, msg => OnReceiveWorldData(msg.UserData, msg.WorldData));
        Mediator.Subscribe<ConnectedMessage>(this, _ => ReconnectLobby());
        Mediator.Subscribe<GposeStartMessage>(this, _ => ResetForGposeTransition());
        Mediator.Subscribe<GposeEndMessage>(this, _ => ResetForGposeTransition());
        Mediator.Subscribe<FrameworkUpdateMessage>(this, _ =>
            _markers.MoveActive(GetSession()?.GetUsers() ?? [], DateTime.UtcNow));
        Mediator.Subscribe<FrameworkTickMessage>(this, _ =>
        {
            if (_dalamud.IsInGpose)
                _actorUpdates.ApplyPending(GetSession());
        });
        Mediator.Subscribe<DisconnectedMessage>(this, _ => ClearLobby());
    }

    public string CurrentGPoseLobbyId => GetSession()?.LobbyId ?? string.Empty;
    public string? LastGPoseLobbyId { get; private set; }
    public IReadOnlyList<GposeLobbyUserData> UsersInLobby => GetSession()?.GetUsers() ?? [];

    public (bool SameMap, bool SameServer, bool SameEverything) IsOnSameMapAndServer(
        GposeLobbyUserData user)
    {
        var local = GetSession()?.Outbound.LastSentWorld?.LocationInfo;
        var remote = user.WorldData?.LocationInfo;
        return local is { } localLocation && remote is { } remoteLocation
            ? (remoteLocation.MapId == localLocation.MapId,
                remoteLocation.ServerId == localLocation.ServerId,
                remoteLocation == localLocation)
            : default;
    }

    public Task PushCharacterDownloadDto()
        => GetSession() is { } session
            ? _publisher.PushCharacterAsync(session)
            : Task.CompletedTask;

    internal void CreateNewLobby()
        => QueueLobbyOperation(CreateNewLobbyAsync);

    internal void JoinGPoseLobby(string lobbyId)
        => QueueLobbyOperation(() => JoinGPoseLobbyAsync(lobbyId));

    internal void LeaveGPoseLobby()
        => QueueLobbyOperation(LeaveGPoseLobbyAsync);

    public Task ApplyCharaData(GposeLobbyUserData user)
        => GetSession() is { } session
            ? _appearance.ApplyAsync(session, user)
            : Task.CompletedTask;

    internal Task SpawnAndApplyData(GposeLobbyUserData user)
        => GetSession() is { } session
            ? _appearance.SpawnAsync(session, user)
            : Task.CompletedTask;

    internal void AssignActor(GposeLobbyUserData user, ActorIdentity? actor)
    {
        var session = GetSession();
        if (session != null && session.TryAssignActor(user, actor, out var released))
            _appearance.Release(released);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing)
            return;

        Interlocked.Exchange(ref _disposed, 1);
        Interlocked.Increment(ref _lobbyRevision);
        CloseCurrentSession();
    }

    private void ReconnectLobby()
    {
        var session = GetSession();
        if (session is { UserCount: > 0 })
            JoinGPoseLobby(session.LobbyId);
        else
            LeaveGPoseLobby();
    }

    private async Task CreateNewLobbyAsync()
    {
        var revision = Interlocked.Increment(ref _lobbyRevision);
        CloseCurrentSession();
        await _transport.RunExclusiveAsync(async api =>
        {
            var lobbyId = await api.GposeLobbyCreate().ConfigureAwait(false);
            if (string.IsNullOrEmpty(lobbyId))
                return;
            if (!TryStartSession(revision, lobbyId, []))
                await api.GposeLobbyLeave().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task JoinGPoseLobbyAsync(string lobbyId)
    {
        if (string.IsNullOrWhiteSpace(lobbyId))
            return;

        var revision = Interlocked.Increment(ref _lobbyRevision);
        await _transport.RunExclusiveAsync(async api =>
        {
            var users = await api.GposeLobbyJoin(lobbyId).ConfigureAwait(false);
            if (!IsCurrentRevision(revision))
            {
                await api.GposeLobbyLeave().ConfigureAwait(false);
                return;
            }

            CloseCurrentSession();
            LastGPoseLobbyId = string.Empty;
            if (users.Count == 0 || !TryStartSession(revision, lobbyId, users))
                await api.GposeLobbyLeave().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task LeaveGPoseLobbyAsync()
    {
        var revision = Interlocked.Increment(ref _lobbyRevision);
        var session = GetSession();
        await _transport.RunExclusiveAsync(async api =>
        {
            if (!await api.GposeLobbyLeave().ConfigureAwait(false) || !IsCurrentRevision(revision))
                return;

            if (session is { UserCount: > 0 })
                LastGPoseLobbyId = session.LobbyId;
            CloseCurrentSession(session);
        }).ConfigureAwait(false);
    }

    private void ClearLobby()
    {
        Interlocked.Increment(ref _lobbyRevision);
        CloseCurrentSession();
    }

    private void ResetForGposeTransition()
    {
        var session = GetSession();
        if (session == null)
            return;

        session.Outbound.ResetForGposeTransition();
        foreach (var user in session.GetUsers())
            Release(user.Reset());
    }

    private void OnReceiveCharaData(CharaDataDownloadDto data)
    {
        if (!TryGetUser(data.Uploader.UID, out var session, out var user))
            return;

        user.CharaData = data;
        if (user.AssignedActor != null)
            _ = _appearance.ApplyAsync(session, user);
    }

    private void OnReceivePoseData(UserData sender, PoseData pose)
    {
        if (!GposeTransportValidator.IsValid(pose))
        {
            Logger.LogWarning("Ignored invalid GPose lobby pose data from {user}", sender.UID);
            return;
        }
        if (!TryGetUser(sender.UID, out _, out var user))
            return;

        if (pose.IsDelta)
            user.DeltaPoseData = pose;
        else
            user.FullPoseData = pose;
    }

    private void OnReceiveWorldData(UserData sender, WorldData world)
    {
        if (!GposeTransportValidator.IsValid(world))
        {
            Logger.LogWarning("Ignored invalid GPose lobby world data from {user}", sender.UID);
            return;
        }
        if (!TryGetUser(sender.UID, out _, out var user))
            return;

        user.WorldData = world;
        _ = ResolveWorldDescriptorAsync(user);
    }

    private async Task ResolveWorldDescriptorAsync(GposeLobbyUserData user)
    {
        try
        {
            await user.SetWorldDataDescriptor(_dalamud).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resolve GPose lobby world data for {user}", user.UserData.UID);
        }
    }

    private void OnUserJoinLobby(UserData data)
    {
        var session = GetSession();
        if (session == null || !session.TryAddOrReplaceUser(data, out var replaced))
            return;

        if (replaced != null)
            ReleaseLobbyUser(replaced);
        _ = _publisher.PushCharacterAsync(session);
    }

    private void OnUserLeaveLobby(UserData data)
    {
        var session = GetSession();
        if (session != null && session.TryRemoveUser(data.UID, out var user))
            ReleaseLobbyUser(user);
    }

    private bool TryGetUser(string uid, out GposeLobbySession session, out GposeLobbyUserData user)
    {
        var current = GetSession();
        if (current != null && current.TryGetUser(uid, out user!))
        {
            session = current;
            return true;
        }

        session = null!;
        user = null!;
        return false;
    }

    private bool TryStartSession(int revision, string lobbyId, IReadOnlyList<UserData> users)
    {
        var session = new GposeLobbySession(lobbyId);
        foreach (var user in users)
            session.TryAddOrReplaceUser(user, out _);

        lock (_sessionLock)
        {
            if (!IsCurrentRevision(revision))
            {
                session.Dispose();
                return false;
            }

            _session = session;
        }

        _publisher.Start(session);
        return true;
    }

    private GposeLobbySession? GetSession()
    {
        lock (_sessionLock)
        {
            return _session is { IsActive: true } ? _session : null;
        }
    }

    private void CloseCurrentSession(GposeLobbySession? expected = null)
    {
        GposeLobbySession? session;
        lock (_sessionLock)
        {
            if (expected != null && !ReferenceEquals(_session, expected))
                return;

            session = _session;
            _session = null;
        }

        if (session == null)
            return;

        foreach (var user in session.Close())
            ReleaseLobbyUser(user);
        session.Dispose();
    }

    private void ReleaseLobbyUser(GposeLobbyUserData user)
        => Release(user.Reset());

    private void Release(GposeUserResources resources)
    {
        _markers.Release(resources.MarkerId);
        _appearance.Release(resources.Appearance);
    }

    private void QueueLobbyOperation(Func<Task> operation)
        => _ = RunLobbyOperationAsync(operation);

    private async Task RunLobbyOperationAsync(Func<Task> operation)
    {
        await _lifecycleSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) == 0)
                await operation().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "GPose lobby operation failed");
        }
        finally
        {
            _lifecycleSemaphore.Release();
        }
    }

    private bool IsCurrentRevision(int revision)
        => revision == Volatile.Read(ref _lobbyRevision) && Volatile.Read(ref _disposed) == 0;
}
