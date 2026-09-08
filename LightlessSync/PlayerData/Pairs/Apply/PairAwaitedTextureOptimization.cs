using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Resolves mod paths again after awaited texture work produces new files.</summary>
    internal static class PairAwaitedTextureOptimization
    {
        public static async Task<PairAssetResolutionResult> RefreshAsync(PairAssetResolutionSession session,
            PairAssetResolutionResult currentResolution, PairAssetOptimizationScheduleResult optimization,
            Func<IReadOnlyList<string>, CancellationToken, Task> waitForPendingJobs, Func<string, long> getOutputVersion,
            Action<IReadOnlyList<string>> invalidateMetrics,
            Func<PairAssetResolutionSession, CancellationToken, Task<PairAssetResolutionResult>> realize,
            CancellationToken token)
        {
            await waitForPendingJobs(optimization.TextureHashes, token).ConfigureAwait(false);

            List<string>? completedHashes = null;
            foreach (var work in optimization.TextureWork)
            {
                if (getOutputVersion(work.Hash) > work.OutputVersion)
                {
                    (completedHashes ??= []).Add(work.Hash);
                }
            }

            if (completedHashes is null)
            {
                return currentResolution;
            }

            invalidateMetrics(completedHashes);
            session.RefreshHashes(completedHashes);
            return await realize(session, token).ConfigureAwait(false);
        }
    }
}
