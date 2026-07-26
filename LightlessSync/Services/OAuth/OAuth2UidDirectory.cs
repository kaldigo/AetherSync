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
    private readonly Dictionary<ServerStorage, Task> _inFlight = [];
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
        if (Volatile.Read(ref _disposeState) != 0 || string.IsNullOrEmpty(server.OAuthToken))
            return Task.CompletedTask;

        Task operation;
        lock (_refreshStateLock)
        {
            if (_disposeState != 0)
                return Task.CompletedTask;

            if (_inFlight.TryGetValue(server, out var existing))
            {
                return existing;
            }

            var generation = _refreshGenerations.GetValueOrDefault(server);
            operation = Task.Run(() => DoRefreshAsync(server, generation));
            _inFlight.Add(server, operation);
        }

        _ = RemoveRefreshWhenCompleteAsync(server, operation);
        return operation;
    }

    private async Task RemoveRefreshWhenCompleteAsync(ServerStorage server, Task operation)
    {
        try
        {
            await operation.ConfigureAwait(false);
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
    public Task RegisterCurrentCharacterIfMissingAsync(ServerStorage server)
    {
        if (_states.GetValueOrDefault(server) is not UidFetchState.Loaded loaded) return Task.CompletedTask;
        if (loaded.Uids.Count != 1) return Task.CompletedTask;
        var auth = GetOrCreateCurrentCharacterAuth(server);
        if (auth is null || !string.IsNullOrEmpty(auth.UID)) return Task.CompletedTask;

        auth.UID = loaded.Uids[0];
        _serverConfigurationManager.Save();
        Changed?.Invoke(server);
        return Task.CompletedTask;
    }

    public Authentication? GetCurrentCharacterAuth(ServerStorage server)
    {
        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        return server.Authentications.Find(a =>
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
        await RefreshAsync(server).ConfigureAwait(false);
        await RegisterCurrentCharacterIfMissingAsync(server).ConfigureAwait(false);
    }

    private async Task DoRefreshAsync(ServerStorage server, long generation)
    {
        if (!TrySetRefreshState(server, generation, new UidFetchState.InFlight()))
            return;

        Changed?.Invoke(server);

        try
        {
            var uids = await _serverConfigurationManager.GetOAuthUidsAsync(server).ConfigureAwait(false);
            if (!IsCurrentRefresh(server, generation))
                return;

            if (uids is null)
            {
                TrySetRefreshState(server, generation, new UidFetchState.Failed(DateTime.UtcNow));
                return;
            }

            var list = uids.Keys.ToList();
            if (!TrySetRefreshState(server, generation, new UidFetchState.Loaded(list)))
                return;

            var auth = GetCurrentCharacterAuth(server);

            if (auth is not null && string.IsNullOrEmpty(auth.UID) && list.Count == 1)
            {
                auth.UID = list[0];
                _serverConfigurationManager.Save();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth2 UID refresh failed for {server}", server.ServerName);
            TrySetRefreshState(server, generation, new UidFetchState.Failed(DateTime.UtcNow));
        }
        finally
        {
            if (IsCurrentRefresh(server, generation))
            {
                Changed?.Invoke(server);
            }
        }
    }

    private bool IsCurrentRefresh(ServerStorage server, long generation)
    {
        lock (_refreshStateLock)
        {
            return IsCurrentRefreshUnsafe(server, generation);
        }
    }

    private bool IsCurrentRefreshUnsafe(ServerStorage server, long generation)
        => _disposeState == 0 && _refreshGenerations.GetValueOrDefault(server) == generation;

    private bool TrySetRefreshState(ServerStorage server, long generation, UidFetchState state)
    {
        lock (_refreshStateLock)
        {
            if (!IsCurrentRefreshUnsafe(server, generation))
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
        server.Authentications.Add(auth);
        return auth;
    }
}
