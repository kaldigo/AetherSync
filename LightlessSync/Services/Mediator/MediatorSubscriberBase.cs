using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Mediator;

public abstract class MediatorSubscriberBase : IMediatorSubscriber
{
    protected MediatorSubscriberBase(ILogger logger, LightlessMediator mediator)
    {
        Logger = logger;

        Logger.LogTrace("Creating {type}", GetType().Name);
        Mediator = mediator;
    }

    public LightlessMediator Mediator { get; }
    protected ILogger Logger { get; }

    protected void UnsubscribeAll()
    {
        Logger.LogTrace("Unsubscribing from all for {type} ({this})", GetType().Name, this);
        Mediator.UnsubscribeAll(this);
    }
}
