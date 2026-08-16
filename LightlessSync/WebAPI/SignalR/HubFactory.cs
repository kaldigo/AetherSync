using LightlessSync.API.Dto.User;
using LightlessSync.API.SignalR;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.WebAPI.SignalR.Utils;
using MessagePack;
using MessagePack.Resolvers;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace LightlessSync.WebAPI.SignalR;

/// <summary>
/// Builds the main SignalR connection. ApiController owns the returned HubConnection.
/// </summary>
public sealed class HubFactory(
    ILogger<HubFactory> logger,
    LightlessMediator mediator,
    ServerConfigurationManager serverConfigurationManager,
    TokenProvider tokenProvider,
    ILoggerProvider pluginLog)
{
    private static readonly ClientCapabilitiesDto ClientCapabilities = new(
        ClientVersion: Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
        DeltaUpdates: true,
        TemporarySync: true);

    public (HubConnection Hub, string ServiceUri) Create()
    {
        var transportType = serverConfigurationManager.GetTransport() switch
        {
            HttpTransportType.None => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.WebSockets => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.ServerSentEvents => HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.LongPolling => HttpTransportType.LongPolling,
            _ => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
        };

        var serviceUri = serverConfigurationManager.CurrentApiUrl.Trim().TrimEnd('/');
        logger.LogDebug("Building new HubConnection for {ServiceUri} using transport {Transport}", serviceUri, transportType);
        var msgpackOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithResolver(ContractlessStandardResolver.Instance);

        var hub = new HubConnectionBuilder()
            .WithUrl(serviceUri + ILightlessHub.Path, options =>
            {
                options.AccessTokenProvider = () => tokenProvider.GetOrUpdateToken(CancellationToken.None);
                options.Transports = transportType;
                options.Headers.Add(ClientCapabilitiesDto.ClientCapabilitiesHeader, ClientCapabilities.ToHeaderValue());
            })
            .AddMessagePackProtocol(options => options.SerializerOptions = msgpackOptions)
            .WithAutomaticReconnect(new ForeverRetryPolicy(mediator))
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders().AddProvider(pluginLog);
                logging.SetMinimumLevel(LogLevel.Information);
            })
            .Build();

        return (hub, serviceUri);
    }

    public async Task DisposeAsync(HubConnection hub)
    {
        logger.LogDebug("Disposing HubConnection");
        try
        {
            await hub.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await hub.DisposeAsync().ConfigureAwait(false);
        }
        logger.LogDebug("HubConnection disposed");
    }
}
