using LightlessSync.API.Routes;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net.Http.Headers;

namespace LightlessSync.WebAPI.SignalR;

public sealed class TokenProvider : IDisposable, IMediatorSubscriber
{
    private readonly DalamudUtilService _dalamudUtil;
    private readonly HttpClient _httpClient;
    private readonly ILogger<TokenProvider> _logger;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ConcurrentDictionary<JwtIdentifier, string> _tokenCache = new();
    private readonly SemaphoreSlim _tokenUpdateLock = new(1, 1);

    public TokenProvider(ILogger<TokenProvider> logger, ServerConfigurationManager serverManager, DalamudUtilService dalamudUtil, LightlessMediator lightlessMediator, HttpClient httpClient)
    {
        _logger = logger;
        _serverManager = serverManager;
        _dalamudUtil = dalamudUtil;
        Mediator = lightlessMediator;
        _httpClient = httpClient;
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) =>
        {
            _lastJwtIdentifier = null;
            _tokenCache.Clear();
        });
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) =>
        {
            _lastJwtIdentifier = null;
            _tokenCache.Clear();
        });
    }

    public LightlessMediator Mediator { get; }

    private JwtIdentifier? _lastJwtIdentifier;

    public void Dispose()
    {
        Mediator.UnsubscribeAll(this);
    }

    private async Task<string> GetNewToken(
        JwtIdentifier identifier,
        string? renewalToken,
        CancellationToken ct)
    {
        var isRenewal = !string.IsNullOrEmpty(renewalToken);
        Uri tokenUri;
        string response = string.Empty;
        HttpResponseMessage result;

        try
        {
            // GetOrUpdateToken handles a rejected access-token renewal by trying fresh authentication.
            // Notify only if that fresh authentication fails, not before the fallback runs.
            if (!isRenewal)
            {
                _logger.LogDebug("GetNewToken: Requesting");

                if (!identifier.UseOAuth2)
                {
                    if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(identifier.ApiUrl, out var baseUri))
                        throw new InvalidOperationException("Current server URI is invalid");

                    tokenUri = LightlessAuth.AuthFullPath(baseUri);
                    var auth = identifier.SecretKeyOrOAuth.GetHash256();
                    using var content = new FormUrlEncodedContent(
                    [
                            new KeyValuePair<string, string>("auth", auth),
                            new KeyValuePair<string, string>("charaIdent", identifier.CharaHash),
                    ]);
                    result = await _httpClient.PostAsync(tokenUri, content, ct).ConfigureAwait(false);
                }
                else
                {
                    if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(identifier.ApiUrl, out var baseUri))
                        throw new InvalidOperationException("Current server URI is invalid");

                    tokenUri = LightlessAuth.AuthWithOauthFullPath(baseUri);
                    using HttpRequestMessage request = new(HttpMethod.Post, tokenUri);
                    request.Content = new FormUrlEncodedContent([
                        new KeyValuePair<string, string>("uid", identifier.UID),
                        new KeyValuePair<string, string>("charaIdent", identifier.CharaHash)
                        ]);
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identifier.SecretKeyOrOAuth);
                    result = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
                }
            }
            else
            {
                _logger.LogDebug("GetNewToken: Renewal");

                if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(identifier.ApiUrl, out var baseUri))
                    throw new InvalidOperationException("Current server URI is invalid");

                tokenUri = LightlessAuth.RenewTokenFullPath(baseUri);
                using HttpRequestMessage request = new(HttpMethod.Get, tokenUri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", renewalToken);
                result = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            }

            using var responseMessage = result;
            response = await responseMessage.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            responseMessage.EnsureSuccessStatusCode();
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(response, out var jwtToken))
            {
                RemoveRenewalToken(identifier, renewalToken);
                throw new InvalidOperationException("Server returned an unreadable authentication token");
            }

            var expirationClaim = jwtToken.Claims.SingleOrDefault(c => string.Equals(c.Type, "expiration_date", StringComparison.Ordinal));
            if (expirationClaim != null && long.TryParse(expirationClaim.Value, out var expirationTicks))
            {
                _logger.LogDebug("GetNewToken: Valid until {date}, ValidClaim until {date}", jwtToken.ValidTo,
                    new DateTime(expirationTicks, DateTimeKind.Utc));
            }
            else
            {
                _logger.LogDebug("GetNewToken: Valid until {date}", jwtToken.ValidTo);
            }

            var dateTimeMinus10 = DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(10));
            var dateTimePlus10 = DateTime.UtcNow.Add(TimeSpan.FromMinutes(10));
            var tokenTime = jwtToken.ValidTo.Subtract(TimeSpan.FromHours(6));
            if (tokenTime <= dateTimeMinus10 || tokenTime >= dateTimePlus10)
            {
                RemoveRenewalToken(identifier, renewalToken);
                Mediator.Publish(new NotificationMessage("Invalid system clock", "The clock of your computer is invalid. " +
                    "Lightless will not function properly if the time zone is not set correctly. " +
                    "Please set your computer's time zone correctly and keep your clock synchronized.",
                    NotificationType.Error));
                throw new InvalidOperationException($"JwtToken is behind DateTime.UtcNow, DateTime.UtcNow is possibly wrong. DateTime.UtcNow is {DateTime.UtcNow}, JwtToken.ValidTo is {jwtToken.ValidTo}");
            }

        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            RemoveRenewalToken(identifier, renewalToken);

            _logger.LogError(ex, "GetNewToken: Failure to get token");

            if (!isRenewal)
                Mediator.Publish(new NotificationMessage("Sign-in failed", "Couldn't sign in to Lightless. Open Lightless (/light) to see the error.",
                NotificationType.Error));
            var failure = AuthFailureClassifier.FromResponse(ex.StatusCode, response);
            throw new LightlessAuthFailureException(response, failure);
        }
        catch (HttpRequestException)
        {
            throw;
        }
        return response;
    }

    private void RemoveRenewalToken(JwtIdentifier identifier, string? renewalToken)
    {
        if (!string.IsNullOrEmpty(renewalToken))
        {
            _tokenCache.TryRemove(new KeyValuePair<JwtIdentifier, string>(identifier, renewalToken));
        }
    }

    private JwtIdentifier? GetIdentifier()
    {
        JwtIdentifier jwtIdentifier;
        try
        {
            var playerIdentifier = _dalamudUtil.GetPlayerNameHashed();

            if (string.IsNullOrEmpty(playerIdentifier))
            {
                _logger.LogTrace("GetIdentifier: PlayerIdentifier was null, using cached identifier: {hasIdentifier}", _lastJwtIdentifier is not null);
                return _lastJwtIdentifier;
            }

            var serverIndex = _serverManager.CurrentServerIndex;
            var server = _serverManager.GetServerByIndex(serverIndex)
                ?? throw new InvalidOperationException("Current server is unavailable");
            if (server.UseOAuth2)
            {
                var (OAuthToken, UID) = _serverManager.GetOAuth2(out _, serverIndex)
                    ?? throw new InvalidOperationException("Requested OAuth2 but received null");

                jwtIdentifier = new(server.ServerUri,
                    playerIdentifier,
                    UID, OAuthToken, UseOAuth2: true);
            }
            else
            {
                var secretKey = _serverManager.GetSecretKey(out _, serverIndex)
                    ?? throw new InvalidOperationException("Requested SecretKey but received null");

                jwtIdentifier = new(server.ServerUri,
                                    playerIdentifier,
                                    string.Empty,
                                    secretKey,
                                    UseOAuth2: false);
            }
            _lastJwtIdentifier = jwtIdentifier;
        }
        catch (Exception ex)
        {
            _lastJwtIdentifier = null;
            _logger.LogWarning(ex, "GetIdentifier: Could not get JwtIdentifier, aborting current token request");
            return null;
        }

        _logger.LogDebug("GetIdentifier: Using identifier for {apiUrl}, UID {uid}, character {character}", jwtIdentifier.ApiUrl, jwtIdentifier.UID, jwtIdentifier.CharaHash);
        return jwtIdentifier;
    }

    public Task<string?> GetToken()
    {
        JwtIdentifier? jwtIdentifier = GetIdentifier();
        if (jwtIdentifier == null) return Task.FromResult<string?>(null);

        if (_tokenCache.TryGetValue(jwtIdentifier, out var token))
        {
            return Task.FromResult<string?>(token);
        }

        return Task.FromException<string?>(new InvalidOperationException("No token present"));
    }

    public async Task<string?> GetOrUpdateToken(CancellationToken ct)
    {
        await _tokenUpdateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            JwtIdentifier? jwtIdentifier = GetIdentifier();
            if (jwtIdentifier == null) return null;

            string? renewalToken = null;
            if (_tokenCache.TryGetValue(jwtIdentifier, out var token))
            {
                if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out var jwt))
                {
                    _logger.LogWarning("GetOrUpdate: Cached token is unreadable, requesting a new token");
                    _tokenCache.TryRemove(new KeyValuePair<JwtIdentifier, string>(jwtIdentifier, token));
                }
                else
                {
                    var action = ConnectionRecoveryPolicy.GetCachedAccessTokenAction(jwt.ValidTo, DateTime.UtcNow);
                    if (action == CachedAccessTokenAction.UseCurrent)
                    {
                        return token;
                    }

                    if (action == CachedAccessTokenAction.RequestNew)
                    {
                        _logger.LogDebug("GetOrUpdate: Cached token expired, requesting a new token");
                        _tokenCache.TryRemove(new KeyValuePair<JwtIdentifier, string>(jwtIdentifier, token));
                    }
                    else
                    {
                        _logger.LogDebug(
                            "GetOrUpdate: Cached token requires renewal, token valid to: {valid}, UtcTime is {utcTime}",
                            jwt.ValidTo, DateTime.UtcNow);
                        renewalToken = token;
                    }
                }
            }
            else
            {
                _logger.LogDebug("GetOrUpdate: Did not find token in cache, requesting a new one");
            }

            _logger.LogTrace("GetOrUpdate: Getting new token");
            try
            {
                var updatedToken = await GetNewToken(jwtIdentifier, renewalToken, ct).ConfigureAwait(false);
                _tokenCache[jwtIdentifier] = updatedToken;
                return updatedToken;
            }
            catch (LightlessAuthFailureException ex) when (renewalToken is not null &&
                                                            ConnectionRecoveryPolicy
                                                                .ShouldRequestNewAccessTokenAfterRenewalFailure(ex.Failure))
            {
                _logger.LogInformation(
                    "Access-token renewal was rejected; requesting a new token with the login credential");
                _tokenCache.TryRemove(new KeyValuePair<JwtIdentifier, string>(jwtIdentifier, renewalToken));
                var updatedToken = await GetNewToken(jwtIdentifier, renewalToken: null, ct).ConfigureAwait(false);
                _tokenCache[jwtIdentifier] = updatedToken;
                return updatedToken;
            }
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    public async Task<bool> TryUpdateOAuth2LoginTokenAsync(ServerStorage currentServer, bool forced = false,
        CancellationToken cancellationToken = default)
    {
        await _tokenUpdateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await TryUpdateOAuth2LoginTokenCoreAsync(currentServer, forced, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    private async Task<bool> TryUpdateOAuth2LoginTokenCoreAsync(ServerStorage currentServer, bool forced,
        CancellationToken cancellationToken)
    {
        var oauthToken = currentServer.OAuthToken;
        if (string.IsNullOrEmpty(oauthToken)) return false;

        if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauthToken, out var jwt))
        {
            if (string.Equals(currentServer.OAuthToken, oauthToken, StringComparison.Ordinal))
            {
                currentServer.OAuthToken = null;
                _serverManager.Save();
            }
            return false;
        }

        var utcNow = DateTime.UtcNow;
        var action = ConnectionRecoveryPolicy.GetOAuthLoginTokenAction(jwt.ValidTo, utcNow, forced);
        if (action == OAuthLoginTokenAction.UseCurrent)
        {
            return true;
        }

        if (action == OAuthLoginTokenAction.Reauthenticate)
        {
            return false;
        }

        if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(currentServer.ServerUri, out var baseUri))
            return false;

        var tokenUri = LightlessAuth.RenewOAuthTokenFullPath(baseUri);
        using HttpRequestMessage request = new(HttpMethod.Post, tokenUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oauthToken);

        bool CanContinueWithCurrent(AuthFailure failure)
        {
            return ConnectionRecoveryPolicy.CanUseExistingOAuthLoginToken(jwt.ValidTo, DateTime.UtcNow, forced, failure);
        }

        try
        {
            using var result = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await result.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            if (!IsCurrentOAuthToken(currentServer, oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            if (!result.IsSuccessStatusCode)
            {
                _logger.LogWarning("Could not renew OAuth2 Login token, error code {error}", result.StatusCode);
                var failure = AuthFailureClassifier.FromResponse(result.StatusCode, body,
                    AuthFailureContext.OAuthMaintenanceEndpoint);
                if (failure.ShouldInvalidateOAuthSession)
                {
                    return KeepNewerOAuthTokenOrInvalidate(currentServer, oauthToken);
                }

                if (CanContinueWithCurrent(failure))
                {
                    _logger.LogWarning(
                        "OAuth2 login token renewal was unavailable; continuing with the current valid token");
                    return true;
                }

                return false;
            }

            if (!ServerConfigurationMaintenance.TryReadOAuthToken(body, out _))
            {
                _logger.LogWarning("Could not renew OAuth2 Login token, service returned an unreadable token");
                var failure = new AuthFailure(AuthFailureKind.Transient, result.StatusCode,
                    "Unreadable OAuth login token response");
                return CanContinueWithCurrent(failure);
            }

            if (!IsCurrentOAuthToken(currentServer, oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            currentServer.OAuthToken = body;
            _serverManager.Save();
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (!IsCurrentOAuthToken(currentServer, oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            var failure = new AuthFailure(AuthFailureKind.Transient, null, "OAuth login token renewal timed out");
            if (CanContinueWithCurrent(failure))
            {
                _logger.LogWarning("OAuth2 login token renewal timed out; continuing with the current valid token");
                return true;
            }
            return false;
        }
        catch (HttpRequestException ex)
        {
            if (!IsCurrentOAuthToken(currentServer, oauthToken))
            {
                return HasReadableOAuthToken(currentServer);
            }

            var failure = AuthFailureClassifier.FromException(ex, context: AuthFailureContext.OAuthMaintenanceEndpoint);
            if (CanContinueWithCurrent(failure))
            {
                _logger.LogWarning(ex, "OAuth2 login token renewal failed; continuing with the current valid token");
                return true;
            }

            return false;
        }
    }

    private bool KeepNewerOAuthTokenOrInvalidate(ServerStorage server, string expectedToken)
    {
        if (!IsCurrentOAuthToken(server, expectedToken))
        {
            return HasReadableOAuthToken(server);
        }

        _serverManager.InvalidateOAuthSession(server);
        return false;
    }

    private static bool HasReadableOAuthToken(ServerStorage server)
        => ServerConfigurationMaintenance.TryReadOAuthToken(server.OAuthToken, out _);

    private static bool IsCurrentOAuthToken(ServerStorage server, string expectedToken)
        => string.Equals(server.OAuthToken, expectedToken, StringComparison.Ordinal);
}
