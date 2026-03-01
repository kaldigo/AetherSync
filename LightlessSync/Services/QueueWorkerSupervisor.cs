using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public static class QueueWorkerSupervisor
{
    public static async Task RunSupervisedWorkerAsync(
        ILogger logger,
        string workerGroupName,
        int workerIndex,
        TimeSpan restartDelay,
        CancellationToken token,
        Func<int, CancellationToken, Task> runWorkerAsync,
        Func<bool>? shouldStop = null)
    {
        while (!token.IsCancellationRequested)
        {
            var terminatedWithException = false;
            try
            {
                await runWorkerAsync(workerIndex, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || IsStopping(shouldStop))
            {
                break;
            }
            catch (ObjectDisposedException) when (IsStopping(shouldStop))
            {
                break;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested || IsStopping(shouldStop))
                {
                    break;
                }

                terminatedWithException = true;
                logger.LogWarning(
                    ex,
                    "{WorkerGroup} worker {WorkerIndex} terminated unexpectedly. Restarting worker.",
                    workerGroupName,
                    workerIndex);
            }

            if (token.IsCancellationRequested || IsStopping(shouldStop))
            {
                break;
            }

            if (!terminatedWithException)
            {
                logger.LogWarning(
                    "{WorkerGroup} worker {WorkerIndex} stopped without cancellation. Restarting worker.",
                    workerGroupName,
                    workerIndex);
            }

            if (restartDelay <= TimeSpan.Zero)
            {
                continue;
            }

            try
            {
                await Task.Delay(restartDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || IsStopping(shouldStop))
            {
                break;
            }
        }
    }

    private static bool IsStopping(Func<bool>? shouldStop)
        => shouldStop?.Invoke() ?? false;
}
