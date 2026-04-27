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
    public List<Authentication> Authentications { get; set; } = [];
    public bool FullPause { get; set; } = false;
    public Dictionary<int, SecretKey> SecretKeys { get; set; } = [];
    public string ServerName { get; set; } = string.Empty;
    public string ServerUri { get; set; } = string.Empty;
    public bool UseOAuth2 { get; set; } = false;
    public AuthProvider AuthProvider { get; set; } = AuthProvider.SecretKey;
    public string? OAuthToken { get; set; } = null;
    public HttpTransportType HttpTransportType { get; set; } = HttpTransportType.WebSockets;
}