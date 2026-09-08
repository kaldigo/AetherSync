using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Animation;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Validates PAP files before local data is sent or remote data is applied.</summary>
internal interface IPairAnimationPolicy
{
    Task<int> StripIncompatiblePapAsync(CharacterSyncSnapshot desiredSnapshot,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token);

    bool IsBlockedPapHash(string? hash);

    AnimationValidationSnapshotBuilder? LastSnapshotBuilder { get; }

    Task VerifyOutgoingPlayerAnimationBonesAsync(
        IReadOnlyList<SkeletonDefinition>? playerSkeletons, HashSet<FileReplacement> replacements,
        CancellationToken token);
}
