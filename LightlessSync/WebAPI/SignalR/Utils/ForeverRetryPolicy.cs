using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Notifications;
using LightlessSync.UtilsEnum.Enum;
using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI.SignalR.Utils;

public class ForeverRetryPolicy : IRetryPolicy
{
    private readonly LightlessMediator _mediator;
    private bool _sentDisconnected = false;

    public ForeverRetryPolicy(LightlessMediator mediator)
    {
        _mediator = mediator;
    }

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        // No point to retry these failures
        var failure = AuthFailureClassifier.FromException(
            retryContext.RetryReason, context: AuthFailureContext.SignalRTransport);
        if (failure.IsTerminal)
        {
            _mediator.Publish(NotificationAlerts.Required("Account not accepted",
                "The server didn't accept this account. Open Lightless (/light) for details.",
                NotificationType.Warning, TimeSpan.FromSeconds(10)));
            _mediator.Publish(new DisconnectedMessage());
            _sentDisconnected = true;
            return null;
        }
        if (failure.ShouldInvalidateOAuthSession)
        {
            _mediator.Publish(NotificationAlerts.Required("Sign-in expired",
                "Your sign-in token is no longer valid. You'll need to sign in again.",
                NotificationType.Warning, TimeSpan.FromSeconds(10)));
            _mediator.Publish(new DisconnectedMessage());
            _sentDisconnected = true;
            return null;
        }

        TimeSpan timeToWait = TimeSpan.FromSeconds(new Random().Next(10, 20));
        if (retryContext.PreviousRetryCount == 0)
        {
            _sentDisconnected = false;
            timeToWait = TimeSpan.FromSeconds(3);
        }
        else if (retryContext.PreviousRetryCount == 1) timeToWait = TimeSpan.FromSeconds(5);
        else if (retryContext.PreviousRetryCount == 2) timeToWait = TimeSpan.FromSeconds(10);
        else
        {
            if (!_sentDisconnected)
            {
                _mediator.Publish(new NotificationMessage("Connection lost", "Connection lost to server", NotificationType.Warning, TimeSpan.FromSeconds(10)));
                _mediator.Publish(new DisconnectedMessage(ConnectionDisconnectReason.ConnectionUnavailable));
            }
            _sentDisconnected = true;
        }

        return timeToWait;
    }
}
