using LightlessSync.Services.Animation;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Data;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using PlayerCharacterDataFragment = LightlessSync.PlayerData.Data.CharacterDataFragmentPlayer;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns incoming and outgoing pap filtering contracts </summary>
internal interface IPairAnimationPolicy
{
    Task<int> StripIncompatiblePapAsync(
        GameObjectHandler handlerForApply,
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token);

    bool IsBlockedPapHash(string? hash);

    AnimationValidationSnapshotBuilder? LastSnapshotBuilder { get; }

    void ClearRetainedState();

    Task VerifyOutgoingPlayerAnimationBonesAsync(
        IReadOnlyList<SkeletonDefinition>? playerSkeletons,
        PlayerCharacterDataFragment fragment,
        CancellationToken token);
}
