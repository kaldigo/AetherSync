using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using System.Net;

namespace LightlessSync.Tests
{
    public sealed class ConnectionRecoveryPolicyScenarioTests
    {
        private static readonly DateTime Now = new(2026, 8, 20, 12, 0, 0, DateTimeKind.Utc);

        [Theory]
        [InlineData(691201, false, (int)OAuthLoginTokenAction.UseCurrent)]
        [InlineData(604801, false, (int)OAuthLoginTokenAction.UseCurrent)]
        [InlineData(604800, false, (int)OAuthLoginTokenAction.Renew)]
        [InlineData(1, false, (int)OAuthLoginTokenAction.Renew)]
        [InlineData(0, false, (int)OAuthLoginTokenAction.Reauthenticate)]
        [InlineData(-1, false, (int)OAuthLoginTokenAction.Reauthenticate)]
        [InlineData(691201, true, (int)OAuthLoginTokenAction.Renew)]
        public void OAuth_login_token_action_covers_renewal_and_expiry_boundaries(int secondsUntilExpiry, bool forced,
            int expected)
        {
            var action = ConnectionRecoveryPolicy.GetOAuthLoginTokenAction(Now.AddSeconds(secondsUntilExpiry), Now, forced);

            Assert.Equal((OAuthLoginTokenAction)expected, action);
        }

        [Theory]
        [InlineData(301, (int)CachedAccessTokenAction.UseCurrent)]
        [InlineData(300, (int)CachedAccessTokenAction.Renew)]
        [InlineData(1, (int)CachedAccessTokenAction.Renew)]
        [InlineData(0, (int)CachedAccessTokenAction.RequestNew)]
        [InlineData(-1, (int)CachedAccessTokenAction.RequestNew)]
        public void Cached_access_token_action_covers_renewal_and_expiry_boundaries(int secondsUntilExpiry, int expected)
        {
            var action = ConnectionRecoveryPolicy.GetCachedAccessTokenAction(Now.AddSeconds(secondsUntilExpiry), Now);

            Assert.Equal((CachedAccessTokenAction)expected, action);
        }

        [Fact]
        public void Tokens_without_an_expiry_remain_usable()
        {
            Assert.Equal(OAuthLoginTokenAction.UseCurrent,
                ConnectionRecoveryPolicy.GetOAuthLoginTokenAction(DateTime.MinValue, Now, false));
            Assert.Equal(CachedAccessTokenAction.UseCurrent,
                ConnectionRecoveryPolicy.GetCachedAccessTokenAction(DateTime.MinValue, Now));
        }

        [Fact]
        public void Transient_OAuth_renewal_failure_keeps_a_still_valid_token()
        {
            var failure = new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.ServiceUnavailable, null);

            var canContinue = ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(Now.AddDays(2), Now, false, failure);

            Assert.True(canContinue);
        }

        [Fact]
        public void Forced_or_rejected_OAuth_renewal_does_not_claim_success()
        {
            var transient = new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.ServiceUnavailable, null);
            var rejected = new AuthFailure(AuthFailureKind.Invalidate, HttpStatusCode.Unauthorized, null);

            Assert.False(ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(Now.AddDays(2), Now, true, transient));
            Assert.False(ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(Now.AddDays(2), Now, false, rejected));
            Assert.False(ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(Now.AddSeconds(-1), Now, false, transient));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized)]
        [InlineData(HttpStatusCode.Forbidden)]
        public void SignalR_proxy_auth_statuses_remain_retryable(HttpStatusCode status)
        {
            var failure = AuthFailureClassifier.FromResponse(status, null, AuthFailureContext.SignalRTransport);

            Assert.Equal(AuthFailureKind.Transient, failure.Kind);
            Assert.Equal(ConnectionFailureAction.Retry, ConnectionRecoveryPolicy.GetConnectionFailureAction(failure));
        }

        [Fact]
        public void OAuth_maintenance_403_is_retryable_for_valid_token_fallback()
        {
            var failure = AuthFailureClassifier.FromResponse(HttpStatusCode.Forbidden, null,
                AuthFailureContext.OAuthMaintenanceEndpoint);

            Assert.Equal(AuthFailureKind.Transient, failure.Kind);
            Assert.True(ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(Now.AddDays(2), Now, false, failure));
        }

        [Fact]
        public void Authentication_endpoint_401_invalidates_but_ban_is_terminal()
        {
            var invalid = AuthFailureClassifier.FromResponse(HttpStatusCode.Unauthorized, "invalid login token");
            var banned = AuthFailureClassifier.FromResponse(HttpStatusCode.Unauthorized,
                "Your Lightless account is banned from using the service.");

            Assert.Equal(AuthFailureKind.Invalidate, invalid.Kind);
            Assert.Equal(AuthFailureKind.Reject, banned.Kind);
        }

        [Fact]
        public void Rejected_access_token_renewal_falls_back_to_fresh_auth_only_for_invalidation()
        {
            Assert.True(ConnectionRecoveryPolicy.ShouldRequestNewAccessTokenAfterRenewalFailure(
                new AuthFailure(AuthFailureKind.Invalidate, HttpStatusCode.Unauthorized, null)));
            Assert.False(ConnectionRecoveryPolicy.ShouldRequestNewAccessTokenAfterRenewalFailure(
                new AuthFailure(AuthFailureKind.Reject, HttpStatusCode.Unauthorized, "banned")));
            Assert.False(ConnectionRecoveryPolicy.ShouldRequestNewAccessTokenAfterRenewalFailure(
                new AuthFailure(AuthFailureKind.Transient, HttpStatusCode.ServiceUnavailable, null)));
        }

        [Fact]
        public void Transient_token_refresh_failure_keeps_the_active_connection()
        {
            var action = ConnectionRecoveryPolicy.GetTokenRefreshFailureAction(
                new HttpRequestException("temporary", null, HttpStatusCode.ServiceUnavailable));

            Assert.Equal(TokenRefreshFailureAction.KeepConnection, action);
        }

        [Fact]
        public void Verified_token_refresh_rejections_stop_in_the_matching_state()
        {
            var invalid = new LightlessAuthFailureException("invalid",
                new AuthFailure(AuthFailureKind.Invalidate, HttpStatusCode.Unauthorized, "invalid"));
            var banned = new LightlessAuthFailureException("banned",
                new AuthFailure(AuthFailureKind.Reject, HttpStatusCode.Unauthorized, "banned"));

            Assert.Equal(TokenRefreshFailureAction.StopUnauthorized,
                ConnectionRecoveryPolicy.GetTokenRefreshFailureAction(invalid));
            Assert.Equal(TokenRefreshFailureAction.StopForbidden,
                ConnectionRecoveryPolicy.GetTokenRefreshFailureAction(banned));
        }

        [Fact]
        public void Typed_auth_failure_survives_exception_wrapping()
        {
            var expected = new AuthFailure(AuthFailureKind.Reject, HttpStatusCode.Unauthorized, "banned");
            var wrapped = new InvalidOperationException("wrapper", new LightlessAuthFailureException("banned", expected));

            Assert.Same(expected, AuthFailureClassifier.FromException(wrapped));
        }
    }
}