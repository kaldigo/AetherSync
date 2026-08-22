using LightlessSync.WebAPI.SignalR.Utils;

namespace LightlessSync.Services.ServerConfiguration
{
    internal enum OAuthUidLookupOutcome
    {
        Available,
        TemporarilyUnavailable,
        InvalidSession,
        Rejected
    }

    internal sealed record OAuthUidLookupResult(
        OAuthUidLookupOutcome Outcome,
        Dictionary<string, string>? Uids,
        AuthFailure? Failure)
    {
        public static OAuthUidLookupResult Available(Dictionary<string, string> uids)
        {
            return new OAuthUidLookupResult(OAuthUidLookupOutcome.Available, uids, null);
        }

        public static OAuthUidLookupResult TemporarilyUnavailable(AuthFailure? failure = null)
        {
            return new OAuthUidLookupResult(OAuthUidLookupOutcome.TemporarilyUnavailable, null, failure);
        }

        public static OAuthUidLookupResult FromFailure(AuthFailure failure)
        {
            return failure.Kind switch
            {
                AuthFailureKind.Invalidate => new OAuthUidLookupResult(OAuthUidLookupOutcome.InvalidSession, null, failure),
                AuthFailureKind.Reject => new OAuthUidLookupResult(OAuthUidLookupOutcome.Rejected, null, failure),
                _ => TemporarilyUnavailable(failure)
            };
        }
    }
}