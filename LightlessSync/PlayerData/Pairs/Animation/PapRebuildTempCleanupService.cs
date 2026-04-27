using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PapRebuildTempCleanupService(ILogger<PapRebuildTempCleanupService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        PairAnimationPolicy.CleanupStalePapRebuildTempFiles(logger);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        PairAnimationPolicy.CleanupAllPapRebuildTempFiles(logger);
        return Task.CompletedTask;
    }
}
