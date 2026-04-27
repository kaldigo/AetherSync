using LightlessSync.PlayerData.Handlers;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> readiness result for apply target checks </summary>
internal enum PairApplyHandlerReadyState
{
    Ready = 0,
    NotReady = 1,
    Invalid = 2,
}

/// <summary> apply dispatch plan built from the current realization input </summary>
internal readonly record struct PairApplyDispatchPlan(
    PairApplyChangeSet ChangeSet,
    bool ConsumedForceApplyMods);

/// <summary> splits pap mappings for penumbra staging </summary>
internal delegate void PairPapMappingSplit(
    IReadOnlyDictionary<(string GamePath, string? Hash), string> source,
    out Dictionary<string, string> withoutPap,
    out Dictionary<(string GamePath, string? Hash), string> papOnly);

/// <summary> immutable input for one download stage pass </summary>
internal readonly record struct PairApplyDownloadStageRequest(
    PlayerRealizationRequest Realization,
    CancellationToken DownloadToken);

/// <summary> download stage outcome used by apply dispatch </summary>
internal readonly record struct PairApplyDownloadStageResult(
    bool ContinueDispatch,
    Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
    IReadOnlyCollection<string> DownloadedTextureHashes,
    IReadOnlyCollection<string> DownloadedModelHashes);

/// <summary> immutable input for one penumbra stage pass </summary>
internal readonly record struct PairApplyPenumbraStageRequest(
    Guid ApplicationId,
    PlayerRealizationRequest Realization,
    GameObjectHandler HandlerForApply,
    Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
    Guid PenumbraCollection,
    CancellationToken Token);

/// <summary> penumbra stage outcome used by apply dispatch </summary>
internal readonly record struct PairApplyPenumbraStageResult(
    bool ContinueApply,
    int? AssignedObjectIndex);

/// <summary> immutable input for one customization stage pass </summary>
internal readonly record struct PairApplyCustomizationStageRequest(
    Guid ApplicationId,
    PlayerRealizationRequest Realization,
    CancellationToken Token,
    int? PenumbraAssignedObjectIndex);

/// <summary> customization stage outcome used by apply orchestration </summary>
internal readonly record struct PairApplyCustomizationStageResult(
    bool PlayerApplied,
    bool AllApplied);
