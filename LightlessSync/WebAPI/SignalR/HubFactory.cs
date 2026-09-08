using LightlessSync.API.Dto;
using LightlessSync.API.Dto.User;
using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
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
    TokenProvider tokenProvider,
    ILoggerProvider pluginLog)
{
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    private static readonly ClientCapabilitiesDto ClientCapabilities = CreateClientCapabilities(
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown");

    internal static ClientCapabilitiesDto CreateClientCapabilities(string clientVersion)
        => new(
            ClientVersion: clientVersion,
            DeltaUpdates: true,
            TemporarySync: true);

    public (HubConnection Hub, string ServiceUri) Create(ServerStorage server, JwtIdentifier identifier)
    {
        var transportType = server.HttpTransportType switch
        {
            HttpTransportType.None => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.WebSockets => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.ServerSentEvents => HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.LongPolling => HttpTransportType.LongPolling,
            _ => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
        };

        var serviceUri = server.ServerUri.Trim().TrimEnd('/');
        logger.LogDebug("Building new HubConnection for {ServiceUri} using transport {Transport}", serviceUri, transportType);
        var msgpackOptions = MessagePackSerializerOptions.Standard
            .WithCompression(MessagePackCompression.Lz4Block)
            .WithResolver(ContractlessStandardResolver.Instance);

        var hub = new HubConnectionBuilder()
            .WithUrl(serviceUri + ILightlessHub.Path, options =>
            {
                options.AccessTokenProvider = async () =>
                    await tokenProvider.GetOrUpdateToken(identifier, CancellationToken.None).ConfigureAwait(false);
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
        using var shutdownCts = new CancellationTokenSource(ShutdownTimeout);
        try
        {
            await hub.StopAsync(shutdownCts.Token)
                .WaitAndObserveAsync(shutdownCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
        {
            logger.LogWarning("HubConnection stop exceeded the {timeoutSeconds} second shutdown timeout", ShutdownTimeout.TotalSeconds);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "HubConnection stop failed during cleanup");
        }

        try
        {
            await hub.DisposeAsync().AsTask()
                .WaitAndObserveAsync(shutdownCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (shutdownCts.IsCancellationRequested)
        {
            logger.LogWarning("HubConnection disposal exceeded the shutdown timeout");
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "HubConnection disposal failed during cleanup");
        }
        logger.LogDebug("HubConnection cleanup finished");
    }
}
