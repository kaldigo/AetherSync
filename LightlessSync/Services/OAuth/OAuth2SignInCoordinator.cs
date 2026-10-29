using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.ServerConfiguration;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services.OAuth;

// Owns the sign-in flow. On sign-in, writes OAuthToken+AuthProvider,
// saves, and raises SignedIn.
public sealed class OAuth2SignInCoordinator : IDisposable
{
    private sealed class SignInOperation
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Task => Completion.Task;
        public string? BrowserUrl;

        public void Cancel()
        {
            try { Cancellation.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly ILogger<OAuth2SignInCoordinator> _logger;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly OAuth2CapabilityProbe _capabilityProbe;
    private readonly Lock _signInLock = new();
    private bool _disposed;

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

    public string? GetPendingUrl(ServerStorage server)
        => _signIns.TryGetValue(server, out SignInOperation? operation) && !operation.Task.IsCompleted ? Volatile.Read(ref operation.BrowserUrl) : null;

    public OAuth2SignInFailure? LastFailure(ServerStorage server)
        => _lastFailures.GetValueOrDefault(server);

    public OAuth2UrlHandling UrlHandling(ServerStorage server)
        => _urlHandling.GetValueOrDefault(server, OAuth2UrlHandling.OpenBrowser);

    public Task Start(ServerStorage server, OAuth2Provider provider, OAuth2UrlHandling urlHandling = OAuth2UrlHandling.OpenBrowser)
    {
        SignInOperation operation;
        lock (_signInLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_signIns.TryGetValue(server, out var existing) && !existing.Task.IsCompleted)
                return existing.Task;

            _lastFailures.TryRemove(server, out _);
            _urlHandling[server] = urlHandling;
            operation = new SignInOperation();
            _signIns[server] = operation;
        }

        Changed?.Invoke(server);
        _ = RunOperationAsync(server, provider, urlHandling, operation);
        return operation.Task;
    }

    private async Task RunOperationAsync(
        ServerStorage server,
        OAuth2Provider provider,
        OAuth2UrlHandling urlHandling,
        SignInOperation operation)
    {
        try
        {
            await RunAsync(server, provider, urlHandling, operation).ConfigureAwait(false);
        }
        finally
        {
            operation.Completion.TrySetResult();
            Complete(server, operation);
        }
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
        if (_signIns.TryGetValue(server, out SignInOperation? signIn))
            signIn.Cancel();
    }

    public void Dispose()
    {
        SignInOperation[] operations;
        lock (_signInLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            operations = _signIns.Values.ToArray();
            _signIns.Clear();
        }

        foreach (SignInOperation operation in operations)
            operation.Cancel();
    }

    public void OnUnlink(ServerStorage server)
    {
        SignInOperation? operation;
        lock (_signInLock)
        {
            _lastFailures.TryRemove(server, out _);
            _signIns.TryRemove(server, out operation);
        }

        if (operation is null)
        {
            return;
        }

        operation.Cancel();
        Changed?.Invoke(server);
    }

    private async Task RunAsync(
        ServerStorage server,
        OAuth2Provider provider,
        OAuth2UrlHandling urlHandling,
        SignInOperation operation)
    {
        var ct = operation.Cancellation.Token;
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
                TrySetFailure(server, operation, new OAuth2SignInFailure(reason));
                return;
            }

            var token = provider switch
            {
                OAuth2Provider.Discord => await _serverConfigurationManager.GetDiscordOAuthToken(server.ServerUri, ct, urlHandling, url => Volatile.Write(ref operation.BrowserUrl, url)).ConfigureAwait(false),
                OAuth2Provider.XIVAuth => await _serverConfigurationManager.GetXIVAuthOAuthToken(server.ServerUri, ct, urlHandling, url => Volatile.Write(ref operation.BrowserUrl, url)).ConfigureAwait(false),
                _ => null,
            };
            if (token is null)
            {
                TrySetFailure(server, operation,
                    new OAuth2SignInFailure("Sign-in didn't complete (timed out or denied). If the connection failed, start sign-in again to choose a working route."));
                return;
            }
            if (!ServerConfigurationMaintenance.TryReadOAuthToken(token, out _))
            {
                TrySetFailure(server, operation, new OAuth2SignInFailure("Server returned an unreadable token."));
                return;
            }

            if (!TryCommitCredentials(server, provider, token, operation))
            {
                return;
            }

            _serverConfigurationManager.Save();

            if (!IsCurrent(server, operation))
            {
                return;
            }

            await RaiseSignedInAsync(server, provider).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TrySetFailure(server, operation, new OAuth2SignInFailure("Sign-in cancelled."));
        }
        catch (Exception ex)
        {
            if (TrySetFailure(server, operation,
                    new OAuth2SignInFailure("Something went wrong. See /xllog for details.")))
            {
                _logger.LogWarning(ex, "OAuth2 sign-in failed for {server}", server.ServerName);
            }
        }
    }

    private bool TryCommitCredentials(
        ServerStorage server,
        OAuth2Provider provider,
        string token,
        SignInOperation operation)
    {
        lock (_signInLock)
        {
            if (!IsCurrentUnsafe(server, operation) || operation.Cancellation.IsCancellationRequested)
            {
                return false;
            }

            server.OAuthToken = token;
            server.AuthProvider = provider switch
            {
                OAuth2Provider.Discord => AuthProvider.Discord,
                OAuth2Provider.XIVAuth => AuthProvider.XIVAuth,
                _ => server.AuthProvider,
            };
            return true;
        }
    }

    private bool TrySetFailure(
        ServerStorage server,
        SignInOperation operation,
        OAuth2SignInFailure failure)
    {
        lock (_signInLock)
        {
            if (!IsCurrentUnsafe(server, operation))
            {
                return false;
            }

            _lastFailures[server] = failure;
            return true;
        }
    }

    private bool IsCurrent(ServerStorage server, SignInOperation operation)
    {
        lock (_signInLock)
        {
            return IsCurrentUnsafe(server, operation);
        }
    }

    private bool IsCurrentUnsafe(ServerStorage server, SignInOperation operation)
        => _signIns.TryGetValue(server, out var current) && ReferenceEquals(current, operation);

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
