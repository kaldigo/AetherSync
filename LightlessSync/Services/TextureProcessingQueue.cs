using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class TextureProcessingQueue : IDisposable
{
    private readonly AssetProcessingQueue _queue;

    public TextureProcessingQueue(ILogger<TextureProcessingQueue> logger, OptimizationQueueThresholdService optimizationQueueThresholdService)
    {
        _queue = new AssetProcessingQueue(logger, "LightlessSync.TextureProcessing", optimizationQueueThresholdService.Current.TextureQueueWorkerCount);
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default, string? label = null)
        => _queue.Enqueue(work, token, label);

    public AssetProcessingQueueMetrics GetMetrics()
        => _queue.GetMetrics();

    public void Dispose()
        => _queue.Dispose();
}
