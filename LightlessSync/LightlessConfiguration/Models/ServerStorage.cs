using Microsoft.AspNetCore.Http.Connections;

namespace LightlessSync.LightlessConfiguration.Models;

public enum AuthProvider
{
    SecretKey = 0,
    Discord = 1,
    XIVAuth = 2
}

[Serializable]
public class ServerStorage
{
    private string? _oauthToken;

    public List<Authentication> Authentications { get; set; } = [];
    public bool FullPause { get; set; } = false;
    public Dictionary<int, SecretKey> SecretKeys { get; set; } = [];
    public string ServerName { get; set; } = string.Empty;
    public string ServerUri { get; set; } = string.Empty;
    public bool EnableGateways { get; set; } = false;
    public bool UseOAuth2 { get; set; } = false;
    public AuthProvider AuthProvider { get; set; } = AuthProvider.SecretKey;

    public string? OAuthToken
    {
        get => Volatile.Read(ref _oauthToken);
        set => Volatile.Write(ref _oauthToken, value);
    }

    public HttpTransportType HttpTransportType { get; set; } = HttpTransportType.WebSockets;

    internal bool IsCurrentOAuthToken(string? expectedToken)
        => expectedToken is not null
            && ReferenceEquals(Volatile.Read(ref _oauthToken), expectedToken);

    internal bool TryReplaceOAuthToken(string? expectedToken, string? replacementToken)
        => expectedToken is not null
            && ReferenceEquals(Interlocked.CompareExchange(ref _oauthToken, replacementToken, expectedToken), expectedToken);

    internal string? ClearOAuthToken()
        => Interlocked.Exchange(ref _oauthToken, null);
}