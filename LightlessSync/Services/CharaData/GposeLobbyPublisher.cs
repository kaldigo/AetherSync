using LightlessSync.API.Data;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.Interop.Ipc;
using LightlessSync.Services.CharaData.Models;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.Services.CharaData;

/// <summary> captures and publishes the local /gpose lobby state </summary>
internal sealed class GposeLobbyPublisher
{
    private readonly IpcCallerBrio _brio;
    private readonly CharaDataFileHandler _charaDataFileHandler;
    private readonly CharaDataManager _charaDataManager;
    private readonly DalamudUtilService _dalamud;
    private readonly GposeActorService _gposeActors;
    private readonly ILogger<GposeLobbyPublisher> _logger;
    private readonly GposeLobbyMarkerService _markers;
    private readonly GposeLobbyTransport _transport;

    public GposeLobbyPublisher(ILogger<GposeLobbyPublisher> logger, IpcCallerBrio brio,
        CharaDataFileHandler charaDataFileHandler, CharaDataManager charaDataManager,
        DalamudUtilService dalamud, GposeActorService gposeActors,
        GposeLobbyMarkerService markers, GposeLobbyTransport transport)
    {
        _logger = logger;
        _brio = brio;
        _charaDataFileHandler = charaDataFileHandler;
        _charaDataManager = charaDataManager;
        _dalamud = dalamud;
        _gposeActors = gposeActors;
        _markers = markers;
        _transport = transport;
    }

    internal void Start(GposeLobbySession session)
    {
        _ = RunAsync(session, () => PublishWorldAsync(session), "world data worker");
        _ = RunAsync(session, () => PublishPoseAsync(session), "pose data worker");
        _ = PushCharacterAsync(session);
    }

    internal Task PushCharacterAsync(GposeLobbySession session)
        => RunAsync(session, () => PushCharacterCoreAsync(session), "push character data");

    private async Task PushCharacterCoreAsync(GposeLobbySession session)
    {
        try
        {
            await session.CharacterDataPushSemaphore.WaitAsync(session.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!session.IsActive)
        {
            return;
        }

        try
        {
            var playerData = await _charaDataFileHandler.CreatePlayerData().ConfigureAwait(false);
            if (playerData == null || !session.IsActive)
                return;

            var created = session.Outbound.CharacterData;
            if (!string.Equals(playerData.DataHash.Value, created?.ApiData.DataHash.Value,
                StringComparison.Ordinal))
            {
                created = (playerData, await CreateCharacterDataAsync(session, playerData).ConfigureAwait(false));
                session.Outbound.CharacterData = created;
            }

            session.Outbound.ForceResend();
            if (created is { } current)
            {
                await _transport.SendAsync(session, api =>
                    api.TryGposeLobbyPushCharacterData(current.Dto)).ConfigureAwait(false);
            }
        }
        finally
        {
            session.CharacterDataPushSemaphore.Release();
        }
    }

    private async Task<CharaDataDownloadDto> CreateCharacterDataAsync(GposeLobbySession session,
        CharacterData playerData)
    {
        var replacements = playerData.FileReplacements[API.Data.Enum.ObjectKind.Player];
        var files = CharaDataFileHandler.NormalizeFileGamePathEntries(replacements
            .Where(static file => string.IsNullOrEmpty(file.FileSwapPath))
            .SelectMany(static file => file.GamePaths,
                static (file, path) => new GamePathEntry(file.Hash, path)));
        var swaps = CharaDataFileHandler.NormalizeFileSwapEntries(replacements
            .Where(static file => !string.IsNullOrEmpty(file.FileSwapPath))
            .SelectMany(static file => file.GamePaths,
                static (file, path) => new GamePathEntry(file.FileSwapPath, path)));
        await _charaDataManager.UploadFiles(files).ConfigureAwait(false);

        return new CharaDataDownloadDto($"GPOSELOBBY:{session.LobbyId}", new(_transport.UID))
        {
            UpdatedDate = DateTime.UtcNow,
            ManipulationData = playerData.ManipulationData,
            CustomizeData = playerData.CustomizePlusData[API.Data.Enum.ObjectKind.Player],
            FileGamePaths = files,
            FileSwaps = swaps,
            GlamourerData = playerData.GlamourerData[API.Data.Enum.ObjectKind.Player],
        };
    }

    private async Task PublishPoseAsync(GposeLobbySession session)
    {
        while (!session.Token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), session.Token).ConfigureAwait(false);
            if (!_dalamud.IsInGpose || session.UserCount == 0)
                continue;

            try
            {
                var player = await _dalamud.GetPlayerCharacterAsync().ConfigureAwait(false);
                if (player == null)
                    continue;

                var address = await ResolveMirrorAddressAsync(player.Name.TextValue).ConfigureAwait(false);
                if (address == nint.Zero)
                    continue;

                var poseJson = await _brio.GetPoseAsync(address).ConfigureAwait(false);
                if (string.IsNullOrEmpty(poseJson))
                    continue;

                var publication = session.Outbound.CreatePosePublication(poseJson);
                if (publication.ShouldSend
                    && await _transport.SendAsync(session, api =>
                        api.TryGposeLobbyPushPoseData(publication.Data)).ConfigureAwait(false))
                {
                    session.Outbound.Acknowledge(publication);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during GPose pose data generation");
            }
        }
    }

    private async Task PublishWorldAsync(GposeLobbySession session)
    {
        while (!session.Token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(_dalamud.IsInGpose ? 10 : 1),
                session.Token).ConfigureAwait(false);
            if (session.UserCount == 0)
                continue;

            try
            {
                var isInGpose = _dalamud.IsInGpose;
                var world = await CaptureWorldAsync(isInGpose).ConfigureAwait(false);
                if (world == null || !GposeTransportValidator.IsValid(world.Value))
                    continue;

                var publication = session.Outbound.CreateWorldPublication(world.Value);
                if (publication.ShouldSend
                    && await _transport.SendAsync(session, api =>
                        api.TryGposeLobbyPushWorldData(publication.Data)).ConfigureAwait(false))
                {
                    session.Outbound.Acknowledge(publication);
                    _logger.LogTrace("World data (gpose: {gpose}): {data}", isInGpose, world.Value);
                }

                await _markers.UpdateAsync(session, world.Value, isInGpose).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during GPose world data generation");
            }
        }
    }

    private async Task<WorldData?> CaptureWorldAsync(bool isInGpose)
    {
        var player = await _dalamud.GetPlayerCharacterAsync().ConfigureAwait(false);
        if (player == null)
            return null;

        WorldData world;
        if (isInGpose)
        {
            var address = await ResolveMirrorAddressAsync(player.Name.TextValue).ConfigureAwait(false);
            if (address == nint.Zero)
                return null;

            world = await _brio.GetTransformAsync(address).ConfigureAwait(false);
        }
        else
        {
            var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, player.Rotation);
            world = new WorldData
            {
                PositionX = player.Position.X,
                PositionY = player.Position.Y,
                PositionZ = player.Position.Z,
                RotationX = rotation.X,
                RotationY = rotation.Y,
                RotationZ = rotation.Z,
                RotationW = rotation.W,
                ScaleX = 1,
                ScaleY = 1,
                ScaleZ = 1,
            };
        }

        world.LocationInfo = _dalamud.GetMapData();
        return world;
    }

    private async Task<nint> ResolveMirrorAddressAsync(string playerName)
    {
        var actor = await _gposeActors.FindGposeMirrorAsync(playerName).ConfigureAwait(false);
        return actor == null
            ? nint.Zero
            : await _gposeActors.ResolveAddressAsync(actor.Value).ConfigureAwait(false);
    }

    private async Task RunAsync(GposeLobbySession session, Func<Task> operation, string name)
    {
        try
        {
            await operation().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!session.IsActive)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "GPose lobby {operation} failed", name);
        }
    }
}
