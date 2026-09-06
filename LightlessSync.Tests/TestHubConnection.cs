using LightlessSync.API.Data;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Intoner;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.WebAPI.SignalR;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace LightlessSync.Tests;

internal sealed class TestHubConnection() : HubConnection(
    new UnusedConnectionFactory(), new JsonHubProtocol(), new DnsEndPoint("example.test", 443),
    new ServiceCollection().BuildServiceProvider(), NullLoggerFactory.Instance)
{
    internal Func<string, object?[], CancellationToken, Task<object?>> Handler { get; set; }
        = (method, _, _) => throw new InvalidOperationException($"Unexpected hub invocation: {method}");

    public override Task<object?> InvokeCoreAsync(string methodName, Type returnType, object?[] args,
        CancellationToken cancellationToken = default)
        => Handler(methodName, args, cancellationToken);

    internal ApiConnectionSession CreateSession(string serviceUri = "wss://example.test", string uid = "user-a",
        IntonerLayoutCapabilitiesDto? capabilities = null)
        => new(this, serviceUri, new ConnectionDto(new UserData(uid))
        {
            ServerCapabilities = new ServerCapabilitiesDto
            {
                IntonerLayouts = capabilities ?? new() { Supported = true, Enabled = true },
            },
        }, new ServerStorage { ServerUri = serviceUri },
            new JwtIdentifier(serviceUri, "character", uid, "secret", UseOAuth2: false));

    private sealed class UnusedConnectionFactory : IConnectionFactory
    {
        public ValueTask<ConnectionContext> ConnectAsync(EndPoint endpoint,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Test hub invocations do not open a connection.");
    }
}
