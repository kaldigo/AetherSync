using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates download orchestration before apply dispatch </summary>
internal interface IPairApplyDownloadStage
{
    Task<PairApplyDownloadStageResult> ExecuteAsync(PairApplyDownloadStageRequest request);
}

/// <summary> immutable input for one download orchestration pass </summary>
internal readonly record struct PairApplyDownloadStageRequest(
    Guid ApplicationBase,
    CharacterData CharacterData,
    Dictionary<ObjectKind, HashSet<PlayerChanges>> UpdatedData,
    bool UpdateModdedPaths,
    CancellationToken DownloadToken,
    bool ConsumedForceApplyMods);

/// <summary> download orchestration outcome used by apply dispatch </summary>
internal readonly record struct PairApplyDownloadStageResult(
    bool ContinueDispatch,
    Dictionary<(string GamePath, string? Hash), string> ModdedPaths);
