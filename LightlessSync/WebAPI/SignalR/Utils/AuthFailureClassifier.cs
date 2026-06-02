using System.Net;

namespace LightlessSync.WebAPI.SignalR.Utils;

public enum AuthFailureKind
{
    /// <summary>Success</summary>
    None,
    /// <summary>5xx, network/transport error, unknown status. Plugin should retry.</summary>
    Transient,
    /// <summary>401 (EXCLUDING bans); session should be invalidated so user signs in again.</summary>
    Invalidate,
    /// <summary>403, or a 401-with-ban-message. Cases where signing in again won't help.</summary>
    Reject,
}

public sealed record AuthFailure(AuthFailureKind Kind, HttpStatusCode? Status, string? Reason)
{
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
    public static AuthFailure FromException(Exception? ex, string? bodyHint = null)
        => FromResponse(ExtractStatus(ex), bodyHint);

    public static AuthFailure FromResponse(HttpStatusCode? status, string? body)
    {
        if (status is null)
            return new(AuthFailureKind.Transient, null, body);

        var code = (int)status;
        if (code >= 200 && code < 300)
            return new(AuthFailureKind.None, status, body);

        return status switch
        {
            HttpStatusCode.Unauthorized when LooksLikeBanResponse(body)
                => new(AuthFailureKind.Reject, status, body),
            HttpStatusCode.Unauthorized
                => new(AuthFailureKind.Invalidate, status, body),
            HttpStatusCode.Forbidden
                => new(AuthFailureKind.Reject, status, body),
            _ => new(AuthFailureKind.Transient, status, body),
        };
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

    // Matches AuthControllerBase.GenericAuthResponse ban responses:
    //   "Your character is banned from using the service."
    //   "Your Lightless account is banned from using the service."
    // Server returns 401 (not 403) for these; this lets us route them as terminal anyway.
    private static bool LooksLikeBanResponse(string? body)
        => !string.IsNullOrEmpty(body)
           && body.Contains("banned from using the service", StringComparison.OrdinalIgnoreCase);
}
