using Microsoft.Extensions.Logging;
using System.Threading.Channels;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> disposes detached pair runtimes after a grace period </summary>
public sealed class PairRuntimeDisposalService : IDisposable
{
    private sealed record RetirementItem(
        string PairUid,
        string Ident,
        DateTimeOffset DisposeAfter,
        Action DisposeAction,
        TaskCompletionSource? Completion);

    private readonly ILogger<PairRuntimeDisposalService> _logger;
    private readonly Channel<RetirementItem> _retirementChannel = Channel.CreateUnbounded<RetirementItem>(
        new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;
    private int _disposed;

    public PairRuntimeDisposalService(ILogger<PairRuntimeDisposalService> logger)
    {
        _logger = logger;
        _workerTask = Task.Run(() => ProcessAsync(_disposeCts.Token), _disposeCts.Token);
    }

    public static TimeSpan OfflineRetirementGracePeriod => TimeSpan.FromSeconds(60);

    public void ScheduleOfflineRetirement(string pairUid, string ident, Action disposeAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairUid);
        ArgumentNullException.ThrowIfNull(disposeAction);

        ScheduleDisposal(pairUid, ident, OfflineRetirementGracePeriod, disposeAction, completion: null);
    }

    public void ScheduleDetachedDisposal(string pairUid, string ident, Action disposeAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairUid);
        ArgumentNullException.ThrowIfNull(disposeAction);

        ScheduleDisposal(pairUid, ident, TimeSpan.Zero, disposeAction, completion: null);
    }

    public Task ScheduleDetachedDisposalAsync(string pairUid, string ident, Action disposeAction)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairUid);
        ArgumentNullException.ThrowIfNull(disposeAction);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ScheduleDisposal(pairUid, ident, TimeSpan.Zero, disposeAction, completion);
        return completion.Task;
    }

    private void ScheduleDisposal(
        string pairUid,
        string ident,
        TimeSpan delay,
        Action disposeAction,
        TaskCompletionSource? completion)
    {
        Enqueue(new RetirementItem(
            pairUid,
            ident,
            DateTimeOffset.UtcNow.Add(delay),
            disposeAction,
            completion));
    }

    private void Enqueue(RetirementItem item)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_retirementChannel.Writer.TryWrite(item))
        {
            InvokeDisposeAction(item);
        }
    }

    private async Task ProcessAsync(CancellationToken token)
    {
        var pending = new PriorityQueue<RetirementItem, DateTimeOffset>();

        try
        {
            while (true)
            {
                DrainChannelUnsafe(pending);

                if (pending.Count == 0)
                {
                    if (!await _retirementChannel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }

                var nextDueAt = pending.Peek().DisposeAfter;
                var delay = nextDueAt - DateTimeOffset.UtcNow;
                if (delay > TimeSpan.Zero)
                {
                    var waitForMoreItems = _retirementChannel.Reader.WaitToReadAsync(token).AsTask();
                    var waitForDelay = Task.Delay(delay, token);
                    var completed = await Task.WhenAny(waitForMoreItems, waitForDelay).ConfigureAwait(false);
                    if (completed == waitForMoreItems && await waitForMoreItems.ConfigureAwait(false))
                    {
                        continue;
                    }

                    await waitForDelay.ConfigureAwait(false);
                }

                DrainReadyItems(pending, force: false);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down clean up worker
        }
        finally
        {
            DrainChannelUnsafe(pending);
            DrainReadyItems(pending, force: true);
        }
    }

    private void DrainChannelUnsafe(PriorityQueue<RetirementItem, DateTimeOffset> pending)
    {
        while (_retirementChannel.Reader.TryRead(out var item))
        {
            pending.Enqueue(item, item.DisposeAfter);
        }
    }

    private void DrainReadyItems(PriorityQueue<RetirementItem, DateTimeOffset> pending, bool force)
    {
        var now = DateTimeOffset.UtcNow;
        while (pending.Count > 0)
        {
            var next = pending.Peek();
            if (!force && next.DisposeAfter > now)
            {
                break;
            }

            InvokeDisposeAction(pending.Dequeue());
        }
    }

    private void InvokeDisposeAction(RetirementItem item)
    {
        try
        {
            item.DisposeAction();
            item.Completion?.TrySetResult();
        }
        catch (Exception ex)
        {
            item.Completion?.TrySetException(ex);
            _logger.LogWarning(ex, "Failed to retire detached runtime for {uid} ({ident})", item.PairUid, item.Ident);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _retirementChannel.Writer.TryComplete();
        _disposeCts.Cancel();

        try
        {
            _workerTask.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // shutdown cancellation
        }
        finally
        {
            _disposeCts.Dispose();
        }
    }
}
