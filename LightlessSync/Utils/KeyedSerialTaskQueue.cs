using System.Collections.Concurrent;

namespace LightlessSync.Utils;

internal sealed class KeyedSerialTaskQueue<TKey, TItem> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, QueueState> _queues;
    private readonly Func<TItem, Task> _processor;
    private readonly Action<TItem, Exception> _failureHandler;
    private readonly Lock _lifetimeLock = new();
    private readonly HashSet<Task> _processors = [];
    private Task? _completion;
    private int _workCount;

    public KeyedSerialTaskQueue(
        Func<TItem, Task> processor,
        Action<TItem, Exception> failureHandler,
        IEqualityComparer<TKey>? comparer = null)
    {
        _processor = processor;
        _failureHandler = failureHandler;
        _queues = new ConcurrentDictionary<TKey, QueueState>(comparer ?? EqualityComparer<TKey>.Default);
    }

    public bool HasWork => Volatile.Read(ref _workCount) > 0;

    /// <summary> accepts work unless completion has closed admission </summary>
    public bool Enqueue(TKey key, TItem item)
    {
        while (true)
        {
            QueueState queue;
            bool startProcessor;

            lock (_lifetimeLock)
            {
                if (_completion is not null)
                    return false;

                queue = _queues.GetOrAdd(key, static _ => new QueueState());
                lock (queue.SyncRoot)
                {
                    if (!_queues.TryGetValue(key, out QueueState? current) || !ReferenceEquals(current, queue))
                        continue;

                    queue.Items.Enqueue(item);
                    Interlocked.Increment(ref _workCount);
                    startProcessor = !queue.IsRunning;
                    queue.IsRunning = true;
                    if (startProcessor)
                        _processors.Add(queue.Completion.Task);
                }
            }

            if (startProcessor)
            {
                _ = ProcessAsync(key, queue);
            }

            return true;
        }
    }

    /// <summary> closes admission and joins every accepted processor </summary>
    public Task CompleteAsync()
    {
        lock (_lifetimeLock)
        {
            return _completion ??= Task.WhenAll(_processors.ToArray());
        }
    }

    public RemovalResult RemoveAllPending()
        => RemovePending(static _ => true);

    public RemovalResult RemovePending(Predicate<TItem> predicate)
    {
        List<TItem> running = [];
        List<TItem> pending = [];
        foreach (KeyValuePair<TKey, QueueState> entry in _queues)
        {
            QueueState queue = entry.Value;
            lock (queue.SyncRoot)
            {
                if (queue.HasCurrentItem && predicate(queue.CurrentItem!))
                    running.Add(queue.CurrentItem!);

                int pendingCount = queue.Items.Count;
                for (int i = 0; i < pendingCount; i++)
                {
                    TItem item = queue.Items.Dequeue();
                    if (predicate(item))
                    {
                        pending.Add(item);
                        Interlocked.Decrement(ref _workCount);
                    }
                    else
                    {
                        queue.Items.Enqueue(item);
                    }
                }
            }
        }

        return new RemovalResult(running, pending);
    }

    private async Task ProcessAsync(TKey key, QueueState queue)
    {
        try
        {
            while (TryTakeNext(key, queue, out TItem? item))
            {
                try
                {
                    await _processor(item).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    try
                    {
                        _failureHandler(item, ex);
                    }
                    catch
                    {
                        // keep later work moving if failure reporting also fails
                    }
                }
                finally
                {
                    ClearCurrent(queue);
                    Interlocked.Decrement(ref _workCount);
                }
            }
        }
        finally
        {
            queue.Completion.TrySetResult();
            lock (_lifetimeLock)
            {
                _processors.Remove(queue.Completion.Task);
            }
        }
    }

    private bool TryTakeNext(TKey key, QueueState queue, out TItem item)
    {
        lock (queue.SyncRoot)
        {
            if (queue.Items.TryDequeue(out item!))
            {
                queue.CurrentItem = item;
                queue.HasCurrentItem = true;
                return true;
            }

            queue.IsRunning = false;
            _queues.TryRemove(new KeyValuePair<TKey, QueueState>(key, queue));
            item = default!;
            return false;
        }
    }

    private static void ClearCurrent(QueueState queue)
    {
        lock (queue.SyncRoot)
        {
            queue.CurrentItem = default;
            queue.HasCurrentItem = false;
        }
    }

    private sealed class QueueState
    {
        public Lock SyncRoot { get; } = new();
        public Queue<TItem> Items { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsRunning { get; set; }
        public bool HasCurrentItem { get; set; }
        public TItem? CurrentItem { get; set; }
    }

    public readonly record struct RemovalResult(
        IReadOnlyList<TItem> Running,
        IReadOnlyList<TItem> Pending);
}
