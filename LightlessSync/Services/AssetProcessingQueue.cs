using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class AssetProcessingQueue : IDisposable
{
    private const int LogThresholdMs = 500;
    private const int WarnThresholdMs = 5000;
    private static readonly TimeSpan WorkerJoinTimeout = TimeSpan.FromSeconds(2);

    private readonly BlockingCollection<WorkItem> _queue = new();
    private readonly Thread[] _workers;
    private readonly ILogger _logger;
    private readonly string _name;
    private int _disposeState;

    public AssetProcessingQueue(ILogger logger, string name, int workerCount = 2)
    {
        _logger = logger;
        _name = string.IsNullOrWhiteSpace(name) ? "LightlessSync.AssetProcessing" : name;

        var resolvedWorkerCount = Math.Max(1, workerCount);
        _workers = new Thread[resolvedWorkerCount];
        for (var i = 0; i < resolvedWorkerCount; i++)
        {
            var workerIndex = i + 1;
            var worker = new Thread(Run)
            {
                IsBackground = true,
                Name = $"{_name}#{workerIndex}"
            };

            _workers[i] = worker;
            worker.Start();
        }
    }

    public Task Enqueue(Func<CancellationToken, Task> work, CancellationToken token = default, string? label = null)
    {
        if (work is null) throw new ArgumentNullException(nameof(work));

        var completion = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (token.IsCancellationRequested)
        {
            completion.TrySetCanceled(token);
            return completion.Task;
        }

        if (_queue.IsAddingCompleted || Volatile.Read(ref _disposeState) != 0)
        {
            completion.TrySetException(new ObjectDisposedException(nameof(AssetProcessingQueue)));
            return completion.Task;
        }

        try
        {
            _queue.Add(new WorkItem(work, token, completion, label ?? "<unnamed>", Stopwatch.GetTimestamp()));
        }
        catch (ObjectDisposedException ex)
        {
            completion.TrySetException(new ObjectDisposedException(nameof(AssetProcessingQueue), ex.Message));
        }
        catch (InvalidOperationException ex)
        {
            completion.TrySetException(new ObjectDisposedException(nameof(AssetProcessingQueue), ex.Message));
        }

        return completion.Task;
    }

    private void Run()
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable())
            {
                if (item.Token.IsCancellationRequested)
                {
                    item.Completion.TrySetCanceled(item.Token);
                    continue;
                }

                var queuedMs = Stopwatch.GetElapsedTime(item.EnqueuedAt).TotalMilliseconds;
                if (queuedMs >= WarnThresholdMs)
                {
                    _logger.LogWarning("Asset queue {Queue} waited {QueuedMs:0}ms before running {Label}.", _name, queuedMs, item.Label);
                }
                else if (queuedMs >= LogThresholdMs && _logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Asset queue {Queue} waited {QueuedMs:0}ms before running {Label}.", _name, queuedMs, item.Label);
                }

                var startTimestamp = Stopwatch.GetTimestamp();
                try
                {
                    item.Work(item.Token).GetAwaiter().GetResult();
                    item.Completion.TrySetResult(null);
                }
                catch (OperationCanceledException ex)
                {
                    var token = ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : item.Token;
                    item.Completion.TrySetCanceled(token);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Asset processing job failed.");
                    item.Completion.TrySetException(ex);
                }
                finally
                {
                    var durationMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
                    if (durationMs >= WarnThresholdMs)
                    {
                        _logger.LogWarning("Asset queue {Queue} job {Label} took {DurationMs:0}ms.", _name, item.Label, durationMs);
                    }
                    else if (durationMs >= LogThresholdMs && _logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug("Asset queue {Queue} job {Label} took {DurationMs:0}ms.", _name, item.Label, durationMs);
                    }
                }
            }
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposeState) != 0)
        {
            // stop the q
        }
        catch (InvalidOperationException) when (Volatile.Read(ref _disposeState) != 0)
        {
            // stop the q
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Asset queue {Queue} worker terminated unexpectedly.", _name);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return; 
        }

        try
        {
            _queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var allStopped = true;
        foreach (var worker in _workers)
        {
            if (worker.Join(WorkerJoinTimeout))
            {
                continue;
            }

            allStopped = false;
            _logger.LogWarning("Asset queue {Queue} worker {Worker} did not stop within {TimeoutMs}ms. Keeping backing queue alive to avoid disposing during active work.",
                _name, worker.Name, WorkerJoinTimeout.TotalMilliseconds);
        }

        if (!allStopped)
            return;

        _queue.Dispose();
    }

    private readonly record struct WorkItem(
        Func<CancellationToken, Task> Work,
        CancellationToken Token,
        TaskCompletionSource<object?> Completion,
        string Label,
        long EnqueuedAt);
}
