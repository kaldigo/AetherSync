namespace LightlessSync.WebAPI.SignalR.Utils;

internal static class HttpExceptionExtensions
{
    public static bool IsUnauthorized(this Exception? ex)
        => MatchesStatus(ex, System.Net.HttpStatusCode.Unauthorized);

    public static bool IsForbidden(this Exception? ex)
        => MatchesStatus(ex, System.Net.HttpStatusCode.Forbidden);

    private static bool MatchesStatus(Exception? ex, System.Net.HttpStatusCode status)
    {
        while (ex is not null)
        {
            if (ex is HttpRequestException http && http.StatusCode == status)
                return true;
            ex = ex.InnerException;
        }
        return false;
    }
}
