using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;

namespace LightlessSync.Services.OAuth;

// Handles JWT parsing and caching parsed results
public sealed class OAuth2TokenInspector
{
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly ConcurrentDictionary<(ServerStorage server, string token), JwtSecurityToken?> _parsedJwtCache = new();

    public OAuth2TokenInspector(ServerConfigurationManager serverConfigurationManager)
    {
        _serverConfigurationManager = serverConfigurationManager;
    }

    public OAuth2Provider? Provider(ServerStorage server)
    {
        var jwt = GetParsedJwt(server);
        if (jwt is null) return null;
        // Discord tokens have "discord_user"; XIVAuth tokens don't.
        // If a third provider is ever added, revisit.
        foreach (var claim in jwt.Claims)
        {
            if (string.Equals(claim.Type, "discord_user", StringComparison.Ordinal))
                return OAuth2Provider.Discord;
        }
        return OAuth2Provider.XIVAuth;
    }

    public string? Username(ServerStorage server) => Provider(server) switch
    {
        OAuth2Provider.Discord => _serverConfigurationManager.GetDiscordUserFromToken(server),
        OAuth2Provider.XIVAuth => _serverConfigurationManager.GetUserFromOAuthToken(server),
        _ => null,
    };

    public bool IsStale(ServerStorage server)
    {
        var jwt = GetParsedJwt(server);
        return jwt is null || jwt.ValidTo <= DateTime.UtcNow;
    }

    public void OnUnlink(ServerStorage server)
    {
        foreach (var key in _parsedJwtCache.SnapshotKeys())
        {
            if (key.server == server) _parsedJwtCache.TryRemove(key, out _);
        }
    }

    private JwtSecurityToken? GetParsedJwt(ServerStorage server)
    {
        var token = server.OAuthToken;
        if (string.IsNullOrEmpty(token)) return null;
        var key = (server, token);
        if (_parsedJwtCache.TryGetValue(key, out var cached)) return cached;
        var result = ServerConfigurationMaintenance.TryReadOAuthToken(token, out var jwt) ? jwt : null;
        _parsedJwtCache[key] = result;
        return result;
    }
}
