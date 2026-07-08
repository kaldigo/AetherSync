using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Interop.Ipc.Framework;

/// <summary> resolves game targets for framework thread ipc calls </summary>
internal static class IpcTargetResolver
{
    public static bool TryGetCharacter(DalamudUtilService dalamudUtil, nint address, out ICharacter character)
    {
        character = null!;
        var gameObject = dalamudUtil.CreateGameObject(address);
        if (gameObject is not ICharacter characterObject)
            return false;

        character = characterObject;
        return true;
    }

    public static bool TryGetCharacter(GameObjectHandler handler, out ICharacter character)
    {
        character = null!;
        if (handler.GetGameObject() is not ICharacter characterObject)
            return false;

        character = characterObject;
        return true;
    }

    public static Task<IGameObject?> GetGameObjectAsync(DalamudUtilService dalamudUtil, nint address)
        => dalamudUtil.CreateGameObjectAsync(address);

    public static bool TryGetPlayerCharacter(DalamudUtilService dalamudUtil, nint address, out IPlayerCharacter player)
    {
        player = null!;
        var gameObject = dalamudUtil.CreateGameObject(address);
        if (gameObject is not IPlayerCharacter playerObject)
            return false;

        player = playerObject;
        return true;
    }

    public static bool TryGetGameObjectIndex(DalamudUtilService dalamudUtil, nint address, out int objectIndex)
    {
        objectIndex = 0;
        var gameObject = dalamudUtil.CreateGameObject(address);
        if (gameObject == null)
            return false;

        objectIndex = gameObject.ObjectIndex;
        return true;
    }

    public static bool TryGetGameObjectIndex(GameObjectHandler handler, out ushort objectIndex)
    {
        objectIndex = 0;
        var gameObject = handler.GetGameObject();
        if (gameObject == null)
            return false;

        objectIndex = gameObject.ObjectIndex;
        return true;
    }

    public static bool TryGetCharacterObjectIndex(GameObjectHandler handler, out ushort objectIndex)
    {
        objectIndex = 0;
        if (!TryGetCharacter(handler, out var character))
            return false;

        objectIndex = character.ObjectIndex;
        return true;
    }

    public static bool TryGetRemotePlayerObjectIndex(
        DalamudUtilService dalamudUtil,
        ILogger logger,
        nint address,
        string serviceName,
        string action,
        out int objectIndex)
    {
        objectIndex = 0;
        if (!TryGetPlayerCharacter(dalamudUtil, address, out var player))
            return false;

        if (player.ObjectIndex == 0)
        {
            logger.LogTrace("Skipping {service} {action} for local player", serviceName, action);
            return false;
        }

        objectIndex = player.ObjectIndex;
        return true;
    }

    public static bool TryGetOptionalObjectIndex(int? objectIndex, out ushort index)
    {
        index = 0;
        if (objectIndex is not { } value || value is < 0 or > ushort.MaxValue)
            return false;

        index = (ushort)value;
        return true;
    }
}
