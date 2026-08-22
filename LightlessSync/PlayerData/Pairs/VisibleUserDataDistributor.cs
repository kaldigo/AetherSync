using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
/// Forwards pair and visibility events to <see cref="PairOutboundDistributionCoordinator"/>.
/// It does not track recipients or sends itself.
/// </summary>
internal sealed class VisibleUserDataDistributor : DisposableMediatorSubscriberBase
{
    private readonly PairOutboundDistributionCoordinator _outbound;

    public VisibleUserDataDistributor(ILogger<VisibleUserDataDistributor> logger,
        PairOutboundDistributionCoordinator outbound,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _outbound = outbound;

        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => RecipientsChanged());
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => RecipientsChanged());
        Mediator.Subscribe<VisibilityChange>(this, _ => RecipientsChanged());
        Mediator.Subscribe<ConnectedMessage>(this, _ => RecipientsChanged());
        Mediator.Subscribe<DisconnectedMessage>(this, _ => RecipientsChanged());
        Mediator.Subscribe<PairOnlineMessage>(this,
            message => Reassert(message.PairIdent, $"visible online pair {message.PairIdent.UserId}"));
        Mediator.Subscribe<PairOutboundFullResendRequestedMessage>(this,
            message => Reassert(message.PairIdent, message.Reason));

        RecipientsChanged();
    }

    private void RecipientsChanged()
    {
        _outbound.RecipientsChanged();
    }

    private void Reassert(PairUniqueIdentifier pairIdent, string reason)
    {
        _outbound.Reassert(pairIdent.UserId, reason);
    }
}
