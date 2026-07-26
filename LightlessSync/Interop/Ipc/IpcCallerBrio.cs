using Brio.API;
using Dalamud.Plugin;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text.Json.Nodes;

namespace LightlessSync.Interop.Ipc;

public sealed class IpcCallerBrio : IpcServiceBase
{
    private static readonly IpcServiceDescriptor BrioDescriptor = new("Brio", "Brio", new Version(0, 0, 0, 0));

    private readonly ILogger<IpcCallerBrio> _logger;
    private readonly DalamudUtilService _dalamudUtilService;

    private readonly ApiVersion _apiVersion;

    private readonly SpawnActor _spawnActor;
    private readonly DespawnActor _despawnActor;
    private readonly GetAllActors _getAllActors;
    private readonly SetModelTransform _setModelTransform;
    private readonly GetModelTransform _getModelTransform;

    private readonly GetPoseAsJson _getPoseAsJson;
    private readonly LoadPoseFromJson _setPoseFromJson;

    private readonly FreezeActor _freezeActor;
    private readonly FreezePhysics _freezePhysics;

    public IpcCallerBrio(ILogger<IpcCallerBrio> logger, IDalamudPluginInterface dalamudPluginInterface,
        DalamudUtilService dalamudUtilService, LightlessMediator mediator) : base(logger, mediator, dalamudPluginInterface, BrioDescriptor)
    {
        _logger = logger;
        _dalamudUtilService = dalamudUtilService;

        _apiVersion = new ApiVersion(dalamudPluginInterface);
        _spawnActor = new SpawnActor(dalamudPluginInterface);
        _despawnActor = new DespawnActor(dalamudPluginInterface);
        _getAllActors = new GetAllActors(dalamudPluginInterface);

        _setModelTransform = new SetModelTransform(dalamudPluginInterface);
        _getModelTransform = new GetModelTransform(dalamudPluginInterface);

        _getPoseAsJson = new GetPoseAsJson(dalamudPluginInterface);
        _setPoseFromJson = new LoadPoseFromJson(dalamudPluginInterface);

        _freezeActor = new FreezeActor(dalamudPluginInterface);
        _freezePhysics = new FreezePhysics(dalamudPluginInterface);

        CheckAPI();
    }

    public Task<nint> SpawnActorAsync()
    {
        if (!APIAvailable) return Task.FromResult(nint.Zero);
        _logger.LogDebug("Spawning Brio Actor");
        return _dalamudUtilService.RunOnFrameworkThread(() =>
            _spawnActor.Invoke(Brio.API.Enums.SpawnFlags.Default, true)?.Address ?? nint.Zero);
    }

    public Task<bool> DespawnActorAsync(nint address)
    {
        if (!APIAvailable) return Task.FromResult(false);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            if (gameObject == null) return false;
            _logger.LogDebug("Despawning Brio Actor {actor}", gameObject.Name.TextValue);
            return _despawnActor.Invoke(gameObject);
        });
    }

    public IReadOnlyList<nint> GetActorAddresses()
    {
        if (!APIAvailable) return [];
        _dalamudUtilService.EnsureIsOnFramework();

        try
        {
            var actors = _getAllActors.Invoke();
            if (actors == null || actors.Length == 0) return [];

            var addresses = new List<nint>(actors.Length);
            foreach (var actor in actors)
                addresses.Add(actor.Address);
            return addresses;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query Brio actors");
            return [];
        }
    }

    public Task<bool> ApplyTransformAsync(nint address, WorldData data)
    {
        if (!APIAvailable) return Task.FromResult(false);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            if (gameObject == null) return false;
            _logger.LogDebug("Applying Transform to Actor {actor}", gameObject.Name.TextValue);
            return _setModelTransform.Invoke(gameObject,
                new Vector3(data.PositionX, data.PositionY, data.PositionZ),
                new Quaternion(data.RotationX, data.RotationY, data.RotationZ, data.RotationW),
                new Vector3(data.ScaleX, data.ScaleY, data.ScaleZ), false);
        });
    }

    public Task<WorldData> GetTransformAsync(nint address)
    {
        if (!APIAvailable) return Task.FromResult(default(WorldData));
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            if (gameObject == null) return default;

            var data = _getModelTransform.Invoke(gameObject);
            if (data is not { Item1: { } position, Item2: { } rotation, Item3: { } scale })
                return default;

            return new WorldData
            {
                PositionX = position.X,
                PositionY = position.Y,
                PositionZ = position.Z,
                RotationX = rotation.X,
                RotationY = rotation.Y,
                RotationZ = rotation.Z,
                RotationW = rotation.W,
                ScaleX = scale.X,
                ScaleY = scale.Y,
                ScaleZ = scale.Z
            };
        });
    }

    public Task<string?> GetPoseAsync(nint address)
    {
        if (!APIAvailable) return Task.FromResult<string?>(null);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            if (gameObject == null) return null;
            _logger.LogDebug("Getting Pose from Actor {actor}", gameObject.Name.TextValue);
            return _getPoseAsJson.Invoke(gameObject);
        });
    }

    public async Task<bool> SetPoseAsync(nint address, string pose)
    {
        if (!APIAvailable) return false;

        var applicablePose = JsonNode.Parse(pose);
        if (applicablePose == null) return false;

        var currentPoseJson = await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            return gameObject == null ? null : _getPoseAsJson.Invoke(gameObject);
        }).ConfigureAwait(false);
        if (string.IsNullOrEmpty(currentPoseJson)) return false;

        var modelDifference = JsonNode.Parse(currentPoseJson)?["ModelDifference"];
        if (modelDifference == null) return false;
        applicablePose["ModelDifference"] = modelDifference.DeepClone();
        var applicablePoseJson = applicablePose.ToJsonString();

        return await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            var gameObject = _dalamudUtilService.CreateGposeGameObject(address);
            if (gameObject == null) return false;
            _logger.LogDebug("Setting Pose to Actor {actor}", gameObject.Name.TextValue);
            _freezeActor.Invoke(gameObject);
            _freezePhysics.Invoke();
            return _setPoseFromJson.Invoke(gameObject, applicablePoseJson, false);
        }).ConfigureAwait(false);
    }

    protected override IpcConnectionState EvaluateState()
    {
        var state = base.EvaluateState();
        if (state != IpcConnectionState.Available)
        {
            return state;
        }

        try
        {
            var version = _apiVersion.Invoke();
            return version.Breaking == 3 && version.Feature >= 0
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to query Brio IPC version");
            return IpcConnectionState.Error;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
    }
}
