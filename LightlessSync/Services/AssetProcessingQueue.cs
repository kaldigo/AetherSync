using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services;

public sealed class AssetProcessingQueue : IDisposable
{
    private const int LogThresholdMs = 500;
    private const int WarnThresholdMs = 5000;
    private static readonly TimeSpan WorkerRestartDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan WorkerJoinTimeout = TimeSpan.FromSeconds(2);

    private readonly BlockingCollection<WorkItem> _queue = new();
    private readonly Thread[] _workers;
    private readonly ILogger _logger;
    private readonly string _name;
    private int _activeWorkers;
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
            var worker = new Thread(() => RunSupervisedWorker(workerIndex))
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

    public AssetProcessingQueueMetrics GetMetrics()
        => new(_queue.Count, Volatile.Read(ref _activeWorkers), _workers.Length);

    private void RunSupervisedWorker(int workerIndex)
    {
        QueueWorkerSupervisor.RunSupervisedWorkerAsync(
                _logger,
                _name,
                workerIndex,
                WorkerRestartDelay,
                CancellationToken.None,
                (_, token) => RunWorkerAsync(token),
                ShouldStopWorkers)
            .GetAwaiter()
            .GetResult();
    }

    private Task RunWorkerAsync(CancellationToken token)
    {
        try
        {
            foreach (var item in _queue.GetConsumingEnumerable(token))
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
                Interlocked.Increment(ref _activeWorkers);
                try
                {
                    item.Work(item.Token).GetAwaiter().GetResult();
                    item.Completion.TrySetResult(null);
                }
                catch (OperationCanceledException ex)
                {
                    var canceledToken = ex.CancellationToken.IsCancellationRequested ? ex.CancellationToken : item.Token;
                    item.Completion.TrySetCanceled(canceledToken);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Asset processing job failed.");
                    item.Completion.TrySetException(ex);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeWorkers);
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
        catch (OperationCanceledException) when (token.IsCancellationRequested || ShouldStopWorkers())
        {
            // stop the q
        }
        catch (ObjectDisposedException) when (ShouldStopWorkers())
        {
            // stop the q
        }
        catch (InvalidOperationException) when (ShouldStopWorkers())
        {
            // stop the q
        }

        return Task.CompletedTask;
    }

    private bool ShouldStopWorkers()
        => Volatile.Read(ref _disposeState) != 0 || _queue.IsAddingCompleted;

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

public readonly record struct AssetProcessingQueueMetrics(
    int PendingCount,
    int ActiveCount,
    int WorkerCount);