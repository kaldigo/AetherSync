using System.Net;

using LightlessSync.WebAPI.Routing;

namespace LightlessSync.WebAPI.SignalR.Utils;

public enum AuthFailureContext
{
    AuthenticationEndpoint,
    OAuthMaintenanceEndpoint,
    SignalRTransport
}

public enum AuthFailureKind
{
    /// <summary>Success</summary>
    None,
    /// <summary>5xx, network/transport error, unknown status. Plugin should retry.</summary>
    Transient,

    /// <summary>The authentication endpoint rejected the credentials; sign in again.</summary>
    Invalidate,

    /// <summary>A request that will not recover by retrying, such as a ban response.</summary>
    Reject,
}

public sealed record AuthFailure(AuthFailureKind Kind, HttpStatusCode? Status, string? Reason)
{
    public TimeSpan? RetryAfter { get; init; }
    public bool ShouldInvalidateOAuthSession => Kind == AuthFailureKind.Invalidate;
    public bool IsTerminal => Kind == AuthFailureKind.Reject;
}

/// <summary>
/// Single home for auth failure classification. Callers can map the kind to
/// their own action, depending on what they're doing at the time, but the underlying
/// decision point is here.
/// </summary>
public static class AuthFailureClassifier
{
    public static AuthFailure FromException(Exception? ex, string? bodyHint = null,
        AuthFailureContext context = AuthFailureContext.AuthenticationEndpoint)
    {
        var authFailure = ExtractAuthFailure(ex);
        return authFailure ?? FromResponse(ExtractStatus(ex), bodyHint, context);
    }

    public static AuthFailure FromResponse(HttpStatusCode? status, string? body,
        AuthFailureContext context = AuthFailureContext.AuthenticationEndpoint)
    {
        if (status is null)
            return new(AuthFailureKind.Transient, null, body);

        var code = (int)status;
        if (code >= 200 && code < 300)
            return new(AuthFailureKind.None, status, body);

        return (status, context) switch
        {
            (HttpStatusCode.Unauthorized, AuthFailureContext.SignalRTransport) => new AuthFailure(AuthFailureKind.Transient,
                status, body),
            (HttpStatusCode.Forbidden, AuthFailureContext.SignalRTransport) => new AuthFailure(AuthFailureKind.Transient,
                status, body),
            (HttpStatusCode.Forbidden, AuthFailureContext.OAuthMaintenanceEndpoint) => new AuthFailure(
                AuthFailureKind.Transient, status, body),
            (HttpStatusCode.Unauthorized, _)
                => new(AuthFailureKind.Invalidate, status, body),
            (HttpStatusCode.Forbidden, _)
                => new(AuthFailureKind.Reject, status, body),
            _ => new(AuthFailureKind.Transient, status, body),
        };
    }

    private static AuthFailure? ExtractAuthFailure(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is ServiceRateLimitException limited)
                return new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.TooManyRequests, limited.Message)
                    { RetryAfter = limited.RetryAfter };
            if (ex is LightlessAuthFailureException auth)
            {
                return auth.Failure;
            }

            ex = ex.InnerException;
        }

        return null;
    }

    private static HttpStatusCode? ExtractStatus(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is HttpRequestException http) return http.StatusCode;
            ex = ex.InnerException;
        }
        return null;
    }

}
