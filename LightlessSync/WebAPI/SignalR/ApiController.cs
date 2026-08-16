using Dalamud.Utility;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto;
using LightlessSync.API.Dto.Chat;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.API.SignalR;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI.SignalR;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace LightlessSync.WebAPI;

#pragma warning disable MA0040
public sealed partial class ApiController : DisposableMediatorSubscriberBase, ILightlessHubClient
{
    private enum InboundRouteKind
    {
        PairShard,
        GroupShard
    }

    private sealed record InboundDispatchItem(
        int Generation,
        long Sequence,
        InboundRouteKind RouteKind,
        string? ShardKey,
        string Description,
        Action Action);

    private sealed record ShardedInboundWorkItem(
        int Generation,
        InboundRouteKind RouteKind,
        string ShardKey,
        string Description,
        Action Action);

    private sealed class InboundShard
    {
        public InboundShard()
        {
            Channel = System.Threading.Channels.Channel.CreateUnbounded<ShardedInboundWorkItem>(new UnboundedChannelOptions()
            {
                SingleReader = true,
                SingleWriter = false
            });
        }

        public Channel<ShardedInboundWorkItem> Channel { get; }
    }

    /// <summary>
    /// TransportHandle represents a physical SignalR connection. It allows other methods
    /// to ask 'which hub produced this callback?' by checking reference equality. That
    /// allows us to avoid (in a fairly concise way) subtle ordering bugs like:
    /// (1) old hub connection enqueues a handler, (2) we reconnect, (3) handler is fired.
    /// With TransportHandle, (3) can determine 'that's not my current handle anymore, ignore it.'
    ///
    /// And most importantly of all, it hides that complexity from downstream consumers
    /// like Lightfinder and Temp Sync.
    /// </summary>
    private sealed class TransportHandle
    {
        private readonly ApiController _owner;
        private readonly Func<Exception?, Task> _closed;
        private readonly Func<Exception?, Task> _reconnecting;
        private readonly Func<string?, Task> _reconnected;
        private object _callbackScope = new();
        private bool _attached = true;

        public TransportHandle(ApiController owner, HubConnection hub, string serviceUri)
        {
            _owner = owner;
            Hub = hub;
            ServiceUri = serviceUri;
            _closed = OnClosed;
            _reconnecting = OnReconnecting;
            _reconnected = OnReconnected;
            Hub.Closed += _closed;
            Hub.Reconnecting += _reconnecting;
            Hub.Reconnected += _reconnected;
        }

        public HubConnection Hub { get; }
        public string ServiceUri { get; }

        public object BeginCallbackScope()
        {
            var scope = new object();
            Volatile.Write(ref _callbackScope, scope);
            return scope;
        }

        public void InvalidateCallbacks()
            => Volatile.Write(ref _callbackScope, new object());

        public bool OwnsCallbackScope(object scope)
            => ReferenceEquals(scope, Volatile.Read(ref _callbackScope));

        public void DetachHandlers()
        {
            if (!_attached)
                return;

            _attached = false;
            InvalidateCallbacks();
            Hub.Closed -= _closed;
            Hub.Reconnecting -= _reconnecting;
            Hub.Reconnected -= _reconnected;
        }

        private Task OnClosed(Exception? exception)
        {
            _owner.LightlessHubOnClosed(this, exception);
            return Task.CompletedTask;
        }

        private Task OnReconnecting(Exception? exception)
        {
            _owner.LightlessHubOnReconnecting(this, exception);
            return Task.CompletedTask;
        }

        private Task OnReconnected(string? connectionId)
        {
            _ = _owner.LightlessHubOnReconnectedAsync(this);
            return Task.CompletedTask;
        }
    }

    public const string MainServer = "Follow the light (Official Central Server)";
    public const string MainServiceUri = "wss://sync.lightless-sync.org";
    private const int PairInboundShardCount = 8;
    private const int GroupInboundShardCount = 4;

    private readonly DalamudUtilService _dalamudUtil;
    private readonly HubFactory _hubFactory;
    private readonly PairManager _pairManager;
    private readonly PairPauseService _pauseService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TokenProvider _tokenProvider;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly Channel<InboundDispatchItem> _inboundDispatchChannel = Channel.CreateUnbounded<InboundDispatchItem>(new UnboundedChannelOptions()
    {
        SingleReader = true,
        SingleWriter = false
    });
    private readonly InboundShard[] _pairInboundShards = [.. Enumerable.Range(0, PairInboundShardCount).Select(static _ => new InboundShard())];
    private readonly InboundShard[] _groupInboundShards = [.. Enumerable.Range(0, GroupInboundShardCount).Select(static _ => new InboundShard())];
    private readonly InboundShard[] _inboundShards;
    private readonly ConcurrentDictionary<string, long> _groupDeleteSequenceByGid = new(StringComparer.Ordinal);
    private readonly Lock _inboundDispatchLock = new();
    private readonly Lock _connectionLock = new();
    private readonly SemaphoreSlim _connectionLifecycleSem = new(1, 1);
    private readonly ReaderWriterLockSlim _inboundExecutionLock = new(LockRecursionPolicy.NoRecursion);
    private readonly SortedDictionary<long, InboundDispatchItem> _pendingDispatchItems = new();
    private readonly CancellationTokenSource _inboundWorkCts = new();
    private readonly Task[] _inboundWorkerTasks;
    private readonly ManualResetEventSlim _inboundDispatchEnabled = new(initialState: true);
    private CancellationTokenSource? _activeConnectionOperationCts;
    private ApiConnectionSession? _connectionSession;
    private ConnectionDto? _connectionDto;
    private bool _doNotNotifyOnNextInfo = false;
    private CancellationTokenSource? _healthCheckTokenSource = new();
    private bool _initialized;
    private string? _lastUsedToken;
    private volatile TransportHandle? _transport;
    private HubConnection? _lightlessHub => _transport?.Hub;
    private ServerState _serverState;
    private long _inboundMessageSequence;
    private long _nextInboundSequenceToDispatch = 1;
    private int _inboundQueueGeneration;
    private int _pairReseedRequested;
    private int _pairReseedRunning;
    private CensusUpdateMessage? _lastCensus;
    private IReadOnlyList<ZoneChatChannelInfoDto> _zoneChatChannels = Array.Empty<ZoneChatChannelInfoDto>();
    private IReadOnlyList<GroupChatChannelInfoDto> _groupChatChannels = Array.Empty<GroupChatChannelInfoDto>();
    private event Action<ChatMessageDto>? ChatMessageReceived;

    public ApiController(ILogger<ApiController> logger, HubFactory hubFactory, DalamudUtilService dalamudUtil,
        PairManager pairManager, PairPauseService pauseService, ServerConfigurationManager serverManager, LightlessMediator mediator,
        TokenProvider tokenProvider, LightlessConfigService lightlessConfigService,
        NotificationService lightlessNotificationService) : base(logger, mediator)
    {
        _hubFactory = hubFactory;
        _dalamudUtil = dalamudUtil;
        _pairManager = pairManager;
        _pauseService = pauseService;
        _serverManager = serverManager;
        _tokenProvider = tokenProvider;
        _lightlessConfigService = lightlessConfigService;
        _inboundShards = [.. _pairInboundShards, .. _groupInboundShards];

        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());
        Mediator.Subscribe<CyclePauseMessage>(this, (msg) => _ = CyclePauseAsync(new PairUniqueIdentifier(msg.UserData.UID)));
        Mediator.Subscribe<CensusUpdateMessage>(this, (msg) => _lastCensus = msg);
        Mediator.Subscribe<PauseMessage>(this, (msg) => _ = PauseAsync(msg.UserData));
        Mediator.Subscribe<UnpauseMessage>(this, (msg) => _ = UnpauseAsync(msg.UserData));
        Mediator.Subscribe<RequestApplyMoodlesMessage>(this, msg => _ = RequestApplyMoodles(msg.target, msg.data));
        Mediator.Subscribe<LightlessConfigurationSavedMessage>(this, (_) => OnLightlessConfigurationSaved());
        Mediator.Subscribe<ActiveServerChangedMessage>(this, message => _ = CreateConnectionsAsync());

        ServerState = ServerState.Offline;
        List<Task> inboundWorkerTasks = new(_inboundShards.Length + 1)
        {
            Task.Run(() => ProcessInboundDispatchAsync(_inboundWorkCts.Token), _inboundWorkCts.Token)
        };
        foreach (var shard in _inboundShards)
        {
            inboundWorkerTasks.Add(Task.Run(() => ProcessInboundShardAsync(shard, _inboundWorkCts.Token), _inboundWorkCts.Token));
        }
        _inboundWorkerTasks = [.. inboundWorkerTasks];

        if (_dalamudUtil.IsLoggedIn)
        {
            DalamudUtilOnLogIn();
        }
    }

    public string AuthFailureMessage { get; private set; } = string.Empty;

    public Version CurrentClientVersion => _connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0);

    public DefaultPermissionsDto? DefaultPermissions => _connectionDto?.DefaultPreferredPermissions ?? null;
    public string DisplayName => _connectionDto?.User.AliasOrUID ?? string.Empty;

    public bool HasVanity => _connectionDto?.HasVanity ?? false;
    public bool IsAdmin => _connectionDto?.IsAdmin ?? false;
    public bool IsModerator => _connectionDto?.IsModerator ?? false;
    public bool IsModeratorOrAdmin => IsAdmin || IsModerator;
    public string TextColorHex => _connectionDto?.TextColorHex ?? string.Empty;
    public string TextGlowColorHex => _connectionDto?.TextGlowColorHex ?? string.Empty;

    public bool IsConnected => ServerState == ServerState.Connected;
    public string? ConnectedServiceUri => ConnectionSession?.ServiceUri;

    /// <summary>
    /// A fully ready API connection, if any has been established.
    ///
    /// Users of the session need to be aware that every operation can throw an
    /// OperationCanceledException, if the underlying connection is replaced
    /// or disconnected.
    /// </summary>
    internal ApiConnectionSession? ConnectionSession
    {
        get
        {
            lock (_connectionLock)
                return _connectionSession;
        }
    }

    public bool IsCurrentVersion => (Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0)) >= (_connectionDto?.CurrentClientVersion ?? new Version(0, 0, 0, 0));

    public int OnlineUsers => SystemInfoDto.OnlineUsers;

    public bool ServerAlive => ServerState is ServerState.Connected or ServerState.RateLimited or ServerState.Unauthorized or ServerState.Disconnected;

    public ServerInfo ServerInfo => _connectionDto?.ServerInfo ?? new ServerInfo();
    public ServerCapabilitiesDto ServerCapabilities => _connectionDto?.ServerCapabilities ?? new ServerCapabilitiesDto();

    public ServerState ServerState
    {
        get => _serverState;
        private set
        {
            Logger.LogDebug("New ServerState: {value}, prev ServerState: {_serverState}", value, _serverState);
            if (_serverState != value)
            {
                _serverStateChangedAt = DateTimeOffset.UtcNow;
            }
            _serverState = value;
        }
    }

    private DateTimeOffset _serverStateChangedAt = DateTimeOffset.UtcNow;
    private System.Net.HttpStatusCode? _lastFailureStatus;
    private string? _lastFailureReason;
    private DateTimeOffset? _lastFailureAt;

    private void RecordFailure(System.Net.HttpStatusCode? status, string? reason)
    {
        _lastFailureStatus = status;
        _lastFailureReason = string.IsNullOrWhiteSpace(reason) ? null : reason;
        _lastFailureAt = DateTimeOffset.UtcNow;
    }

    private void ClearFailureRecord()
    {
        _lastFailureStatus = null;
        _lastFailureReason = null;
        _lastFailureAt = null;
    }

    // Used if the server doesn't give us a body
    private static string DefaultFailureReason(AuthFailureKind kind, string? fallback)
        => kind switch
        {
            AuthFailureKind.Reject => "Account not accepted",
            AuthFailureKind.Invalidate => "Unauthorized",
            _ => fallback ?? "Unknown",
        };

    // Note: called per-frame on diagnostic tab
    public AuthDiagnosticSnapshot GetAuthDiagnosticSnapshot()
    {
        var now = DateTimeOffset.UtcNow;
        return new AuthDiagnosticSnapshot(
            ServerState: ServerState,
            TimeInServerState: now - _serverStateChangedAt,
            LastFailureStatus: _lastFailureStatus,
            LastFailureReason: _lastFailureReason,
            TimeSinceLastFailure: _lastFailureAt is { } at ? now - at : null);
    }

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var snapshot = GetAuthDiagnosticSnapshot();
        return new Dictionary<string, object?>
        {
            ["serverState"] = ServerState.ToString(),
            ["serverStateForSeconds"] = (int)snapshot.TimeInServerState.TotalSeconds,
            ["lastFailureStatus"] = snapshot.LastFailureStatus?.ToString(),
            ["lastFailureReason"] = snapshot.LastFailureReason,
            ["lastFailureSecondsAgo"] = snapshot.TimeSinceLastFailure is { } since ? (int)since.TotalSeconds : (object?)null,
            ["authFailureMessage"] = string.IsNullOrEmpty(AuthFailureMessage) ? null : AuthFailureMessage,
            ["onlineUsers"] = OnlineUsers,
            ["isCurrentVersion"] = IsCurrentVersion,
            ["serverExpectedVersion"] = CurrentClientVersion.ToString(),
            ["hasModifiedGameFiles"] = _dalamudUtil.HasModifiedGameFiles,
            ["isLodEnabled"] = _dalamudUtil.IsLodEnabled,
        };
    }

    public SystemInfoDto SystemInfoDto { get; private set; } = new();

    public IReadOnlyList<ZoneChatChannelInfoDto> ZoneChatChannels => _zoneChatChannels;
    public IReadOnlyList<GroupChatChannelInfoDto> GroupChatChannels => _groupChatChannels;
    public string UID => _connectionDto?.User.UID ?? string.Empty;

    public event Action? OnConnected;
    private readonly List<Action<ApiConnectionSession?>> _connectionSessionSubscribers = [];

    /// <summary>
    /// Subscribe to the current and new ApiConnectionSession. subscriber will be *immediately invoked*
    /// with either the current session (if one is ready) or null if not. subscriber will also be invoked
    /// when the session changes in the future.
    ///
    /// We don't use a normal `event` because it would be weird to write code like:
    /// <code>
    ///     ApiController.OnSession += HandleSession;
    /// </code>
    /// and have HandleSession get invoked *as part of that statement*.
    /// </summary>
    internal void SubscribeConnectionSession(Action<ApiConnectionSession?> subscriber)
    {
        lock (_connectionLock)
        {
            _connectionSessionSubscribers.Add(subscriber);
            subscriber(_connectionSession);
        }
    }

    internal void UnsubscribeConnectionSession(Action<ApiConnectionSession?> subscriber)
    {
        lock (_connectionLock)
            _connectionSessionSubscribers.Remove(subscriber);
    }

    public async Task<bool> CheckClientHealth()
    {
        var hub = _lightlessHub;
        if (hub is null || !IsConnected)
        {
            return false;
        }

        try
        {
            return await hub.InvokeAsync<bool>(nameof(CheckClientHealth)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Client health check failed.");
            return false;
        }
    }

    public async Task RefreshChatChannelsAsync()
    {
        if (_lightlessHub is null || !IsConnected)
            return;

        await Task.WhenAll(GetZoneChatChannelsAsync(), GetGroupChatChannelsAsync()).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ZoneChatChannelInfoDto>> GetZoneChatChannelsAsync()
    {
        if (_lightlessHub is null || !IsConnected)
            return _zoneChatChannels;

        var channels = await _lightlessHub.InvokeAsync<IReadOnlyList<ZoneChatChannelInfoDto>>("GetZoneChatChannels").ConfigureAwait(false);
        _zoneChatChannels = channels;
        return channels;
    }

    public async Task<IReadOnlyList<GroupChatChannelInfoDto>> GetGroupChatChannelsAsync()
    {
        if (_lightlessHub is null || !IsConnected)
            return _groupChatChannels;

        var channels = await _lightlessHub.InvokeAsync<IReadOnlyList<GroupChatChannelInfoDto>>("GetGroupChatChannels").ConfigureAwait(false);
        _groupChatChannels = channels;
        return channels;
    }

    Task<IReadOnlyList<ZoneChatChannelInfoDto>> ILightlessHub.GetZoneChatChannels()
        => _lightlessHub!.InvokeAsync<IReadOnlyList<ZoneChatChannelInfoDto>>("GetZoneChatChannels");

    Task<IReadOnlyList<GroupChatChannelInfoDto>> ILightlessHub.GetGroupChatChannels()
        => _lightlessHub!.InvokeAsync<IReadOnlyList<GroupChatChannelInfoDto>>("GetGroupChatChannels");

    public Task CreateConnectionsAsync()
        => RunConnectionOperationAsync(CreateConnectionsCoreAsync);

    private async Task RunConnectionOperationAsync(
        Func<CancellationToken, Task> operation,
        TransportHandle? origin = null,
        ConnectionDisconnectReason retiredReason = ConnectionDisconnectReason.SessionEnded)
    {
        if (_inboundWorkCts.IsCancellationRequested)
            return;

        CancellationTokenSource operationCts;
        TransportHandle? transportToDispose;
        ApiConnectionSession? endedSession;
        _inboundExecutionLock.EnterWriteLock();
        try
        {
            lock (_connectionLock)
            {
                if (origin is not null && !ReferenceEquals(origin, _transport))
                    return;

                origin?.InvalidateCallbacks();
                _activeConnectionOperationCts?.Cancel();
                transportToDispose = origin is null ? _transport : null;
                if (transportToDispose is not null)
                {
                    _transport = null;
                    transportToDispose.DetachHandlers(); // clear handlers now
                }

                operationCts = new CancellationTokenSource();
                _activeConnectionOperationCts = operationCts;
                endedSession = _connectionSession;
                endedSession?.End();
                _connectionSession = null;
                if (endedSession is not null)
                    PublishConnectionSessionLocked(session: null);
            }

            if (endedSession is not null && retiredReason != ConnectionDisconnectReason.PluginUnload)
                _pairManager.ClearTemporaryPairs(TemporarySyncChangeReason.SessionEnded);
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
        }

        var acquiredSemaphore = false;
        try
        {
            // Even a superseded operation must dispose the transport it already claimed.
            await _connectionLifecycleSem.WaitAsync().ConfigureAwait(false);
            acquiredSemaphore = true;
            if (transportToDispose is not null)
                await DisposeTransportAsync(transportToDispose, retiredReason).ConfigureAwait(false);

            operationCts.Token.ThrowIfCancellationRequested();
            await operation(operationCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (operationCts.IsCancellationRequested)
        {
        }
        finally
        {
            if (acquiredSemaphore)
                _connectionLifecycleSem.Release();
            lock (_connectionLock)
            {
                if (!operationCts.IsCancellationRequested)
                    _activeConnectionOperationCts = null;
            }
            operationCts.Dispose();
        }
    }

    private async Task CreateConnectionsCoreAsync(CancellationToken token)
    {
        if (!_serverManager.ShownCensusPopup)
        {
            Mediator.Publish(new OpenCensusPopupMessage());
            try
            {
                while (!_serverManager.ShownCensusPopup)
                {
                    await Task.Delay(500, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }

        Logger.LogDebug("CreateConnections called");

        if (_serverManager.CurrentServer?.FullPause ?? true)
        {
            Logger.LogInformation("Not recreating Connection, paused");
            _connectionDto = null;
            await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
            return;
        }

        if (!_serverManager.CurrentServer.UseOAuth2)
        {
            var secretKey = _serverManager.GetSecretKey(out bool multi);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                Mediator.Publish(new NotificationMessage("Multiple Identical Characters detected", "Your Service configuration has multiple characters with the same name and world set up. Delete the duplicates in the character management to be able to connect to Lightless.",
                    NotificationType.Error));
                await StopConnectionCoreAsync(ServerState.MultiChara).ConfigureAwait(false);
                return;
            }

            if (secretKey.IsNullOrEmpty())
            {
                Logger.LogWarning("No secret key set for current character");
                _connectionDto = null;
                await StopConnectionCoreAsync(ServerState.NoSecretKey).ConfigureAwait(false);
                return;
            }
        }
        else
        {
            var oauth2 = _serverManager.GetOAuth2(out bool multi, out var misconfigReason);
            if (multi)
            {
                Logger.LogWarning("Multiple secret keys for current character");
                _connectionDto = null;
                Mediator.Publish(new NotificationMessage("Multiple Identical Characters detected", "Your Service configuration has multiple characters with the same name and world set up. Delete the duplicates in the character management to be able to connect to Lightless.",
                    NotificationType.Error));
                await StopConnectionCoreAsync(ServerState.MultiChara).ConfigureAwait(false);
                return;
            }

            if (!oauth2.HasValue)
            {
                Logger.LogWarning("OAuth2 not configured for current character: {reason}", misconfigReason);
                _connectionDto = null;
                var stoppedState = misconfigReason switch
                {
                    OAuthMisconfigReason.NotSignedIn => ServerState.OAuthNotSignedIn,
                    OAuthMisconfigReason.CharacterNotRegistered => ServerState.OAuthCharacterNotRegistered,
                    OAuthMisconfigReason.UidNotAssigned => ServerState.OAuthUidNotAssigned,
                    _ => ServerState.OAuthNotSignedIn,
                };
                await StopConnectionCoreAsync(stoppedState).ConfigureAwait(false);
                return;
            }

            if (!await _tokenProvider.TryUpdateOAuth2LoginTokenAsync(_serverManager.CurrentServer).ConfigureAwait(false))
            {
                Logger.LogWarning("OAuth2 login token could not be updated");
                _connectionDto = null;
                await StopConnectionCoreAsync(ServerState.OAuthLoginTokenStale).ConfigureAwait(false);
                return;
            }

            var accountUids = await _serverManager.GetOAuthUidsAsync(_serverManager.CurrentServer).ConfigureAwait(false);
            if (accountUids is not null && !accountUids.ContainsKey(oauth2.Value.UID))
            {
                Logger.LogWarning("Assigned UID {uid} is not on the signed-in account; refusing to connect", oauth2.Value.UID);
                _connectionDto = null;
                await StopConnectionCoreAsync(ServerState.OAuthUidNotOnAccount).ConfigureAwait(false);
                return;
            }
        }

        await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);

        Logger.LogInformation("Recreating Connection");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
            $"Starting Connection to {_serverManager.CurrentServer.ServerName}")));

        while (ServerState is not ServerState.Connected && !token.IsCancellationRequested)
        {
            AuthFailureMessage = string.Empty;

            await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
            ServerState = ServerState.Connecting;

            try
            {
                Logger.LogDebug("Building connection");

                try
                {
                    _lastUsedToken = await _tokenProvider.GetOrUpdateToken(token).ConfigureAwait(false);
                }
                catch (LightlessAuthFailureException ex)
                {
                    AuthFailureMessage = ex.Reason;
                    throw new HttpRequestException("Error during authentication", ex, System.Net.HttpStatusCode.Unauthorized);
                }

                while (!await _dalamudUtil.GetIsPlayerPresentAsync().ConfigureAwait(false) && !token.IsCancellationRequested)
                {
                    Logger.LogDebug("Player not loaded in yet, waiting");
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested) break;

                var (hub, serviceUri) = _hubFactory.Create();
                var transport = new TransportHandle(this, hub, serviceUri);
                if (!TryOwnTransport(token, transport))
                {
                    transport.DetachHandlers();
                    await _hubFactory.DisposeAsync(hub).ConfigureAwait(false);
                    return;
                }
                InitializeApiHooks(transport);
                BeginInboundBootstrap();

                await hub.StartAsync(token).ConfigureAwait(false);

                var connectionDto = await hub
                    .InvokeCoreAsync<ConnectionDto>(nameof(GetConnectionDto), [], token)
                    .ConfigureAwait(false);
                token.ThrowIfCancellationRequested();

                var currentClientVer = Assembly.GetExecutingAssembly().GetName().Version!;

                if (connectionDto.ServerVersion != ILightlessHub.ApiVersion)
                {
                    if (connectionDto.CurrentClientVersion > currentClientVer)
                    {
                        Mediator.Publish(new NotificationMessage("Client incompatible",
                            $"Your client is outdated ({currentClientVer.Major}.{currentClientVer.Minor}.{currentClientVer.Build}), current is: " +
                            $"{connectionDto.CurrentClientVersion.Major}.{connectionDto.CurrentClientVersion.Minor}.{connectionDto.CurrentClientVersion.Build}. " +
                            $"This client version is incompatible and will not be able to connect. Please update your Lightless Sync client.",
                            NotificationType.Error));
                    }
                    await StopConnectionCoreAsync(ServerState.VersionMisMatch).ConfigureAwait(false);
                    return;
                }

                ClearFailureRecord();

                if (connectionDto.CurrentClientVersion > currentClientVer)
                {
                    Mediator.Publish(new NotificationMessage("Client outdated",
                        $"Your client is outdated ({currentClientVer.Major}.{currentClientVer.Minor}.{currentClientVer.Build}), current is: " +
                        $"{connectionDto.CurrentClientVersion.Major}.{connectionDto.CurrentClientVersion.Minor}.{connectionDto.CurrentClientVersion.Build}. " +
                        $"Please keep your Lightless Sync client up-to-date.",
                        NotificationType.Warning));
                }

                if (_dalamudUtil.HasModifiedGameFiles)
                {
                    Logger.LogError("Detected modified game files on connection");
                    if (!_lightlessConfigService.Current.DebugStopWhining)
                        Mediator.Publish(new NotificationMessage("Modified Game Files detected",
                            "Dalamud is reporting your FFXIV installation has modified game files. Any mods installed through TexTools will produce this message. " +
                            "Lightless Sync, Penumbra, and some other plugins assume your FFXIV installation is unmodified in order to work. " +
                            "Synchronization with pairs/shells can break because of this. Exit the game, open XIVLauncher, click the arrow next to Log In " +
                            "and select 'repair game files' to resolve this issue. Afterwards, do not install any mods with TexTools. Your plugin configurations will remain, as will mods enabled in Penumbra.",
                            NotificationType.Error, TimeSpan.FromSeconds(15)));
                }

                if (_dalamudUtil.IsLodEnabled && !_naggedAboutLod)
                {
                    _naggedAboutLod = true;
                    Logger.LogWarning("Model LOD is enabled during connection");
                    if (!_lightlessConfigService.Current.DebugStopWhining)
                    {
                        Mediator.Publish(new NotificationMessage("Model LOD is enabled",
                            "You have \"Use low-detail models on distant objects (LOD)\" enabled. Having model LOD enabled is known to be a reason to cause " +
                            "random crashes when loading in or rendering modded pairs. Disabling LOD has a very low performance impact. Disable LOD while using Lightless: " +
                            "Go to XIV Menu -> System Configuration -> Graphics Settings and disable the model LOD option.", NotificationType.Warning, TimeSpan.FromSeconds(15)));
                    }
                }

                if (_naggedAboutLod && !_dalamudUtil.IsLodEnabled)
                {
                    _naggedAboutLod = false;
                }

                try
                {
                    await LoadBootstrapPairsAsync(hub, token).ConfigureAwait(false);
                    if (!TryPublishReadySession(transport, connectionDto, token))
                        return;

                    OnConnected?.Invoke();
                    Mediator.Publish(new ConnectedMessage(connectionDto));
                }
                finally
                {
                    _inboundDispatchEnabled.Set();
                }
            }
            catch (OperationCanceledException)
            {
                Logger.LogWarning("Connection attempt cancelled");
                return;
            }
            catch (HttpRequestException ex)
            {
                Logger.LogWarning(ex, "HttpRequestException on Connection");

                var failure = AuthFailureClassifier.FromException(ex, AuthFailureMessage);
                RecordFailure(failure.Status, failure.Reason ?? DefaultFailureReason(failure.Kind, ex.Message));

                if (failure.IsTerminal)
                {
                    await StopConnectionCoreAsync(ServerState.Forbidden).ConfigureAwait(false);
                    return;
                }
                if (failure.ShouldInvalidateOAuthSession)
                {
                    if (_serverManager.CurrentServer.UseOAuth2)
                    {
                        _serverManager.InvalidateOAuthSession(_serverManager.CurrentServer);
                    }
                    await StopConnectionCoreAsync(ServerState.Unauthorized).ConfigureAwait(false);
                    return;
                }

                ServerState = ServerState.Reconnecting;
                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(new Random().Next(5, 20)), token).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                Logger.LogWarning(ex, "InvalidOperationException on connection");
                await StopConnectionCoreAsync(ServerState.Disconnected).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Exception on Connection");

                Logger.LogInformation("Failed to establish connection, retrying");
                await Task.Delay(TimeSpan.FromSeconds(new Random().Next(5, 20)), token).ConfigureAwait(false);
            }
        }
    }

    private bool _naggedAboutLod = false;

    public Task CyclePauseAsync(Pair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);
        return CyclePauseAsync(pair.UniqueIdent);
    }

    public async Task CyclePauseAsync(PairUniqueIdentifier ident)
    {
        try
        {
            var pair = _pairManager.GetPairByUID(ident.UserId);
            if (pair is null)
            {
                Logger.LogWarning("CyclePauseAsync: pair {uid} not found", ident.UserId);
                return;
            }

            var targetPermissions = pair.UserPair.OwnPermissions;
            targetPermissions.SetPaused(paused: true);

            if (!await TryUserSetPairPermissionsAsync(new UserPermissionsDto(pair.UserData, targetPermissions)).ConfigureAwait(false))
            {
                Logger.LogWarning("CyclePauseAsync failed to send pause request for {uid}", ident.UserId);
                return;
            }

            pair = _pairManager.GetPairByUID(ident.UserId) ?? pair;
            targetPermissions = pair.UserPair.OwnPermissions;
            targetPermissions.SetPaused(paused: false);
            if (!await TryUserSetPairPermissionsAsync(new UserPermissionsDto(pair.UserData, targetPermissions)).ConfigureAwait(false))
            {
                Logger.LogWarning("CyclePauseAsync failed to send unpause request for {uid}", ident.UserId);
                return;
            }

            Logger.LogDebug("CyclePauseAsync completed pause cycle for {uid}", ident.UserId);
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("CyclePauseAsync cancelled for {uid}", ident.UserId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "CyclePauseAsync failed for {uid}", ident.UserId);
        }
    }

    public async Task PauseAsync(UserData userData)
    {
        await SetPausedStateAsync(userData, paused: true).ConfigureAwait(false);
    }

    public async Task UnpauseAsync(UserData userData)
    {
        await SetPausedStateAsync(userData, paused: false).ConfigureAwait(false);
    }

    private async Task SetPausedStateAsync(UserData userData, bool paused)
    {
        var pair = _pairManager.GetPairByUID(userData.UID);
        if (pair is null)
        {
            Logger.LogWarning("SetPausedStateAsync: pair {uid} not found", userData.UID);
            return;
        }

        var permissions = pair.UserPair.OwnPermissions;
        permissions.SetPaused(paused);
        await UserSetPairPermissions(new UserPermissionsDto(userData, permissions)).ConfigureAwait(false);
    }

    public Task<ConnectionDto> GetConnectionDto()
        => _lightlessHub!.InvokeAsync<ConnectionDto>(nameof(GetConnectionDto));

    public Task ShutdownAsync(
        ServerState state = ServerState.Disconnected,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
        => StopConnectionAsync(state, reason);

    protected override void Dispose(bool disposing)
    {
        _healthCheckTokenSource?.Cancel();
        try
        {
            StopConnectionAsync(ServerState.Disconnected).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Ignoring shutdown error during ApiController dispose");
        }

        base.Dispose(disposing);

        ResetInboundWork();
        _inboundDispatchChannel.Writer.TryComplete();
        foreach (var shard in _inboundShards)
        {
            shard.Channel.Writer.TryComplete();
        }

        _inboundWorkCts.Cancel();
        try
        {
            Task.WhenAll(_inboundWorkerTasks).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // stopping inbound workers
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Inbound worker failed during ApiController dispose");
        }

        _inboundWorkCts.Dispose();
        _inboundDispatchEnabled.Dispose();
        _inboundExecutionLock.Dispose();
        _connectionLifecycleSem.Dispose();
    }

    private async Task ClientHealthCheckAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_lightlessHub is null)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                Logger.LogDebug("Checking Client Health State");

                bool requireReconnect = await RefreshTokenAsync(ct).ConfigureAwait(false);

                if (requireReconnect) break;

                _ = await CheckClientHealth().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal connection shutdown
        }
    }

    private void DalamudUtilOnLogIn()
    {
        var charaName = _dalamudUtil.GetPlayerName();
        var worldId = _dalamudUtil.GetHomeWorldId();
        var auth = _serverManager.CurrentServer.Authentications.Find(f => string.Equals(f.CharacterName, charaName, StringComparison.Ordinal) && f.WorldId == worldId);

        // Auto login to new, unregistered characters so that they get an "add a character" button
        // (instead of a prompt saying "this character has auto login disabled" - which isn't 100% true,
        // because there is no character config at all...)
        if (auth is null || auth.AutoLogin)
        {
            Logger.LogInformation("Logging into {chara}", charaName);
            _ = Task.Run(CreateConnectionsAsync);
        }
        else
        {
            Logger.LogInformation("Not logging into {chara}, auto login disabled", charaName);
            _ = Task.Run(async () => await StopConnectionAsync(ServerState.NoAutoLogon).ConfigureAwait(false));
        }
    }

    private void DalamudUtilOnLogOut()
    {
        _ = StopConnectionAsync(ServerState.Disconnected);
        ServerState = ServerState.Offline;
    }

    // Used for equality checking below, to only reconnect if this record changes
    private sealed record AuthSignature(
        int CurrentServerIndex,
        bool UseOAuth2,
        string CredentialFingerprint,
        string Uid,
        OAuthMisconfigReason MisconfigReason);

    private AuthSignature? _lastSeenAuthSignature;

    private void OnLightlessConfigurationSaved()
    {
        // Save() fires for any config change (pair permissions, server list edits, etc.).
        // Only reconnect when auth-relevant state actually changed.
        var signature = ComputeAuthSignature();
        if (signature == _lastSeenAuthSignature) return;
        _lastSeenAuthSignature = signature;
        _ = CreateConnectionsAsync();
    }

    private AuthSignature ComputeAuthSignature()
    {
        var server = _serverManager.CurrentServer;
        var oauth = _serverManager.GetOAuth2(out _, out var reason);
        var credential = server.UseOAuth2
            ? server.OAuthToken
            : _serverManager.GetSecretKey(out _);
        return new AuthSignature(
            CurrentServerIndex: _serverManager.CurrentServerIndex,
            UseOAuth2: server.UseOAuth2,
            CredentialFingerprint: ComputeCredentialFingerprint(credential),
            Uid: oauth?.UID ?? string.Empty,
            MisconfigReason: reason);
    }

    private static string ComputeCredentialFingerprint(string? credential)
        => string.IsNullOrEmpty(credential)
            ? string.Empty
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)));

    private void InitializeApiHooks(TransportHandle transport)
    {
        if (_lightlessHub == null) return;

        var callbackScope = transport.BeginCallbackScope();
        Logger.LogDebug("Initializing data");
        OnDownloadReady((guid) => _ = Client_DownloadReady(guid));
        OnReceiveServerMessage((sev, msg) => _ = Client_ReceiveServerMessage(sev, msg));
        OnReceiveBroadcastPairRequest(dto => _ = Client_ReceiveBroadcastPairRequest(dto));
        OnUpdateSystemInfo((dto) => _ = Client_UpdateSystemInfo(dto));

        OnUserSendOffline((dto) => _ = Client_UserSendOffline(dto));
        OnUserAddClientPair((dto) => _ = Client_UserAddClientPair(dto));
        OnTemporarySyncPairChanged((dto) => _ = Client_TemporarySyncPairChanged(transport, callbackScope, dto));
        OnUserReceiveCharacterData((dto) => _ = Client_UserReceiveCharacterData(dto));
        OnPairReceiveVisualSingle((dto) => _ = Client_PairReceiveVisualSingle(dto));
        OnPairReceiveVisualDelta((dto) => _ = Client_PairReceiveVisualDelta(dto));
        OnPairReceiveModDelta((dto) => _ = Client_PairReceiveModDelta(dto));
        OnUserRemoveClientPair(dto => _ = Client_UserRemoveClientPair(dto));
        OnUserSendOnline(dto => _ = Client_UserSendOnline(dto));
        OnUserUpdateDecoration(dto => _ = Client_UserUpdateDecoration(dto));
        OnUserUpdateOtherPairPermissions(dto => _ = Client_UserUpdateOtherPairPermissions(dto));
        OnUserUpdateSelfPairPermissions(dto => _ = Client_UserUpdateSelfPairPermissions(dto));
        OnUserReceiveUploadStatus(dto => _ = Client_UserReceiveUploadStatus(dto));
        OnUserUpdateProfile(dto => _ = Client_UserUpdateProfile(dto));
        OnUserDefaultPermissionUpdate(dto => _ = Client_UserUpdateDefaultPermissions(dto));
        OnUpdateUserIndividualPairStatusDto(dto => _ = Client_UpdateUserIndividualPairStatusDto(dto));

        OnGroupChangePermissions((dto) => _ = Client_GroupChangePermissions(dto));
        OnGroupDelete((dto) => _ = Client_GroupDelete(dto));
        OnGroupPairChangeUserInfo((dto) => _ = Client_GroupPairChangeUserInfo(dto));
        OnGroupPairJoined((dto) => _ = Client_GroupPairJoined(dto));
        OnGroupPairLeft((dto) => _ = Client_GroupPairLeft(dto));
        OnGroupSendFullInfo((dto) => _ = Client_GroupSendFullInfo(dto));
        OnGroupSendInfo((dto) => _ = Client_GroupSendInfo(dto));
        OnGroupUpdateProfile((dto) => _ = Client_GroupSendProfile(dto));
        OnGroupChangeUserPairPermissions((dto) => _ = Client_GroupChangeUserPairPermissions(dto));
        if (!_initialized)
        {
            _lightlessHub.On(nameof(Client_ChatReceive), (Func<ChatMessageDto, Task>)Client_ChatReceive);
        }

        OnGposeLobbyJoin((dto) => _ = Client_GposeLobbyJoin(dto));
        OnGposeLobbyLeave((dto) => _ = Client_GposeLobbyLeave(dto));
        OnGposeLobbyPushCharacterData((dto) => _ = Client_GposeLobbyPushCharacterData(dto));
        OnGposeLobbyPushPoseData((dto, data) => _ = Client_GposeLobbyPushPoseData(dto, data));
        OnGposeLobbyPushWorldData((dto, data) => _ = Client_GposeLobbyPushWorldData(dto, data));
        OnReceiveLocation((dto, time) => _ = Client_SendLocationToClient(dto, time));
        OnApplyMoodles(((user, data) => Client_ApplyMoodles(user, data)));

        _healthCheckTokenSource?.Cancel();
        _healthCheckTokenSource?.Dispose();
        _healthCheckTokenSource = new CancellationTokenSource();
        _ = ClientHealthCheckAsync(_healthCheckTokenSource.Token);

        _initialized = true;
    }

    private readonly HashSet<Action<ChatMessageDto>> _chatHandlers = new();

    public void RegisterChatMessageHandler(Action<ChatMessageDto> handler)
    {
        if (_chatHandlers.Add(handler))
        {
            ChatMessageReceived += handler;
        }
    }

    public void UnregisterChatMessageHandler(Action<ChatMessageDto> handler)
    {
        if (_chatHandlers.Remove(handler))
        {
            ChatMessageReceived -= handler;
        }
    }

    private async Task LoadBootstrapPairsAsync(
        HubConnection hub,
        CancellationToken cancellationToken)
    {
        await _pairManager.WaitForPendingRuntimeCleanupAsync(cancellationToken).ConfigureAwait(false);
        _pairManager.BeginBootstrapOnlineBuffering();
        try
        {
            var censusData = BuildOnlinePairsCensusData();
            var groupsTask = hub.InvokeCoreAsync<List<GroupFullInfoDto>>(
                nameof(GroupsGetAll), [], cancellationToken);
            var pairedClientsTask = hub.InvokeCoreAsync<List<UserFullPairDto>>(
                nameof(UserGetPairedClients), [], cancellationToken);
            var onlinePairsTask = hub.InvokeCoreAsync<List<OnlineUserIdentDto>>(
                nameof(UserGetOnlinePairs), [censusData], cancellationToken);

            await Task.WhenAll(groupsTask, pairedClientsTask, onlinePairsTask).ConfigureAwait(false);

            var groups = await groupsTask.ConfigureAwait(false);
            var pairedClients = await pairedClientsTask.ConfigureAwait(false);
            var onlinePairs = await onlinePairsTask.ConfigureAwait(false);

            Logger.LogDebug(
                "Loaded bootstrap snapshot: {groupCount} groups, {pairCount} paired clients, {onlinePairCount} online pairs",
                groups.Count,
                pairedClients.Count,
                onlinePairs.Count);

            cancellationToken.ThrowIfCancellationRequested();
            _pairManager.ApplyBootstrapSnapshot(groups, pairedClients, onlinePairs);
        }
        finally
        {
            _pairManager.EndBootstrapOnlineBuffering();
        }
    }

    internal void RequestPairInboundFullReseed(string reason)
    {
        Interlocked.Exchange(ref _pairReseedRequested, 1);
        if (Interlocked.CompareExchange(ref _pairReseedRunning, 1, 0) == 0)
        {
            _ = ProcessPairInboundFullReseedRequestsAsync(reason);
        }
    }

    private async Task ProcessPairInboundFullReseedRequestsAsync(string reason)
    {
        try
        {
            while (Interlocked.Exchange(ref _pairReseedRequested, 0) != 0)
            {
                if (!IsConnected)
                {
                    continue;
                }

                Logger.LogDebug("Requesting fresh pair state after {reason}", reason);
                // querying online pairs also announces this client, prompting peers to resend full state
                await UserGetOnlinePairs(BuildOnlinePairsCensusData()).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed requesting fresh pair state after {reason}", reason);
        }
        finally
        {
            Interlocked.Exchange(ref _pairReseedRunning, 0);
            if (Volatile.Read(ref _pairReseedRequested) != 0)
            {
                RequestPairInboundFullReseed(reason);
            }
        }
    }

    private CensusDataDto? BuildOnlinePairsCensusData()
    {
        if (!_serverManager.SendCensusData || _lastCensus == null)
        {
            return null;
        }

        var world = _dalamudUtil.GetWorldId();
        var dto = new CensusDataDto((ushort)world, _lastCensus.RaceId, _lastCensus.TribeId, _lastCensus.Gender);
        Logger.LogDebug("Attaching Census Data: {data}", dto);
        return dto;
    }

    private void LightlessHubOnClosed(TransportHandle transport, Exception? arg)
    {
        if (!EndConnectionSession(transport))
            return;

        _healthCheckTokenSource?.Cancel();
        ResetInboundWork();

        var failure = AuthFailureClassifier.FromException(arg);

        if (failure.IsTerminal)
        {
            Logger.LogWarning(arg, "Connection closed: Forbidden");
            RecordFailure(failure.Status, failure.Reason ?? DefaultFailureReason(failure.Kind, null));
            Mediator.Publish(new DisconnectedMessage());
            ServerState = ServerState.Forbidden;
            return;
        }

        if (failure.ShouldInvalidateOAuthSession)
        {
            Logger.LogWarning(arg, "Connection closed: Unauthorized");
            RecordFailure(failure.Status, "Reconnect rejected: Unauthorized");
            Mediator.Publish(new DisconnectedMessage());
            ServerState = ServerState.Unauthorized;
            if (_serverManager.CurrentServer.UseOAuth2)
            {
                _serverManager.InvalidateOAuthSession(_serverManager.CurrentServer);
            }
            return;
        }

        Mediator.Publish(new DisconnectedMessage());
        ServerState = ServerState.Offline;
        if (arg != null)
        {
            Logger.LogWarning(arg, "Connection closed");
        }
        else
        {
            Logger.LogInformation("Connection closed");
        }
    }

    private Task LightlessHubOnReconnectedAsync(TransportHandle transport)
        => RunConnectionOperationAsync(
            cancellationToken => RestoreReconnectedTransportAsync(transport, cancellationToken),
            origin: transport);

    private async Task RestoreReconnectedTransportAsync(
        TransportHandle transport,
        CancellationToken cancellationToken)
    {
        var hub = transport.Hub;
        ServerState = ServerState.Reconnecting;
        BeginInboundBootstrap();
        try
        {
            InitializeApiHooks(transport);
            var connectionDto = await hub
                .InvokeCoreAsync<ConnectionDto>(nameof(GetConnectionDto), [], cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (connectionDto.ServerVersion != ILightlessHub.ApiVersion)
            {
                await StopConnectionCoreAsync(ServerState.VersionMisMatch).ConfigureAwait(false);
                return;
            }
            ClearFailureRecord();
            await LoadBootstrapPairsAsync(hub, cancellationToken).ConfigureAwait(false);
            if (!TryPublishReadySession(transport, connectionDto, cancellationToken))
                return;

            OnConnected?.Invoke();
            Mediator.Publish(new ConnectedMessage(connectionDto));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogDebug("Reconnected API bootstrap was superseded");
        }
        catch (Exception ex)
        {
            // Keep retrying connections. With the way our deploys work, the server can be
            // unstable through the deployment, until it finishes.
            Logger.LogWarning(ex, "Failure to obtain data after reconnection; restarting connection");
            _ = CreateConnectionsAsync();
        }
        finally
        {
            _inboundDispatchEnabled.Set();
        }
    }

    private void LightlessHubOnReconnecting(TransportHandle transport, Exception? arg)
    {
        if (!EndConnectionSession(transport))
            return;

        _doNotNotifyOnNextInfo = true;
        _healthCheckTokenSource?.Cancel();
        BeginInboundBootstrap();
        ServerState = ServerState.Reconnecting;
        Logger.LogWarning(arg, "Connection closed... Reconnecting");
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Warning,
            $"Connection interrupted, reconnecting to {_serverManager.CurrentServer.ServerName}")));

    }

    private async Task<bool> RefreshTokenAsync(CancellationToken ct)
    {
        bool requireReconnect = false;
        try
        {
            var token = await _tokenProvider.GetOrUpdateToken(ct).ConfigureAwait(false);
            if (!string.Equals(token, _lastUsedToken, StringComparison.Ordinal))
            {
                Logger.LogDebug("Reconnecting due to updated token");

                _doNotNotifyOnNextInfo = true;
                await CreateConnectionsAsync().ConfigureAwait(false);
                requireReconnect = true;
            }
        }
        catch (LightlessAuthFailureException ex)
        {
            AuthFailureMessage = ex.Reason;
            await StopConnectionAsync(ServerState.Unauthorized).ConfigureAwait(false);
            requireReconnect = true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not refresh token, forcing reconnect");
            _doNotNotifyOnNextInfo = true;
            await CreateConnectionsAsync().ConfigureAwait(false);
            requireReconnect = true;
        }

        return requireReconnect;
    }

    private Task StopConnectionAsync(
        ServerState state,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
        => RunConnectionOperationAsync(
            _ => StopConnectionCoreAsync(state, reason),
            retiredReason: reason);

    private async Task StopConnectionCoreAsync(
        ServerState state,
        ConnectionDisconnectReason reason = ConnectionDisconnectReason.SessionEnded)
    {
        TransportHandle? transport;
        lock (_connectionLock)
        {
            transport = _transport;
            _transport = null;
            transport?.DetachHandlers();
        }

        if (transport is not null)
            await DisposeTransportAsync(transport, reason).ConfigureAwait(false);

        ServerState = state;
    }

    private async Task DisposeTransportAsync(
        TransportHandle transport,
        ConnectionDisconnectReason reason)
    {
        transport.DetachHandlers();
        ServerState = ServerState.Disconnecting;
        Logger.LogInformation("Stopping existing connection");
        await _hubFactory.DisposeAsync(transport.Hub).ConfigureAwait(false);

        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(ApiController), Services.Events.EventSeverity.Informational,
            $"Stopping existing connection to {_serverManager.CurrentServer.ServerName}")));

        _initialized = false;
        if (_healthCheckTokenSource != null)
        {
            await _healthCheckTokenSource.CancelAsync().ConfigureAwait(false);
        }
        ResetInboundWork();
        Mediator.Publish(new DisconnectedMessage(reason));
        _connectionDto = null;
        _zoneChatChannels = Array.Empty<ZoneChatChannelInfoDto>();
        _groupChatChannels = Array.Empty<GroupChatChannelInfoDto>();
        ServerState = ServerState.Disconnected;
    }

    private bool TryOwnTransport(
        CancellationToken cancellationToken,
        TransportHandle transport)
    {
        lock (_connectionLock)
        {
            if (cancellationToken.IsCancellationRequested)
                return false;

            _transport = transport;
            return true;
        }
    }

    private bool IsCurrentCallbackScope(TransportHandle transport, object callbackScope)
    {
        lock (_connectionLock)
            return ReferenceEquals(transport, _transport)
                && transport.OwnsCallbackScope(callbackScope);
    }

    private bool TryPublishReadySession(
        TransportHandle transport,
        ConnectionDto connectionDto,
        CancellationToken cancellationToken)
    {
        ApiConnectionSession session;
        lock (_connectionLock)
        {
            if (cancellationToken.IsCancellationRequested
                || !ReferenceEquals(transport, _transport)
                || transport.Hub.State != HubConnectionState.Connected
                || !ServiceUrisEqual(transport.ServiceUri, _serverManager.CurrentApiUrl))
            {
                return false;
            }

            session = new ApiConnectionSession(
                transport.Hub,
                transport.ServiceUri,
                connectionDto);
            _connectionSession = session;
            _connectionDto = connectionDto;
            ServerState = ServerState.Connected;
            PublishConnectionSessionLocked(session);
        }

        return true;
    }

    private bool EndConnectionSession(TransportHandle origin)
    {
        ApiConnectionSession? endedSession;
        _inboundExecutionLock.EnterWriteLock();
        try
        {
            lock (_connectionLock)
            {
                if (!ReferenceEquals(origin, _transport))
                    return false;

                origin.InvalidateCallbacks();
                endedSession = _connectionSession;
                endedSession?.End();
                _connectionSession = null;
                _activeConnectionOperationCts?.Cancel();
                _activeConnectionOperationCts = null;
                if (endedSession is not null)
                    PublishConnectionSessionLocked(null);
            }

            if (endedSession is not null)
                _pairManager.ClearTemporaryPairs(TemporarySyncChangeReason.SessionEnded);
            return true;
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
        }
    }

    // We use the same lock for session changes and these subscriptions, so downstream
    // subscribers don't need to worry about event ordering shenanigans.
    private void PublishConnectionSessionLocked(ApiConnectionSession? session)
    {
        foreach (var subscriber in _connectionSessionSubscribers)
        {
            try
            {
                subscriber(session);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "API session subscriber failed");
            }
        }
    }

    private static bool ServiceUrisEqual(string? left, string? right)
        => !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(
                left.Trim().TrimEnd('/'),
                right.Trim().TrimEnd('/'),
                StringComparison.OrdinalIgnoreCase);

    private long NextInboundMessageSequence()
        => Interlocked.Increment(ref _inboundMessageSequence);

    private void DispatchPairInboundWork(string userUid, string description, Action action)
    {
        DispatchPairInboundWork(userUid, description, _ => action());
    }

    private void DispatchPairSyncDataWork(string userUid, string description, Action action)
        => DispatchPairInboundWork(userUid, description, action);

    private void DispatchPairInboundWork(string userUid, string description, Action<long> action)
    {
        var sequence = NextInboundMessageSequence();
        ExecuteSafely(() => QueueInboundDispatchWork(sequence, InboundRouteKind.PairShard, userUid, description, () => action(sequence)));
    }

    private void DispatchGroupInboundWork(string groupId, string description, Action action)
    {
        DispatchGroupInboundWork(groupId, description, _ => action());
    }

    private void DispatchGroupInboundWork(string groupId, string description, Action<long> action)
    {
        var sequence = NextInboundMessageSequence();
        ExecuteSafely(() => QueueInboundDispatchWork(sequence, InboundRouteKind.GroupShard, groupId, description, () => action(sequence)));
    }

    private void QueueInboundDispatchWork(long sequence, InboundRouteKind routeKind, string? shardKey, string description, Action action)
    {
        if (_inboundWorkCts.IsCancellationRequested)
        {
            return;
        }

        var generation = Volatile.Read(ref _inboundQueueGeneration);
        if (!_inboundDispatchChannel.Writer.TryWrite(new InboundDispatchItem(generation, sequence, routeKind, shardKey, description, action)))
        {
            Logger.LogWarning("Failed to queue inbound work {description} with sequence {sequence}", description, sequence);
        }
    }

    private void QueueShardedInboundWork(ShardedInboundWorkItem workItem)
    {
        if (_inboundWorkCts.IsCancellationRequested)
        {
            return;
        }

        if (workItem.Generation != Volatile.Read(ref _inboundQueueGeneration))
        {
            return;
        }

        var shard = GetInboundShards(workItem.RouteKind)[GetInboundShardIndex(workItem.ShardKey, workItem.RouteKind)];
        if (!shard.Channel.Writer.TryWrite(workItem))
        {
            Logger.LogWarning("Failed to queue inbound {route} work {description} for {key}", GetInboundRouteName(workItem.RouteKind), workItem.Description, workItem.ShardKey);
        }
    }

    private async Task ProcessInboundDispatchAsync(CancellationToken token)
    {
        try
        {
            while (await _inboundDispatchChannel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (_inboundDispatchChannel.Reader.TryRead(out var workItem))
                {
                    List<InboundDispatchItem>? readyWorkItems = null;
                    lock (_inboundDispatchLock)
                    {
                        if (workItem.Generation != _inboundQueueGeneration
                            || workItem.Sequence < _nextInboundSequenceToDispatch)
                        {
                            continue;
                        }

                        _pendingDispatchItems[workItem.Sequence] = workItem;
                        readyWorkItems = DrainReadyInboundDispatchUnsafe();
                    }

                    foreach (var readyWorkItem in readyWorkItems)
                    {
                        DispatchInboundWork(readyWorkItem, token);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopping inbound dispatcher
        }
    }

    private async Task ProcessInboundShardAsync(InboundShard shard, CancellationToken token)
    {
        try
        {
            while (await shard.Channel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                while (shard.Channel.Reader.TryRead(out var workItem))
                    ExecuteShardedInboundWork(workItem);
            }
        }
        catch (OperationCanceledException)
        {
            // stopping pair inbound shard
        }
    }

    private void DispatchInboundWork(InboundDispatchItem workItem, CancellationToken token)
    {
        _inboundDispatchEnabled.Wait(token);

        if (workItem.Generation != Volatile.Read(ref _inboundQueueGeneration))
        {
            return;
        }

        QueueShardedInboundWork(new ShardedInboundWorkItem(workItem.Generation, workItem.RouteKind, workItem.ShardKey!, workItem.Description, workItem.Action));
    }

    private void ExecuteShardedInboundWork(ShardedInboundWorkItem workItem)
    {
        if (workItem.Generation != Volatile.Read(ref _inboundQueueGeneration))
        {
            return;
        }

        _inboundExecutionLock.EnterReadLock();
        try
        {
            if (workItem.Generation != Volatile.Read(ref _inboundQueueGeneration))
            {
                return;
            }

            workItem.Action();
        }
        catch (Exception ex)
        {
            Logger.LogCritical(ex,
                "Error processing inbound {route} work {description} for {key}",
                GetInboundRouteName(workItem.RouteKind),
                workItem.Description,
                workItem.ShardKey);
        }
        finally
        {
            _inboundExecutionLock.ExitReadLock();
        }
    }

    private List<InboundDispatchItem> DrainReadyInboundDispatchUnsafe()
    {
        List<InboundDispatchItem> readyWorkItems = [];
        while (_pendingDispatchItems.Remove(_nextInboundSequenceToDispatch, out var workItem))
        {
            readyWorkItems.Add(workItem);
            _nextInboundSequenceToDispatch++;
        }

        return readyWorkItems;
    }

    private void BeginInboundBootstrap()
    {
        _inboundDispatchEnabled.Reset();
        ResetInboundWork(resumeDispatch: false);
    }

    private void ResetInboundWork(bool resumeDispatch = true)
    {
        _inboundExecutionLock.EnterWriteLock();
        try
        {
            Interlocked.Increment(ref _inboundQueueGeneration);
            _groupDeleteSequenceByGid.Clear();

            lock (_inboundDispatchLock)
            {
                _pendingDispatchItems.Clear();
                _nextInboundSequenceToDispatch = Interlocked.Read(ref _inboundMessageSequence) + 1;
            }
        }
        finally
        {
            _inboundExecutionLock.ExitWriteLock();
            if (resumeDispatch)
            {
                _inboundDispatchEnabled.Set();
            }
        }
    }

    private void RecordGroupDeleteBarrier(string groupId, long sequence)
    {
        _groupDeleteSequenceByGid.AddOrUpdate(
            groupId,
            sequence,
            (_, currentSequence) => Math.Max(currentSequence, sequence));
    }

    private bool ShouldSkipStaleGroupMembershipWork(string groupId, long sequence)
        => _groupDeleteSequenceByGid.TryGetValue(groupId, out var deleteSequence)
            && deleteSequence > sequence;

    private InboundShard[] GetInboundShards(InboundRouteKind routeKind)
        => routeKind switch
        {
            InboundRouteKind.PairShard => _pairInboundShards,
            InboundRouteKind.GroupShard => _groupInboundShards,
            _ => throw new InvalidOperationException($"Route {routeKind} is not sharded")
        };

    private int GetInboundShardIndex(string shardKey, InboundRouteKind routeKind)
    {
        var hashCode = StringComparer.Ordinal.GetHashCode(shardKey);
        var shardCount = routeKind == InboundRouteKind.PairShard ? _pairInboundShards.Length : _groupInboundShards.Length;
        return (hashCode & int.MaxValue) % shardCount;
    }

    private static string GetInboundRouteName(InboundRouteKind routeKind)
        => routeKind switch
        {
            InboundRouteKind.PairShard => "pair",
            InboundRouteKind.GroupShard => "group",
            _ => "exclusive"
        };
}
#pragma warning restore MA0040
