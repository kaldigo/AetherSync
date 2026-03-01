using LightlessSync.API.Data;
using LightlessSync.PlayerData.Handlers;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> splits pap mappings for penumbra staging </summary>
internal delegate void PairPapMappingSplit(
    Dictionary<(string GamePath, string? Hash), string> source,
    out Dictionary<(string GamePath, string? Hash), string> withoutPap,
    out Dictionary<(string GamePath, string? Hash), string> papOnly);

/// <summary> coordinates penumbra state apply stage before customization apply </summary>
internal interface IPairApplyPenumbraStage
{
    Task<PairApplyPenumbraStageResult> ExecuteAsync(PairApplyPenumbraStageRequest request);
}

/// <summary> immutable input for one penumbra apply stage pass </summary>
internal readonly record struct PairApplyPenumbraStageRequest(
    Guid ApplicationBase,
    Guid ApplicationId,
    GameObjectHandler HandlerForApply,
    CharacterData CharacterData,
    Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
    bool UpdateModdedPaths,
    bool UpdateManip,
    Guid PenumbraCollection,
    bool ConsumedForceApplyMods,
    CancellationToken Token);

/// <summary> penumbra apply stage outcome used by apply orchestration </summary>
internal readonly record struct PairApplyPenumbraStageResult(bool ContinueApply);
