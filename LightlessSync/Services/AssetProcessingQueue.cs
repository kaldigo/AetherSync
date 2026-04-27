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
    private readonly ILogger _logger;
    private readonly string _name;
    private readonly Lock _workerGate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<int, WorkerRegistration> _workers = [];
    private int _activeWorkers;
    private int _disposeState;
    private int _nextWorkerIndex;

    public AssetProcessingQueue(ILogger logger, string name, int workerCount = 2)
    {
        _logger = logger;
        _name = string.IsNullOrWhiteSpace(name) ? "LightlessSync.AssetProcessing" : name;
        UpdateWorkerCount(workerCount);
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
        => new(_queue.Count, Volatile.Read(ref _activeWorkers), GetConfiguredWorkerCount());

    public void UpdateWorkerCount(int workerCount)
    {
        var resolvedWorkerCount = Math.Max(1, workerCount);
        List<WorkerRegistration>? workersToStop = null;

        lock (_workerGate)
        {
            if (Volatile.Read(ref _disposeState) != 0)
            {
                return;
            }

            var runningWorkers = _workers.Values
                .Where(static worker => !worker.StopSource.IsCancellationRequested)
                .OrderByDescending(static worker => worker.WorkerIndex)
                .ToList();

            if (resolvedWorkerCount > runningWorkers.Count)
            {
                var toAdd = resolvedWorkerCount - runningWorkers.Count;
                for (var i = 0; i < toAdd; i++)
                {
                    StartWorkerUnsafe();
                }

                return;
            }

            if (resolvedWorkerCount >= runningWorkers.Count)
            {
                return;
            }

            workersToStop = runningWorkers
                .Take(runningWorkers.Count - resolvedWorkerCount)
                .ToList();
        }

        if (workersToStop is null)
        {
            return;
        }

        foreach (var worker in workersToStop)
        {
            worker.StopSource.Cancel();
        }
    }

    private int GetConfiguredWorkerCount()
    {
        lock (_workerGate)
        {
            return _workers.Values.Count(static worker => !worker.StopSource.IsCancellationRequested);
        }
    }

    private void StartWorkerUnsafe()
    {
        var workerIndex = ++_nextWorkerIndex;
        var stopSource = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
        var worker = new Thread(() => RunSupervisedWorker(workerIndex, stopSource.Token))
        {
            IsBackground = true,
            Name = $"{_name}#{workerIndex}"
        };

        _workers[workerIndex] = new WorkerRegistration(workerIndex, worker, stopSource);
        worker.Start();
    }

    private void RunSupervisedWorker(int workerIndex, CancellationToken token)
    {
        try
        {
            QueueWorkerSupervisor.RunSupervisedWorkerAsync(
                    _logger,
                    _name,
                    workerIndex,
                    WorkerRestartDelay,
                    token,
                    (_, workerToken) => RunWorkerAsync(workerToken),
                    () => ShouldStopWorkers() || token.IsCancellationRequested)
                .GetAwaiter()
                .GetResult();
        }
        finally
        {
            lock (_workerGate)
            {
                if (_workers.Remove(workerIndex, out var registration))
                {
                    registration.StopSource.Dispose();
                }
            }
        }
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

        _disposeCts.Cancel();
        try
        {
            _queue.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        List<Thread> workers;
        lock (_workerGate)
        {
            workers = _workers.Values.Select(static worker => worker.Thread).ToList();
        }

        var allStopped = true;
        foreach (var worker in workers)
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

        _disposeCts.Dispose();
        _queue.Dispose();
    }

    private readonly record struct WorkerRegistration(
        int WorkerIndex,
        Thread Thread,
        CancellationTokenSource StopSource);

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
