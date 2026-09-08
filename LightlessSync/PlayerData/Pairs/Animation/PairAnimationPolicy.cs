using LightlessSync.PlayerData.Data;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Animation;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Validates PAP files before local data is sent or remote data is applied.</summary>
internal sealed partial class PairAnimationPolicy : IPairAnimationPolicy, IDisposable
{
    private AnimationValidationSnapshotBuilder? _lastSnapshotBuilder;

    public AnimationValidationSnapshotBuilder? LastSnapshotBuilder => _lastSnapshotBuilder;

    public Task<int> StripIncompatiblePapAsync(CharacterSyncSnapshot desiredSnapshot,
        Dictionary<(string GamePath, string? Hash), string> papOnly, CancellationToken token)
    {
        return _getLogIdentifier != null
            ? StripIncompatiblePapCoreAsync(desiredSnapshot, papOnly, token)
            : throw new InvalidOperationException("Incoming animation policy not configured");
    }

    public Task VerifyOutgoingPlayerAnimationBonesAsync(
        IReadOnlyList<SkeletonDefinition>? playerSkeletons, HashSet<FileReplacement> replacements, CancellationToken token)
    {
        return _fileCacheManager != null
            ? VerifyOutgoingPlayerAnimationBonesCoreAsync(playerSkeletons, replacements, token)
            : throw new InvalidOperationException("Outgoing animation policy not configured");
    }

    public bool IsBlockedPapHash(string? hash)
    {
        return !string.IsNullOrWhiteSpace(hash) && IsBlockedPapHashInternal(hash);
    }

    public void Dispose()
    {
        _lastSnapshotBuilder = null;
        DisposeIncomingPapRebuildCache();
    }
}
