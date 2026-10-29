using System.Net;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.Routing
{
    internal sealed class ServiceRateLimitException(TimeSpan retryAfter) : HttpRequestException(
        "The service requested a retry delay", null, HttpStatusCode.TooManyRequests)
    {
        internal TimeSpan RetryAfter { get; } = retryAfter;

        internal static TimeSpan ReadRetryAfter(RetryConditionHeaderValue? header)
        {
            TimeSpan delay = header?.Delta ?? (header?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(30);
            return TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 1, TimeSpan.FromDays(1).TotalSeconds));
        }
    }
}
