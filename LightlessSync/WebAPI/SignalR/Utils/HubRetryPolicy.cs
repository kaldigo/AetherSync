using Microsoft.AspNetCore.SignalR.Client;

namespace LightlessSync.WebAPI.SignalR.Utils;

public sealed class HubRetryPolicy(Action<Exception?> recoverAuthentication, Action connectionUnavailable) : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        recoverAuthentication(retryContext.RetryReason);
        var failure = AuthFailureClassifier.FromException(
            retryContext.RetryReason, context: AuthFailureContext.SignalRTransport);
        if (failure.IsTerminal || failure.ShouldInvalidateOAuthSession)
            return null;

        if (retryContext.PreviousRetryCount == 3)
        {
            connectionUnavailable();
            return null;
        }
        if (retryContext.PreviousRetryCount > 3)
            return null;

        return failure.RetryAfter ?? TimeSpan.FromSeconds(retryContext.PreviousRetryCount switch
        {
            0 => 3,
            1 => 5,
            _ => 10,
        });
    }
}
