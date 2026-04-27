using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> captures current outbound pending state </summary>
internal readonly record struct PairOutboundPendingStateSnapshot(
    IReadOnlyList<PairOutboundPendingUpdate> PendingUpdates,
    PairChangeType Types,
    bool RequiresFullRefresh)
{
    public bool HasModdedPathChanges => Types.HasFlag(PairChangeType.ModdedPaths);

    public bool HasChanges
        => RequiresFullRefresh
        || Types != PairChangeType.None;
}

/// <summary> captures the current outbound dispatchable state </summary>
internal readonly record struct PairOutboundDispatchSnapshot(
    bool HasDispatchedBaseline,
    PairOutboundPendingStateSnapshot PendingState,
    int SessionVersion,
    int StateVersion);

/// <summary> holds the payloads prepared for one outbound dispatch plan </summary>
internal readonly record struct PairOutboundPreparedDispatch(
    PairOutboundDispatchSnapshot DispatchSnapshot,
    CharacterData? FullData,
    PairVisualDeltaDto? VisualDelta,
    PairVisualDeltaEntryDto? SingleVisualEntry,
    PairModDeltaDto? ModDelta,
    string ManipulationData);

/// <summary> captures the exact outbound state successfully sent for commit </summary>
internal readonly record struct PairOutboundDispatchCommit(
    PairOutboundDispatchSnapshot DispatchSnapshot,
    CharacterData? FullData,
    PairVisualDeltaDto? VisualDelta,
    PairModDeltaDto? ModDelta);
