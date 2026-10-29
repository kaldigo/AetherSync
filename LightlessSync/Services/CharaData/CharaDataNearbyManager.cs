using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Services.CharaData;
using LightlessSync.Interop;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.Services;

public sealed class CharaDataNearbyManager : DisposableMediatorSubscriberBase
{
    public readonly record struct NearbyCharaDataEntry
    {
        public float Direction { get; init; }
        public float Distance { get; init; }
    }

    private readonly DalamudUtilService _dalamudUtilService;
    private readonly Dictionary<PoseEntryExtended, NearbyCharaDataEntry> _nearbyData = [];
    private readonly Dictionary<PoseEntryExtended, Guid> _poseVfx = [];
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly CharaDataConfigService _charaDataConfigService;
    private sealed record SharedPoseData(KeyValuePair<UserData, NearbyPoseSource[]>[] Groups, NearbyPoseSource[][] Poses, bool HasForeignPoses);
    private SharedPoseData _sharedPoseData = new([], [], false);
    private readonly CancellationTokenSource _filterLifetime = new();
    private readonly CancellationToken _filterToken;
    private int _inputVersion;
    private int _disposed;
    private string _userNoteFilter = string.Empty;
    private readonly VfxSpawnManager _vfxSpawnManager;
    private bool _computeNearbyData;
    private sealed record FilterWork(SharedPoseData Snapshot, int Version, nint Address, NearbyPoseView View,
        NearbyPoseFilterSettings Settings, HashSet<UserData>? Matched, Task<List<NearbyPoseMatch>?> Result);
    private FilterWork? _filterWork;
    private (Guid VfxId, PoseEntryExtended Pose)? _hoveredVfx = null;
    private DateTime _lastExecutionTime = DateTime.UtcNow;
    private readonly Lock _sharedDataUpdateLock = new();
    public CharaDataNearbyManager(ILogger<CharaDataNearbyManager> logger, LightlessMediator mediator,
        DalamudUtilService dalamudUtilService, VfxSpawnManager vfxSpawnManager,
        ServerConfigurationManager serverConfigurationManager,
        CharaDataConfigService charaDataConfigService) : base(logger, mediator)
    {
        mediator.Subscribe<FrameworkUpdateMessage>(this, (_) => HandleFrameworkUpdate());
        mediator.Subscribe<CutsceneFrameworkUpdateMessage>(this, (_) => HandleFrameworkUpdate());
        _dalamudUtilService = dalamudUtilService;
        _vfxSpawnManager = vfxSpawnManager;
        _serverConfigurationManager = serverConfigurationManager;
        _charaDataConfigService = charaDataConfigService;
        _filterToken = _filterLifetime.Token;
        mediator.Subscribe<DalamudLogoutMessage>(this, _ => Interlocked.Increment(ref _inputVersion));
        mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => Interlocked.Increment(ref _inputVersion));
        mediator.Subscribe<ActiveServerChangedMessage>(this, _ => Interlocked.Increment(ref _inputVersion));
        mediator.Subscribe<GposeStartMessage>(this, (_) => ClearAllVfx());
    }

    public bool ComputeNearbyData
    {
        get => _computeNearbyData;
        set
        {
            if (_computeNearbyData != value)
                Interlocked.Increment(ref _inputVersion);
            _computeNearbyData = value;
            if (!value)
                SetHoveredVfx(null);
        }
    }

    public IDictionary<PoseEntryExtended, NearbyCharaDataEntry> NearbyData => _nearbyData;

    public string UserNoteFilter
    {
        get => _userNoteFilter;
        set
        {
            value ??= string.Empty;
            if (string.Equals(_userNoteFilter, value, StringComparison.Ordinal))
                return;
            _userNoteFilter = value;
            Interlocked.Increment(ref _inputVersion);
        }
    }

    private bool CanShowWisps => _dalamudUtilService.IsLoggedIn && !_dalamudUtilService.IsZoning
        && !_dalamudUtilService.IsInGpose && !_dalamudUtilService.IsInCombat
        && !_dalamudUtilService.IsPerforming && !_dalamudUtilService.IsInInstance;

    public void UpdateSharedData(Dictionary<string, CharaDataMetaInfoExtendedDto?> newData)
    {
        lock (_sharedDataUpdateLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            Dictionary<UserData, List<NearbyPoseSource>> groups = [];
            bool hasForeignPoses = false;
            foreach (var data in newData.Values)
            {
                if (data == null)
                    continue;
                foreach (var pose in data.PoseExtended)
                {
                    if (!pose.HasPoseData || !pose.HasWorldData || pose.WorldData is not { } world)
                        continue;
                    if (!groups.TryGetValue(data.Uploader, out var sources))
                        groups[data.Uploader] = sources = [];
                    sources.Add(new(pose, data.IsOwnData, world.LocationInfo));
                    hasForeignPoses |= !data.IsOwnData;
                }
            }

            var entries = groups.Select(static group => new KeyValuePair<UserData, NearbyPoseSource[]>(group.Key, [.. group.Value])).ToArray();
            Volatile.Write(ref _sharedPoseData, new(entries, entries.Select(static group => group.Value).ToArray(), hasForeignPoses));
            Interlocked.Increment(ref _inputVersion);
        }
    }

    internal void SetHoveredVfx(PoseEntryExtended? hoveredPose)
    {
        if (hoveredPose != null && !CanShowWisps)
            hoveredPose = null;

        if (hoveredPose == _hoveredVfx?.Pose)
            return;

        if (_hoveredVfx is { } previous)
            _vfxSpawnManager.DespawnObject(previous.VfxId);
        _hoveredVfx = null;

        if (hoveredPose != null)
        {
            var vfxGuid = _vfxSpawnManager.SpawnObject(hoveredPose.Position, hoveredPose.Rotation, Vector3.One * 4, 1, 0.2f, 0.2f, 1f);
            if (vfxGuid != null)
                _hoveredVfx = (vfxGuid.Value, hoveredPose);
        }
    }

    protected override void Dispose(bool disposing)
    {
        Interlocked.Exchange(ref _disposed, 1);
        _filterLifetime.Cancel();
        _filterLifetime.Dispose();
        base.Dispose(disposing);
        ClearAllVfx();
    }

    private void ClearAllVfx()
    {
        SetHoveredVfx(null);
        ClearPoseVfx();
    }

    private void ClearPoseVfx()
    {
        foreach (var vfx in _poseVfx)
        {
            _vfxSpawnManager.DespawnObject(vfx.Value);
        }
        _poseVfx.Clear();
    }

    internal bool MatchesUserFilter(UserData user)
    {
        return string.IsNullOrWhiteSpace(UserNoteFilter)
            || (user.Alias?.Contains(UserNoteFilter, StringComparison.OrdinalIgnoreCase) ?? false)
            || user.UID.Contains(UserNoteFilter, StringComparison.OrdinalIgnoreCase)
            || (_serverConfigurationManager.GetNoteForUid(user.UID)?.Contains(UserNoteFilter, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private NearbyPoseFilterSettings CaptureFilterSettings()
    {
        var config = _charaDataConfigService.Current;
        return new(config.NearbyShowOwnData, config.NearbyIgnoreHousingLimitations,
            config.NearbyOwnServerOnly, config.NearbyDistanceFilter, UserNoteFilter);
    }

    private void StartFilter(Vector3 cameraPos, Vector3 cameraLookAt)
    {
        var player = _dalamudUtilService.GetPlayerCharacter();
        if (player == null)
        {
            _nearbyData.Clear();
            ClearAllVfx();
            return;
        }

        nint address = player.Address;
        LocationInfo location = _dalamudUtilService.GetMapData();
        NearbyPoseView view = new(location, player.Position, cameraPos, cameraLookAt);
        NearbyPoseFilterSettings settings = CaptureFilterSettings();
        SharedPoseData snapshot = Volatile.Read(ref _sharedPoseData);
        int version = Volatile.Read(ref _inputVersion);
        HashSet<UserData>? matched = null;
        NearbyPoseSource[][] groups = snapshot.Poses;
        if (!string.IsNullOrWhiteSpace(settings.UserFilter))
        {
            matched = [];
            List<NearbyPoseSource[]> filtered = [];
            foreach (var group in snapshot.Groups)
            {
                if (MatchesUserFilter(group.Key))
                {
                    matched.Add(group.Key);
                    filtered.Add(group.Value);
                }
            }
            groups = [.. filtered];
        }

        if (groups.Length == 0 || (!settings.ShowOwnData && !snapshot.HasForeignPoses))
        {
            _nearbyData.Clear();
            ClearPoseVfx();
            return;
        }

        Task<List<NearbyPoseMatch>?> result = Task.Run(() =>
        {
            try
            {
                return (List<NearbyPoseMatch>?)NearbyPoseFilter.Calculate(groups, view, settings, _filterToken);
            }
            catch (OperationCanceledException) when (_filterToken.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Could not filter nearby poses");
                return null;
            }
        }, _filterToken);
        _filterWork = new(snapshot, version, address, view, settings, matched, result);
    }

    private void CompleteFilter()
    {
        if (_filterWork is not { Result.IsCompleted: true } work)
            return;
        _filterWork = null;
        if (work.Result.IsCanceled || work.Result.GetAwaiter().GetResult() is not { } result
            || work.Version != Volatile.Read(ref _inputVersion)
            || !ReferenceEquals(work.Snapshot, Volatile.Read(ref _sharedPoseData))
            || !_dalamudUtilService.IsLoggedIn || _dalamudUtilService.IsZoning
            || (!ComputeNearbyData && !_charaDataConfigService.Current.NearbyShowAlways)
            || work.Settings != CaptureFilterSettings()
            || work.View.Location != _dalamudUtilService.GetMapData()
            || _dalamudUtilService.GetPlayerCharacter()?.Address != work.Address)
            return;
        if (work.Matched != null && work.Snapshot.Groups.Any(group => work.Matched.Contains(group.Key) != MatchesUserFilter(group.Key)))
            return;

        _nearbyData.Clear();
        foreach (var match in result)
            _nearbyData[match.Pose] = new() { Direction = match.Direction, Distance = match.Distance };
        if (_charaDataConfigService.Current.NearbyDrawWisps && CanShowWisps)
            ManageWispsNearby();
        else
            ClearPoseVfx();
    }

    private unsafe void HandleFrameworkUpdate()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        CompleteFilter();
        if (_lastExecutionTime.AddSeconds(0.5) > DateTime.UtcNow) return;
        _lastExecutionTime = DateTime.UtcNow;
        if (!_dalamudUtilService.IsLoggedIn || _dalamudUtilService.IsZoning
            || (!ComputeNearbyData && !_charaDataConfigService.Current.NearbyShowAlways))
        {
            Interlocked.Increment(ref _inputVersion);
            _nearbyData.Clear();
            ClearAllVfx();
            return;
        }

        if (!CanShowWisps)
            ClearAllVfx();
        else if (!_charaDataConfigService.Current.NearbyDrawWisps)
            ClearPoseVfx();

        var cameraManager = CameraManager.Instance();
        var camera = cameraManager == null ? null : cameraManager->CurrentCamera;
        if (camera == null)
        {
            _nearbyData.Clear();
            ClearAllVfx();
            return;
        }
        Vector3 cameraPos = new(camera->Position.X, camera->Position.Y, camera->Position.Z);
        Vector3 lookAt = new(camera->LookAtVector.X, camera->LookAtVector.Y, camera->LookAtVector.Z);

        if (_filterWork == null)
            StartFilter(cameraPos, lookAt);
    }

    internal void ManageWispsNearby()
    {
        foreach (var data in _nearbyData.Keys)
        {
            if (_poseVfx.ContainsKey(data)) continue;

            Guid? vfxGuid;
            if (data.MetaInfo.IsOwnData)
            {
                vfxGuid = _vfxSpawnManager.SpawnObject(data.Position, data.Rotation, Vector3.One * 2, 0.8f, 0.5f, 0.0f, 0.7f);
            }
            else
            {
                vfxGuid = _vfxSpawnManager.SpawnObject(data.Position, data.Rotation, Vector3.One * 2);
            }
            if (vfxGuid != null)
            {
                _poseVfx[data] = vfxGuid.Value;
            }
        }

        foreach (var data in _poseVfx)
        {
            if (!_nearbyData.ContainsKey(data.Key) && _poseVfx.Remove(data.Key, out var guid))
            {
                _vfxSpawnManager.DespawnObject(guid);
            }
        }
    }
}
