using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Threading.Channels;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Mediator;

public sealed class LightlessMediator(
    ILogger<LightlessMediator> logger,
    PerformanceCollectorService performanceCollector,
    LightlessConfigService lightlessConfigService) : IHostedService
{
    private readonly Lock _addRemoveLock = new();
    private readonly ConcurrentDictionary<object, DateTime> _lastErrorTime = [];
    private readonly CancellationTokenSource _queueCts = new();

    private readonly Channel<(MessageBase Message, IMediatorExecutionGuard? Guard)> _messageChannel =
        Channel.CreateUnbounded<(MessageBase, IMediatorExecutionGuard?)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Dictionary<Type, HashSet<SubscriberAction>> _subscriberDict = [];
    private readonly ConcurrentDictionary<Type, SubscriberAction[]> _subscriberCache = [];
    private readonly TaskCompletionSource _processQueueStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly ConcurrentDictionary<Type, Action<IReadOnlyList<SubscriberAction>, MessageBase>> _executeDelegates =
        new();
    private Task? _queueTask;

    public void PrintSubscriberInfo()
    {
        List<(IMediatorSubscriber Subscriber, string MessageType)> subscriptions = [];
        lock (_addRemoveLock)
        {
            foreach (var (messageType, subscribers) in _subscriberDict)
            {
                foreach (var action in subscribers)
                {
                    subscriptions.Add((action.Subscriber, messageType.Name));
                }
            }
        }

        foreach (var subscription in subscriptions
                     .GroupBy(entry => entry.Subscriber)
                     .OrderBy(group => group.Key.GetType().FullName, StringComparer.Ordinal))
        {
            var subscriber = subscription.Key;
            logger.LogInformation("Subscriber {type}: {sub}", subscriber.GetType().Name, subscriber.ToString());
            StringBuilder sb = new();
            sb.Append("=> ");
            foreach (var (_, messageType) in subscription.OrderBy(entry => entry.MessageType, StringComparer.Ordinal))
            {
                sb.Append(messageType).Append(", ");
            }

            if (!string.Equals(sb.ToString(), "=> ", StringComparison.Ordinal))
                logger.LogInformation("{sb}", sb.ToString());
            logger.LogInformation("---");
        }
    }

    public void Publish<T>(T message) where T : MessageBase
    {
        if (message.KeepThreadContext)
        {
            ExecuteMessage(message);
        }
        else
        {
            _messageChannel.Writer.TryWrite((message, MediatorExecutionScope.Capture()));
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        logger.LogInformation("Starting LightlessMediator");
        _queueTask = RunQueueAsync(_queueCts.Token);

        logger.LogInformation("Started LightlessMediator");

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _messageChannel.Writer.TryComplete();
        await _queueCts.CancelAsync().ConfigureAwait(false);
        if (_queueTask is not null)
        {
            await _queueTask.ConfigureAwait(false);
        }

        _queueCts.Dispose();
    }

    private async Task RunQueueAsync(CancellationToken token)
    {
        try
        {
            await _processQueueStarted.Task.WaitAsync(token).ConfigureAwait(false);

            var reader = _messageChannel.Reader;
            while (await reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                HashSet<(MessageBase, MediatorExecutionLifetime?)> processedMessages = [];
                while (reader.TryRead(out var queuedMessage))
                {
                    var message = queuedMessage.Message;

                    if (queuedMessage.Guard is { } guard)
                    {
                        guard.TryRun(() =>
                        {
                            if (processedMessages.Add((message, guard.Lifetime)))
                            {
                                ExecuteMessage(message);
                            }
                        });
                    }
                    else if (processedMessages.Add((message, null)))
                    {
                        ExecuteMessage(message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            logger.LogInformation("LightlessMediator stopped");
        }
    }

    public void Subscribe<T>(IMediatorSubscriber subscriber, Action<T> action) where T : MessageBase
    {
        lock (_addRemoveLock)
        {
            if (!_subscriberDict.TryGetValue(typeof(T), out var subscribers))
            {
                subscribers = [];
                _subscriberDict.Add(typeof(T), subscribers);
            }

            if (!subscribers.Add(new(subscriber, action)))
            {
                throw new InvalidOperationException("Already subscribed");
            }

            _subscriberCache.TryRemove(typeof(T), out _);
        }
    }

    public void Unsubscribe<T>(IMediatorSubscriber subscriber) where T : MessageBase
    {
        lock (_addRemoveLock)
        {
            if (_subscriberDict.TryGetValue(typeof(T), out var subscribers)
                && subscribers.RemoveWhere(action => action.Subscriber == subscriber) > 0)
            {
                _subscriberCache.TryRemove(typeof(T), out _);
            }
        }
    }

    internal void UnsubscribeAll(IMediatorSubscriber subscriber)
    {
        lock (_addRemoveLock)
        {
            logger.LogDebug("unsubscribed from {num}", _subscriberDict.Count);
            foreach (var (messageType, subscribers) in _subscriberDict)
            {
                if (subscribers.RemoveWhere(action => action.Subscriber == subscriber) > 0)
                {
                    _subscriberCache.TryRemove(messageType, out _);
                }
            }
        }
    }

    private void ExecuteMessage(MessageBase message)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.MediatorDispatch);
        var msgType = message.GetType();
        if (!_subscriberCache.TryGetValue(msgType, out var cached))
        {
            lock (_addRemoveLock)
            {
                if (!_subscriberCache.TryGetValue(msgType, out cached))
                {
                    if (!_subscriberDict.TryGetValue(msgType, out var subscribers) || subscribers.Count == 0)
                    {
                        return;
                    }

                    var list = new List<SubscriberAction>(subscribers.Count);
                    foreach (var sub in subscribers)
                    {
                        if (sub.Subscriber != null)
                            list.Add(sub);
                    }

                    list.Sort((a, b) =>
                    {
                        var aPriority = a.Subscriber is IHighPriorityMediatorSubscriber ? 0 : 1;
                        var bPriority = b.Subscriber is IHighPriorityMediatorSubscriber ? 0 : 1;
                        return aPriority.CompareTo(bPriority);
                    });

                    cached = [.. list];
                    _subscriberCache[msgType] = cached;
                }
            }
        }

        var executor = _executeDelegates.GetOrAdd(msgType, CreateExecutor);
        executor(cached, message);
    }

    private Action<IReadOnlyList<SubscriberAction>, MessageBase> CreateExecutor(Type messageType)
    {
        var method = GetType()
            .GetMethod(nameof(CreateExecutorGeneric), BindingFlags.Public | BindingFlags.Instance)
            ?.MakeGenericMethod(messageType);

        if (method == null)
            throw new InvalidOperationException($"Unable to create executor for {messageType.Name}");

        return (Action<IReadOnlyList<SubscriberAction>, MessageBase>)method.Invoke(this, Array.Empty<object>())!;
    }

    public Action<IReadOnlyList<SubscriberAction>, MessageBase> CreateExecutorGeneric<T>() where T : MessageBase
    {
        Action<IReadOnlyList<SubscriberAction>, T> exec = ExecuteReflected;
        return (subscribers, message) => exec(subscribers, (T)message);
    }

    private void ExecuteReflected<T>(IReadOnlyList<SubscriberAction> subscribers, T message) where T : MessageBase
    {
        var skipPerf = message is DelayedFrameworkUpdateMessage or FrameworkUpdateMessage or FrameworkTickMessage;
        foreach (SubscriberAction subscriber in subscribers)
        {
            try
            {
                if (lightlessConfigService.Current.LogPerformance && !skipPerf)
                {
                    var isSameThread = message.KeepThreadContext ? "$" : string.Empty;
                    performanceCollector.LogPerformance(this,
                        $"{isSameThread}Execute>{message.GetType().Name}+{subscriber.Subscriber.GetType().Name}>{subscriber.Subscriber}",
                        () => ((Action<T>)subscriber.Action).Invoke(message));
                }
                else
                {
                    ((Action<T>)subscriber.Action).Invoke(message);
                }
            }
            catch (Exception ex)
            {
                if (_lastErrorTime.TryGetValue(subscriber, out var lastErrorTime) &&
                    lastErrorTime.Add(TimeSpan.FromSeconds(10)) > DateTime.UtcNow)
                    continue;

                logger.LogError(ex.InnerException ?? ex, "Error executing {type} for subscriber {subscriber}",
                    message.GetType().Name, subscriber.Subscriber.GetType().Name);
                _lastErrorTime[subscriber] = DateTime.UtcNow;
            }
        }
    }

    public void StartQueueProcessing()
    {
        logger.LogInformation("Starting Message Queue Processing");
        _processQueueStarted.TrySetResult();
    }

    public sealed class SubscriberAction(IMediatorSubscriber subscriber, object action)
    {
        public object Action { get; } = action;
        public IMediatorSubscriber Subscriber { get; } = subscriber;
    }
}
