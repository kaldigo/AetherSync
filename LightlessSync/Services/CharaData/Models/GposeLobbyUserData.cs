using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using Lumina.Excel.Sheets;
using System.Numerics;

namespace LightlessSync.Services.CharaData.Models;

public sealed record GposeLobbyUserData
{
    private readonly GposeUserAppearanceState _appearance = new();
    private readonly GposeMarkerState _marker = new();
    private readonly Lock _operationLock = new();
    private readonly GposeUserPoseState _pose = new();
    private readonly GposeUserWorldState _world = new();

    public GposeLobbyUserData(UserData userData)
    {
        UserData = userData;
    }

    public UserData UserData { get; }
    public CharaDataDownloadDto? CharaData
    {
        get => _appearance.Data;
        set => _appearance.Data = value;
    }
    public PoseData? FullPoseData
    {
        get => _pose.Full;
        set => _pose.Full = value;
    }
    public PoseData? DeltaPoseData
    {
        get => _pose.Delta;
        set => _pose.Delta = value;
    }
    public WorldData? WorldData
    {
        get => _world.Data;
        set => _world.Data = value;
    }
    public DateTime LastUpdatedCharaData => _appearance.LastUpdated;
    public DateTime LastAppliedCharaDataDate => _appearance.LastApplied;
    public string WorldDataDescriptor => _world.Descriptor;
    internal ActorIdentity? AssignedActor => _appearance.Actor;

    public void SetWorldDataDescriptor(DalamudUtilService dalamudUtilService)
        => _world.ResolveDescriptor(dalamudUtilService);

    internal GposeUserResources Reset()
    {
        lock (_operationLock)
        {
            RequestActorDataApply();
            return new GposeUserResources(_appearance.Reset(), _marker.Take());
        }
    }

    internal GposeAppearanceLease? AssignActor(ActorIdentity? actor)
    {
        lock (_operationLock)
        {
            return _appearance.Assign(actor);
        }
    }

    internal bool TryGetApplyRequest(out GposeApplyRequest request)
        => _appearance.TryCreateApplyRequest(out request);

    internal bool TryGetSpawnRequest(out GposeSpawnRequest request)
        => _appearance.TryCreateSpawnRequest(out request);

    internal bool TryCommitAppliedAppearance(GposeAppearanceLease appearance,
        in GposeApplyRequest request, out GposeAppearanceLease? replaced)
    {
        lock (_operationLock)
        {
            if (!_appearance.TryCommit(appearance, request, out replaced))
                return false;

            RequestActorDataApply();
            return true;
        }
    }

    internal bool TryCommitSpawnedAppearance(GposeAppearanceLease appearance,
        in GposeSpawnRequest request, out GposeAppearanceLease? replaced)
    {
        lock (_operationLock)
        {
            if (!_appearance.TryCommit(appearance, request, out replaced))
                return false;

            RequestActorDataApply();
            return true;
        }
    }

    internal bool TryTakePendingActorUpdates(ActorIdentity expectedActor, out GposeActorUpdate update)
    {
        lock (_operationLock)
        {
            if (!_appearance.TryGetAssignment(out var actor, out var revision) || actor != expectedActor)
            {
                update = default;
                return false;
            }

            var pose = _pose.TakePending();
            var world = _world.TakePending();
            if (_appearance.IsAssignment(actor, revision) && (pose != null || world != null))
            {
                update = new GposeActorUpdate(UserData.UID, actor, pose, world, _appearance.ActorUpdateToken);
                return true;
            }

            _pose.RestorePending(pose);
            _world.RestorePending(world);
            update = default;
            return false;
        }
    }

    internal bool TryGetPendingWorldData(out WorldData worldData)
        => _world.TryGetPending(out worldData);

    internal bool TryGetMapMarker(out Vector3 position, out Map map)
        => _world.TryGetMapMarker(out position, out map);

    internal bool TryBeginMarkerSpawn(out long markerRevision)
        => _marker.TryBeginSpawn(out markerRevision);

    internal bool TryCommitMarker(Guid? markerId, Vector3 position, long expectedRevision)
        => _marker.TryCommit(markerId, position, expectedRevision);

    internal void UpdateMarkerTarget(Vector3 position, DateTime now)
        => _marker.SetTarget(position, now);

    internal bool TryGetMarkerPosition(DateTime now, out Guid markerId, out Vector3 position)
        => _marker.TryGetPosition(now, out markerId, out position);

    internal Guid? TakeMarker()
        => _marker.Take();

    private void RequestActorDataApply()
    {
        _pose.RequestApply();
        _world.RequestApply();
    }
}

internal readonly record struct GposeUserResources(GposeAppearanceLease? Appearance, Guid? MarkerId);

internal readonly record struct GposeActorUpdate(string UID, ActorIdentity Actor, PoseData? Pose, WorldData? World,
    CancellationToken AssignmentToken);
