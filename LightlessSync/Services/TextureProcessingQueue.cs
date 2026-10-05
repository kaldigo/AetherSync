using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace LightlessSync.Services;

public sealed class TextureProcessingQueue : IHostedService, IDisposable
{
    private readonly AssetProcessingQueue _queue;
    private readonly OptimizationQueueThresholdService _optimizationQueueThresholdService;

    public TextureProcessingQueue(ILogger<TextureProcessingQueue> logger, OptimizationQueueThresholdService optimizationQueueThresholdService)
    {
        _optimizationQueueThresholdService = optimizationQueueThresholdService;
        _queue = new AssetProcessingQueue(logger, "LightlessSync.TextureProcessing", optimizationQueueThresholdService.Current.TextureQueueWorkerCount);
        _optimizationQueueThresholdService.ThresholdsChanged += HandleThresholdsChanged;
    }

    public Task Enqueue(
        Func<CancellationToken, Task> work,
        CancellationToken token = default,
        string? label = null,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => _queue.Enqueue(work, token, label, priority);

    public AssetProcessingQueueMetrics GetMetrics()
        => _queue.GetMetrics();

    public Task StartAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
        => _queue.ShutdownAsync();

    public void Dispose()
    {
        _optimizationQueueThresholdService.ThresholdsChanged -= HandleThresholdsChanged;
        _queue.Dispose();
    }

    private void HandleThresholdsChanged(OptimizationQueueThresholds thresholds)
        => _queue.UpdateWorkerCount(thresholds.TextureQueueWorkerCount);
}
