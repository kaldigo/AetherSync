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

public class HubFactory : MediatorSubscriberBase
{
    private readonly ILoggerProvider _loggingProvider;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly TokenProvider _tokenProvider;
    private readonly Lock _instanceLock = new();
    private HubConnection? _instance;
    private bool _isDisposed = false;

    private static readonly ClientCapabilitiesDto _clientCapabilities = new(
        ClientVersion: Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
        DeltaUpdates: true,
        TemporarySync: true
    );

    public HubFactory(ILogger<HubFactory> logger, LightlessMediator mediator,
        ServerConfigurationManager serverConfigurationManager,
        TokenProvider tokenProvider, ILoggerProvider pluginLog) : base(logger, mediator)
    {
        _serverConfigurationManager = serverConfigurationManager;
        _tokenProvider = tokenProvider;
        _loggingProvider = pluginLog;
    }

    public async Task DisposeHubAsync()
    {
        HubConnection instance;
        lock (_instanceLock)
        {
            if (_instance == null || _isDisposed) return;

            _isDisposed = true;
            instance = _instance;
            _instance = null;
        }

        Logger.LogDebug("Disposing current HubConnection");

        instance.Closed -= HubOnClosed;
        instance.Reconnecting -= HubOnReconnecting;
        instance.Reconnected -= HubOnReconnected;

        try
        {
            await instance.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await instance.DisposeAsync().ConfigureAwait(false);
        }

        Logger.LogDebug("Current HubConnection disposed");
    }

    public HubConnection GetOrCreate(CancellationToken ct)
    {
        lock (_instanceLock)
        {
            if (!_isDisposed && _instance != null) return _instance;

            return BuildHubConnection(ct);
        }
    }

    private HubConnection BuildHubConnection(CancellationToken ct)
    {
        var transportType = _serverConfigurationManager.GetTransport() switch
        {
            HttpTransportType.None => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.WebSockets => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.ServerSentEvents => HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
            HttpTransportType.LongPolling => HttpTransportType.LongPolling,
            _ => HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling
        };

        string serviceUri = _serverConfigurationManager.CurrentApiUrl.Trim().TrimEnd('/');
        Logger.LogDebug("Building new HubConnection for {ServiceUri} using transport {transport}", serviceUri, transportType);
        var msgpackOptions = MessagePackSerializerOptions.Standard.WithCompression(MessagePackCompression.Lz4Block).WithResolver(ContractlessStandardResolver.Instance);

        _instance = new HubConnectionBuilder()
            .WithUrl(serviceUri + ILightlessHub.Path, options =>
            {
                options.AccessTokenProvider = () => _tokenProvider.GetOrUpdateToken(ct);
                options.Transports = transportType;
                options.Headers.Add(ClientCapabilitiesDto.ClientCapabilitiesHeader, _clientCapabilities.ToHeaderValue());
            })
            .AddMessagePackProtocol(opt =>
            {
                opt.SerializerOptions = msgpackOptions;
            })
            .WithAutomaticReconnect(new ForeverRetryPolicy(Mediator))
            .ConfigureLogging(a =>
            {
                a.ClearProviders().AddProvider(_loggingProvider);
                a.SetMinimumLevel(LogLevel.Information);
            })
            .Build();

        _instance.Closed += HubOnClosed;
        _instance.Reconnecting += HubOnReconnecting;
        _instance.Reconnected += HubOnReconnected;

        _isDisposed = false;

        return _instance;
    }

    private Task HubOnClosed(Exception? arg)
    {
        Mediator.Publish(new HubClosedMessage(arg));
        return Task.CompletedTask;
    }

    private Task HubOnReconnected(string? arg)
    {
        Mediator.Publish(new HubReconnectedMessage(arg));
        return Task.CompletedTask;
    }

    private Task HubOnReconnecting(Exception? arg)
    {
        Mediator.Publish(new HubReconnectingMessage(arg));
        return Task.CompletedTask;
    }
}