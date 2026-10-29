using Brio.API;
using Dalamud.Plugin;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.CharaData.Models;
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
    private readonly ActorObjectService _actors;

    private readonly ApiVersion _apiVersion;

    private readonly SpawnActor _spawnActor;
    private readonly DespawnActor _despawnActor;
    private readonly SetModelTransform _setModelTransform;
    private readonly GetModelTransform _getModelTransform;

    private readonly GetPoseAsJson _getPoseAsJson;
    private readonly LoadPoseFromJson _setPoseFromJson;

    private readonly FreezeActor _freezeActor;
    private readonly FreezePhysics _freezePhysics;

    public IpcCallerBrio(ILogger<IpcCallerBrio> logger, IDalamudPluginInterface dalamudPluginInterface,
        DalamudUtilService dalamudUtilService, ActorObjectService actors, LightlessMediator mediator) : base(logger, mediator, dalamudPluginInterface, BrioDescriptor)
    {
        _logger = logger;
        _dalamudUtilService = dalamudUtilService;
        _actors = actors;

        _apiVersion = new ApiVersion(dalamudPluginInterface);
        _spawnActor = new SpawnActor(dalamudPluginInterface);
        _despawnActor = new DespawnActor(dalamudPluginInterface);

        _setModelTransform = new SetModelTransform(dalamudPluginInterface);
        _getModelTransform = new GetModelTransform(dalamudPluginInterface);

        _getPoseAsJson = new GetPoseAsJson(dalamudPluginInterface);
        _setPoseFromJson = new LoadPoseFromJson(dalamudPluginInterface);

        _freezeActor = new FreezeActor(dalamudPluginInterface);
        _freezePhysics = new FreezePhysics(dalamudPluginInterface);

        CheckAPI();
    }

    internal Task<ActorIdentity?> SpawnActorAsync()
    {
        if (!APIAvailable) return Task.FromResult<ActorIdentity?>(null);
        _logger.LogDebug("Spawning Brio Actor");
        return _dalamudUtilService.RunOnFrameworkThread<ActorIdentity?>(() =>
        {
            if (!APIAvailable) return null;
            var actor = _spawnActor.Invoke(Brio.API.Enums.SpawnFlags.Default, true);
            if (actor is null || !_actors.TryResolveDescriptorByAddressOnFrameworkThread(actor.Address, out var descriptor))
                return null;

            var gameObject = _dalamudUtilService.CreateGposeGameObject(descriptor);
            return gameObject is null ? null : new ActorIdentity(descriptor, gameObject.Name.TextValue);
        });
    }

    internal Task<bool> DespawnActorAsync(ActorIdentity actor)
    {
        if (!APIAvailable) return Task.FromResult(false);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return false;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
            if (gameObject == null) return false;
            _logger.LogDebug("Despawning Brio Actor {actor}", gameObject.Name.TextValue);
            return _despawnActor.Invoke(gameObject);
        });
    }

    internal Task<bool> ApplyTransformAsync(ActorIdentity actor, WorldData data, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable) return Task.FromResult(false);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return false;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
            if (gameObject == null) return false;
            _logger.LogDebug("Applying Transform to Actor {actor}", gameObject.Name.TextValue);
            return _setModelTransform.Invoke(gameObject,
                new Vector3(data.PositionX, data.PositionY, data.PositionZ),
                new Quaternion(data.RotationX, data.RotationY, data.RotationZ, data.RotationW),
                new Vector3(data.ScaleX, data.ScaleY, data.ScaleZ), false);
        }, cancellationToken);
    }

    internal Task<WorldData> GetTransformAsync(ActorIdentity actor)
    {
        if (!APIAvailable) return Task.FromResult(default(WorldData));
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return default;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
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

    internal Task<string?> GetPoseAsync(ActorIdentity actor)
    {
        if (!APIAvailable) return Task.FromResult<string?>(null);
        return _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return null;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
            if (gameObject == null) return null;
            _logger.LogDebug("Getting Pose from Actor {actor}", gameObject.Name.TextValue);
            return _getPoseAsJson.Invoke(gameObject);
        });
    }

    internal async Task SetPoseAsync(ActorIdentity actor, string pose, CancellationToken cancellationToken = default)
    {
        if (!APIAvailable)
        {
            return;
        }

        var currentPoseJson = await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return null;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
            return gameObject == null ? null : _getPoseAsJson.Invoke(gameObject);
        }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(currentPoseJson))
        {
            return;
        }

        var applicablePoseJson = await Task.Run(() => PreparePoseJson(pose, currentPoseJson), cancellationToken)
            .ConfigureAwait(false);
        if (applicablePoseJson is null)
            return;

        await _dalamudUtilService.RunOnFrameworkThread(() =>
        {
            if (!APIAvailable) return false;
            var gameObject = _dalamudUtilService.CreateGposeGameObject(actor.Descriptor);
            if (gameObject == null) return false;
            _logger.LogDebug("Setting Pose to Actor {actor}", gameObject.Name.TextValue);
            _freezeActor.Invoke(gameObject);
            _freezePhysics.Invoke();
            return _setPoseFromJson.Invoke(gameObject, applicablePoseJson, false);
        }, cancellationToken).ConfigureAwait(false);
    }

    internal static string? PreparePoseJson(string pose, string currentPoseJson)
    {
        var applicablePose = JsonNode.Parse(pose);
        if (applicablePose is null)
            return null;

        var modelDifference = JsonNode.Parse(currentPoseJson)?["ModelDifference"];
        if (modelDifference is null)
            return null;

        applicablePose["ModelDifference"] = modelDifference.DeepClone();
        return applicablePose.ToJsonString();
    }

    protected override IpcConnectionState EvaluateState()
    {
        return EvaluateAvailableState(() =>
        {
            var version = _apiVersion.Invoke();
            return version is { Breaking: 3, Feature: >= 0 }
                ? IpcConnectionState.Available
                : IpcConnectionState.VersionMismatch;
        });
    }
}
