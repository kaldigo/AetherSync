using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.User;
namespace LightlessSync.PlayerData.Pairs;

/// <summary> captures outbound update state and visible user snapshots </summary>
internal interface IPairOutboundUpdateIngestor
{
    string? CurrentDataHash { get; }
    bool HasCurrentState { get; }
    bool HasPendingChanges { get; }
    PairOutboundPendingStateSnapshot PendingState { get; }
    int SessionVersion { get; }

    void RecordPendingUpdates(IEnumerable<PairOutboundPendingUpdate> updates);

    bool TryApplyLiveStateDelta(PairVisualDeltaDto visualDelta, PairModDeltaDto modDelta);

    bool TryCaptureDispatchSnapshot(out PairOutboundDispatchSnapshot snapshot);

    bool TryPrepareDispatch(
        PairOutboundDispatchSnapshot dispatchSnapshot,
        bool includeFullData,
        bool includeVisualDelta,
        bool includeSingleVisual,
        bool includeModDelta,
        out PairOutboundPreparedDispatch preparedDispatch);

    bool TryCaptureCurrentFullData(out CharacterData characterData);

    void ReseedCurrentState(CharacterData characterData, IReadOnlyCollection<ObjectKind> fullRefreshObjectKinds, bool markPendingFullRefresh = true);

    void MarkDispatchCommitted(PairOutboundDispatchCommit dispatchCommit);

    void ResetSession();
}
