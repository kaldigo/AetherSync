using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using LightlessSync.Utils;
using BattleNpcSubKind = FFXIVClientStructs.FFXIV.Client.Game.Object.BattleNpcSubKind;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using LightlessObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> shared owned object mapping rules for tracked local actor kinds </summary>
internal static unsafe class PairOwnedObjectTrackingRules
{
    public static bool IsPetOwnerSupported(uint classJobId)
    {
        return classJobId != 30;
    }

    public static bool TryResolveLocalOwnedObjectKind(
        GameObject* gameObject,
        nint address,
        DalamudObjectKind objectKind,
        nint localPlayerAddress,
        out LightlessObjectKind ownedKind)
    {
        ownedKind = default;
        if (gameObject == null || address == nint.Zero || localPlayerAddress == nint.Zero)
        {
            return false;
        }

        if (!TryResolveExpectedLocalOwnedAddress(objectKind, gameObject, localPlayerAddress, out var expectedAddress, out ownedKind))
        {
            return false;
        }

        return expectedAddress != nint.Zero && expectedAddress == address;
    }

    private static bool TryResolveExpectedLocalOwnedAddress(
        DalamudObjectKind objectKind,
        GameObject* gameObject,
        nint localPlayerAddress,
        out nint expectedAddress,
        out LightlessObjectKind ownedKind)
    {
        expectedAddress = nint.Zero;
        ownedKind = default;
        if (gameObject == null || localPlayerAddress == nint.Zero)
        {
            return false;
        }

        if (objectKind is DalamudObjectKind.Mount or DalamudObjectKind.Companion or DalamudObjectKind.Ornament)
        {
            var playerObject = (GameObject*)localPlayerAddress;
            var expectedIndex = playerObject->ObjectIndex + 1;
            if (expectedIndex > ushort.MaxValue
                || !NativeGameObjectUtils.TryGetGameObjectByIndex((ushort)expectedIndex, nint.Zero, out var expectedObject))
            {
                return false;
            }

            expectedAddress = (nint)expectedObject;
            ownedKind = objectKind == DalamudObjectKind.Ornament
                ? LightlessObjectKind.FashionAccessory
                : LightlessObjectKind.MinionOrMount;
            return true;
        }

        if (objectKind != DalamudObjectKind.BattleNpc)
        {
            return false;
        }

        var characterManager = CharacterManager.Instance();
        if ((nint)characterManager == nint.Zero)
        {
            return false;
        }

        switch (gameObject->BattleNpcSubKind)
        {
            case BattleNpcSubKind.Pet:
                expectedAddress = (nint)characterManager->LookupPetByOwnerObject((BattleChara*)localPlayerAddress);
                ownedKind = LightlessObjectKind.Pet;
                return true;
            case BattleNpcSubKind.Buddy:
                expectedAddress = (nint)characterManager->LookupBuddyByOwnerObject((BattleChara*)localPlayerAddress);
                ownedKind = LightlessObjectKind.Companion;
                return true;
            default:
                return false;
        }
    }
}
