using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class ModelProcessingQueue : IDisposable
{
    private readonly AssetProcessingQueue _queue;

    public ModelProcessingQueue(ILogger<ModelProcessingQueue> logger)
    {
        _queue = new AssetProcessingQueue(logger, "LightlessSync.ModelProcessing");
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default)
        => _queue.Enqueue(work, token);

    public void Dispose()
        => _queue.Dispose();
}
