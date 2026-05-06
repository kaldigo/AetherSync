using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace LightlessSync.Utils;

internal static unsafe class ActorEntityIdUtils
{
    private const uint InvalidEntityId = 0xE0000000u;

    public static bool IsValid(uint entityId)
        => entityId != 0 && entityId != InvalidEntityId;

    public static uint Normalize(uint entityId)
        => IsValid(entityId) ? entityId : 0;

    public static uint ResolveOwnerId(GameObject* gameObject)
        => gameObject != null ? Normalize(gameObject->OwnerId) : 0;

    public static uint ResolveMinionOrMountOwnerId(Character* character)
    {
        if (character == null)
        {
            return 0;
        }

        var gameObject = (GameObject*)character;
        var ownerId = ResolveOwnerId(gameObject);
        if (ownerId != 0)
        {
            return ownerId;
        }

        var parent = character->GetParentCharacter();
        return parent != null ? Normalize(parent->EntityId) : 0;
    }
}
