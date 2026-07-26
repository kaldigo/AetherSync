using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Animation;
using ApiCharacterData = LightlessSync.API.Data.CharacterData;
using PlayerCharacterDataFragment = LightlessSync.PlayerData.Data.CharacterDataFragmentPlayer;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> owns incoming and outgoing pap filtering for a pair </summary>
internal sealed partial class PairAnimationPolicy : IPairAnimationPolicy, IDisposable
{
    private AnimationValidationSnapshotBuilder? _lastSnapshotBuilder;

    public AnimationValidationSnapshotBuilder? LastSnapshotBuilder => _lastSnapshotBuilder;


    public Task<int> StripIncompatiblePapAsync(
        GameObjectHandler handlerForApply,
        ApiCharacterData desiredData,
        PairModApplyState modApplyState,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token)
        => _getLogIdentifier != null
            ? StripIncompatiblePapCoreAsync(desiredData, modApplyState, papOnly, token)
            : throw new InvalidOperationException("Incoming animation policy not configured");

    public Task VerifyOutgoingPlayerAnimationBonesAsync(
        IReadOnlyList<SkeletonDefinition>? playerSkeletons,
        PlayerCharacterDataFragment fragment,
        CancellationToken token)
        => _fileCacheManager != null
            ? VerifyOutgoingPlayerAnimationBonesCoreAsync(playerSkeletons, fragment, token)
            : throw new InvalidOperationException("Outgoing animation policy not configured");

    public bool IsBlockedPapHash(string? hash)
        => !string.IsNullOrWhiteSpace(hash) && IsBlockedPapHashInternal(hash);

    public void ClearRetainedState()
    {
        _lastSnapshotBuilder = null;
        ClearIncomingPapRebuildCache(deleteRebuiltFiles: false);
    }

    public void Dispose()
    {
        _lastSnapshotBuilder = null;
        DisposeIncomingPapRebuildCache();
    }

}
