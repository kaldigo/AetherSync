using Dalamud.Interface.Windowing;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.UI.Style;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Mediator;

public abstract class WindowMediatorSubscriberBase : Window, IMediatorSubscriber, IDisposable
{
    protected readonly ILogger _logger;
    protected readonly PerformanceCollectorService _performanceCollectorService;
    private readonly Action _drawAction;
    private readonly string _drawPerformanceCounterName;

    protected WindowMediatorSubscriberBase(ILogger logger, LightlessMediator mediator, string name,
        PerformanceCollectorService performanceCollectorService, bool subscribeToUiToggle = true) : base(name)
    {
        _logger = logger;
        Mediator = mediator;
        _performanceCollectorService = performanceCollectorService;
        _drawAction = DrawInternal;
        _drawPerformanceCounterName = PerformanceCollectorService.BuildCounterName(this, "Draw");
        _logger.LogTrace("Creating {type}", GetType());
        AllowBackgroundBlur = false;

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
    internal bool IsTemporarilyHidden { get; set; }

    public override bool DrawConditions()
        => !IsTemporarilyHidden && base.DrawConditions();

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    public override void Draw()
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.UIWindowDraw);
        var useLightlessBackdrop = MainStyle.ShouldUseTheme;
        AllowBackgroundBlur = !useLightlessBackdrop;
        if (useLightlessBackdrop)
            WindowBackdropRenderer.Draw(Flags, BgAlpha);

        _performanceCollectorService.LogPerformance(_drawPerformanceCounterName, _drawAction);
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