using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class ModelProcessingQueue : IDisposable
{
    private readonly AssetProcessingQueue _queue;

    public ModelProcessingQueue(ILogger<ModelProcessingQueue> logger)
        => _queue = new AssetProcessingQueue(logger, "LightlessSync.ModelProcessing", workerCount: 1);

    public Task Enqueue(
        Func<CancellationToken, Task> work,
        CancellationToken token = default,
        string? label = null,
        AssetProcessingPriority priority = AssetProcessingPriority.Background)
        => _queue.Enqueue(work, token, label, priority);

    public AssetProcessingQueueMetrics GetMetrics()
        => _queue.GetMetrics();

    public void Dispose()
        => _queue.Dispose();
}
