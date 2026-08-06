namespace LightlessSync.PlayerData.Pairs;

public sealed record PairDebugInfo(
    bool HasHandler,
    bool HandlerInitialized,
    bool HandlerVisible,
    bool HandlerScheduledForDeletion,
    DateTime? LastDataReceivedAt,
    DateTime? LastApplyAttemptAt,
    DateTime? LastSuccessfulApplyAt,
    string? LastDownloadCancelReason,
    DateTime? LastDownloadCancelAt,
    string? LastFailureReason,
    IReadOnlyList<string> BlockingConditions,
    bool IsApplying,
    bool IsDownloading,
    int PendingDownloadCount,
    int ForbiddenDownloadCount,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods,
    int MissingInvalidMods,
    PairApplyMetricsInfo ApplyMetrics,
    PairVisibilityDebugInfo Visibility,
    PairHeightThresholdDebugInfo HeightThreshold,
    Guid PenumbraCollectionId,
    ushort LastKnownObjectIndex,
    Dictionary<string, object?>? DownloadManagerDiagnostics = null)
{
    public static PairDebugInfo Empty { get; } = new(
        false,
        false,
        false,
        false,
        null,
        null,
        null,
        null,
        null,
        null,
        Array.Empty<string>(),
        false,
        false,
        0,
        0,
        0,
        0,
        0,
        0,
        PairApplyMetricsInfo.Empty,
        PairVisibilityDebugInfo.Empty,
        PairHeightThresholdDebugInfo.Empty,
        Guid.Empty,
        ushort.MaxValue);
}

public sealed record PairHeightThresholdDebugInfo(
    bool HasEvaluation,
    string? Status,
    string? Disposition,
    string? UnavailableReason,
    string? Details,
    DateTime? EvaluatedAtUtc,
    string? InputFingerprint)
{
    public static PairHeightThresholdDebugInfo Empty { get; } = new(
        false,
        null,
        null,
        null,
        null,
        null,
        null);
}

public sealed record PairVisibilityDebugInfo(
    bool HooksActive,
    nint HandlerAddress,
    nint CurrentTrackedAddress,
    nint LastKnownAddress,
    string? LastKnownName,
    bool IsTracked,
    nint TrackedAddressByHash,
    string? ResolvedHash,
    string? LastVisibilityLossReason,
    DateTime? LastVisibilityLossAt)
{
    public static PairVisibilityDebugInfo Empty { get; } = new(
        false,
        nint.Zero,
        nint.Zero,
        nint.Zero,
        null,
        false,
        nint.Zero,
        null,
        null,
        null);
}
