namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private readonly Lock _runtimeWarmupLock = new();
    private Task? _runtimeWarmupTask;

    internal Task EnsureRuntimeTextureBackendsReadyAsync(CancellationToken token)
    {
        Task warmupTask;
        lock (_runtimeWarmupLock)
        {
            warmupTask = _runtimeWarmupTask ??= Task.Run(TexFileHelper.WarmRuntimeBackends);
        }

        return warmupTask.WaitAsync(token);
    }
}
