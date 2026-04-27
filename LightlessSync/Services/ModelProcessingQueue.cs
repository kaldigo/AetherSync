using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class ModelProcessingQueue : IDisposable
{
    private readonly AssetProcessingQueue _queue;
    private readonly OptimizationQueueThresholdService _optimizationQueueThresholdService;

    public ModelProcessingQueue(ILogger<ModelProcessingQueue> logger, OptimizationQueueThresholdService optimizationQueueThresholdService)
    {
        _optimizationQueueThresholdService = optimizationQueueThresholdService;
        _queue = new AssetProcessingQueue(logger, "LightlessSync.ModelProcessing", optimizationQueueThresholdService.Current.ModelQueueWorkerCount);
        _optimizationQueueThresholdService.ThresholdsChanged += HandleThresholdsChanged;
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default, string? label = null)
        => _queue.Enqueue(work, token, label);

    public AssetProcessingQueueMetrics GetMetrics()
        => _queue.GetMetrics();

    public void Dispose()
    {
        _optimizationQueueThresholdService.ThresholdsChanged -= HandleThresholdsChanged;
        _queue.Dispose();
    }

    private void HandleThresholdsChanged(OptimizationQueueThresholds thresholds)
        => _queue.UpdateWorkerCount(thresholds.ModelQueueWorkerCount);
}
