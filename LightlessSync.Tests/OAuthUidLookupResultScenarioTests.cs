using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Net;

namespace LightlessSync.Tests
{
    public sealed class OAuthUidLookupResultScenarioTests
    {
        [Fact]
        public void Verified_credential_rejection_is_preserved_as_invalid_session()
        {
            var failure = new AuthFailure(AuthFailureKind.Invalidate, HttpStatusCode.Unauthorized, "expired");

            var result = OAuthUidLookupResult.FromFailure(failure);

            Assert.Equal(OAuthUidLookupOutcome.InvalidSession, result.Outcome);
            Assert.Same(failure, result.Failure);
            Assert.Null(result.Uids);
        }

        [Fact]
        public void Verified_account_rejection_remains_distinct_from_expired_session()
        {
            var failure = new AuthFailure(AuthFailureKind.Reject, HttpStatusCode.Unauthorized, "banned");

            var result = OAuthUidLookupResult.FromFailure(failure);

            Assert.Equal(OAuthUidLookupOutcome.Rejected, result.Outcome);
            Assert.Same(failure, result.Failure);
        }

        [Fact]
        public void Service_unavailability_remains_nonterminal()
        {
            var failure = new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.ServiceUnavailable, null);

            var result = OAuthUidLookupResult.FromFailure(failure);

            Assert.Equal(OAuthUidLookupOutcome.TemporarilyUnavailable, result.Outcome);
            Assert.Same(failure, result.Failure);
        }
    }
}