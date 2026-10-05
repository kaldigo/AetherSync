using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;

namespace LightlessSync.Services;

public sealed class ModelProcessingQueue : IHostedService, IDisposable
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

    public Task StartAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
        => _queue.ShutdownAsync();

    public void Dispose()
        => _queue.Dispose();
}
