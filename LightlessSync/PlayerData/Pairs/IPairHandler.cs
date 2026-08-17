using LightlessSync.API.Data;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     orchestrates the lifecycle of a paired character
/// </summary>
public interface IPairHandler : IDisposable, IPairPerformanceSubject
{
    new string Ident { get; }
    bool Initialized { get; }
    bool IsVisible { get; }
    bool ScheduledForDeletion { get; set; }
    CharacterData? LastReceivedCharacterData { get; }
    long LastAppliedDataBytes { get; }
    new string? PlayerName { get; }
    string PlayerNameHash { get; }
    nint PlayerCharacter { get; }
    uint PlayerCharacterId { get; }
    ulong PlayerObjectId { get; }
    DateTime? LastDataReceivedAt { get; }
    DateTime? LastApplyAttemptAt { get; }
    DateTime? LastSuccessfulApplyAt { get; }
    DateTime? LastVisibilityLossAt { get; }
    string? LastDownloadCancelReason { get; }
    DateTime? LastDownloadCancelAt { get; }
    string? LastFailureReason { get; }
    IReadOnlyList<string> LastBlockingConditions { get; }
    bool IsApplying { get; }
    bool IsDownloading { get; }
    int PendingDownloadCount { get; }
    int ForbiddenDownloadCount { get; }
    int MissingCriticalMods { get; }
    int MissingNonCriticalMods { get; }
    int MissingForbiddenMods { get; }
    int MissingInvalidMods { get; }
    Guid PenumbraCollectionId { get; }
    ushort LastKnownObjectIndex { get; }
    IReadOnlyDictionary<string, string>? LastAppliedModPaths { get; }
    string? LastAppliedManipulationData { get; }
    PairApplyMetricsInfo GetApplyMetrics();
    AnimationValidationSnapshot? LastAnimationValidationSnapshot { get; }
    Task RefreshRenderedSkeletonSnapshotAsync();

    Task InitializeAsync();
    void ApplyCurrentReceivedState(PairInboundUpdateType updateType, IReadOnlyList<PairInboundDeltaHint>? deltaHints, bool forceApplyCustomization = false);
    void ApplyLastReceivedData(bool forced = false);
    void PrepareForDetachedDisposal();
    Task CancelDetachedDisposal();
    bool TryGetPendingPauseTransition(out Task transitionTask);
    Task EnsurePerformanceMetricsAsync(CancellationToken cancellationToken);
    bool FetchPerformanceMetricsFromCache();
    void LoadCachedCharacterData(CharacterData data);
    void SetUploading(bool uploading);
    Task SetPaused(bool paused);
    Task ClearRetainedCharacterDataAsync(string reason, CancellationToken cancellationToken);
    PairVisibilityDebugInfo GetVisibilityDebugInfo();
    PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo();
    Dictionary<string, object?>? GetDownloadManagerDiagnostics();
}
