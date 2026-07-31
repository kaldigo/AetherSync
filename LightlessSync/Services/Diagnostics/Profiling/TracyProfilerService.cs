#if LIGHTLESS_TRACY
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Diagnostics.Profiling;

internal sealed class TracyProfilerService(ILogger<TracyProfilerService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        string version = typeof(TracyProfilerService).Assembly.GetName().Version?.ToString() ?? "unknown";
        LightlessProfiler.Start($"LightlessSync {version}");
        logger.LogInformation("Tracy profiling is available on localhost");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        LightlessProfiler.Stop();
        return Task.CompletedTask;
    }
}
#endif
