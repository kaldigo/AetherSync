using LightlessSync.API.Data;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates customization apply batches after penumbra stage </summary>
internal interface IPairApplyCustomizationStage
{
    Task<PairApplyCustomizationStageResult> ExecuteAsync(PairApplyCustomizationStageRequest request);
}

/// <summary> immutable input for one customization apply stage pass </summary>
internal readonly record struct PairApplyCustomizationStageRequest(
    Guid ApplicationId,
    Dictionary<ObjectKind, HashSet<PlayerChanges>> UpdatedData,
    CharacterData CharacterData,
    CancellationToken Token);

/// <summary> customization stage outcome used by apply orchestration </summary>
internal readonly record struct PairApplyCustomizationStageResult(bool PlayerApplied);
