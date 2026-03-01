namespace LightlessSync.PlayerData.Pairs;

/// <summary> coordinates runtime initialization entrypoints </summary>
internal interface IPairRuntimeCoordinator
{
    bool IsPaused { get; }
    string? LastVisibilityLossReason { get; }
    DateTime? LastVisibilityLossAt { get; }

    void EnsureInitialized();
    void SetPaused(bool paused);
    void FrameworkUpdate();
    void HandleVisibilityGain(Guid appData);
    void HandleVisibilityLoss(bool logChange, string? cancellationReason = null);
    bool TryBeginActorLookup(DateTime now);
    void RecordVisibilityLoss(string? reason);
}
