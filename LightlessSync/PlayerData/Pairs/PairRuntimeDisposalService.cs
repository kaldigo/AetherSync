using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>Disposes PairHandlers after PairRuntimeController detaches them.</summary>
public sealed class PairRuntimeDisposalService(ILogger<PairRuntimeDisposalService> logger) : IDisposable
{
    private readonly ILogger<PairRuntimeDisposalService> _logger = logger;
    private readonly RuntimeScopeWorkTracker _workTracker = new();

    internal Task ScheduleAsync(
        string pairUid, string ident, Func<CancellationToken, Task> disposeAsync,
        CancellationToken cancellationToken = default)
    {
        var retirement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_workTracker.TryRun(async cancellationToken =>
            {
                try
                {
                    await disposeAsync(cancellationToken).ConfigureAwait(false);
                    retirement.TrySetResult();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    retirement.TrySetCanceled(cancellationToken);
                }
                catch (Exception exception)
                {
                    _logger.LogWarning(exception, "Failed to retire detached runtime for {uid} ({ident})", pairUid, ident);
                    retirement.TrySetException(exception);
                }
            }, cancellationToken, out _))
        {
            throw new InvalidOperationException("Pair runtime disposal admission is closed.");
        }

        return retirement.Task;
    }

    /// <summary>Stops accepting disposal jobs and waits for running jobs to finish.</summary>
    public Task ShutdownAsync()
    {
        return _workTracker.ShutdownAsync();
    }

    /// <summary>Waits for disposal jobs already scheduled when this method is called.</summary>
    public Task WaitForIdleAsync()
    {
        return _workTracker.WaitForIdleAsync();
    }

    public void Dispose()
    {
        _workTracker.Dispose();
    }
}
