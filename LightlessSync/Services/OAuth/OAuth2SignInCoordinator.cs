using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.OAuth;

// Owns the sign-in flow. On sign-in, writes OAuthToken+AuthProvider,
// saves, and raises SignedIn.
public sealed class OAuth2SignInCoordinator
{
    private sealed record SignInOperation(Task Task, CancellationTokenSource Cancellation);

    private readonly ILogger<OAuth2SignInCoordinator> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly OAuth2CapabilityProbe _capabilityProbe;
    private readonly Lock _signInLock = new();

    private readonly ConcurrentDictionary<ServerStorage, SignInOperation> _signIns = new();
    private readonly ConcurrentDictionary<ServerStorage, OAuth2SignInFailure?> _lastFailures = new();
    private readonly ConcurrentDictionary<ServerStorage, OAuth2UrlHandling> _urlHandling = new();

    // Raised on successful sign-in, after OAuthToken+AuthProvider are updated
    public event Func<ServerStorage, OAuth2Provider, Task>? SignedIn;

    public event Action<ServerStorage>? Changed;

    public OAuth2SignInCoordinator(
        ILogger<OAuth2SignInCoordinator> logger,
        ServerConfigurationManager serverConfigurationManager,
        OAuth2CapabilityProbe capabilityProbe)
    {
        _logger = logger;
        _serverConfigurationManager = serverConfigurationManager;
        _capabilityProbe = capabilityProbe;
    }

    public bool IsSigningIn(ServerStorage server)
        => _signIns.TryGetValue(server, out var signIn) && !signIn.Task.IsCompleted;

    public OAuth2SignInFailure? LastFailure(ServerStorage server)
        => _lastFailures.GetValueOrDefault(server);

    public OAuth2UrlHandling UrlHandling(ServerStorage server)
        => _urlHandling.GetValueOrDefault(server, OAuth2UrlHandling.OpenBrowser);

    public Task Start(ServerStorage server, OAuth2Provider provider, OAuth2UrlHandling urlHandling = OAuth2UrlHandling.OpenBrowser)
    {
        SignInOperation operation;
        lock (_signInLock)
        {
            if (_signIns.TryGetValue(server, out var existing) && !existing.Task.IsCompleted)
                return existing.Task;

            _lastFailures.TryRemove(server, out _);
            _urlHandling[server] = urlHandling;
            var cancellation = new CancellationTokenSource();
            operation = new SignInOperation(
                RunAsync(server, provider, urlHandling, cancellation.Token),
                cancellation);
            _signIns[server] = operation;
        }

        Changed?.Invoke(server);

        _ = operation.Task.ContinueWith(
            _ => Complete(server, operation),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return operation.Task;
    }

    private void Complete(ServerStorage server, SignInOperation operation)
    {
        bool removed;
        lock (_signInLock)
        {
            removed = _signIns.TryRemove(new KeyValuePair<ServerStorage, SignInOperation>(server, operation));
        }

        operation.Cancellation.Dispose();
        if (removed)
        {
            Changed?.Invoke(server);
        }
    }

    public void Cancel(ServerStorage server)
    {
        if (_signIns.TryGetValue(server, out var signIn))
        {
            try { signIn.Cancellation.Cancel(); } catch { /* already disposed */ }
        }
    }

    public void OnUnlink(ServerStorage server)
    {
        _lastFailures.TryRemove(server, out _);
    }

    private async Task RunAsync(ServerStorage server, OAuth2Provider provider, OAuth2UrlHandling urlHandling, CancellationToken ct)
    {
        try
        {
            // If we don't know if a server supports a provider, probe for it now
            var capInfo = _capabilityProbe.Get(server);
            if (capInfo is null || capInfo.For(provider).IsUnknown)
            {
                capInfo = await _capabilityProbe.EnsureAndAwaitAsync(server, ct).ConfigureAwait(false);
            }

            var endpoint = capInfo?.EndpointFor(provider);
            if (endpoint is null)
            {
                var providerCap = capInfo?.For(provider);
                var reason = providerCap?.IsUnsupported == true
                    ? $"{provider.DisplayName()} not supported by this server."
                    : "Couldn't reach the server to check sign-in support. Try again in a moment.";
                _lastFailures[server] = new OAuth2SignInFailure(reason);
                return;
            }

            var token = provider switch
            {
                OAuth2Provider.Discord => await _serverConfigurationManager.GetDiscordOAuthToken(endpoint, server.ServerUri, ct, urlHandling).ConfigureAwait(false),
                OAuth2Provider.XIVAuth => await _serverConfigurationManager.GetXIVAuthOAuthToken(endpoint, server.ServerUri, ct, urlHandling).ConfigureAwait(false),
                _ => null,
            };
            if (token is null)
            {
                _lastFailures[server] = new OAuth2SignInFailure("Sign-in didn't complete (timed out or denied).");
                return;
            }
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out _))
            {
                _lastFailures[server] = new OAuth2SignInFailure("Server returned an unreadable token.");
                return;
            }

            server.OAuthToken = token;
            // User may have clicked Sign-in with Discord while AuthProvider was set to XIVAuth
            // (or vice versa). Reconcile the config field to whichever button they pressed.
            server.AuthProvider = provider switch
            {
                OAuth2Provider.Discord => AuthProvider.Discord,
                OAuth2Provider.XIVAuth => AuthProvider.XIVAuth,
                _ => server.AuthProvider,
            };
            _serverConfigurationManager.Save();

            await RaiseSignedInAsync(server, provider).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _lastFailures[server] = new OAuth2SignInFailure("Sign-in cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "OAuth2 sign-in failed for {server}", server.ServerName);
            _lastFailures[server] = new OAuth2SignInFailure("Something went wrong. See /xllog for details.");
        }
    }

    private async Task RaiseSignedInAsync(ServerStorage server, OAuth2Provider provider)
    {
        var handlers = SignedIn;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            if (d is not Func<ServerStorage, OAuth2Provider, Task> handler) continue;
            try
            {
                await handler(server, provider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "OAuth2 SignedIn handler threw");
            }
        }
    }
}
