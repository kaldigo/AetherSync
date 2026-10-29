using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.OAuth;

// Owns the UID directory state. Subscribes to OAuth2SignInCoordinator.SignedIn
// for first-sign-in auto-registration
public sealed class OAuth2UidDirectory : IDisposable
{
    private readonly ILogger<OAuth2UidDirectory> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly OAuth2SignInCoordinator _signInCoordinator;

    private readonly ConcurrentDictionary<ServerStorage, UidFetchState> _states = new();
    private readonly ConcurrentDictionary<ServerStorage, DateTime> _lastVisibleRefresh = new();
    private readonly Lock _refreshStateLock = new();
    private readonly Dictionary<ServerStorage, RefreshOperation> _inFlight = [];
    private readonly Dictionary<ServerStorage, long> _refreshGenerations = [];
    private int _disposeState;

    public event Action<ServerStorage>? Changed;

    public OAuth2UidDirectory(
        ILogger<OAuth2UidDirectory> logger,
        ServerConfigurationManager serverConfigurationManager,
        DalamudUtilService dalamudUtil,
        OAuth2SignInCoordinator signInCoordinator)
    {
        _logger = logger;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtil = dalamudUtil;
        _signInCoordinator = signInCoordinator;
        _signInCoordinator.SignedIn += OnSignedIn;
    }

    public void Dispose()
    {
        lock (_refreshStateLock)
        {
            if (_disposeState != 0)
                return;

            _disposeState = 1;
            _inFlight.Clear();
        }

        _signInCoordinator.SignedIn -= OnSignedIn;
    }

    public UidFetchState? GetState(ServerStorage server)
        => _states.GetValueOrDefault(server);

    public IReadOnlyList<string>? Get(ServerStorage server)
        => _states.GetValueOrDefault(server) is UidFetchState.Loaded loaded ? loaded.Uids : null;

    // Used for the "steady state" refresh that happens on API connect
    public Task RefreshAsync(ServerStorage server)
    {
        var oauthToken = server.OAuthToken;
        if (Volatile.Read(ref _disposeState) != 0 || string.IsNullOrEmpty(oauthToken))
            return Task.CompletedTask;

        RefreshOperation operation;
        lock (_refreshStateLock)
        {
            if (_disposeState != 0 || !server.IsCurrentOAuthToken(oauthToken))
                return Task.CompletedTask;

            if (_inFlight.TryGetValue(server, out var existing)
                && ReferenceEquals(existing.OAuthToken, oauthToken))
            {
                return existing.Operation;
            }

            var generation = _refreshGenerations.GetValueOrDefault(server) + 1;
            _refreshGenerations[server] = generation;
            operation = new RefreshOperation(
                oauthToken,
                Task.Run(() => DoRefreshAsync(server, oauthToken, generation)));
            _inFlight[server] = operation;
        }

        _ = RemoveRefreshWhenCompleteAsync(server, operation);
        return operation.Operation;
    }

    private async Task RemoveRefreshWhenCompleteAsync(ServerStorage server, RefreshOperation operation)
    {
        try
        {
            await operation.Operation.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth2 UID refresh completion failed for {server}", server.ServerName);
        }
        finally
        {
            lock (_refreshStateLock)
            {
                if (_inFlight.TryGetValue(server, out var current) && ReferenceEquals(current, operation))
                {
                    _inFlight.Remove(server);
                }
            }
        }
    }

    // Used for the sign-in flow explicitly, where we'll auto-register characters
    // if missing, to make the UX a little nicer
    private Task RegisterCurrentCharacterIfMissingAsync(ServerStorage server, string oauthToken)
        => _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (!server.IsCurrentOAuthToken(oauthToken)
                || _states.GetValueOrDefault(server) is not UidFetchState.Loaded { Uids.Count: 1 } loaded)
            {
                return;
            }

            var auth = GetOrCreateCurrentCharacterAuth(server);
            if (auth is null || !string.IsNullOrEmpty(auth.UID))
                return;

            auth.UID = loaded.Uids[0];
            _serverConfigurationManager.Save();
            Changed?.Invoke(server);
        });

    public Authentication? GetCurrentCharacterAuth(ServerStorage server)
    {
        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        return server.Authentications.Snapshot.Find(a =>
            string.Equals(a.CharacterName, charaName, StringComparison.Ordinal)
            && a.WorldId == worldId);
    }

    public IReadOnlyList<string> GetCharactersUsingUid(ServerStorage server, string uid)
    {
        var matches = new List<string>();
        foreach (var auth in server.Authentications)
        {
            if (!string.Equals(auth.UID, uid, StringComparison.Ordinal)) continue;
            var world = _dalamudUtil.WorldData.Value.TryGetValue((ushort)auth.WorldId, out var name) ? name : "Unknown";
            matches.Add($"{auth.CharacterName} @ {world}");
        }
        return matches;
    }

    public void SetForCurrentCharacter(ServerStorage server, string uid)
    {
        if (string.IsNullOrEmpty(uid)) return;

        var auth = GetOrCreateCurrentCharacterAuth(server);
        if (auth is null) return;
        if (string.Equals(auth.UID, uid, StringComparison.Ordinal)) return;
        auth.UID = uid;
        _serverConfigurationManager.Save();
        Changed?.Invoke(server);
    }

    public void NotifyPanelVisible(ServerStorage server)
    {
        if (!server.UseOAuth2 || string.IsNullOrEmpty(server.OAuthToken)) return;
        var last = _lastVisibleRefresh.GetValueOrDefault(server);
        if ((DateTime.UtcNow - last).TotalSeconds < 30) return;
        _lastVisibleRefresh[server] = DateTime.UtcNow;
        _ = RefreshAsync(server);
    }

    public void OnUnlink(ServerStorage server)
    {
        lock (_refreshStateLock)
        {
            _refreshGenerations[server] = _refreshGenerations.GetValueOrDefault(server) + 1;
            _inFlight.Remove(server);
            _states.TryRemove(server, out _);
            _lastVisibleRefresh.TryRemove(server, out _);
        }
    }

    private async Task OnSignedIn(ServerStorage server, OAuth2Provider _)
    {
        var oauthToken = server.OAuthToken;
        if (string.IsNullOrEmpty(oauthToken))
            return;

        await RefreshAsync(server).ConfigureAwait(false);
        if (!server.IsCurrentOAuthToken(oauthToken))
            return;

        await RegisterCurrentCharacterIfMissingAsync(server, oauthToken).ConfigureAwait(false);
    }

    private async Task DoRefreshAsync(ServerStorage server, string oauthToken, long generation)
    {
        if (!TrySetRefreshState(server, oauthToken, generation, new UidFetchState.InFlight()))
            return;

        Changed?.Invoke(server);

        try
        {
            var uids = await _serverConfigurationManager.GetOAuthUidsForTokenAsync(server, oauthToken)
                .ConfigureAwait(false);
            if (!IsCurrentRefresh(server, oauthToken, generation))
                return;

            if (uids is null)
            {
                TrySetRefreshState(server, oauthToken, generation, new UidFetchState.Failed(DateTime.UtcNow));
                return;
            }

            var list = uids.Keys.ToList();
            if (!TrySetRefreshState(server, oauthToken, generation, new UidFetchState.Loaded(list)))
                return;

            await AssignSingleUidIfCurrentAsync(server, oauthToken, generation, list).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth2 UID refresh failed for {server}", server.ServerName);
            TrySetRefreshState(server, oauthToken, generation, new UidFetchState.Failed(DateTime.UtcNow));
        }
        finally
        {
            if (IsCurrentRefresh(server, oauthToken, generation))
            {
                Changed?.Invoke(server);
            }
        }
    }

    private bool IsCurrentRefresh(ServerStorage server, string oauthToken, long generation)
    {
        lock (_refreshStateLock)
        {
            return IsCurrentRefreshUnsafe(server, oauthToken, generation);
        }
    }

    private Task AssignSingleUidIfCurrentAsync(
        ServerStorage server,
        string oauthToken,
        long generation,
        IReadOnlyList<string> uids)
        => _dalamudUtil.RunOnFrameworkThread(() =>
        {
            if (uids.Count != 1 || !IsCurrentRefresh(server, oauthToken, generation))
                return;

            var auth = GetCurrentCharacterAuth(server);
            if (auth is null || !string.IsNullOrEmpty(auth.UID))
                return;

            auth.UID = uids[0];
            _serverConfigurationManager.Save();
        });

    private bool IsCurrentRefreshUnsafe(ServerStorage server, string oauthToken, long generation)
        => _disposeState == 0
            && _refreshGenerations.GetValueOrDefault(server) == generation
            && server.IsCurrentOAuthToken(oauthToken);

    private bool TrySetRefreshState(ServerStorage server, string oauthToken, long generation, UidFetchState state)
    {
        lock (_refreshStateLock)
        {
            if (!IsCurrentRefreshUnsafe(server, oauthToken, generation))
                return false;

            _states[server] = state;
            return true;
        }
    }

    private Authentication? GetOrCreateCurrentCharacterAuth(ServerStorage server)
    {
        var auth = GetCurrentCharacterAuth(server);
        if (auth != null)
            return auth;

        var characterName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        if (string.IsNullOrWhiteSpace(characterName) || worldId == 0)
            return null;

        auth = new Authentication
        {
            CharacterName = characterName,
            WorldId = worldId,
            SecretKeyIdx = -1,
            LastSeenCID = _dalamudUtil.GetCID(),
        };
        server.Authentications.Update(authentications => authentications.Exists(current =>
            string.Equals(current.CharacterName, characterName, StringComparison.Ordinal) && current.WorldId == worldId)
                ? authentications : authentications.Add(auth));
        return server.Authentications.Snapshot.Find(current =>
            string.Equals(current.CharacterName, characterName, StringComparison.Ordinal) && current.WorldId == worldId);
    }

    private sealed record RefreshOperation(string OAuthToken, Task Operation);
}
