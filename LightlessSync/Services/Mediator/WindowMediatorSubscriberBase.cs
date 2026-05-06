using Dalamud.Interface.Windowing;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Mediator;

public abstract class WindowMediatorSubscriberBase : Window, IMediatorSubscriber, IDisposable
{
    protected readonly ILogger _logger;
    protected readonly PerformanceCollectorService _performanceCollectorService;

    protected WindowMediatorSubscriberBase(ILogger logger, LightlessMediator mediator, string name,
        PerformanceCollectorService performanceCollectorService, bool subscribeToUiToggle = true) : base(name)
    {
        _logger = logger;
        Mediator = mediator;
        _performanceCollectorService = performanceCollectorService;
        _logger.LogTrace("Creating {type}", GetType());

        if (subscribeToUiToggle)
        {
            Mediator.Subscribe<UiToggleMessage>(this, (msg) =>
            {
                if (msg.UiType == GetType())
                {
                    Toggle();
                }
            });
        }
    }

    public LightlessMediator Mediator { get; }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public override void Draw()
    {
        _performanceCollectorService.LogPerformance(this, $"Draw", DrawInternal);
    }

    protected abstract void DrawInternal();

    public virtual Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    protected virtual void Dispose(bool disposing)
    {
        _logger.LogTrace("Disposing {type}", GetType());

        Mediator.UnsubscribeAll(this);
    }
}