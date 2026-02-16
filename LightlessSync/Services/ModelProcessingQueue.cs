using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class ModelProcessingQueue : IDisposable
{
    private const int DefaultWorkerCount = 2;
    private readonly AssetProcessingQueue _queue;

    public ModelProcessingQueue(ILogger<ModelProcessingQueue> logger)
    {
        _queue = new AssetProcessingQueue(logger, "LightlessSync.ModelProcessing", DefaultWorkerCount);
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default, string? label = null)
        => _queue.Enqueue(work, token, label);

    public void Dispose()
        => _queue.Dispose();
}
