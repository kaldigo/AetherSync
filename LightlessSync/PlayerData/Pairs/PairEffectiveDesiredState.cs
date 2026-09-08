using LightlessSync.API.Data.Enum;
using LightlessSync.PlayerData.Integrations;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Pair data remaining after permissions and local filters are applied.</summary>
internal sealed record PairEffectiveDesiredState(
    CharacterSyncSnapshot Snapshot,
    CharacterSyncPatch Patch,
    PairChangeType PlayerTypes);
