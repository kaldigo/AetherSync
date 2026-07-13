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
    private readonly ConcurrentDictionary<ServerStorage, Task> _inFlight = new();
    private readonly ConcurrentDictionary<ServerStorage, DateTime> _lastVisibleRefresh = new();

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
        _signInCoordinator.SignedIn -= OnSignedIn;
    }

    public UidFetchState? GetState(ServerStorage server)
        => _states.GetValueOrDefault(server);

    public IReadOnlyList<string>? Get(ServerStorage server)
        => _states.GetValueOrDefault(server) is UidFetchState.Loaded loaded ? loaded.Uids : null;

    // Used for the "steady state" refresh that happens on API connect
    public Task RefreshAsync(ServerStorage server)
    {
        if (string.IsNullOrEmpty(server.OAuthToken)) return Task.CompletedTask;
        if (_inFlight.TryGetValue(server, out var existing)) return existing;

        var task = DoRefreshAsync(server);
        if (!_inFlight.TryAdd(server, task))
        {
            return _inFlight.TryGetValue(server, out var winner) ? winner : task;
        }
        _ = task.ContinueWith(t => _inFlight.TryRemove(server, out _), TaskScheduler.Default);
        return task;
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
        _states.TryRemove(server, out _);
        _lastVisibleRefresh.TryRemove(server, out _);
    }

    private async Task OnSignedIn(ServerStorage server, OAuth2Provider _)
    {
        await RefreshAsync(server).ConfigureAwait(false);
        await RegisterCurrentCharacterIfMissingAsync(server).ConfigureAwait(false);
    }

    private async Task DoRefreshAsync(ServerStorage server)
    {
        _states[server] = new UidFetchState.InFlight();
        Changed?.Invoke(server);

        try
        {
            var uids = await _serverConfigurationManager.GetOAuthUidsAsync(server).ConfigureAwait(false);
            if (uids is null)
            {
                _states[server] = new UidFetchState.Failed(DateTime.UtcNow);
                return;
            }

            var list = uids.Keys.ToList();
            _states[server] = new UidFetchState.Loaded(list);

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
            _states[server] = new UidFetchState.Failed(DateTime.UtcNow);
        }
        finally
        {
            Changed?.Invoke(server);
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
