using LightlessSync.API.Data;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

internal readonly record struct PairReceivedUpdate(
    UserData User,
    CharacterSyncSnapshot? Baseline,
    CharacterSyncPatch Patch)
{
    public bool IsFull => Baseline is not null;

    public static PairReceivedUpdate Replace(UserData user, CharacterSyncSnapshot baseline)
    {
        return new PairReceivedUpdate(user, baseline, CharacterSyncPatch.Empty);
    }

    public static PairReceivedUpdate ApplyPatch(UserData user, CharacterSyncPatch patch)
    {
        return new PairReceivedUpdate(user, null, patch);
    }
}
