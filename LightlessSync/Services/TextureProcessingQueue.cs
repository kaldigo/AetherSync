using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class TextureProcessingQueue : IDisposable
{
    private const int DefaultWorkerCount = 2;
    private readonly AssetProcessingQueue _queue;

    public TextureProcessingQueue(ILogger<TextureProcessingQueue> logger)
    {
        _queue = new AssetProcessingQueue(logger, "LightlessSync.TextureProcessing", DefaultWorkerCount);
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default, string? label = null)
        => _queue.Enqueue(work, token, label);

    public void Dispose()
        => _queue.Dispose();
}
