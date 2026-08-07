using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using System.Threading.Channels;

namespace LightlessSync.Services.Mediator;

public sealed class LightlessMediator : IHostedService
{
    private readonly Lock _addRemoveLock = new();
    private readonly ConcurrentDictionary<object, DateTime> _lastErrorTime = [];
    private readonly ILogger<LightlessMediator> _logger;
    private readonly CancellationTokenSource _queueCts = new();
    private readonly Channel<MessageBase> _messageChannel = Channel.CreateUnbounded<MessageBase>(new UnboundedChannelOptions()
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly ConcurrentDictionary<Type, HashSet<SubscriberAction>> _subscriberDict = [];
    private readonly ConcurrentDictionary<Type, SubscriberAction[]> _subscriberCache = [];
    private readonly TaskCompletionSource _processQueueStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<Type, Action<IReadOnlyList<SubscriberAction>, MessageBase>> _executeDelegates = new();
    private Task? _queueTask;
    public LightlessMediator(ILogger<LightlessMediator> logger, PerformanceCollectorService performanceCollector, LightlessConfigService lightlessConfigService)
    {
        _logger = logger;
        _performanceCollector = performanceCollector;
        _lightlessConfigService = lightlessConfigService;
    }

    public void PrintSubscriberInfo()
    {
        foreach (var subscriber in _subscriberDict.SelectMany(c => c.Value.Select(v => v.Subscriber))
            .DistinctBy(p => p).OrderBy(p => p.GetType().FullName, StringComparer.Ordinal).ToList())
        {
            _logger.LogInformation("Subscriber {type}: {sub}", subscriber.GetType().Name, subscriber.ToString());
            StringBuilder sb = new();
            sb.Append("=> ");
            foreach (var item in _subscriberDict.Where(item => item.Value.Any(v => v.Subscriber == subscriber)).ToList())
            {
                sb.Append(item.Key.Name).Append(", ");
            }

            if (!string.Equals(sb.ToString(), "=> ", StringComparison.Ordinal))
                _logger.LogInformation("{sb}", sb.ToString());
            _logger.LogInformation("---");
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
            _messageChannel.Writer.TryWrite(message);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting LightlessMediator");
        _queueTask = RunQueueAsync(_queueCts.Token);

        _logger.LogInformation("Started LightlessMediator");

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
                HashSet<MessageBase> processedMessages = [];
                while (reader.TryRead(out var message))
                {
                    if (!processedMessages.Add(message)) { continue; }

                    ExecuteMessage(message);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogInformation("LightlessMediator stopped");
        }
    }

    public void Subscribe<T>(IMediatorSubscriber subscriber, Action<T> action) where T : MessageBase
    {
        lock (_addRemoveLock)
        {
            _subscriberDict.TryAdd(typeof(T), []);

            if (!_subscriberDict[typeof(T)].Add(new(subscriber, action)))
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
            if (_subscriberDict.ContainsKey(typeof(T)))
            {
                _subscriberDict[typeof(T)].RemoveWhere(p => p.Subscriber == subscriber);
                _subscriberCache.TryRemove(typeof(T), out _);
            }
        }
    }

    internal void UnsubscribeAll(IMediatorSubscriber subscriber)
    {
        lock (_addRemoveLock)
        {

            _logger.LogDebug("unsubscribed from {num}", _subscriberDict.Count);
            foreach (Type kvp in _subscriberDict.Select(k => k.Key))
            {
                int unSubbed = _subscriberDict[kvp]?.RemoveWhere(p => p.Subscriber == subscriber) ?? 0;
                if (unSubbed > 0)
                {
                    _subscriberCache.TryRemove(kvp, out _);
                }
            }
        }
    }

    private void ExecuteMessage(MessageBase message)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.MediatorDispatch);
        var msgType = message.GetType();
        if (!_subscriberDict.TryGetValue(msgType, out HashSet<SubscriberAction>? subscribers) || subscribers == null || subscribers.Count == 0)
            return;

        if (!_subscriberCache.TryGetValue(msgType, out var cached))
        {
            lock (_addRemoveLock)
            {
                if (!_subscriberCache.TryGetValue(msgType, out cached))
                {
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
            .GetMethod(nameof(CreateExecutorGeneric), BindingFlags.Public | BindingFlags.Instance)?
            .MakeGenericMethod(messageType);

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
        var skipPerf = message is DelayedFrameworkUpdateMessage or FrameworkUpdateMessage;
        foreach (SubscriberAction subscriber in subscribers)
        {
            try
            {
                if (_lightlessConfigService.Current.LogPerformance && !skipPerf)
                {
                    var isSameThread = message.KeepThreadContext ? "$" : string.Empty;
                    _performanceCollector.LogPerformance(this, $"{isSameThread}Execute>{message.GetType().Name}+{subscriber.Subscriber.GetType().Name}>{subscriber.Subscriber}",
                        () => ((Action<T>)subscriber.Action).Invoke(message));
                }
                else
                {
                    ((Action<T>)subscriber.Action).Invoke(message);
                }
            }
            catch (Exception ex)
            {
                if (_lastErrorTime.TryGetValue(subscriber, out var lastErrorTime) && lastErrorTime.Add(TimeSpan.FromSeconds(10)) > DateTime.UtcNow)
                    continue;

                _logger.LogError(ex.InnerException ?? ex, "Error executing {type} for subscriber {subscriber}",
                    message.GetType().Name, subscriber.Subscriber.GetType().Name);
                _lastErrorTime[subscriber] = DateTime.UtcNow;
            }
        }
    }

    public void StartQueueProcessing()
    {
        _logger.LogInformation("Starting Message Queue Processing");
        _processQueueStarted.TrySetResult();
    }

    public sealed class SubscriberAction
    {
        public SubscriberAction(IMediatorSubscriber subscriber, object action)
        {
            Subscriber = subscriber;
            Action = action;
        }

        public object Action { get; }
        public IMediatorSubscriber Subscriber { get; }
    }
}