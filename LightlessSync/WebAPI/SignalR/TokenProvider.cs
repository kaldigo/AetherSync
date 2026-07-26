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

    private async Task<string> GetNewToken(bool isRenewal, JwtIdentifier identifier, CancellationToken ct)
    {
        Uri tokenUri;
        string response = string.Empty;
        HttpResponseMessage result;

        try
        {
            if (!isRenewal)
            {
                _logger.LogDebug("GetNewToken: Requesting");

                if (!_serverManager.CurrentServer.UseOAuth2)
                {
                    if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(_serverManager.CurrentApiUrl, out var baseUri))
                        throw new InvalidOperationException("Current server URI is invalid");

                    tokenUri = LightlessAuth.AuthFullPath(baseUri);
                    var secretKey = _serverManager.GetSecretKey(out _)!;
                    var auth = secretKey.GetHash256();
                    using var content = new FormUrlEncodedContent(
                    [
                            new KeyValuePair<string, string>("auth", auth),
                            new KeyValuePair<string, string>("charaIdent", _dalamudUtil.GetPlayerNameHashed()),
                    ]);
                    result = await _httpClient.PostAsync(tokenUri, content, ct).ConfigureAwait(false);
                }
                else
                {
                    if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(_serverManager.CurrentApiUrl, out var baseUri))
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

                if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(_serverManager.CurrentApiUrl, out var baseUri))
                    throw new InvalidOperationException("Current server URI is invalid");

                tokenUri = LightlessAuth.RenewTokenFullPath(baseUri);
                using HttpRequestMessage request = new(HttpMethod.Get, tokenUri);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _tokenCache[identifier]);
                result = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            }

            using var responseMessage = result;
            response = await responseMessage.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            responseMessage.EnsureSuccessStatusCode();
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(response, out var jwtToken))
            {
                _tokenCache.TryRemove(identifier, out _);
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
                _tokenCache.TryRemove(identifier, out _);
                Mediator.Publish(new NotificationMessage("Invalid system clock", "The clock of your computer is invalid. " +
                    "Lightless will not function properly if the time zone is not set correctly. " +
                    "Please set your computer's time zone correctly and keep your clock synchronized.",
                    NotificationType.Error));
                throw new InvalidOperationException($"JwtToken is behind DateTime.UtcNow, DateTime.UtcNow is possibly wrong. DateTime.UtcNow is {DateTime.UtcNow}, JwtToken.ValidTo is {jwtToken.ValidTo}");
            }

            _tokenCache[identifier] = response;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _tokenCache.TryRemove(identifier, out _);

            _logger.LogError(ex, "GetNewToken: Failure to get token");

            if (isRenewal)
                Mediator.Publish(new NotificationMessage("Session expired", "Your sign-in session expired. Open Lightless (/light) to sign in again.",
                NotificationType.Error));
            else
                Mediator.Publish(new NotificationMessage("Sign-in failed", "Couldn't sign in to Lightless. Open Lightless (/light) to see the error.",
                NotificationType.Error));
            Mediator.Publish(new DisconnectedMessage());
            throw new LightlessAuthFailureException(response);
        }
        catch (HttpRequestException)
        {
            _tokenCache.TryRemove(identifier, out _);
            throw;
        }
        return response;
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

            if (_serverManager.CurrentServer.UseOAuth2)
            {
                var (OAuthToken, UID) = _serverManager.GetOAuth2(out _)
                    ?? throw new InvalidOperationException("Requested OAuth2 but received null");

                jwtIdentifier = new(_serverManager.CurrentApiUrl,
                    playerIdentifier,
                    UID, OAuthToken);
            }
            else
            {
                var secretKey = _serverManager.GetSecretKey(out _)
                    ?? throw new InvalidOperationException("Requested SecretKey but received null");

                jwtIdentifier = new(_serverManager.CurrentApiUrl,
                                    playerIdentifier,
                                    string.Empty,
                                    secretKey);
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

            bool renewal = false;
            if (_tokenCache.TryGetValue(jwtIdentifier, out var token))
            {
                if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out var jwt))
                {
                    _logger.LogWarning("GetOrUpdate: Cached token is unreadable, requesting a new token");
                    _tokenCache.TryRemove(jwtIdentifier, out _);
                }
                else if (jwt.ValidTo == DateTime.MinValue || jwt.ValidTo.Subtract(TimeSpan.FromMinutes(5)) > DateTime.UtcNow)
                {
                    return token;
                }
                else
                {
                    _logger.LogDebug("GetOrUpdate: Cached token requires renewal, token valid to: {valid}, UtcTime is {utcTime}", jwt.ValidTo, DateTime.UtcNow);
                    renewal = true;
                }
            }
            else
            {
                _logger.LogDebug("GetOrUpdate: Did not find token in cache, requesting a new one");
            }

            _logger.LogTrace("GetOrUpdate: Getting new token");
            return await GetNewToken(renewal, jwtIdentifier, ct).ConfigureAwait(false);
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    public async Task<bool> TryUpdateOAuth2LoginTokenAsync(ServerStorage currentServer, bool forced = false)
    {
        await _tokenUpdateLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await TryUpdateOAuth2LoginTokenCoreAsync(currentServer, forced).ConfigureAwait(false);
        }
        finally
        {
            _tokenUpdateLock.Release();
        }
    }

    private async Task<bool> TryUpdateOAuth2LoginTokenCoreAsync(ServerStorage currentServer, bool forced)
    {
        var oauth2 = _serverManager.GetOAuth2(out _);
        if (oauth2 == null) return false;

        if (!ServerConfigurationMaintenance.TryReadOAuthToken(oauth2.Value.OAuthToken, out var jwt))
        {
            currentServer.OAuthToken = null;
            _serverManager.Save();
            return false;
        }

        if (!forced)
        {
            if (jwt.ValidTo == DateTime.MinValue || jwt.ValidTo.Subtract(TimeSpan.FromDays(7)) > DateTime.UtcNow)
                return true;

            if (jwt.ValidTo < DateTime.UtcNow)
                return false;
        }

        if (!ServerConfigurationMaintenance.TryGetHttpBaseUri(currentServer.ServerUri, out var baseUri))
            return false;

        var tokenUri = LightlessAuth.RenewOAuthTokenFullPath(baseUri);
        using HttpRequestMessage request = new(HttpMethod.Post, tokenUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oauth2.Value.OAuthToken);
        using var result = await _httpClient.SendAsync(request).ConfigureAwait(false);

        if (!result.IsSuccessStatusCode)
        {
            _logger.LogWarning("Could not renew OAuth2 Login token, error code {error}", result.StatusCode);
            var failure = AuthFailureClassifier.FromResponse(result.StatusCode, body: null);
            if (failure.ShouldInvalidateOAuthSession)
            {
                _serverManager.InvalidateOAuthSession(currentServer);
            }
            return false;
        }

        var newToken = await result.Content.ReadAsStringAsync().ConfigureAwait(false);
        if (!ServerConfigurationMaintenance.TryReadOAuthToken(newToken, out _))
        {
            _logger.LogWarning("Could not renew OAuth2 Login token, service returned an unreadable token");
            currentServer.OAuthToken = null;
            _serverManager.Save();
            return false;
        }

        currentServer.OAuthToken = newToken;
        _serverManager.Save();

        return true;
    }
}