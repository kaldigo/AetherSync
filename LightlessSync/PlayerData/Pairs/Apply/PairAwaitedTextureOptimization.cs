using LightlessSync.Services;

namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>Resolves mod paths again after awaited texture work produces new files.</summary>
    internal static class PairAwaitedTextureOptimization
    {
        public static async Task<PairAssetResolutionProgress?> RefreshAsync(PairAssetResolutionSession session,
            PairAssetOptimizationScheduleResult optimization,
            Func<IReadOnlyList<string>, CancellationToken, Task> waitForPendingJobs, Func<string, long> getOutputVersion,
            Func<PairAssetResolutionSession, CancellationToken, Task<PairAssetResolutionProgress>> realize,
            CancellationToken token)
        {
            await waitForPendingJobs(optimization.TextureHashes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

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
                return null;
            }

            session.RefreshHashes(completedHashes);
            return await realize(session, token).ConfigureAwait(false);
        }
    }
}
