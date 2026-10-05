using System.IdentityModel.Tokens.Jwt;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.ServerConfiguration;

internal static class ServerConfigurationMaintenance
{
    internal static bool RepairMainServiceEntries(ServerConfig config, ILogger? logger = null)
    {
        var changed = false;
        var storage = config.ServerStorage;
        if (storage.Count == 0)
        {
            storage.Add(CreateMainService());
            config.CurrentServer = 0;
            return true;
        }

        changed |= NormalizeStoredServiceUris(storage);
        var currentIndex = Math.Clamp(config.CurrentServer, 0, storage.Count - 1);
        if (currentIndex != config.CurrentServer)
        {
            config.CurrentServer = currentIndex;
            changed = true;
        }

        var mainIndices = GetCanonicalMainServiceIndices(storage);
        if (mainIndices.Count == 0)
        {
            storage.Insert(0, CreateMainService());
            config.CurrentServer = currentIndex + 1;
            return true;
        }

        var targetIndex = SelectMainServiceTarget(storage, mainIndices, currentIndex);
        var target = storage[targetIndex];
        changed |= SetCanonicalMainServiceIdentity(target);

        for (var i = mainIndices.Count - 1; i >= 0; i--)
        {
            var sourceIndex = mainIndices[i];
            if (sourceIndex == targetIndex)
                continue;

            var sourceWasCurrent = config.CurrentServer == sourceIndex;
            MergeServiceStorage(target, storage[sourceIndex]);
            storage.RemoveAt(sourceIndex);
            changed = true;

            if (sourceIndex < targetIndex)
            {
                targetIndex--;
            }

            if (sourceWasCurrent)
            {
                config.CurrentServer = targetIndex;
            }
            else if (sourceIndex < config.CurrentServer)
            {
                config.CurrentServer--;
            }
        }

        config.CurrentServer = Math.Clamp(config.CurrentServer, 0, storage.Count - 1);
        if (changed)
        {
            logger?.LogInformation("Repaired Lightless main service entries, current server index is {index}", config.CurrentServer);
        }

        return changed;
    }

    internal static bool IsCanonicalMainService(ServerStorage server)
        => IsCanonicalMainServiceUri(server.ServerUri);

    internal static bool TryNormalizeServiceUri(string? value, out string normalizedUri)
    {
        normalizedUri = string.Empty;
        if (string.Equals(value, ApiController.MainServiceUri, StringComparison.Ordinal))
        {
            normalizedUri = ApiController.MainServiceUri;
            return true;
        }

        if (string.IsNullOrWhiteSpace(value))
            return false;

        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        if (!string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
            return false;

        var builder = new UriBuilder(
            uri.Scheme.ToLowerInvariant(),
            uri.Host.ToLowerInvariant(),
            IsDefaultServicePort(uri) ? -1 : uri.Port);
        normalizedUri = builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return true;
    }

    internal static bool TryGetHttpBaseUri(string serverUri, out Uri baseUri)
    {
        baseUri = null!;
        if (!TryNormalizeServiceUri(serverUri, out var normalizedUri))
            return false;

        var uri = new Uri(normalizedUri);
        var scheme = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase)
            ? Uri.UriSchemeHttps
            : Uri.UriSchemeHttp;
        var builder = new UriBuilder(uri)
        {
            Scheme = scheme,
            Port = IsDefaultHttpPort(scheme, uri.Port) ? -1 : uri.Port,
        };
        baseUri = builder.Uri;
        return true;
    }

    internal static bool TryReadOAuthToken(string? token, out JwtSecurityToken jwt)
    {
        jwt = null!;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var handler = new JwtSecurityTokenHandler();
        if (!handler.CanReadToken(token))
            return false;

        try
        {
            jwt = handler.ReadJwtToken(token);
            return true;
        }
        catch
        {
            jwt = null!;
            return false;
        }
    }

    private static List<int> GetCanonicalMainServiceIndices(List<ServerStorage> storage)
    {
        List<int> indices = [];
        for (var i = 0; i < storage.Count; i++)
        {
            if (IsCanonicalMainService(storage[i]))
            {
                indices.Add(i);
            }
        }

        return indices;
    }

    private static bool NormalizeStoredServiceUris(List<ServerStorage> storage)
    {
        var changed = false;
        foreach (var server in storage)
        {
            if (!TryNormalizeServiceUri(server.ServerUri, out var normalizedUri)
                || string.Equals(server.ServerUri, normalizedUri, StringComparison.Ordinal))
                continue;

            server.ServerUri = normalizedUri;
            changed = true;
        }

        return changed;
    }

    private static int SelectMainServiceTarget(List<ServerStorage> storage, List<int> indices, int currentIndex)
    {
        if (indices.Contains(currentIndex))
            return currentIndex;

        var bestIndex = indices[0];
        var bestScore = GetMainServiceScore(storage[bestIndex]);
        for (var i = 1; i < indices.Count; i++)
        {
            var index = indices[i];
            var score = GetMainServiceScore(storage[index]);
            if (score <= bestScore)
                continue;

            bestIndex = index;
            bestScore = score;
        }

        return bestIndex;
    }

    private static int GetMainServiceScore(ServerStorage server)
    {
        var score = 0;
        if (!string.IsNullOrEmpty(server.OAuthToken))
            score += 50;

        score += server.Authentications.Count * 10;
        score += server.SecretKeys.Count * 5;
        if (server.UseOAuth2)
            score += 1;

        return score;
    }

    private static bool SetCanonicalMainServiceIdentity(ServerStorage server)
    {
        var changed = false;
        if (!string.Equals(server.ServerUri, ApiController.MainServiceUri, StringComparison.Ordinal))
        {
            server.ServerUri = ApiController.MainServiceUri;
            changed = true;
        }

        if (!string.Equals(server.ServerName, ApiController.MainServer, StringComparison.Ordinal))
        {
            server.ServerName = ApiController.MainServer;
            changed = true;
        }

        return changed;
    }

    private static bool IsCanonicalMainServiceUri(string? serverUri)
        => TryNormalizeServiceUri(serverUri, out var normalizedUri)
            && string.Equals(normalizedUri, ApiController.MainServiceUri, StringComparison.OrdinalIgnoreCase);

    private static bool IsDefaultServicePort(Uri uri)
        => string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) && uri.Port is -1 or 443
            || string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) && uri.Port is -1 or 80;

    private static bool IsDefaultHttpPort(string scheme, int port)
        => string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && port is -1 or 443
            || string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && port is -1 or 80;

    private static ServerStorage CreateMainService()
        => new()
        {
            ServerUri = ApiController.MainServiceUri,
            ServerName = ApiController.MainServer,
            UseOAuth2 = true,
            AuthProvider = AuthProvider.Discord,
        };

    private static void MergeServiceStorage(ServerStorage target, ServerStorage source)
    {
        if (string.IsNullOrEmpty(target.OAuthToken) && !string.IsNullOrEmpty(source.OAuthToken))
        {
            target.OAuthToken = source.OAuthToken;
        }

        if (!target.UseOAuth2 && source.UseOAuth2 && !string.IsNullOrEmpty(source.OAuthToken))
        {
            target.UseOAuth2 = true;
            target.AuthProvider = source.AuthProvider == AuthProvider.SecretKey
                ? AuthProvider.Discord
                : source.AuthProvider;
        }

        var secretKeyMapping = MergeSecretKeys(target, source);
        MergeAuthentications(target, source, secretKeyMapping);
    }

    private static Dictionary<int, int> MergeSecretKeys(ServerStorage target, ServerStorage source)
    {
        Dictionary<int, int> mapping = [];
        var nextKey = target.SecretKeys.Count == 0 ? 0 : target.SecretKeys.Keys.Max() + 1;
        foreach (var (sourceIndex, sourceKey) in source.SecretKeys)
        {
            var existing = target.SecretKeys.FirstOrDefault(pair => SecretKeysMatch(pair.Value, sourceKey));
            if (existing.Value != null)
            {
                mapping[sourceIndex] = existing.Key;
                continue;
            }

            while (target.SecretKeys.ContainsKey(nextKey))
            {
                nextKey++;
            }

            target.SecretKeys[nextKey] = new SecretKey
            {
                FriendlyName = sourceKey.FriendlyName,
                Key = sourceKey.Key,
            };
            mapping[sourceIndex] = nextKey;
            nextKey++;
        }

        return mapping;
    }

    private static bool SecretKeysMatch(SecretKey left, SecretKey right)
    {
        if (!string.IsNullOrEmpty(left.Key) || !string.IsNullOrEmpty(right.Key))
            return string.Equals(left.Key, right.Key, StringComparison.Ordinal);

        return string.Equals(left.FriendlyName, right.FriendlyName, StringComparison.Ordinal);
    }

    private static void MergeAuthentications(ServerStorage target, ServerStorage source, Dictionary<int, int> secretKeyMapping)
    {
        foreach (var sourceAuth in source.Authentications)
        {
            var secretKeyIndex = MapSecretKeyIndex(sourceAuth.SecretKeyIdx, secretKeyMapping);

            var existing = target.Authentications.FirstOrDefault(auth =>
                string.Equals(auth.CharacterName, sourceAuth.CharacterName, StringComparison.Ordinal)
                && auth.WorldId == sourceAuth.WorldId);
            if (existing == null)
            {
                target.Authentications.Add(sourceAuth with
                {
                    SecretKeyIdx = secretKeyIndex,
                });
                continue;
            }

            if (string.IsNullOrEmpty(existing.UID) && !string.IsNullOrEmpty(sourceAuth.UID))
            {
                existing.UID = sourceAuth.UID;
            }

            if (existing.SecretKeyIdx == -1 && secretKeyIndex != -1)
            {
                existing.SecretKeyIdx = secretKeyIndex;
            }

            if ((existing.LastSeenCID == null || existing.LastSeenCID == 0) && sourceAuth.LastSeenCID is > 0)
            {
                existing.LastSeenCID = sourceAuth.LastSeenCID;
            }

            existing.AutoLogin |= sourceAuth.AutoLogin;
        }
    }

    private static int MapSecretKeyIndex(int sourceIndex, Dictionary<int, int> secretKeyMapping)
    {
        if (sourceIndex == -1)
            return -1;

        return secretKeyMapping.TryGetValue(sourceIndex, out var mappedIndex)
            ? mappedIndex
            : -1;
    }
}
