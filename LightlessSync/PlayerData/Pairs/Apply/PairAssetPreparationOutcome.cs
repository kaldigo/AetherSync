using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs
{
    internal enum PairAssetPreparationFailureKind
    {
        FileTransferNotInitialized,
        HandlerUnavailable,
        VRAMThreshold,
        StorageUnavailable,
        AssetResolutionPending,
        PerformanceThreshold
    }

    internal sealed record PairAssetPreparationFailure(PairAssetPreparationFailureKind Kind, string Reason);

    internal abstract record PairAssetPreparationOutcome(PairAssetResolutionProgress? Resolution);

    /// <summary>Texture or model work that may replace file paths after the initial apply.</summary>
    internal sealed record PairPostApplyOptimization(
        IReadOnlyList<PairAssetOptimizationWork> TextureWork,
        IReadOnlyList<PairAssetOptimizationWork> ModelWork)
    {
        public static PairPostApplyOptimization Empty { get; } = new([], []);

        public bool HasWork => TextureWork.Count > 0 || ModelWork.Count > 0;

        public static PairPostApplyOptimization From(PairAssetOptimizationScheduleResult scheduled, bool texturesWereAwaited)
        {
            return new PairPostApplyOptimization(texturesWereAwaited ? [] : scheduled.TextureWork, scheduled.ModelWork);
        }

        public static PairRedrawDecision GetReplayRedrawDecision(int completedTextureCount, int completedModelCount)
        {
            return completedModelCount > 0 ? PairRedrawDecision.HardRedraw :
                completedTextureCount > 0 ? PairRedrawDecision.DeferredSoftReapply : PairRedrawDecision.None;
        }
    }

    /// <summary>Mod data ready to apply after its files have been resolved and downloaded.</summary>
    internal sealed record PairAssetsReady(
        CharacterSyncSnapshot PreparedSnapshot,
        Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
        PairPostApplyOptimization PostApplyOptimization,
        PairAssetResolutionProgress? Resolution = null,
        PlayerPerformanceMeasurement? PerformanceMeasurement = null) : PairAssetPreparationOutcome(Resolution);

    /// <summary>Why mod asset preparation could not finish.</summary>
    internal sealed record PairAssetsBlocked(
        PairAssetPreparationFailure Failure,
        PairAssetResolutionProgress? Resolution = null) : PairAssetPreparationOutcome(Resolution);
}
