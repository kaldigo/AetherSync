using System.Collections.Concurrent;
using System.Diagnostics;
using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DalamudObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     handles lifecycle, visibility, queued data, character data for a paired user
/// </summary>
internal sealed class PairHandlerAdapter : DisposableMediatorSubscriberBase, IPairHandlerAdapter
{
    private sealed record CombatData(Guid ApplicationId, CharacterData CharacterData, bool Forced);
    private sealed record ApplyRequest(
        long Version,
        Guid ApplicationBase,
        CharacterData? CharacterData,
        bool ForceApplyCustomization,
        bool SuppressForcedModRedraw,
        string Source);

    private readonly DalamudUtilService _dalamudUtil;
    private readonly ActorObjectService _actorObjectService;
    private readonly FileDownloadManager _downloadManager;
    private readonly FileCacheManager _fileDbManager;
    private readonly BlacklistService _blacklist;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairStateCache _pairStateCache;
    private readonly PairPerformanceMetricsCache _performanceMetricsCache;
    private readonly XivDataAnalyzer _modelAnalyzer;
    private readonly PenumbraTempCollectionJanitor _tempCollectionJanitor;
    private readonly LightlessConfigService _configService;
    private readonly SemaphoreSlim _metricsComputeGate = new(1, 1);
    private readonly SemaphoreSlim _applicationDispatchGate = new(1, 1);
    private readonly PairManager _pairManager;
    private readonly IFramework _framework;
    private CancellationTokenSource? _applicationCancellationTokenSource;
    private Guid _applicationId;
    private Task? _applicationTask;
    private CharacterData? _cachedData = null;
    private CharacterData? _lastAppliedData = null;
    private GameObjectHandler? _charaHandler;
    private readonly Dictionary<ObjectKind, Guid?> _customizeIds = [];
    private readonly Lock _customizeIdsGate = new();
    private CombatData? _dataReceivedInDowntime;
    private CancellationTokenSource? _downloadCancellationTokenSource;
    private bool _forceApplyCustomization = false;
    private CancellationTokenSource? _pendingReapplyCts;
    private bool _forceApplyMods = false;
    private bool _pendingModReapply;
    private bool _lastModApplyDeferred;
    private int _lastMissingCriticalMods;
    private int _lastMissingNonCriticalMods;
    private int _lastMissingForbiddenMods;
    private bool _isVisible;
    private Guid _penumbraCollection;
    private readonly Lock _collectionGate = new();
    private Task<Guid>? _penumbraCollectionTask;
    private bool _redrawOnNextApplication = false;
    private volatile bool _stateInvalidated;
    private readonly Lock _initializationGate = new();
    private readonly Lock _applyRequestGate = new();
    private readonly Lock _downloadGate = new();
    private readonly Lock _pendingReapplyGate = new();
    private readonly Lock _pauseLock = new();
    private Task _pauseTransitionTask = Task.CompletedTask;
    private bool _hardPauseRequested;
    private bool _wasRevertedOnPause;
    private DateTime? _lastDataReceivedAt;
    private DateTime? _lastApplyAttemptAt;
    private DateTime? _lastSuccessfulApplyAt;
    private string? _lastFailureReason;
    private IReadOnlyList<string> _lastBlockingConditions = Array.Empty<string>();
    private Task _pendingReapplyTask = Task.CompletedTask;
    private Task _applyRequestTask = Task.CompletedTask;
    private readonly Lock _ownedRetryGate = new();
    private readonly Dictionary<ObjectKind, HashSet<PlayerChanges>> _pendingOwnedChanges = new();
    private CancellationTokenSource? _ownedRetryCts;
    private Task _ownedRetryTask = Task.CompletedTask;
    private readonly Lock _moodlesSnapshotGate = new();
    private bool _moodlesSnapshotCaptured;
    private string _moodlesOriginalSnapshot = string.Empty;
    private string? _moodlesLastAppliedSnapshot;
    private CancellationTokenSource? _applyRequestCts;
    private ApplyRequest? _pendingApplyRequest;
    private long _applyRequestVersion;


    private static readonly TimeSpan OwnedRetryInitialDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OwnedRetryMaxDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan OwnedRetryStaleDataGrace = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, byte> _blockedPapHashes = new(StringComparer.OrdinalIgnoreCase);
    private AnimationValidationMode _lastAnimMode = (AnimationValidationMode)(-1);
    private bool _lastAllowOneBasedShift;
    private bool _lastAllowNeighborTolerance;
    private readonly ConcurrentDictionary<string, byte> _dumpedRemoteSkeletonForHash = new(StringComparer.OrdinalIgnoreCase);

    private DateTime _nextActorLookupUtc = DateTime.MinValue;
    private static readonly TimeSpan ActorLookupInterval = TimeSpan.FromSeconds(1);
    private static readonly SemaphoreSlim ActorInitializationLimiter = new(1, 1);
    private static readonly SemaphoreSlim _papParseLimiter = new(1, 1);
    private const int FullyLoadedTimeoutMsPlayer = 30000;
    private const int FullyLoadedTimeoutMsOther = 5000;
    private string? _activeDownloadHash;
    private int _downloadSequence;
    private int _activeDownloadSequence;
    private string? _lastDownloadCancelReason;
    private DateTime? _lastDownloadCancelAt;
    private string? _lastVisibilityLossReason;
    private DateTime? _lastVisibilityLossAt;
    private readonly Lock _actorInitializationGate = new();
    private readonly Lock _addressTrackingGate = new();
    private readonly Lock _readyMessageSubscriptionGate = new();
    private ActorObjectService.ActorDescriptor? _pendingActorDescriptor;
    private bool _actorInitializationInProgress;
    private bool _frameworkUpdateSubscribed;
    private bool _addressTrackingSubscribed;
    private bool _readyMessageSubscriptionsRegistered;
    private bool _pendingLastKnownAdopt;
    private nint _lastKnownAddress = nint.Zero;
    private nint _currentTrackedAddress = nint.Zero;
    private ushort _lastKnownObjectIndex = ushort.MaxValue;
    private string? _lastKnownName;
    public string Ident { get; }
    public bool Initialized { get; private set; }
    public bool ScheduledForDeletion { get; set; }

    public bool IsVisible
    {
        get => _isVisible;
        private set
        {
            if (_isVisible == value) return;

            _isVisible = value;

            if (!_isVisible)
            {
                DisableSync();
            }

            var user = GetPrimaryUserData();
            Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandlerAdapter),
                EventSeverity.Informational, "User Visibility Changed, now: " + (_isVisible ? "Is Visible" : "Is not Visible"))));
            Mediator.Publish(new RefreshUiMessage());
            Mediator.Publish(new VisibilityChange());
        }
    }

    public long LastAppliedDataBytes { get; private set; }
    public long LastAppliedDataTris { get; set; } = -1;
    public long LastAppliedApproximateEffectiveTris { get; set; } = -1;
    public long LastAppliedApproximateVRAMBytes { get; set; } = -1;
    public long LastAppliedApproximateEffectiveVRAMBytes { get; set; } = -1;
    public CharacterData? LastReceivedCharacterData { get; private set; }
    public bool PendingModReapply => _pendingModReapply;
    public bool ModApplyDeferred => _lastModApplyDeferred;
    public int MissingCriticalMods => _lastMissingCriticalMods;
    public int MissingNonCriticalMods => _lastMissingNonCriticalMods;
    public int MissingForbiddenMods => _lastMissingForbiddenMods;
    public DateTime? LastDataReceivedAt => _lastDataReceivedAt;
    public DateTime? LastApplyAttemptAt => _lastApplyAttemptAt;
    public DateTime? LastSuccessfulApplyAt => _lastSuccessfulApplyAt;
    public string? LastDownloadCancelReason => _lastDownloadCancelReason;
    public DateTime? LastDownloadCancelAt => _lastDownloadCancelAt;
    public string? LastVisibilityLossReason => _lastVisibilityLossReason;
    public DateTime? LastVisibilityLossAt => _lastVisibilityLossAt;
    public string? LastFailureReason => _lastFailureReason;
    public IReadOnlyList<string> LastBlockingConditions => _lastBlockingConditions;
    public bool IsApplying => _applicationTask is { IsCompleted: false };
    public bool IsDownloading => _downloadManager.IsDownloadingFor(_charaHandler);
    public int PendingDownloadCount => _downloadManager.GetPendingDownloadCount(_charaHandler);
    public int ForbiddenDownloadCount => _downloadManager.ForbiddenTransfers.Count;

    public PairHandlerAdapter(
        ILogger<PairHandlerAdapter> logger,
        LightlessMediator mediator,
        PairManager pairManager,
        string ident,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager,
        FileDownloadManager transferManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtil,
        IFramework framework,
        ActorObjectService actorObjectService,
        IHostApplicationLifetime lifetime,
        FileCacheManager fileDbManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        PairProcessingLimiter pairProcessingLimiter,
        ServerConfigurationManager serverConfigManager,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        PairStateCache pairStateCache,
        PairPerformanceMetricsCache performanceMetricsCache,
        PenumbraTempCollectionJanitor tempCollectionJanitor,
        XivDataAnalyzer modelAnalyzer,
        LightlessConfigService configService,
        BlacklistService blacklist) : base(logger, mediator)
    {
        _pairManager = pairManager;
        Ident = ident;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil = dalamudUtil;
        _framework = framework;
        _actorObjectService = actorObjectService;
        _lifetime = lifetime;
        _fileDbManager = fileDbManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerPerformanceService = playerPerformanceService;
        _pairProcessingLimiter = pairProcessingLimiter;
        _serverConfigManager = serverConfigManager;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _pairStateCache = pairStateCache;
        _performanceMetricsCache = performanceMetricsCache;
        _tempCollectionJanitor = tempCollectionJanitor;
        _modelAnalyzer = modelAnalyzer;
        _configService = configService;
        _blacklist = blacklist;

        _ = EnsurePenumbraCollectionAsync();
    }

    public void Initialize()
    {
        EnsureInitialized();
    }

    private void EnsureInitialized()
    {
        if (Initialized)
        {
            return;
        }

        lock (_initializationGate)
        {
            if (Initialized)
            {
                return;
            }

            if (LastAppliedDataBytes < 0 || LastAppliedDataTris < 0 || LastAppliedApproximateEffectiveTris < 0
                || LastAppliedApproximateVRAMBytes < 0 || LastAppliedApproximateEffectiveVRAMBytes < 0)
            {
                _forceApplyMods = true;
            }

            var useFrameworkUpdate = !_actorObjectService.HooksActive;
            if (useFrameworkUpdate)
            {
                Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => FrameworkUpdate());
                _frameworkUpdateSubscribed = true;
            }
            Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ =>
            {
                HandleVisibilityLoss(logChange: false, cancellationReason: "zone switch start");
            });
            Mediator.Subscribe<PenumbraInitializedMessage>(this, __ =>
            {
                _ = EnsurePenumbraCollectionAsync();
                if (!IsVisible && _charaHandler is not null)
                {
                    PlayerName = string.Empty;
                    _charaHandler.Dispose();
                    _charaHandler = null;
                }
                EnableSync();
            });
            Mediator.Subscribe<ClassJobChangedMessage>(this, msg =>
            {
                if (msg.GameObjectHandler == _charaHandler)
                {
                    _redrawOnNextApplication = true;
                }
            });
            Mediator.Subscribe<CombatEndMessage>(this, _ => EnableSync());
            Mediator.Subscribe<CombatStartMessage>(this, _ => DisableSync());
            Mediator.Subscribe<PerformanceEndMessage>(this, _ => EnableSync());
            Mediator.Subscribe<PerformanceStartMessage>(this, _ => DisableSync());
            Mediator.Subscribe<InstanceOrDutyStartMessage>(this, _ => DisableSync());
            Mediator.Subscribe<InstanceOrDutyEndMessage>(this, _ => EnableSync());
            Mediator.Subscribe<CutsceneStartMessage>(this, _ => DisableSync());
            Mediator.Subscribe<CutsceneEndMessage>(this, _ => EnableSync());
            Mediator.Subscribe<GposeStartMessage>(this, _ => DisableSync());
            Mediator.Subscribe<GposeEndMessage>(this, _ => EnableSync());
            SubscribeAddressTracking();
            Mediator.Subscribe<ActorAddressUntrackedMessage>(this, msg => HandleActorAddressUntracked(msg));
            Mediator.Subscribe<OwnedObjectTrackedMessage>(this, msg => HandleOwnedObjectTracked(msg));
            Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ =>
            {
                ValidateVisibleAddress();
                TryAdoptLastKnownAddress();
                TryResolveActorOnDemand();
                TryApplyPendingReapplyNow();
            });
            Mediator.Subscribe<DownloadFinishedMessage>(this, msg =>
            {
                if (_charaHandler is null || !ReferenceEquals(msg.DownloadId, _charaHandler))
                {
                    return;
                }

                TryApplyQueuedData();
            });

            Initialized = true;
        }

    }

    private void ValidateVisibleAddress()
    {
        if (!_actorObjectService.HooksActive || !IsVisible)
            return;

        if (_charaHandler is null)
            return;

        var address = _charaHandler.Address;
        if (address == nint.Zero)
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "address lost");
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(address, out var tracked)
            || tracked.ObjectKind != DalamudObjectKind.Player)
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "not tracked");
            return;
        }

        var resolvedHash = tracked.HashedContentId;
        if (!string.IsNullOrEmpty(resolvedHash)
            && !string.Equals(resolvedHash, Ident, StringComparison.Ordinal))
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "hash mismatch");
        }
    }

    private IReadOnlyList<PairConnection> GetCurrentPairs()
    {
        return _pairManager.GetPairsByIdent(Ident);
    }
    private string GetBlacklistKey()
    {
        var user = GetPrimaryUserDataSafe();
        return !string.IsNullOrWhiteSpace(user.UID) ? user.UID : Ident;
    }
    private bool IsBlacklistedNow()
    {
        var key = GetBlacklistKey();
        return _blacklist.IsBlacklisted(key) || _blacklist.IsBlacklisted(Ident);
    }

    private bool BlockIfBlacklisted(string where, Guid? appBase = null)
    {
        if (!IsBlacklistedNow())
            return false;

        var key = GetBlacklistKey();

        if (appBase.HasValue)
            Logger.LogInformation("[BASE-{appBase}] {handler}: Blocked ({where}) - UID is blacklisted: {uid}", appBase.Value, GetLogIdentifier(), where, key);
        else
            Logger.LogInformation("{handler}: Blocked ({where}) - UID is blacklisted: {uid}", GetLogIdentifier(), where, key);

        // Stop any in-flight work and prevent retries from spinning.
        DisableSync();
        LogDownloadCancellation($"blacklist ({where})", appBase);
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;

        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;

        _pendingModReapply = false;
        _dataReceivedInDowntime = null;

        RecordFailure("User is blacklisted", "Blacklisted");
        SetUploading(false);

        return true;
    }

    private PairConnection? GetPrimaryPair()
    {
        var pairs = GetCurrentPairs();
        var direct = pairs.FirstOrDefault(p => p.IsDirectlyPaired);
        if (direct is not null)
        {
            return direct;
        }

        var online = pairs.FirstOrDefault(p => p.IsOnline);
        if (online is not null)
        {
            return online;
        }

        return pairs.FirstOrDefault();
    }

    private UserData GetPrimaryUserData()
    {
        return GetPrimaryPair()?.User ?? new UserData(Ident);
    }

    private string GetPrimaryAliasOrUid()
    {
        var pair = GetPrimaryPair();
        if (pair?.User is null)
        {
            return Ident;
        }

        return string.IsNullOrEmpty(pair.User.AliasOrUID) ? Ident : pair.User.AliasOrUID;
    }

    private string GetPrimaryAliasOrUidSafe()
    {
        try
        {
            return GetPrimaryAliasOrUid();
        }
        catch
        {
            return Ident;
        }
    }

    private UserData GetPrimaryUserDataSafe()
    {
        try
        {
            return GetPrimaryUserData();
        }
        catch
        {
            return new UserData(Ident);
        }
    }

    private string GetLogIdentifier()
    {
        var alias = GetPrimaryAliasOrUidSafe();
        return string.Equals(alias, Ident, StringComparison.Ordinal) ? alias : $"{alias} ({Ident})";
    }

    private void LogDownloadCancellation(string reason, Guid? applicationBase = null)
    {
        if (_downloadCancellationTokenSource is null)
        {
            return;
        }

        _lastDownloadCancelReason = reason;
        _lastDownloadCancelAt = DateTime.UtcNow;

        var inFlight = _pairDownloadTask is { IsCompleted: false };
        if (inFlight)
        {
            if (applicationBase.HasValue)
            {
                Logger.LogDebug("[BASE-{appBase}] {handler}: Cancelling in-flight download ({reason})",
                    applicationBase.Value, GetLogIdentifier(), reason);
            }
            else
            {
                Logger.LogDebug("{handler}: Cancelling in-flight download ({reason})",
                    GetLogIdentifier(), reason);
            }
        }
        else
        {
            if (applicationBase.HasValue)
            {
                Logger.LogDebug("[BASE-{appBase}] {handler}: Cancelling download token ({reason}, in-flight={inFlight})",
                    applicationBase.Value, GetLogIdentifier(), reason, inFlight);
            }
            else
            {
                Logger.LogDebug("{handler}: Cancelling download token ({reason}, in-flight={inFlight})",
                    GetLogIdentifier(), reason, inFlight);
            }
        }
    }

    private Task<Guid> EnsurePenumbraCollectionAsync()
    {
        if (IsBlacklistedNow())
            return Task.FromResult(Guid.Empty);

        if (_penumbraCollection != Guid.Empty)
        {
            return Task.FromResult(_penumbraCollection);
        }

        lock (_collectionGate)
        {
            if (_penumbraCollection != Guid.Empty)
            {
                return Task.FromResult(_penumbraCollection);
            }

            _penumbraCollectionTask ??= Task.Run(CreatePenumbraCollectionAsync);
            return _penumbraCollectionTask;
        }
    }

    private async Task<Guid> CreatePenumbraCollectionAsync()
    {
        try
        {
            if (!_ipcManager.Penumbra.APIAvailable)
            {
                return Guid.Empty;
            }

            var user = GetPrimaryUserDataSafe();
            var uid = !string.IsNullOrEmpty(user.UID) ? user.UID : Ident;
            var collection = await _ipcManager.Penumbra.CreateTemporaryCollectionAsync(Logger, uid).ConfigureAwait(false);
            if (collection != Guid.Empty)
            {
                _tempCollectionJanitor.Register(collection);
            }

            lock (_collectionGate)
            {
                if (_penumbraCollection == Guid.Empty && collection != Guid.Empty)
                {
                    _penumbraCollection = collection;
                }
            }

            return collection;
        }
        finally
        {
            lock (_collectionGate)
            {
                _penumbraCollectionTask = null;
            }
        }
    }

    private void ResetPenumbraCollection(bool releaseFromPenumbra = true, string? reason = null, bool awaitIpc = true)
    {
        Guid toRelease = Guid.Empty;
        bool hadCollection = false;
        lock (_collectionGate)
        {
            if (_penumbraCollection != Guid.Empty)
            {
                toRelease = _penumbraCollection;
                _penumbraCollection = Guid.Empty;
                hadCollection = true;
            }
        }

        if (hadCollection)
        {
            _tempCollectionJanitor.Unregister(toRelease);
        }

        if (!releaseFromPenumbra || toRelease == Guid.Empty || !_ipcManager.Penumbra.APIAvailable)
        {
            return;
        }

        var applicationId = Guid.NewGuid();
        if (awaitIpc)
        {
            try
            {
                Logger.LogTrace("[{applicationId}] Removing temp collection {CollectionId} for {handler} ({reason})", applicationId, toRelease, GetLogIdentifier(), reason ?? "Cleanup");
                _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, toRelease).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to remove temporary Penumbra collection for {handler}", GetLogIdentifier());
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                Logger.LogTrace("[{applicationId}] Removing temp collection {CollectionId} for {handler} ({reason})", applicationId, toRelease, GetLogIdentifier(), reason ?? "Cleanup");
                await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, toRelease).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to remove temporary Penumbra collection for {handler}", GetLogIdentifier());
            }
        });
    }

    private bool AnyPair(Func<PairConnection, bool> predicate)
    {
        return GetCurrentPairs().Any(predicate);
    }

    private bool IsPreferredDirectPair()
    {
        return GetCurrentPairs().Any(p => p.IsDirectlyPaired && p.SelfToOtherPermissions.IsSticky());
    }

    private bool ShouldSkipDownscale()
    {
        if (!_playerPerformanceConfigService.Current.SkipTextureDownscaleForPreferredPairs)
        {
            return false;
        }

        return IsPreferredDirectPair();
    }

    private bool ShouldSkipDecimation()
    {
        if (!_playerPerformanceConfigService.Current.SkipModelDecimationForPreferredPairs)
        {
            return false;
        }

        return IsPreferredDirectPair();
    }

    private bool IsPaused()
    {
        return _hardPauseRequested;
    }

    bool IPairPerformanceSubject.IsPaused => IsPaused();

    bool IPairPerformanceSubject.IsDirectlyPaired => AnyPair(p => p.IsDirectlyPaired);

    bool IPairPerformanceSubject.HasStickyPermissions => AnyPair(p => p.SelfToOtherPermissions.HasFlag(UserPermissions.Sticky));

    UserData IPairPerformanceSubject.UserData => GetPrimaryUserData();

    string IPairPerformanceSubject.PlayerName => PlayerName ?? GetPrimaryAliasOrUidSafe();
    private UserPermissions GetCombinedPermissions()
    {
        var pairs = GetCurrentPairs();
        if (pairs.Count == 0)
        {
            return UserPermissions.NoneSet;
        }

        var combined = pairs[0].SelfToOtherPermissions | pairs[0].OtherToSelfPermissions;
        for (int i = 1; i < pairs.Count; i++)
        {
            var perms = pairs[i].SelfToOtherPermissions | pairs[i].OtherToSelfPermissions;
            combined &= perms;
        }

        return combined;
    }
    public nint PlayerCharacter => _charaHandler?.Address ?? nint.Zero;
    public uint PlayerCharacterId => _charaHandler?.EntityId ?? uint.MaxValue;
    public string? PlayerName { get; private set; }
    public string PlayerNameHash => Ident;

    public void ApplyData(CharacterData data)
    {
        if (BlockIfBlacklisted(nameof(ApplyData)))
            return;

        EnsureInitialized();
        if (IsPaused())
        {
            Logger.LogTrace("Ignoring character data for {Ident}: paused.", Ident);
            return;
        }

        LastReceivedCharacterData = data;
        _lastDataReceivedAt = DateTime.UtcNow;
        RequestApplyLastReceived(forced: false, source: nameof(ApplyData));
    }

    public void LoadCachedCharacterData(CharacterData data)
    {
        if (data is null)
        {
            return;
        }

        LastReceivedCharacterData = data;
        _cachedData = null;
        _forceApplyMods = true;
        LastAppliedDataBytes = -1;
        LastAppliedDataTris = -1;
        LastAppliedApproximateEffectiveTris = -1;
        LastAppliedApproximateVRAMBytes = -1;
        LastAppliedApproximateEffectiveVRAMBytes = -1;
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        RequestApplyLastReceived(forced, nameof(ApplyLastReceivedData));
    }

    private void ApplyLastReceivedDataCore(bool forced = false)
    {
        if (BlockIfBlacklisted(nameof(ApplyData)))
            return;

        EnsureInitialized();
        if (LastReceivedCharacterData is null)
        {
            Logger.LogTrace("No cached data to apply for {Ident}", Ident);
            return;
        }

        if (IsPaused())
        {
            Logger.LogTrace("Permissions paused for {Ident}, skipping reapply", Ident);
            return;
        }

        var sanitized = CloneAndSanitizeLastReceived(out _);
        if (sanitized is null)
        {
            Logger.LogTrace("Sanitized data null for {Ident}", Ident);
            return;
        }

        _pairStateCache.Store(Ident, sanitized);

        if (!IsVisible)
        {
            Logger.LogTrace("Handler for {Ident} not visible, caching sanitized data for later", Ident);
            _cachedData = sanitized;
            if ((_charaHandler is null || _charaHandler.Address == nint.Zero)
                && TryResolveActorOnDemand())
            {
                // actor initialization queued, cached data will apply on visibility
            }
            return;
        }

        ApplyCharacterDataCore(Guid.NewGuid(), sanitized, forceApplyCustomization: forced);
    }

    private void RequestApplyLastReceived(bool forced, string source)
    {
        var request = new ApplyRequest(
            Version: Interlocked.Increment(ref _applyRequestVersion),
            ApplicationBase: Guid.NewGuid(),
            CharacterData: null,
            ForceApplyCustomization: forced,
            SuppressForcedModRedraw: false,
            Source: source);
        EnqueueApplyRequest(request);
    }

    private void RequestApplyCharacterData(
        Guid applicationBase,
        CharacterData characterData,
        bool forceApplyCustomization = false,
        bool suppressForcedModRedraw = false,
        string source = nameof(ApplyCharacterData))
    {
        var request = new ApplyRequest(
            Version: Interlocked.Increment(ref _applyRequestVersion),
            ApplicationBase: applicationBase,
            CharacterData: characterData.DeepClone(),
            ForceApplyCustomization: forceApplyCustomization,
            SuppressForcedModRedraw: suppressForcedModRedraw,
            Source: source);
        EnqueueApplyRequest(request);
    }

    private void EnqueueApplyRequest(ApplyRequest request)
    {
        lock (_applyRequestGate)
        {
            _pendingApplyRequest = _pendingApplyRequest is ApplyRequest pending
                ? MergeApplyRequests(pending, request)
                : request;

            if (!_applyRequestTask.IsCompleted)
            {
                return;
            }

            if (_applyRequestCts is null || _applyRequestCts.IsCancellationRequested)
            {
                _applyRequestCts?.Dispose();
                _applyRequestCts = new CancellationTokenSource();
            }

            var token = _applyRequestCts.Token;
            _applyRequestTask = Task.Run(() => ProcessApplyRequestsAsync(token), token);
        }
    }

    private static ApplyRequest MergeApplyRequests(ApplyRequest pending, ApplyRequest incoming)
    {
        var mergedCharacterData = incoming.CharacterData ?? pending.CharacterData;
        var mergedApplicationBase = incoming.CharacterData is not null
            ? incoming.ApplicationBase
            : pending.CharacterData is not null
                ? pending.ApplicationBase
                : incoming.ApplicationBase;

        return incoming with
        {
            ApplicationBase = mergedApplicationBase,
            CharacterData = mergedCharacterData,
            ForceApplyCustomization = pending.ForceApplyCustomization || incoming.ForceApplyCustomization,
            SuppressForcedModRedraw = pending.SuppressForcedModRedraw || incoming.SuppressForcedModRedraw
        };
    }

    private async Task ProcessApplyRequestsAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            ApplyRequest? request;
            lock (_applyRequestGate)
            {
                request = _pendingApplyRequest;
                _pendingApplyRequest = null;
            }

            if (request is null)
            {
                return;
            }

            try
            {
                ExecuteApplyRequest(request);
                await WaitForApplyIdleAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex,
                    "[REQ-{version}] Failed processing apply request for {handler} (source={source})",
                    request.Version,
                    GetLogIdentifier(),
                    request.Source);
            }
        }
    }

    private void ExecuteApplyRequest(ApplyRequest request)
    {
        if (request.CharacterData is null)
        {
            ApplyLastReceivedDataCore(request.ForceApplyCustomization);
            return;
        }

        if (IsPaused())
        {
            _dataReceivedInDowntime = new(request.ApplicationBase, request.CharacterData, request.ForceApplyCustomization);
            Logger.LogTrace("[REQ-{version}] Deferring explicit apply for {handler}: paused",
                request.Version,
                GetLogIdentifier());
            return;
        }

        ApplyCharacterDataCore(
            request.ApplicationBase,
            request.CharacterData,
            request.ForceApplyCustomization,
            request.SuppressForcedModRedraw);
    }

    private async Task WaitForApplyIdleAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && (IsApplying || HasActiveOrQueuedDownload()))
        {
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    public bool FetchPerformanceMetricsFromCache()
    {
        if (BlockIfBlacklisted(nameof(FetchPerformanceMetricsFromCache)))
            return false;

        EnsureInitialized();
        var sanitized = CloneAndSanitizeLastReceived(out var dataHash);
        if (sanitized is null || string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        if (!TryApplyCachedMetrics(dataHash))
        {
            return false;
        }

        _cachedData = sanitized;
        _pairStateCache.Store(Ident, sanitized);
        return true;
    }

    public async Task EnsurePerformanceMetricsAsync(CancellationToken cancellationToken)
    {
        if (BlockIfBlacklisted(nameof(EnsurePerformanceMetricsAsync)))
            return;

        EnsureInitialized();

        if (LastReceivedCharacterData is null || IsApplying)
        {
            return;
        }

        if (LastAppliedApproximateVRAMBytes >= 0
            && LastAppliedDataTris >= 0
            && LastAppliedApproximateEffectiveVRAMBytes >= 0
            && LastAppliedApproximateEffectiveTris >= 0)
        {
            return;
        }

        await _metricsComputeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (LastReceivedCharacterData is null)
            {
                return;
            }

            if (LastAppliedApproximateVRAMBytes >= 0
                && LastAppliedDataTris >= 0
                && LastAppliedApproximateEffectiveVRAMBytes >= 0
                && LastAppliedApproximateEffectiveTris >= 0)
            {
                return;
            }

            var sanitized = CloneAndSanitizeLastReceived(out var dataHash);
            if (sanitized is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(dataHash) && TryApplyCachedMetrics(dataHash))
            {
                _cachedData = sanitized;
                _pairStateCache.Store(Ident, sanitized);
                return;
            }

            if (LastAppliedApproximateVRAMBytes < 0 || LastAppliedApproximateEffectiveVRAMBytes < 0)
            {
                _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, sanitized, []);
            }

            if (LastAppliedDataTris < 0 || LastAppliedApproximateEffectiveTris < 0)
            {
                await _playerPerformanceService.CheckTriangleUsageThresholds(this, sanitized).ConfigureAwait(false);
            }

            StorePerformanceMetrics(sanitized);
            _cachedData = sanitized;
            _pairStateCache.Store(Ident, sanitized);
        }
        finally
        {
            _metricsComputeGate.Release();
        }
    }

    private CharacterData? CloneAndSanitizeLastReceived(out string? dataHash)
    {
        dataHash = null;
        if (LastReceivedCharacterData is null)
        {
            return null;
        }

        var sanitized = RemoveNotSyncedFiles(LastReceivedCharacterData.DeepClone());
        if (sanitized is null)
        {
            return null;
        }

        dataHash = GetDataHashSafe(sanitized);
        return sanitized;
    }

    private string? GetDataHashSafe(CharacterData data)
    {
        try
        {
            return data.DataHash.Value;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to compute character data hash for {Ident}", Ident);
            return null;
        }
    }

    private bool TryApplyCachedMetrics(string? dataHash)
    {
        if (string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        if (!_performanceMetricsCache.TryGetMetrics(Ident, dataHash, out var metrics))
        {
            return false;
        }

        ApplyCachedMetrics(metrics);
        return true;
    }

    private void ApplyCachedMetrics(PairPerformanceMetrics metrics)
    {
        LastAppliedDataTris = metrics.TriangleCount;
        LastAppliedApproximateEffectiveTris = metrics.ApproximateEffectiveTris;
        LastAppliedApproximateVRAMBytes = metrics.ApproximateVramBytes;
        LastAppliedApproximateEffectiveVRAMBytes = metrics.ApproximateEffectiveVramBytes;
    }

    private void StorePerformanceMetrics(CharacterData charaData)
    {
        if (LastAppliedDataTris < 0
            || LastAppliedApproximateEffectiveTris < 0
            || LastAppliedApproximateVRAMBytes < 0
            || LastAppliedApproximateEffectiveVRAMBytes < 0)
        {
            return;
        }

        var dataHash = GetDataHashSafe(charaData);
        if (string.IsNullOrEmpty(dataHash))
        {
            return;
        }

        _performanceMetricsCache.StoreMetrics(
            Ident,
            dataHash,
            new PairPerformanceMetrics(LastAppliedDataTris, LastAppliedApproximateVRAMBytes, LastAppliedApproximateEffectiveVRAMBytes, LastAppliedApproximateEffectiveTris));
    }

    private CharacterData? RemoveNotSyncedFiles(CharacterData? data)
    {
        Logger.LogTrace("Removing not synced files for {Ident}", Ident);
        if (data is null)
        {
            return null;
        }

        var permissions = GetCombinedPermissions();
        bool disableAnimations = permissions.IsDisableAnimations();
        bool disableVfx = permissions.IsDisableVFX();
        bool disableSounds = permissions.IsDisableSounds();

        if (!(disableAnimations || disableVfx || disableSounds))
        {
            return data;
        }

        foreach (var objectKind in data.FileReplacements.Keys.ToList())
        {
            var replacements = data.FileReplacements[objectKind];
            if (disableSounds)
            {
                replacements = replacements
                    .Where(f => !f.GamePaths.Any(p => p.EndsWith("scd", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            if (disableAnimations)
            {
                replacements = replacements
                    .Where(f => !f.GamePaths.Any(p =>
                        p.EndsWith("tmb", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith("pap", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            if (disableVfx)
            {
                replacements = replacements
                    .Where(f => !f.GamePaths.Any(p =>
                        p.EndsWith("atex", StringComparison.OrdinalIgnoreCase) ||
                        p.EndsWith("avfx", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            data.FileReplacements[objectKind] = replacements;
        }

        return data;
    }

    private CharacterData GetCharacterDataForDiff(CharacterData data)
    {
        var comparableData = data.DeepClone();
        StripBlockedPapFromDiffData(comparableData);
        return comparableData;
    }

    private CharacterData GetCachedDataForDiff()
    {
        var comparableData = _cachedData?.DeepClone() ?? new();
        StripBlockedPapFromDiffData(comparableData);
        return comparableData;
    }

    private void StripBlockedPapFromDiffData(CharacterData data)
    {
        if (_blockedPapHashes.IsEmpty)
        {
            return;
        }

        if (!data.FileReplacements.TryGetValue(ObjectKind.Player, out var replacements) || replacements.Count == 0)
        {
            return;
        }

        replacements.RemoveAll(replacement =>
            !string.IsNullOrWhiteSpace(replacement.Hash)
            && _blockedPapHashes.ContainsKey(replacement.Hash)
            && replacement.GamePaths.Any(path => path.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsForbiddenHash(string hash)
        => _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, hash, StringComparison.Ordinal));

    private bool HasMissingFiles(CharacterData data)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in data.FileReplacements.SelectMany(k => k.Value))
        {
            if (!string.IsNullOrEmpty(replacement.FileSwapPath))
            {
                continue;
            }

            var hash = replacement.Hash;
            if (string.IsNullOrWhiteSpace(hash) || !seen.Add(hash))
            {
                continue;
            }

            var fileCache = _fileDbManager.GetFileCacheByHash(hash);
            if (fileCache is null || !File.Exists(fileCache.ResolvedFilepath))
            {
                if (fileCache is not null)
                {
                    _fileDbManager.RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
                }

                if (!IsForbiddenHash(hash))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool CanApplyNow()
    {
        return !_dalamudUtil.IsInCombat
               && !_dalamudUtil.IsPerforming
               && !_dalamudUtil.IsInInstance
               && !_dalamudUtil.IsInCutscene
               && !_dalamudUtil.IsInGpose
               && _ipcManager.Penumbra.APIAvailable
               && _ipcManager.Glamourer.APIAvailable;
    }

    private void RecordFailure(string reason, params string[] conditions)
    {
        _lastFailureReason = reason;
        _lastBlockingConditions = conditions.Length == 0 ? Array.Empty<string>() : conditions.ToArray();
    }

    private void ClearFailureState()
    {
        _lastFailureReason = null;
        _lastBlockingConditions = Array.Empty<string>();
    }

    private void LogApplyGateState(Guid applicationBase, string stage)
    {
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug("[BASE-{appBase}] Apply gate {stage} for {handler}: visible={visible} paused={paused} applying={applying} downloading={downloading} pendingReapply={pending} hasQueued={queued} hasCached={cached} charaHandlerNull={charaNull} playerPtrZero={ptrZero} canApplyNow={canApplyNow} combat={combat} performing={performing} instance={instance} cutscene={cutscene} gpose={gpose} zoning={zoning} penumbra={penumbra} glamourer={glamourer} hooks={hooks} tracked=0x{tracked:X} lastKnown=0x{lastKnown:X}",
            applicationBase,
            stage,
            GetLogIdentifier(),
            IsVisible,
            IsPaused(),
            IsApplying,
            IsDownloading,
            _pendingModReapply,
            _dataReceivedInDowntime is not null,
            _cachedData is not null,
            _charaHandler == null,
            PlayerCharacter == IntPtr.Zero,
            CanApplyNow(),
            _dalamudUtil.IsInCombat,
            _dalamudUtil.IsPerforming,
            _dalamudUtil.IsInInstance,
            _dalamudUtil.IsInCutscene,
            _dalamudUtil.IsInGpose,
            _dalamudUtil.IsZoning,
            _ipcManager.Penumbra.APIAvailable,
            _ipcManager.Glamourer.APIAvailable,
            _actorObjectService.HooksActive,
            (long)_currentTrackedAddress,
            (long)_lastKnownAddress);
    }

    private void DeferApplication(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user, string reason,
        string failureKey, LogLevel logLevel, string logMessage, params object?[] logArgs)
    {
        Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandlerAdapter), EventSeverity.Warning, reason)));
        Logger.Log(logLevel, logMessage, logArgs);
        RecordFailure(reason, failureKey);
        _dataReceivedInDowntime = new(applicationBase, characterData, forceApplyCustomization);
        SetUploading(false);
        LogApplyGateState(applicationBase, failureKey);
    }

    public void ApplyCharacterData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false, bool suppressForcedModRedraw = false)
    {
        if (characterData is null)
        {
            RecordFailure("Received null character data", "InvalidData");
            Logger.LogWarning("[BASE-{appBase}] Received null character data, skipping application for {handler}", applicationBase, GetLogIdentifier());
            SetUploading(false);
            return;
        }

        RequestApplyCharacterData(
            applicationBase,
            characterData,
            forceApplyCustomization,
            suppressForcedModRedraw,
            nameof(ApplyCharacterData));
    }

    private void ApplyCharacterDataCore(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false, bool suppressForcedModRedraw = false)
    {
        if (BlockIfBlacklisted(nameof(ApplyCharacterData), applicationBase))
            return;

        _lastApplyAttemptAt = DateTime.UtcNow;
        ClearFailureState();

        if (characterData is null)
        {
            RecordFailure("Received null character data", "InvalidData");
            Logger.LogWarning("[BASE-{appBase}] Received null character data, skipping application for {handler}", applicationBase, GetLogIdentifier());
            SetUploading(false);
            return;
        }

        var user = GetPrimaryUserData();
        if (_dalamudUtil.IsInCombat)
        {
            const string reason = "Cannot apply character data: you are in combat, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "Combat", LogLevel.Debug,
                "[BASE-{appBase}] Received data but player is in combat", applicationBase);
            return;
        }

        if (_dalamudUtil.IsPerforming)
        {
            const string reason = "Cannot apply character data: you are performing music, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "Performance", LogLevel.Debug,
                "[BASE-{appBase}] Received data but player is performing", applicationBase);
            return;
        }

        if (_dalamudUtil.IsInInstance)
        {
            const string reason = "Cannot apply character data: you are in an instance, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "Instance", LogLevel.Debug,
                "[BASE-{appBase}] Received data but player is in instance", applicationBase);
            return;
        }

        if (_dalamudUtil.IsInCutscene)
        {
            const string reason = "Cannot apply character data: you are in a cutscene, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "Cutscene", LogLevel.Debug,
                "[BASE-{appBase}] Received data but player is in a cutscene", applicationBase);
            return;
        }

        if (_dalamudUtil.IsInGpose)
        {
            const string reason = "Cannot apply character data: you are in GPose, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "GPose", LogLevel.Debug,
                "[BASE-{appBase}] Received data but player is in GPose", applicationBase);
            return;
        }

        if (!_ipcManager.Penumbra.APIAvailable || !_ipcManager.Glamourer.APIAvailable)
        {
            const string reason = "Cannot apply character data: Penumbra or Glamourer is not available, deferring application";
            DeferApplication(applicationBase, characterData, forceApplyCustomization, user, reason, "PluginUnavailable", LogLevel.Information,
                "[BASE-{appbase}] Application of data for {player} while Penumbra/Glamourer unavailable, returning", applicationBase, GetLogIdentifier());
            return;
        }

        var handlerReady = _charaHandler is not null && PlayerCharacter != IntPtr.Zero;
        if (!handlerReady)
        {
            handlerReady = TryConstructHandlerFromTracking();
        }

        if (!handlerReady)
        {
            Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandlerAdapter), EventSeverity.Warning,
                "Cannot apply character data: Receiving Player is in an invalid state, deferring application")));
            Logger.LogDebug("[BASE-{appBase}] Received data but player was in invalid state, charaHandlerIsNull: {charaIsNull}, playerPointerIsNull: {ptrIsNull}",
                applicationBase, _charaHandler == null, PlayerCharacter == IntPtr.Zero);
            LogApplyGateState(applicationBase, "InvalidState");
            var hasDiffMods = GetCharacterDataForDiff(characterData).CheckUpdatedData(applicationBase, GetCachedDataForDiff(), Logger,
                this, forceApplyCustomization, forceApplyMods: false)
                .Any(p => p.Value.Contains(PlayerChanges.ModManip) || p.Value.Contains(PlayerChanges.ModFiles));
            _forceApplyMods = hasDiffMods || _forceApplyMods || _cachedData == null;
            _pendingModReapply = true;
            _cachedData = characterData;
            _dataReceivedInDowntime = new(applicationBase, characterData, forceApplyCustomization);
            SchedulePendingReapply();
            Logger.LogDebug("[BASE-{appBase}] Setting data: {hash}, forceApplyMods: {force}", applicationBase, _cachedData.DataHash.Value, _forceApplyMods);
            return;
        }

        SetUploading(false);

        Logger.LogDebug("[BASE-{appbase}] Applying data for {player}, forceApplyCustomization: {forced}, forceApplyMods: {forceMods}", applicationBase, GetLogIdentifier(), forceApplyCustomization, _forceApplyMods);
        Logger.LogDebug("[BASE-{appbase}] Hash for data is {newHash}, desired hash is {oldHash}, last applied hash is {appliedHash}",
            applicationBase, characterData.DataHash.Value, _cachedData?.DataHash.Value ?? "NODATA", _lastAppliedData?.DataHash.Value ?? "NODATA");

        if (_stateInvalidated)
        {
            Logger.LogDebug("[BASE-{appbase}] Local state invalidated for {handler}; forcing full reapply and redraw", applicationBase, GetLogIdentifier());
            _forceApplyMods = true;
            _redrawOnNextApplication = true;
        }

        var pendingReapplyRequested = _pendingModReapply;
        var hasDesiredAppliedDrift = !string.Equals(
            _cachedData?.DataHash.Value ?? string.Empty,
            _lastAppliedData?.DataHash.Value ?? string.Empty,
            StringComparison.Ordinal);
        var effectiveForceApplyCustomization = forceApplyCustomization
                                              || _forceApplyCustomization
                                              || _stateInvalidated
                                              || (pendingReapplyRequested && hasDesiredAppliedDrift);

        var hasMissingFiles = false;
        if (string.Equals(characterData.DataHash.Value, _cachedData?.DataHash.Value ?? string.Empty, StringComparison.Ordinal)
            && !effectiveForceApplyCustomization
            && !_forceApplyMods
            && !pendingReapplyRequested
            && !_stateInvalidated)
        {
            hasMissingFiles = HasMissingFiles(characterData);
            if (!hasMissingFiles)
            {
                Logger.LogDebug("[BASE-{appBase}] Skipping apply for {handler}: no desired changes and no missing files (forceCustomization={forceCustom}, forceMods={forceMods}, pendingReapply={pending})",
                    applicationBase, GetLogIdentifier(), effectiveForceApplyCustomization, _forceApplyMods, pendingReapplyRequested);
                return;
            }
        }

        _pendingModReapply = false;
        _lastModApplyDeferred = false;
        _lastMissingCriticalMods = 0;
        _lastMissingNonCriticalMods = 0;
        _lastMissingForbiddenMods = 0;

        Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandlerAdapter), EventSeverity.Informational,
            "Applying Character Data")));

        _forceApplyCustomization = effectiveForceApplyCustomization;
        _forceApplyMods |= effectiveForceApplyCustomization || hasMissingFiles || pendingReapplyRequested;

        var charaDataToUpdate = GetCharacterDataForDiff(characterData).CheckUpdatedData(applicationBase, GetCachedDataForDiff(), Logger, this,
            effectiveForceApplyCustomization, _forceApplyMods, suppressForcedModRedraw);

        var consumedForceApplyMods = false;
        if (handlerReady && _forceApplyMods)
        {
            _forceApplyMods = false;
            consumedForceApplyMods = true;
        }

        var consumedRedrawOnNextApplication = false;
        if (_redrawOnNextApplication && charaDataToUpdate.TryGetValue(ObjectKind.Player, out var player))
        {
            player.Add(PlayerChanges.ForcedRedraw);
            _redrawOnNextApplication = false;
            consumedRedrawOnNextApplication = true;
        }

        if (charaDataToUpdate.TryGetValue(ObjectKind.Player, out var playerChanges))
        {
            _pluginWarningNotificationManager.NotifyForMissingPlugins(user, PlayerName!, playerChanges);
        }

        Logger.LogDebug("[BASE-{appbase}] Downloading and applying character for {name}", applicationBase, GetPrimaryAliasOrUidSafe());
        DownloadAndApplyCharacter(applicationBase, characterData.DeepClone(), charaDataToUpdate, consumedForceApplyMods, consumedRedrawOnNextApplication);
    }

    public override string ToString()
    {
        var alias = GetPrimaryAliasOrUidSafe();
        return $"{alias}:{PlayerName ?? string.Empty}:{(PlayerCharacter != nint.Zero ? "HasChar" : "NoChar")}";
    }

    public void SetUploading(bool uploading)
    {
        Logger.LogTrace("Setting {name} uploading {uploading}", GetPrimaryAliasOrUidSafe(), uploading);
        if (_charaHandler != null)
        {
            Mediator.Publish(new PlayerUploadingMessage(_charaHandler, uploading));
        }
    }

    public void SetPaused(bool paused)
    {
        lock (_pauseLock)
        {
            if (_hardPauseRequested == paused)
            {
                return;
            }

            _hardPauseRequested = paused;
            _pauseTransitionTask = _pauseTransitionTask
                .ContinueWith(_ => paused ? PauseInternalAsync() : ResumeInternalAsync(), TaskScheduler.Default)
                .Unwrap();
        }
    }

    private void ScheduleOwnedObjectRetry(ObjectKind kind, HashSet<PlayerChanges> changes)
    {
        if (kind == ObjectKind.Player || changes.Count == 0)
        {
            return;
        }

        lock (_ownedRetryGate)
        {
            _pendingOwnedChanges[kind] = new HashSet<PlayerChanges>(changes);
            if (!_ownedRetryTask.IsCompleted)
            {
                return;
            }

            _ownedRetryCts = _ownedRetryCts?.CancelRecreate() ?? new CancellationTokenSource();
            var token = _ownedRetryCts.Token;
            _ownedRetryTask = Task.Run(() => OwnedObjectRetryLoopAsync(token), token);
        }
    }

    private void ClearOwnedObjectRetry(ObjectKind kind)
    {
        lock (_ownedRetryGate)
        {
            _pendingOwnedChanges.Remove(kind);
        }
    }

    private void ClearAllOwnedObjectRetries()
    {
        lock (_ownedRetryGate)
        {
            _pendingOwnedChanges.Clear();
        }
    }

    private bool IsOwnedRetryDataStale()
    {
        if (!_lastDataReceivedAt.HasValue)
        {
            return true;
        }

        return DateTime.UtcNow - _lastDataReceivedAt.Value > OwnedRetryStaleDataGrace;
    }

    private async Task OwnedObjectRetryLoopAsync(CancellationToken token)
    {
        var delay = OwnedRetryInitialDelay;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (IsOwnedRetryDataStale())
                {
                    ClearAllOwnedObjectRetries();
                    return;
                }

                Dictionary<ObjectKind, HashSet<PlayerChanges>> pending;
                lock (_ownedRetryGate)
                {
                    if (_pendingOwnedChanges.Count == 0)
                    {
                        return;
                    }

                    pending = _pendingOwnedChanges.ToDictionary(kvp => kvp.Key, kvp => new HashSet<PlayerChanges>(kvp.Value));
                }

                if (!IsVisible || IsPaused() || !CanApplyNow() || PlayerCharacter == nint.Zero || _charaHandler is null)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = IncreaseRetryDelay(delay);
                    continue;
                }

                if (_applicationTask is { IsCompleted: false } || _pairDownloadTask is { IsCompleted: false })
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = IncreaseRetryDelay(delay);
                    continue;
                }

                var sanitized = CloneAndSanitizeLastReceived(out _);
                if (sanitized is null)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = IncreaseRetryDelay(delay);
                    continue;
                }

                bool anyApplied = false;
                foreach (var entry in pending)
                {
                    if (!HasAppearanceDataForKind(sanitized, entry.Key))
                    {
                        ClearOwnedObjectRetry(entry.Key);
                        continue;
                    }

                    var applied = await ApplyCustomizationDataAsync(Guid.NewGuid(), entry, sanitized, token).ConfigureAwait(false);
                    if (applied)
                    {
                        ClearOwnedObjectRetry(entry.Key);
                        anyApplied = true;
                    }
                }

                if (!anyApplied)
                {
                    await Task.Delay(delay, token).ConfigureAwait(false);
                    delay = IncreaseRetryDelay(delay);
                }
                else
                {
                    delay = OwnedRetryInitialDelay;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // ignore
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Owned object retry task failed for {handler}", GetLogIdentifier());
        }
    }

    private static TimeSpan IncreaseRetryDelay(TimeSpan delay)
    {
        var nextMs = Math.Min(delay.TotalMilliseconds * 2, OwnedRetryMaxDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(nextMs);
    }

    private static bool HasAppearanceDataForKind(CharacterData data, ObjectKind kind)
    {
        if (data.FileReplacements.TryGetValue(kind, out var replacements) && replacements.Count > 0)
        {
            return true;
        }

        if (data.GlamourerData.TryGetValue(kind, out var glamourer) && !string.IsNullOrEmpty(glamourer))
        {
            return true;
        }

        if (data.CustomizePlusData.TryGetValue(kind, out var customize) && !string.IsNullOrEmpty(customize))
        {
            return true;
        }

        return false;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);

        SetUploading(false);
        var name = PlayerName;
        if (!string.IsNullOrEmpty(name))
        {
            _lastKnownName = name;
        }

        var currentAddress = PlayerCharacter;
        if (currentAddress != nint.Zero)
        {
            _lastKnownAddress = currentAddress;
        }

        var user = GetPrimaryUserDataSafe();
        var alias = GetPrimaryAliasOrUidSafe();
        Logger.LogDebug("Disposing {name} ({user})", name, alias);
        try
        {
            Guid applicationId = Guid.NewGuid();
            _applicationCancellationTokenSource?.CancelDispose();
            _applicationCancellationTokenSource = null;
            lock (_applyRequestGate)
            {
                _applyRequestCts?.CancelDispose();
                _applyRequestCts = null;
                _pendingApplyRequest = null;
            }
            LogDownloadCancellation("dispose");
            _downloadCancellationTokenSource?.CancelDispose();
            _downloadCancellationTokenSource = null;
            _pendingReapplyCts?.CancelDispose();
            _pendingReapplyCts = null;
            ClearAllOwnedObjectRetries();
            _ownedRetryCts?.CancelDispose();
            _ownedRetryCts = null;
            _downloadManager.Dispose();
            _charaHandler?.Dispose();
            _charaHandler = null;

            if (!string.IsNullOrEmpty(name))
            {
                Mediator.Publish(new EventMessage(new Event(name, user, nameof(PairHandlerAdapter), EventSeverity.Informational, "Disposing User")));
            }

            if (IsFrameworkUnloading())
            {
                Logger.LogWarning("Framework is unloading, skipping disposal for {name} ({user})", name, alias);
                return;
            }

            var isStopping = _lifetime.ApplicationStopping.IsCancellationRequested;
            if (isStopping)
            {
                ScheduleSafeRevertOnDisposal(applicationId, name, alias);
                return;
            }

            if (string.IsNullOrEmpty(name)
                || !_dalamudUtil.IsLoggedIn
                || _dalamudUtil.IsZoning
                || _dalamudUtil.IsInCutscene)
            {
                return;
            }

            Logger.LogTrace("[{applicationId}] Restoring state for {name} ({user})", applicationId, name, alias);
            Logger.LogDebug("[{applicationId}] Removing Temp Collection for {name} ({user})", applicationId, name, alias);
            ResetPenumbraCollection(reason: nameof(Dispose));
            if (!IsVisible)
            {
                Logger.LogDebug("[{applicationId}] Restoring Glamourer for {name} ({user})", applicationId, name, alias);
                _ipcManager.Glamourer.RevertByNameAsync(Logger, name, applicationId).GetAwaiter().GetResult();
            }
            else
            {
                using var cts = new CancellationTokenSource();
                cts.CancelAfter(TimeSpan.FromSeconds(60));

                var effectiveCachedData = _cachedData ?? _pairStateCache.TryLoad(Ident);
                if (effectiveCachedData is not null)
                {
                    _cachedData = effectiveCachedData;
                }

                Logger.LogInformation("[{applicationId}] CachedData is null {isNull}, contains things: {contains}",
                    applicationId, _cachedData == null, _cachedData?.FileReplacements.Any() ?? false);

                foreach (KeyValuePair<ObjectKind, List<FileReplacementData>> item in _cachedData?.FileReplacements ?? [])
                {
                    try
                    {
                        RevertCustomizationDataAsync(item.Key, name, applicationId, cts.Token).GetAwaiter().GetResult();
                    }
                    catch (InvalidOperationException ex)
                    {
                        Logger.LogWarning(ex, "Failed disposing player (not present anymore?)");
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error on disposal of {name}", name);
        }
        finally
        {
            PlayerName = null;
            _cachedData = null;
            _lastAppliedData = null;
            LastReceivedCharacterData = null;
            _performanceMetricsCache.Clear(Ident);
            Logger.LogDebug("Disposing {name} complete", name);
        }
    }

    private bool IsFrameworkUnloading()
    {
        try
        {
            var prop = _framework.GetType().GetProperty("IsFrameworkUnloading");
            if (prop?.PropertyType == typeof(bool))
            {
                return (bool)prop.GetValue(_framework)!;
            }
        }
        catch
        {
            // ignore
        }

        return false;
    }

    private void ScheduleSafeRevertOnDisposal(Guid applicationId, string? name, string alias)
    {
        var cleanupName = !string.IsNullOrEmpty(name) ? name : _lastKnownName;
        var cleanupAddress = _lastKnownAddress;
        var cleanupObjectIndex = _lastKnownObjectIndex;
        var cleanupIdent = Ident;
        var customizeIds = SnapshotCustomizeIds();

        if (string.IsNullOrEmpty(cleanupName)
            && cleanupAddress == nint.Zero
            && cleanupObjectIndex == ushort.MaxValue
            && customizeIds.Count == 0)
        {
            return;
        }

        _ = Task.Run(() => SafeRevertOnDisposalAsync(
            applicationId,
            cleanupName,
            cleanupAddress,
            cleanupObjectIndex,
            cleanupIdent,
            customizeIds,
            alias));
    }

    private async Task SafeRevertOnDisposalAsync(
        Guid applicationId,
        string? cleanupName,
        nint cleanupAddress,
        ushort cleanupObjectIndex,
        string cleanupIdent,
        IReadOnlyList<Guid> customizeIds,
        string alias)
    {
        try
        {
            if (IsFrameworkUnloading())
            {
                return;
            }

            if (!string.IsNullOrEmpty(cleanupName) && _ipcManager.Glamourer.APIAvailable)
            {
                Logger.LogDebug("[{applicationId}] Restoring Glamourer for {name} ({user})", applicationId, cleanupName, alias);
                await _ipcManager.Glamourer.RevertByNameAsync(Logger, cleanupName, applicationId).ConfigureAwait(false);
            }

            if (_ipcManager.CustomizePlus.APIAvailable && customizeIds.Count > 0)
            {
                foreach (var customizeId in customizeIds)
                {
                    await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                }
            }

            var address = cleanupAddress;
            if (address == nint.Zero && cleanupObjectIndex != ushort.MaxValue)
            {
                address = await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    var obj = _dalamudUtil.GetCharacterFromObjectTableByIndex(cleanupObjectIndex);
                    if (obj is not Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter player)
                    {
                        return nint.Zero;
                    }

                    if (!DalamudUtilService.TryGetHashedCID(player, out var hash)
                        || !string.Equals(hash, cleanupIdent, StringComparison.Ordinal))
                    {
                        return nint.Zero;
                    }

                    return player.Address;
                }).ConfigureAwait(false);
            }

            if (address == nint.Zero)
            {
                return;
            }

            if (_ipcManager.CustomizePlus.APIAvailable)
            {
                await _ipcManager.CustomizePlus.RevertAsync(address).ConfigureAwait(false);
            }

            if (_ipcManager.Heels.APIAvailable)
            {
                await _ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
            }

            if (_ipcManager.Honorific.APIAvailable)
            {
                await _ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
            }

            if (_ipcManager.Moodles.APIAvailable)
            {
                await RevertMoodlesAsync(address).ConfigureAwait(false);
            }

            if (_ipcManager.PetNames.APIAvailable)
            {
                await _ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed shutdown cleanup for {name}", cleanupName ?? cleanupIdent);
        }
    }

    private async Task<bool> ApplyCustomizationDataAsync(Guid applicationId, KeyValuePair<ObjectKind, HashSet<PlayerChanges>> changes, CharacterData charaData, CancellationToken token)
    {
        if (PlayerCharacter == nint.Zero) return false;
        var ptr = PlayerCharacter;

        var handler = changes.Key switch
        {
            ObjectKind.Player => _charaHandler!,
            ObjectKind.Companion => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetCompanionPtr(ptr), isWatched: false).ConfigureAwait(false),
            ObjectKind.MinionOrMount => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetMinionOrMountPtr(ptr), isWatched: false).ConfigureAwait(false),
            ObjectKind.Pet => await _gameObjectHandlerFactory.Create(changes.Key, () => _dalamudUtil.GetPetPtr(ptr), isWatched: false).ConfigureAwait(false),
            _ => throw new NotSupportedException("ObjectKind not supported: " + changes.Key)
        };

        try
        {
            if (handler.Address == nint.Zero)
            {
                return false;
            }

            Logger.LogDebug("[{applicationId}] Applying Customization Data for {handler}", applicationId, handler);
            await handler.IsBeingDrawnRunOnFrameworkAsync().ConfigureAwait(false);
            if (handler.ObjectKind != ObjectKind.Player
                && handler.CurrentDrawCondition == GameObjectHandler.DrawCondition.DrawObjectZero)
            {
                Logger.LogDebug("[{applicationId}] Skipping customization apply for {handler}, draw object not available", applicationId, handler);
                return false;
            }

            var drawTimeoutMs = handler.ObjectKind == ObjectKind.Player ? 30000 : 5000;
            var fullyLoadedTimeoutMs = handler.ObjectKind == ObjectKind.Player ? FullyLoadedTimeoutMsPlayer : FullyLoadedTimeoutMsOther;
            await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, handler, applicationId, drawTimeoutMs, token).ConfigureAwait(false);
            if (handler.Address != nint.Zero)
            {
                var fullyLoaded = await _actorObjectService.WaitForFullyLoadedAsync(handler.Address, token, fullyLoadedTimeoutMs).ConfigureAwait(false);
                if (!fullyLoaded)
                {
                    Logger.LogDebug("[{applicationId}] Timed out waiting for {handler} to fully load, skipping customization apply", applicationId, handler);
                    return false;
                }
            }

            token.ThrowIfCancellationRequested();
            var tasks = new List<Task>();
            bool needsRedraw = false;
            foreach (var change in changes.Value.OrderBy(p => (int)p))
            {
                Logger.LogDebug("[{applicationId}] Processing {change} for {handler}", applicationId, change, handler);
                switch (change)
                {
                    case PlayerChanges.Customize:
                        if (charaData.CustomizePlusData.TryGetValue(changes.Key, out var customizePlusData))
                        {
                            tasks.Add(ApplyCustomizeAsync(handler.Address, customizePlusData, changes.Key));
                        }
                        else if (TryGetCustomizeId(changes.Key, out var customizeId))
                        {
                            tasks.Add(RevertCustomizeAsync(customizeId, changes.Key));
                        }
                        break;

                    case PlayerChanges.Heels:
                        tasks.Add(_ipcManager.Heels.SetOffsetForPlayerAsync(handler.Address, charaData.HeelsData));
                        break;

                    case PlayerChanges.Honorific:
                        tasks.Add(_ipcManager.Honorific.SetTitleAsync(handler.Address, charaData.HonorificData));
                        break;

                    case PlayerChanges.Glamourer:
                        if (charaData.GlamourerData.TryGetValue(changes.Key, out var glamourerData))
                        {
                            tasks.Add(_ipcManager.Glamourer.ApplyAllAsync(Logger, handler, glamourerData, applicationId, token));
                        }
                        break;

                    case PlayerChanges.Moodles:
                        if (!await CaptureMoodlesSnapshotAsync(handler.Address).ConfigureAwait(false))
                        {
                            Logger.LogDebug("[{applicationId}] Skipping Moodles apply for {handler}: failed to capture baseline snapshot", applicationId, handler);
                            break;
                        }

                        tasks.Add(ApplyMoodlesAsync(handler.Address, charaData.MoodlesData));
                        break;

                    case PlayerChanges.PetNames:
                        tasks.Add(_ipcManager.PetNames.SetPlayerData(handler.Address, charaData.PetNamesData));
                        break;

                    case PlayerChanges.ForcedRedraw:
                        needsRedraw = true;
                        break;

                    default:
                        break;
                }
                token.ThrowIfCancellationRequested();
            }

            if (tasks.Count > 0)
                await Task.WhenAll(tasks).ConfigureAwait(false);

            if (needsRedraw)
                await _ipcManager.Penumbra.RedrawAsync(Logger, handler, applicationId, token).ConfigureAwait(false);

            return true;
        }
        finally
        {
            if (handler != _charaHandler) handler.Dispose();
        }
    }

    private async Task<bool> CaptureMoodlesSnapshotAsync(nint address)
    {
        if (!_ipcManager.Moodles.APIAvailable || address == nint.Zero)
        {
            return false;
        }

        bool needsCapture;
        lock (_moodlesSnapshotGate)
        {
            needsCapture = !_moodlesSnapshotCaptured;
        }

        if (!needsCapture)
        {
            return true;
        }

        var snapshot = await _ipcManager.Moodles.GetStatusAsync(address).ConfigureAwait(false);
        if (snapshot == null)
        {
            return false;
        }
        lock (_moodlesSnapshotGate)
        {
            if (_moodlesSnapshotCaptured)
            {
                return true;
            }

            _moodlesOriginalSnapshot = snapshot;
            _moodlesSnapshotCaptured = true;
        }

        return true;
    }

    private async Task ApplyMoodlesAsync(nint address, string moodlesData)
    {
        if (!_ipcManager.Moodles.APIAvailable || address == nint.Zero)
        {
            return;
        }

        await _ipcManager.Moodles.SetStatusAsync(address, moodlesData).ConfigureAwait(false);
        var appliedSnapshot = await _ipcManager.Moodles.GetStatusAsync(address).ConfigureAwait(false);
        MarkMoodlesApplied(appliedSnapshot ?? moodlesData);
    }

    private void MarkMoodlesApplied(string moodlesData)
    {
        lock (_moodlesSnapshotGate)
        {
            _moodlesLastAppliedSnapshot = moodlesData;
        }
    }

    private async Task RevertMoodlesAsync(nint address)
    {
        if (!_ipcManager.Moodles.APIAvailable || address == nint.Zero)
        {
            return;
        }

        bool captured;
        string originalSnapshot;
        string? lastAppliedSnapshot;
        lock (_moodlesSnapshotGate)
        {
            captured = _moodlesSnapshotCaptured;
            originalSnapshot = _moodlesOriginalSnapshot;
            lastAppliedSnapshot = _moodlesLastAppliedSnapshot;
        }

        if (!captured)
        {
            if (lastAppliedSnapshot != null)
            {
                Logger.LogDebug("No Moodles baseline snapshot for {handler}; clearing applied Moodles state", GetLogIdentifier());
                await _ipcManager.Moodles.SetStatusAsync(address, string.Empty).ConfigureAwait(false);
            }

            ResetMoodlesSnapshot();
            return;
        }

        if (lastAppliedSnapshot == null)
        {
            ResetMoodlesSnapshot();
            return;
        }

        var currentSnapshot = await _ipcManager.Moodles.GetStatusAsync(address).ConfigureAwait(false);
        if (currentSnapshot == null)
        {
            Logger.LogDebug("Could not read current Moodles state for {handler}; restoring baseline snapshot directly", GetLogIdentifier());
            await _ipcManager.Moodles.SetStatusAsync(address, originalSnapshot).ConfigureAwait(false);
            ResetMoodlesSnapshot();
            return;
        }

        if (string.Equals(currentSnapshot, lastAppliedSnapshot, StringComparison.Ordinal))
        {
            await _ipcManager.Moodles.SetStatusAsync(address, originalSnapshot).ConfigureAwait(false);
        }
        else
        {
            Logger.LogDebug("Skipping Moodles restore for {handler} because current data differs from applied snapshot", GetLogIdentifier());
        }

        ResetMoodlesSnapshot();
    }

    private void ResetMoodlesSnapshot()
    {
        lock (_moodlesSnapshotGate)
        {
            _moodlesSnapshotCaptured = false;
            _moodlesOriginalSnapshot = string.Empty;
            _moodlesLastAppliedSnapshot = null;
        }
    }


    private void DownloadAndApplyCharacter(Guid applicationBase, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData,
        bool consumedForceApplyMods, bool consumedRedrawOnNextApplication)
    {
		if (BlockIfBlacklisted(nameof(DownloadAndApplyCharacter), applicationBase))
			return;

		if (!updatedData.Any())
        {
            Logger.LogDebug("[BASE-{appBase}] Nothing to update for {obj}", applicationBase, GetLogIdentifier());
            RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
            return;
        }

        var updateModdedPaths = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModFiles));
        var updateManip = updatedData.Values.Any(v => v.Any(p => p == PlayerChanges.ModManip));
        var downloadSequence = 0;
        CancellationToken downloadToken;

        if (updateModdedPaths)
        {
            lock (_downloadGate)
            {
                var hash = charaData.DataHash.Value;
                if (_activeDownloadSequence != 0
                    && !string.IsNullOrEmpty(_activeDownloadHash)
                    && string.Equals(_activeDownloadHash, hash, StringComparison.Ordinal))
                {
                    Logger.LogDebug("[BASE-{appBase}] Download already queued or active for {handler} hash {hash}, skipping duplicate request",
                        applicationBase, GetLogIdentifier(), _activeDownloadHash);
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }

                downloadSequence = Interlocked.Increment(ref _downloadSequence);
                _activeDownloadHash = hash;
                _activeDownloadSequence = downloadSequence;

                LogDownloadCancellation("new download request", applicationBase);
                _downloadCancellationTokenSource = _downloadCancellationTokenSource?.CancelRecreate() ?? new CancellationTokenSource();
                downloadToken = _downloadCancellationTokenSource.Token;
            }
        }
        else
        {
            downloadToken = CancellationToken.None;
        }

        _ = DownloadAndApplyCharacterAsync(applicationBase, charaData, updatedData, updateModdedPaths, updateManip, downloadToken, downloadSequence,
                consumedForceApplyMods, consumedRedrawOnNextApplication)
            .ConfigureAwait(false);
    }

    private Task? _pairDownloadTask;

    private async Task DownloadAndApplyCharacterAsync(Guid applicationBase, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData,
     bool updateModdedPaths, bool updateManip, CancellationToken downloadToken, int downloadSequence, bool consumedForceApplyMods, bool consumedRedrawOnNextApplication)
    {
        var intentTransferredToApplyTask = false;
        try
        {
            bool skipDownscaleForPair = ShouldSkipDownscale();
            bool skipDecimationForPair = ShouldSkipDecimation();
            var user = GetPrimaryUserData();
            Dictionary<(string GamePath, string? Hash), string> moddedPaths = [];
            await using var concurrencyLease = await _pairProcessingLimiter.AcquireAsync(downloadToken).ConfigureAwait(false);

            if (updateModdedPaths)
            {
                int attempts = 0;
                var downloadedTextureHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var downloadedModelHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<FileReplacementData> toDownloadReplacements = TryCalculateModdedDictionary(applicationBase, charaData, out moddedPaths, downloadToken);

                while (toDownloadReplacements.Count > 0 && attempts++ <= 10 && !downloadToken.IsCancellationRequested)
                {
                if (_pairDownloadTask != null && !_pairDownloadTask.IsCompleted)
                {
                    Logger.LogDebug("[BASE-{appBase}] Finishing prior running download task for player {name}, {kind}", applicationBase, PlayerName, updatedData);
                    try
                    {
                        await _pairDownloadTask.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Logger.LogDebug("[BASE-{appBase}] Prior download task canceled for {handler} (reason={reason}, at={at})",
                            applicationBase,
                            GetLogIdentifier(),
                            _lastDownloadCancelReason ?? "unknown",
                            _lastDownloadCancelAt?.ToString("O") ?? "n/a");
                    }
                }

                if (!_downloadManager.IsReady)
                {
                    InvalidateLocalState("File transfer not initialized");
                    Logger.LogDebug("[BASE-{appBase}] File transfer not initialized, deferring download/apply for {handler}", applicationBase, GetLogIdentifier());
                    _pendingModReapply = true;
                    _cachedData = charaData;
                    SchedulePendingReapply();
                    _pairStateCache.Store(Ident, charaData);
                    RecordFailure("File transfer not initialized", "FileTransferNotInitialized");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }

                Logger.LogDebug("[BASE-{appBase}] Downloading missing files for player {name}, {kind}", applicationBase, PlayerName, updatedData);

                    Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandlerAdapter), EventSeverity.Informational,
                        $"Starting download for {toDownloadReplacements.Count} files")));

                    var toDownloadFiles = await _downloadManager.InitiateDownloadList(_charaHandler!, toDownloadReplacements, downloadToken).ConfigureAwait(false);

                    var ownerUid = GetPrimaryUserDataSafe().UID;
                    if (string.IsNullOrWhiteSpace(ownerUid))
                        ownerUid = Ident;

                    if (!_playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, charaData, toDownloadFiles))
                    {
                        InvalidateLocalState("VRAM threshold auto-pause during download");
                        RecordFailure("Auto pause triggered by VRAM usage thresholds", "VRAMThreshold");
                        _downloadManager.ClearDownload();
                        RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                        return;
                    }

                    var handlerForDownload = _charaHandler;
                    _pairDownloadTask = _downloadManager.DownloadFiles(handlerForDownload, toDownloadReplacements, toDownloadFiles, downloadToken, skipDownscaleForPair, skipDecimationForPair, ownerUid: ownerUid);

                    await _pairDownloadTask.ConfigureAwait(false);

                    if (downloadToken.IsCancellationRequested)
                    {
                        InvalidateLocalState("Download cancelled");
                        Logger.LogTrace("[BASE-{appBase}] Detected cancellation", applicationBase);
                        _pendingModReapply = true;
                        _cachedData = charaData;
                        _pairStateCache.Store(Ident, charaData);
                        TryApplyPendingReapplyNow();
                        SchedulePendingReapply();
                        RecordFailure("Download cancelled", "Cancellation");
                        RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                        return;
                    }

                    foreach (var replacement in toDownloadReplacements)
                    {
                        if (string.IsNullOrWhiteSpace(replacement.Hash))
                        {
                            continue;
                        }

                        if (!skipDownscaleForPair && replacement.GamePaths.Any(static path => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)))
                        {
                            downloadedTextureHashes.Add(replacement.Hash);
                        }

                        if (!skipDecimationForPair && replacement.GamePaths.Any(static path => path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)))
                        {
                            downloadedModelHashes.Add(replacement.Hash);
                        }
                    }

                    toDownloadReplacements = RecalculateMissingModdedEntries(
                        applicationBase,
                        toDownloadReplacements,
                        moddedPaths,
                        skipDownscaleForPair,
                        skipDecimationForPair,
                        downloadToken);

                    if (toDownloadReplacements.TrueForAll(c => _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, c.Hash, StringComparison.Ordinal))))
                    {
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(2), downloadToken).ConfigureAwait(false);
                }

                if (toDownloadReplacements.Count > 0)
                {
                    var unresolvedHashes = toDownloadReplacements
                        .Select(static r => r.Hash)
                        .Where(static hash => !string.IsNullOrWhiteSpace(hash))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var forbiddenHashes = unresolvedHashes
                        .Where(IsForbiddenHash)
                        .ToList();
                    var unresolvedNonForbidden = unresolvedHashes.Count - forbiddenHashes.Count;

                    _lastMissingCriticalMods = Math.Max(0, unresolvedNonForbidden);
                    _lastMissingNonCriticalMods = 0;
                    _lastMissingForbiddenMods = forbiddenHashes.Count;

                    if (unresolvedNonForbidden > 0)
                    {
                        InvalidateLocalState("Required mod files unresolved after retries");
                        _lastModApplyDeferred = true;
                        _pendingModReapply = true;
                        _cachedData = charaData;
                        _pairStateCache.Store(Ident, charaData);
                        TryApplyPendingReapplyNow();
                        SchedulePendingReapply();
                        Logger.LogWarning(
                            "[BASE-{appBase}] Deferring apply for {handler}: {missing} required file hashes still missing after retries (forbidden={forbidden})",
                            applicationBase,
                            GetLogIdentifier(),
                            unresolvedNonForbidden,
                            forbiddenHashes.Count);
                        RecordFailure($"Deferred apply: {unresolvedNonForbidden} required files still missing", "MissingMods");
                        RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                        return;
                    }
                }

                if (!await _playerPerformanceService.CheckBothThresholds(this, charaData).ConfigureAwait(false))
                {
                    InvalidateLocalState("Performance threshold auto-pause during download/apply");
                    RecordFailure("Auto pause triggered by performance thresholds", "PerformanceThreshold");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }

                ScheduleOptimizationCompletionReapply(applicationBase, charaData, downloadedTextureHashes, downloadedModelHashes, downloadToken);
            }

            _pendingModReapply = false;
            _lastMissingCriticalMods = 0;
            _lastMissingNonCriticalMods = 0;
            _lastMissingForbiddenMods = 0;
            _lastModApplyDeferred = false;

            downloadToken.ThrowIfCancellationRequested();

            var handlerForApply = _charaHandler;
            if (handlerForApply is null || handlerForApply.Address == nint.Zero)
            {
                InvalidateLocalState("Handler unavailable before application dispatch");
                Logger.LogDebug("[BASE-{appBase}] Handler not available for {player}, cached data for later application", applicationBase, GetLogIdentifier());
                _pendingModReapply = true;
                _cachedData = charaData;
                _pairStateCache.Store(Ident, charaData);
                TryApplyPendingReapplyNow();
                SchedulePendingReapply();
                RecordFailure("Handler not available for application", "HandlerUnavailable");
                RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                return;
            }

            await _applicationDispatchGate.WaitAsync(downloadToken).ConfigureAwait(false);

            try
            {
                while (_applicationTask is { IsCompleted: false } && !downloadToken.IsCancellationRequested)
                {
                    Logger.LogDebug("[BASE-{appBase}] Waiting for current data application (Id: {id}) for player ({handler}) to finish",
                        applicationBase, _applicationId, PlayerName);
                    await Task.Delay(250, downloadToken).ConfigureAwait(false);
                }

                if (downloadToken.IsCancellationRequested)
                {
                    InvalidateLocalState("Application cancelled while waiting for dispatch");
                    _pendingModReapply = true;
                    _cachedData = charaData;
                    _pairStateCache.Store(Ident, charaData);
                    TryApplyPendingReapplyNow();
                    SchedulePendingReapply();
                    RecordFailure("Application cancelled", "Cancellation");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }

                _applicationCancellationTokenSource = _applicationCancellationTokenSource.CancelRecreate() ?? new CancellationTokenSource();
                var token = _applicationCancellationTokenSource.Token;

                _applicationTask = ApplyCharacterDataAsync(applicationBase, handlerForApply, charaData, updatedData, updateModdedPaths, updateManip, moddedPaths, token,
                    consumedForceApplyMods, consumedRedrawOnNextApplication);
                intentTransferredToApplyTask = true;
            }
            finally
            {
                _applicationDispatchGate.Release();
            }
        }
        catch (OperationCanceledException) when (downloadToken.IsCancellationRequested)
        {
            InvalidateLocalState("Download/apply canceled");
            _pendingModReapply = true;
            _cachedData = charaData;
            _pairStateCache.Store(Ident, charaData);
            TryApplyPendingReapplyNow();
            SchedulePendingReapply();
            RecordFailure("Download cancelled", "Cancellation");
            RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
        }
        catch (Exception ex)
        {
            InvalidateLocalState("Download/apply exception");
            Logger.LogError(ex, "[BASE-{appBase}] Download/apply failed for {handler}", applicationBase, GetLogIdentifier());
            _pendingModReapply = true;
            _cachedData = charaData;
            SchedulePendingReapply();
            _pairStateCache.Store(Ident, charaData);
            RecordFailure($"Download/apply failed: {ex.Message}", "Exception");
            RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
        }
        finally
        {
            if (!intentTransferredToApplyTask)
            {
                RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
            }

            ClearActiveDownloadState(downloadSequence);
        }
    }

    private void ClearActiveDownloadState(int downloadSequence)
    {
        if (downloadSequence == 0)
        {
            return;
        }

        lock (_downloadGate)
        {
            if (_activeDownloadSequence != downloadSequence)
            {
                return;
            }

            _activeDownloadHash = null;
            _activeDownloadSequence = 0;
        }
    }

    private void ScheduleOptimizationCompletionReapply(Guid applicationBase, CharacterData charaData, IReadOnlyCollection<string> textureHashes, IReadOnlyCollection<string> modelHashes, CancellationToken cancellationToken)
    {
        if (textureHashes.Count == 0 && modelHashes.Count == 0)
        {
            return;
        }

        var targetHash = charaData.DataHash.Value;
        _ = Task.Run(async () =>
        {
            try
            {
                if (textureHashes.Count > 0)
                {
                    await _textureDownscaleService.WaitForPendingJobsAsync(textureHashes, cancellationToken).ConfigureAwait(false);
                }

                if (modelHashes.Count > 0)
                {
                    await _modelDecimationService.WaitForPendingJobsAsync(modelHashes, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "[BASE-{appBase}] Failed waiting for optimization completion for {handler}", applicationBase, GetLogIdentifier());
                return;
            }

            if (cancellationToken.IsCancellationRequested || !IsVisible || IsPaused() || !CanApplyNow())
            {
                return;
            }

            var cachedData = _cachedData;
            if (cachedData is null || !string.Equals(cachedData.DataHash.Value, targetHash, StringComparison.Ordinal))
            {
                return;
            }

            Logger.LogDebug("[BASE-{appBase}] Optimization finished for {handler} hash {hash}; scheduling reapply", applicationBase, GetLogIdentifier(), targetHash);
            _pendingModReapply = true;
            TryApplyPendingReapplyNow();
            SchedulePendingReapply();
        });
    }

    private void InvalidateLocalState(string reason)
    {
        if (_stateInvalidated)
        {
            return;
        }

        _stateInvalidated = true;
        Logger.LogDebug("Invalidating local apply state for {handler}: {reason}", GetLogIdentifier(), reason);
    }

    private void RestoreApplyIntent(bool consumedForceApplyMods, bool consumedRedrawOnNextApplication)
    {
        if (!consumedForceApplyMods && !consumedRedrawOnNextApplication)
        {
            return;
        }

        if (consumedForceApplyMods)
        {
            _forceApplyMods = true;
        }

        if (consumedRedrawOnNextApplication)
        {
            _redrawOnNextApplication = true;
        }
    }

    private async Task ApplyCharacterDataAsync(Guid applicationBase, GameObjectHandler handlerForApply, CharacterData charaData, Dictionary<ObjectKind, HashSet<PlayerChanges>> updatedData, bool updateModdedPaths, bool updateManip,
        Dictionary<(string GamePath, string? Hash), string> moddedPaths, CancellationToken token, bool consumedForceApplyMods, bool consumedRedrawOnNextApplication)
    {
        var applyCompletedSuccessfully = false;
        try
        {
            _applicationId = Guid.NewGuid();
            Logger.LogDebug("[BASE-{applicationId}] Starting application task for {handler}: {appId}", applicationBase, GetLogIdentifier(), _applicationId);

            Logger.LogDebug("[{applicationId}] Waiting for initial draw for for {handler}", _applicationId, handlerForApply);
            await _dalamudUtil.WaitWhileCharacterIsDrawing(Logger, handlerForApply, _applicationId, 30000, token).ConfigureAwait(false);
            if (handlerForApply.Address != nint.Zero)
            {
                var fullyLoaded = await _actorObjectService.WaitForFullyLoadedAsync(handlerForApply.Address, token, FullyLoadedTimeoutMsPlayer).ConfigureAwait(false);
                if (!fullyLoaded)
                {
                    InvalidateLocalState("Actor did not fully load before customization apply");
                    Logger.LogDebug("[BASE-{applicationId}] Timed out waiting for {handler} to fully load, caching data for later application",
                        applicationBase, GetLogIdentifier());
                    _pendingModReapply = true;
                    _cachedData = charaData;
                    SchedulePendingReapply();
                    _pairStateCache.Store(Ident, charaData);
                    RecordFailure("Actor not fully loaded within timeout", "FullyLoadedTimeout");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }
            }

            token.ThrowIfCancellationRequested();

            Guid penumbraCollection = Guid.Empty;
            if (updateModdedPaths || updateManip)
            {
                penumbraCollection = await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
                if (penumbraCollection == Guid.Empty)
                {
                    InvalidateLocalState("Penumbra collection unavailable during apply");
                    Logger.LogTrace("[BASE-{applicationId}] Penumbra collection unavailable for {handler}, caching data for later application", applicationBase, GetLogIdentifier());
                    _pendingModReapply = true;
                    _cachedData = charaData;
                    SchedulePendingReapply();
                    _pairStateCache.Store(Ident, charaData);
                    RecordFailure("Penumbra collection unavailable", "PenumbraUnavailable");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }
            }

            if (updateModdedPaths)
            {
                var objIndex = await _dalamudUtil.RunOnFrameworkThread(() =>
                {
                    var gameObject = handlerForApply.GetGameObject();
                    return gameObject?.ObjectIndex;
                }).ConfigureAwait(false);

                if (!objIndex.HasValue)
                {
                    InvalidateLocalState("Game object not available during apply");
                    Logger.LogDebug("[BASE-{applicationId}] GameObject not available for {handler}, caching data for later application", applicationBase, GetLogIdentifier());
                    _pendingModReapply = true;
                    _cachedData = charaData;
                    SchedulePendingReapply();
                    _pairStateCache.Store(Ident, charaData);
                    RecordFailure("Game object not available for application", "GameObjectUnavailable");
                    RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                    return;
                }

                await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, penumbraCollection, objIndex.Value).ConfigureAwait(false);

                SplitPapMappings(moddedPaths, out var withoutPap, out var papOnly);
                var hasPap = papOnly.Count > 0;

                await _ipcManager.Penumbra.SetTemporaryModsAsync(
                    Logger, _applicationId, penumbraCollection,
                    withoutPap.ToDictionary(k => k.Key.GamePath, k => k.Value, StringComparer.Ordinal))
                    .ConfigureAwait(false);

                if (hasPap)
                {
                    var removedPap = await StripIncompatiblePapAsync(handlerForApply, charaData, papOnly, token).ConfigureAwait(false);
                    if (removedPap > 0)
                    {
                        Logger.LogTrace("[{applicationId}] Removed {removedPap} incompatible PAP mappings found for {handler}", _applicationId, removedPap, GetLogIdentifier());
                    }

                    var merged = new Dictionary<(string GamePath, string? Hash), string>(withoutPap, withoutPap.Comparer);
                    foreach (var kv in papOnly)
                        merged[kv.Key] = kv.Value;

                    await _ipcManager.Penumbra.SetTemporaryModsAsync(
                        Logger, _applicationId, penumbraCollection,
                        merged.ToDictionary(k => k.Key.GamePath, k => k.Value, StringComparer.Ordinal))
                        .ConfigureAwait(false);
                }

                LastAppliedDataBytes = -1;
                foreach (var path in moddedPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase).Select(v => new FileInfo(v)).Where(p => p.Exists))
                {
                    if (LastAppliedDataBytes == -1) LastAppliedDataBytes = 0;

                    LastAppliedDataBytes += path.Length;
                }
            }

            if (updateManip)
            {
                await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, _applicationId, penumbraCollection, charaData.ManipulationData).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();

            var playerApplied = true;
            foreach (var kind in updatedData)
            {
                var applied = await ApplyCustomizationDataAsync(_applicationId, kind, charaData, token).ConfigureAwait(false);
                if (kind.Key == ObjectKind.Player)
                {
                    playerApplied = applied;
                    if (!applied)
                    {
                        Logger.LogDebug("[{applicationId}] Player customization apply failed for {handler}, scheduling reapply", _applicationId, GetLogIdentifier());
                    }
                }
                else if (applied)
                {
                    ClearOwnedObjectRetry(kind.Key);
                }
                else
                {
                    ScheduleOwnedObjectRetry(kind.Key, kind.Value);
                }
                token.ThrowIfCancellationRequested();
            }

            if (!playerApplied)
            {
                InvalidateLocalState("Player customization apply failed");
                _pendingModReapply = true;
                _cachedData = charaData;
                SchedulePendingReapply();
                _pairStateCache.Store(Ident, charaData);
                RecordFailure("Player customization apply failed", "PlayerApplyFailed");
                RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
                return;
            }

            _cachedData = charaData;
            _lastAppliedData = charaData;
            _forceApplyCustomization = false;
            _forceApplyMods = false;
            _pairStateCache.Store(Ident, charaData);
            if (LastAppliedApproximateVRAMBytes < 0 || LastAppliedApproximateEffectiveVRAMBytes < 0)
            {
                _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, charaData, new List<DownloadFileTransfer>());
            }

            if (LastAppliedDataTris < 0 || LastAppliedApproximateEffectiveTris < 0)
            {
                await _playerPerformanceService.CheckTriangleUsageThresholds(this, charaData).ConfigureAwait(false);
            }

            StorePerformanceMetrics(charaData);
            _lastSuccessfulApplyAt = DateTime.UtcNow;
            _stateInvalidated = false;
            ClearFailureState();
            applyCompletedSuccessfully = true;
            Logger.LogDebug("[{applicationId}] Application finished", _applicationId);
        }
        catch (OperationCanceledException)
        {
            InvalidateLocalState("Application canceled");
            Logger.LogDebug("[{applicationId}] Application cancelled for {handler}", _applicationId, GetLogIdentifier());
            _pendingModReapply = true;
            _cachedData = charaData;
            SchedulePendingReapply();
            _pairStateCache.Store(Ident, charaData);
            RecordFailure("Application cancelled", "Cancellation");
            RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
        }
        catch (Exception ex)
        {
            InvalidateLocalState("Application exception");
            RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
            if (ex is AggregateException aggr && aggr.InnerExceptions.Any(e => e is ArgumentNullException))
            {
                IsVisible = false;
                _forceApplyMods = true;
                _cachedData = charaData;
                _pairStateCache.Store(Ident, charaData);
                Logger.LogDebug("[{applicationId}] Cancelled, player turned null during application", _applicationId);
            }
            else
            {
                Logger.LogWarning(ex, "[{applicationId}] Cancelled", _applicationId);
            }
            _pendingModReapply = true;
            _cachedData = charaData;
            SchedulePendingReapply();
            _pairStateCache.Store(Ident, charaData);
            RecordFailure($"Application failed: {ex.Message}", "Exception");
        }
        finally
        {
            if (!applyCompletedSuccessfully)
            {
                RestoreApplyIntent(consumedForceApplyMods, consumedRedrawOnNextApplication);
            }
        }
    }

    private void FrameworkUpdate()
    {
        if (string.IsNullOrEmpty(PlayerName) && _charaHandler is null)
        {
            var now = DateTime.UtcNow;
            if (now < _nextActorLookupUtc)
            {
                return;
            }

            _nextActorLookupUtc = now + ActorLookupInterval;
            var pc = _dalamudUtil.FindPlayerByNameHash(Ident);
            if (pc == default((string, nint))) return;
            Logger.LogDebug("One-Time Initializing {handler}", GetLogIdentifier());
            Initialize(pc.Name, pc.Address);
            Logger.LogDebug("One-Time Initialized {handler}", GetLogIdentifier());
            Mediator.Publish(new EventMessage(new Event(PlayerName, GetPrimaryUserData(), nameof(PairHandlerAdapter), EventSeverity.Informational,
                $"Initializing User For Character {pc.Name}")));
        }

        TryHandleVisibilityUpdate();
    }

    private void TryHandleVisibilityUpdate()
    {
        if (!_actorObjectService.HooksActive)
        {
            if (_charaHandler?.Address != nint.Zero && !IsVisible && !IsPaused())
            {
                HandleVisibilityGain(Guid.NewGuid());
            }
            else if (_charaHandler?.Address == nint.Zero && IsVisible)
            {
                HandleVisibilityLoss(logChange: true);
            }
        }

        TryApplyQueuedData();

        if (_pendingModReapply && IsVisible && !IsApplying && LastReceivedCharacterData is not null)
        {
            SchedulePendingReapply();
        }
    }

    private void HandleVisibilityGain(Guid appData)
    {
		if (BlockIfBlacklisted(nameof(TryHandleVisibilityUpdate)))
			return;
		IsVisible = true;
        if (_cachedData is not null)
        {
            var cachedData = _cachedData;
            Logger.LogTrace("[BASE-{appBase}] {handler} visibility changed, now: {visi}, cached data exists", appData, GetLogIdentifier(), IsVisible);

            if (!IsPaused())
            {
                RequestApplyCharacterData(
                    appData,
                    cachedData!,
                    forceApplyCustomization: true,
                    source: nameof(HandleVisibilityGain));
            }
        }
        else if (LastReceivedCharacterData is not null)
        {
            Logger.LogTrace("[BASE-{appBase}] {handler} visibility changed, now: {visi}, last received data exists", appData, GetLogIdentifier(), IsVisible);

            if (!IsPaused())
            {
                RequestApplyLastReceived(forced: true, source: nameof(HandleVisibilityGain));
            }
        }
        else
        {
            Logger.LogTrace("{handler} visibility changed, now: {visi}, no cached or received data exists", GetLogIdentifier(), IsVisible);
        }
    }

    private void HandleVisibilityLoss(bool logChange, string? cancellationReason = null)
    {
        IsVisible = false;
        _lastVisibilityLossReason = cancellationReason;
        _lastVisibilityLossAt = DateTime.UtcNow;
        InvalidateLocalState(cancellationReason ?? "visibility lost");
        ClearAllOwnedObjectRetries();
        _pendingReapplyCts?.CancelDispose();
        _pendingReapplyCts = null;
        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;
        LogDownloadCancellation(cancellationReason ?? "visibility lost");
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;
        _charaHandler?.Invalidate();
        _currentTrackedAddress = nint.Zero;
        _pendingLastKnownAdopt = _lastKnownAddress != nint.Zero;
        SubscribeAddressTracking();
        if (logChange)
        {
            Logger.LogTrace("{handler} visibility changed, now: {visi}", GetLogIdentifier(), IsVisible);
        }
    }

    private void Initialize(string name, nint address)
    {
        PlayerName = name;
        UpdateLastKnownActor(address, name);
        _charaHandler = _gameObjectHandlerFactory.Create(ObjectKind.Player, GetValidatedActorAddress, isWatched: false).GetAwaiter().GetResult();
        UpdateLastKnownActor(_charaHandler.Address, name);

        var user = GetPrimaryUserData();
        if (!string.IsNullOrEmpty(user.UID))
        {
            _serverConfigManager.AutoPopulateNoteForUid(user.UID, name);
        }

        EnsureReadyMessageSubscriptions();

        var handlerForAssign = _charaHandler;
        _ = Task.Run(async () =>
        {
            if (handlerForAssign is null)
            {
                return;
            }

            var penumbraCollection = await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
            if (penumbraCollection == Guid.Empty)
            {
                return;
            }

            var objIndex = await _dalamudUtil.RunOnFrameworkThread(() => handlerForAssign.GetGameObject()?.ObjectIndex)
                .ConfigureAwait(false);
            if (objIndex.HasValue)
            {
                await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, penumbraCollection, objIndex.Value)
                    .ConfigureAwait(false);
            }
        });
    }

    private void EnsureReadyMessageSubscriptions()
    {
        lock (_readyMessageSubscriptionGate)
        {
            if (_readyMessageSubscriptionsRegistered)
            {
                return;
            }

            Mediator.Subscribe<HonorificReadyMessage>(this, _message =>
            {
                var honorificData = _cachedData?.HonorificData;
                if (string.IsNullOrEmpty(honorificData))
                    return;

                _ = ReapplyHonorificAsync(honorificData);
            });

            Mediator.Subscribe<PetNamesReadyMessage>(this, _message =>
            {
                var petNamesData = _cachedData?.PetNamesData;
                if (string.IsNullOrEmpty(petNamesData))
                    return;

                _ = ReapplyPetNamesAsync(petNamesData);
            });

            _readyMessageSubscriptionsRegistered = true;
        }
    }

    private async Task ReapplyHonorificAsync(string honorificData)
    {
        Logger.LogTrace("Reapplying Honorific data for {handler}", GetLogIdentifier());
        await _ipcManager.Honorific.SetTitleAsync(PlayerCharacter, honorificData).ConfigureAwait(false);
    }

    private async Task ReapplyPetNamesAsync(string petNamesData)
    {
        Logger.LogTrace("Reapplying Pet Names data for {handler}", GetLogIdentifier());
        await _ipcManager.PetNames.SetPlayerData(PlayerCharacter, petNamesData).ConfigureAwait(false);
    }

    private async Task RevertCustomizationDataAsync(ObjectKind objectKind, string name, Guid applicationId, CancellationToken cancelToken)
    {
        nint address = PlayerCharacter != nint.Zero ? PlayerCharacter : GetValidatedActorAddress();
        if (address == nint.Zero) return;

        var alias = GetPrimaryAliasOrUid();
        Logger.LogDebug("[{applicationId}] Reverting all Customization for {alias}/{name} {objectKind}", applicationId, alias, name, objectKind);

        TryTakeCustomizeId(objectKind, out var customizeId);

        if (objectKind == ObjectKind.Player)
        {
            using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () => address, isWatched: false).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("[{applicationId}] Restoring Customization and Equipment for {alias}/{name}", applicationId, alias, name);
            await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("[{applicationId}] Restoring Heels for {alias}/{name}", applicationId, alias, name);
            await _ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("[{applicationId}] Restoring C+ for {alias}/{name}", applicationId, alias, name);
            await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
            tempHandler.CompareNameAndThrow(name);
            Logger.LogDebug("[{applicationId}] Restoring Honorific for {alias}/{name}", applicationId, alias, name);
            await _ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
            Logger.LogDebug("[{applicationId}] Restoring Moodles for {alias}/{name}", applicationId, alias, name);
            await RevertMoodlesAsync(address).ConfigureAwait(false);
            Logger.LogDebug("[{applicationId}] Restoring Pet Nicknames for {alias}/{name}", applicationId, alias, name);
            await _ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
        }
        else if (objectKind == ObjectKind.MinionOrMount)
        {
            var minionOrMount = await _dalamudUtil.GetMinionOrMountAsync(address).ConfigureAwait(false);
            if (minionOrMount != nint.Zero)
            {
                await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.MinionOrMount, () => minionOrMount, isWatched: false).ConfigureAwait(false);
                await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
        else if (objectKind == ObjectKind.Pet)
        {
            var pet = await _dalamudUtil.GetPetAsync(address).ConfigureAwait(false);
            if (pet != nint.Zero)
            {
                await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Pet, () => pet, isWatched: false).ConfigureAwait(false);
                await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
        else if (objectKind == ObjectKind.Companion)
        {
            var companion = await _dalamudUtil.GetCompanionAsync(address).ConfigureAwait(false);
            if (companion != nint.Zero)
            {
                await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
                using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Companion, () => companion, isWatched: false).ConfigureAwait(false);
                await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
                await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
            }
        }
    }

    private List<FileReplacementData> TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, out Dictionary<(string GamePath, string? Hash), string> moddedDictionary, CancellationToken token)
    {
        Stopwatch st = Stopwatch.StartNew();
        ConcurrentBag<FileReplacementData> missingFiles = [];
        moddedDictionary = [];
        ConcurrentDictionary<(string GamePath, string? Hash), string> outputDict = new();
        var hasMigrationChanges = 0;
        bool skipDownscaleForPair = ShouldSkipDownscale();
        bool skipDecimationForPair = ShouldSkipDecimation();

        try
        {
            RefreshPapBlockCacheIfAnimSettingsChanged();

            var replacementList = charaData.FileReplacements.SelectMany(k => k.Value.Where(v => string.IsNullOrEmpty(v.FileSwapPath))).ToList();

            if (_configService.Current.BlockCharacterLegacyShpk)
            {
                foreach (var item in replacementList)
                {
                    item.GamePaths = item.GamePaths
                        .Where(p => !Path.GetFileName(p).Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                }
                replacementList.RemoveAll(r => r.GamePaths.Length == 0);
            }

            Parallel.ForEach(replacementList, new ParallelOptions
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = 4
            },
            (item) =>
            {
                token.ThrowIfCancellationRequested();

                var resolved = TryResolveReplacementPaths(
                    applicationBase,
                    item,
                    outputDict,
                    skipDownscaleForPair,
                    skipDecimationForPair,
                    removeExistingEntries: false,
                    out var migrated);

                if (migrated)
                {
                    Interlocked.Exchange(ref hasMigrationChanges, 1);
                }

                if (!resolved)
                {
                    Logger.LogTrace("Missing file: {hash}", item.Hash);
                    missingFiles.Add(item);
                }
            });

            moddedDictionary = outputDict.ToDictionary(k => k.Key, k => k.Value);

            foreach (var item in charaData.FileReplacements.SelectMany(k => k.Value.Where(v => !string.IsNullOrEmpty(v.FileSwapPath))).ToList())
            {
                foreach (var gamePath in item.GamePaths)
                {
                    Logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Logger.LogTrace("[BASE-{appBase}] Modded path calculation cancelled", applicationBase);
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements", applicationBase);
        }

        if (hasMigrationChanges != 0)
        {
            _fileDbManager.WriteOutFullCsv();
        }

        st.Stop();
        Logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}", applicationBase, st.ElapsedMilliseconds, missingFiles.Count, moddedDictionary.Keys.Count);
        return [.. missingFiles];
    }

    private List<FileReplacementData> RecalculateMissingModdedEntries(
        Guid applicationBase,
        List<FileReplacementData> replacementsToRecheck,
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary,
        bool skipDownscaleForPair,
        bool skipDecimationForPair,
        CancellationToken token)
    {
        if (replacementsToRecheck.Count == 0)
        {
            return replacementsToRecheck;
        }

        var stillMissing = new List<FileReplacementData>(replacementsToRecheck.Count);
        var hasMigrationChanges = false;

        foreach (var item in replacementsToRecheck)
        {
            token.ThrowIfCancellationRequested();

            var resolved = TryResolveReplacementPaths(
                applicationBase,
                item,
                moddedDictionary,
                skipDownscaleForPair,
                skipDecimationForPair,
                removeExistingEntries: true,
                out var migrated);

            hasMigrationChanges |= migrated;
            if (!resolved)
            {
                stillMissing.Add(item);
            }
        }

        if (hasMigrationChanges)
        {
            _fileDbManager.WriteOutFullCsv();
        }

        Logger.LogTrace("[BASE-{appBase}] Rechecked {rechecked} replacement hashes, still missing: {missing}",
            applicationBase,
            replacementsToRecheck.Count,
            stillMissing.Count);

        return stillMissing;
    }

    private bool TryResolveReplacementPaths(
        Guid applicationBase,
        FileReplacementData item,
        IDictionary<(string GamePath, string? Hash), string> outputDict,
        bool skipDownscaleForPair,
        bool skipDecimationForPair,
        bool removeExistingEntries,
        out bool hasMigrationChanges)
    {
        hasMigrationChanges = false;

        if (string.IsNullOrWhiteSpace(item.Hash))
        {
            Logger.LogTrace("[BASE-{appBase}] Skipping replacement with empty hash for paths: {paths}", applicationBase, string.Join(", ", item.GamePaths));
            return true;
        }

        if (removeExistingEntries)
        {
            foreach (var gamePath in item.GamePaths)
            {
                outputDict.Remove((gamePath, item.Hash));
            }
        }

        var fileCache = _fileDbManager.GetFileCacheByHash(item.Hash);
        if (fileCache is not null && !File.Exists(fileCache.ResolvedFilepath))
        {
            Logger.LogTrace("[BASE-{appBase}] Cached path {Path} missing on disk for hash {Hash}, removing cache entry", applicationBase, fileCache.ResolvedFilepath, item.Hash);
            _fileDbManager.RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            fileCache = null;
        }

        if (fileCache is null)
        {
            return false;
        }

        if (string.IsNullOrEmpty(new FileInfo(fileCache.ResolvedFilepath).Extension))
        {
            var anyGamePath = item.GamePaths.FirstOrDefault();
            if (!string.IsNullOrEmpty(anyGamePath))
            {
                var ext = Path.GetExtension(anyGamePath);
                var extNoDot = ext.StartsWith('.') ? ext[1..] : ext;
                if (!string.IsNullOrEmpty(extNoDot))
                {
                    fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, extNoDot);
                    hasMigrationChanges = true;
                }
            }
        }

        var mode = _configService.Current.AnimationValidationMode;
        foreach (var gamePath in item.GamePaths)
        {
            if (mode != AnimationValidationMode.Unsafe
                && gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)
                && _blockedPapHashes.ContainsKey(item.Hash))
            {
                continue;
            }

            var preferredPath = fileCache.ResolvedFilepath;
            if (!skipDownscaleForPair && gamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase))
            {
                preferredPath = _textureDownscaleService.GetPreferredPath(item.Hash, preferredPath);
            }

            if (!skipDecimationForPair && gamePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            {
                preferredPath = _modelDecimationService.GetPreferredPath(item.Hash, preferredPath, gamePath);
            }

            outputDict[(gamePath, item.Hash)] = preferredPath;
        }

        return true;
    }

    private async Task PauseInternalAsync()
    {
        try
        {
            if (!_hardPauseRequested)
            {
                return;
            }

            Logger.LogDebug("Pausing handler {handler}", GetLogIdentifier());
            DisableSync();
            _wasRevertedOnPause = false;

            if (_charaHandler is null || _charaHandler.Address == nint.Zero)
            {
                if (IsPaused())
                {
                    IsVisible = false;
                }
                return;
            }

            var applicationId = Guid.NewGuid();
            _applicationCancellationTokenSource ??= new CancellationTokenSource();
            var revertToken = _applicationCancellationTokenSource.Token;
            _wasRevertedOnPause = await RevertToRestoredAsync(applicationId, revertToken).ConfigureAwait(false);
            if (IsPaused())
            {
                IsVisible = false;
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to pause handler {handler}", GetLogIdentifier());
        }
    }

    private async Task ResumeInternalAsync()
    {
        try
        {
            if (_hardPauseRequested)
            {
                return;
            }

            Logger.LogDebug("Resuming handler {handler}", GetLogIdentifier());
            if (_charaHandler is null || _charaHandler.Address == nint.Zero)
            {
                return;
            }

            if (!IsVisible)
            {
                IsVisible = true;
            }

            var forceApply = _wasRevertedOnPause;
            _wasRevertedOnPause = false;

            if (LastReceivedCharacterData is not null)
            {
                ApplyLastReceivedData(forced: forceApply);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resume handler {handler}", GetLogIdentifier());
        }
    }

    private async Task<bool> RevertToRestoredAsync(Guid applicationId, CancellationToken cancelToken)
    {
        var handler = _charaHandler;
        if (handler is null || handler.Address == nint.Zero)
        {
            return false;
        }

        try
        {
            var reverted = false;
            var gameObject = await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                if (handler.Address == nint.Zero)
                {
                    return null;
                }

                return handler.GetGameObject();
            }).ConfigureAwait(false);
            if (gameObject is not Dalamud.Game.ClientState.Objects.Types.ICharacter character)
            {
                return false;
            }
            cancelToken.ThrowIfCancellationRequested();

            if (_ipcManager.Penumbra.APIAvailable)
            {
                var penumbraCollection = await EnsurePenumbraCollectionAsync().ConfigureAwait(false);
                if (penumbraCollection != Guid.Empty)
                {
                    await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, penumbraCollection, character.ObjectIndex).ConfigureAwait(false);
                    await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, applicationId, penumbraCollection, new Dictionary<string, string>(StringComparer.Ordinal)).ConfigureAwait(false);
                    await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, applicationId, penumbraCollection, string.Empty).ConfigureAwait(false);
                    reverted = true;
                }
            }

            var kinds = SnapshotCustomizeKinds();
            if (_cachedData is not null)
            {
                foreach (var kind in _cachedData.FileReplacements.Keys)
                {
                    kinds.Add(kind);
                }
            }

            kinds.Add(ObjectKind.Player);

            var characterName = character.Name.TextValue;
            if (string.IsNullOrEmpty(characterName))
            {
                characterName = character.Name.ToString();
            }
            if (string.IsNullOrEmpty(characterName))
            {
                Logger.LogWarning("[{applicationId}] Failed to determine character name for {handler} while reverting", applicationId, GetLogIdentifier());
                return reverted;
            }

            foreach (var kind in kinds)
            {
                cancelToken.ThrowIfCancellationRequested();
                await RevertCustomizationDataAsync(kind, characterName, applicationId, cancelToken).ConfigureAwait(false);
                reverted = true;
            }

            return reverted;
        }
        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
        {
            Logger.LogDebug("[{applicationId}] Revert canceled for {handler}", applicationId, GetLogIdentifier());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handler {handler} during pause", GetLogIdentifier());
        }

        return false;
    }

    private void DisableSync()
    {
        InvalidateLocalState("sync disabled");
        LogDownloadCancellation("sync disabled");
        _downloadCancellationTokenSource = _downloadCancellationTokenSource?.CancelRecreate();
        _applicationCancellationTokenSource = _applicationCancellationTokenSource?.CancelRecreate();
    }

    private void EnableSync()
    {
        TryApplyQueuedData();

        if (_pendingModReapply && LastReceivedCharacterData is not null && !IsApplying && !HasActiveOrQueuedDownload() && CanApplyNow())
        {
            ApplyLastReceivedData(forced: true);
        }
        else if (_pendingModReapply && LastReceivedCharacterData is not null)
        {
            SchedulePendingReapply();
        }
    }

    private void SchedulePendingReapply()
    {
        if (!_pendingModReapply || LastReceivedCharacterData is null)
            return;

        lock (_pendingReapplyGate)
        {
            if (!_pendingReapplyTask.IsCompleted)
            {
                return;
            }

            _pendingReapplyCts = _pendingReapplyCts.CancelRecreate() ?? new CancellationTokenSource();
            var token = _pendingReapplyCts.Token;
            _pendingReapplyTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                    if (token.IsCancellationRequested)
                        return;

                    if (!_pendingModReapply || !IsVisible || IsApplying || HasActiveOrQueuedDownload() || LastReceivedCharacterData is null || !CanApplyNow())
                        return;

                    ApplyLastReceivedData(forced: true);
                }
                catch (OperationCanceledException)
                {
                    // expected when the pending reapply gets canceled
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "Failed to reapply pending data for {handler}", GetLogIdentifier());
                }
            });
        }
    }

    private void TryApplyPendingReapplyNow()
    {
        if (!_pendingModReapply || LastReceivedCharacterData is null || !IsVisible || IsApplying || HasActiveOrQueuedDownload() || !CanApplyNow())
            return;

        if (_charaHandler is null || PlayerCharacter == nint.Zero)
            return;

        RequestApplyLastReceived(forced: true, source: nameof(TryApplyPendingReapplyNow));
    }

    private bool HasActiveOrQueuedDownload()
    {
        return _activeDownloadSequence != 0
            || _pairDownloadTask is { IsCompleted: false }
            || _downloadManager.IsDownloadingFor(_charaHandler);
    }

    private void TryApplyQueuedData()
    {
        var pending = _dataReceivedInDowntime;
        if (pending is null || !IsVisible || IsPaused())
        {
            return;
        }

        if (!CanApplyNow())
        {
            return;
        }

        _dataReceivedInDowntime = null;
        RequestApplyCharacterData(
            pending.ApplicationId,
            pending.CharacterData,
            pending.Forced,
            source: nameof(TryApplyQueuedData));
    }

    private void HandleActorAddressTracked(ActorAddressTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (msg.ObjectKind != DalamudObjectKind.Player)
        {
            return;
        }

        if (string.IsNullOrEmpty(Ident))
        {
            return;
        }

        if (!_actorObjectService.TryGetTrackedDescriptor(msg.Address, out var descriptor)
            && !_actorObjectService.TryResolveDescriptorByAddress(msg.Address, out descriptor))
        {
            return;
        }

        if (!TryResolveDescriptorHashFromAddressLive(descriptor, out var hashedCid))
        {
            return;
        }

        if (!string.Equals(hashedCid, Ident, StringComparison.Ordinal))
        {
            if (_charaHandler is not null && _charaHandler.Address == msg.Address)
            {
                HandleVisibilityLoss(logChange: true, cancellationReason: "hash mismatch");
            }

            return;
        }

        HandleActorTracked(descriptor);
    }

    private void HandleActorAddressUntracked(ActorAddressUntrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
        {
            return;
        }

        if (_charaHandler is null || _charaHandler.Address != msg.Address)
        {
            return;
        }

        HandleVisibilityLoss(logChange: true);
    }

    private void HandleOwnedObjectTracked(OwnedObjectTrackedMessage msg)
    {
        if (msg.Address == nint.Zero)
            return;

        if (msg.OwnedKind == ObjectKind.Player)
            return;

        if (PlayerCharacterId == uint.MaxValue || msg.OwnerEntityId != PlayerCharacterId)
            return;

        lock (_ownedRetryGate)
        {
            if (!_pendingOwnedChanges.TryGetValue(msg.OwnedKind, out var changes) || changes.Count == 0)
                return;
        }

        TriggerOwnedObjectRetry();
    }

    private void TriggerOwnedObjectRetry()
    {
        lock (_ownedRetryGate)
        {
            if (_pendingOwnedChanges.Count == 0)
                return;

            _ownedRetryCts = _ownedRetryCts?.CancelRecreate() ?? new CancellationTokenSource();
            var token = _ownedRetryCts.Token;
            _ownedRetryTask = Task.Run(() => OwnedObjectRetryLoopAsync(token), token);
        }
    }

    private void TryAdoptLastKnownAddress()
    {
        if (!_pendingLastKnownAdopt)
            return;

        _pendingLastKnownAdopt = false;
        if (IsVisible || IsPaused())
            return;

        if (_lastKnownAddress == nint.Zero)
            return;

        if (!_actorObjectService.TryResolveDescriptorByAddress(_lastKnownAddress, out var descriptor))
            return;

        _actorObjectService.AdoptDescriptor(descriptor);
        if (TryResolveDescriptorHash(descriptor, out var hashedCid)
            && string.Equals(hashedCid, Ident, StringComparison.Ordinal))
        {
            HandleActorTracked(descriptor);
        }
    }

    private void HandleActorTracked(ActorObjectService.ActorDescriptor descriptor)
    {
        if (!TryResolveDescriptorHash(descriptor, out var hashedCid))
            return;

        if (!string.Equals(hashedCid, Ident, StringComparison.Ordinal))
            return;

        if (descriptor.Address == nint.Zero)
            return;

        UpdateLastKnownActor(descriptor);
        RefreshTrackedHandler(descriptor);
        QueueActorInitialization(descriptor);
        if (!IsVisible && !IsPaused())
        {
            HandleVisibilityGain(Guid.NewGuid());
        }
    }

    public PairVisibilityDebugInfo GetVisibilityDebugInfo()
    {
        var handlerAddress = _charaHandler?.Address ?? nint.Zero;
        var currentTracked = _currentTrackedAddress;
        var lastKnown = _lastKnownAddress;
        var lastKnownName = _lastKnownName;
        var hooksActive = _actorObjectService.HooksActive;
        var trackedByHash = nint.Zero;
        if (!string.IsNullOrEmpty(Ident)
            && _actorObjectService.TryGetTrackedActorByHash(Ident, out var byHash))
        {
            trackedByHash = byHash.Address;
        }

        var isTracked = false;
        string? resolvedHash = null;
        if (handlerAddress != nint.Zero
            && _actorObjectService.TryGetTrackedDescriptor(handlerAddress, out var tracked))
        {
            isTracked = true;
            if (TryResolveDescriptorHashFromAddress(tracked, out var resolved))
                resolvedHash = resolved;
        }

        return new PairVisibilityDebugInfo(
            hooksActive,
            handlerAddress,
            currentTracked,
            lastKnown,
            lastKnownName,
            isTracked,
            trackedByHash,
            resolvedHash,
            _lastVisibilityLossReason,
            _lastVisibilityLossAt);
    }

    private void SubscribeAddressTracking()
    {
        lock (_addressTrackingGate)
        {
            if (_addressTrackingSubscribed)
            {
                return;
            }

            Mediator.Subscribe<ActorAddressTrackedMessage>(this, msg => HandleActorAddressTracked(msg));
            _addressTrackingSubscribed = true;
        }
    }

    private bool TryResolveActorOnDemand()
    {
        if (IsPaused())
            return false;

        if (string.IsNullOrEmpty(Ident))
            return false;

        if (_actorObjectService.TryGetVisibleActorByHash(Ident, out var descriptor)
            && descriptor.Address != nint.Zero)
        {
            if (IsVisible && _currentTrackedAddress == descriptor.Address)
                return true;

            HandleActorTracked(descriptor);
            return true;
        }

        if (IsVisible)
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "not in snapshot");
        }

        return false;
    }

    private nint GetValidatedActorAddress()
    {
        var address = _currentTrackedAddress;
        if (address == nint.Zero)
            return nint.Zero;

        if (_actorObjectService.HooksActive
            && _actorObjectService.TryGetTrackedDescriptor(address, out var descriptor))
        {
            return TryResolveDescriptorHash(descriptor, out var hash)
                && string.Equals(hash, Ident, StringComparison.Ordinal)
                ? address
                : nint.Zero;
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(address, out var resolvedHash)
            && string.Equals(resolvedHash, Ident, StringComparison.Ordinal))
        {
            return address;
        }

        return nint.Zero;
    }

    private void QueueActorInitialization(ActorObjectService.ActorDescriptor descriptor)
    {
        lock (_actorInitializationGate)
        {
            _pendingActorDescriptor = descriptor;
            if (_actorInitializationInProgress)
            {
                return;
            }

            _actorInitializationInProgress = true;
        }

        _ = Task.Run(InitializeFromTrackedAsync);
    }

    private async Task InitializeFromTrackedAsync()
    {
        try
        {
            await ActorInitializationLimiter.WaitAsync().ConfigureAwait(false);
            while (true)
            {
                ActorObjectService.ActorDescriptor? descriptor;
                lock (_actorInitializationGate)
                {
                    descriptor = _pendingActorDescriptor;
                    _pendingActorDescriptor = null;
                }

                if (!descriptor.HasValue)
                {
                    break;
                }

                if (_frameworkUpdateSubscribed && _actorObjectService.HooksActive)
                {
                    Mediator.Unsubscribe<FrameworkUpdateMessage>(this);
                    _frameworkUpdateSubscribed = false;
                }

                if (string.IsNullOrEmpty(PlayerName) || _charaHandler is null)
                {
                    Logger.LogDebug("Actor tracked for {handler}, initializing from hook", GetLogIdentifier());
                    Initialize(descriptor.Value.Name, descriptor.Value.Address);
                    Mediator.Publish(new EventMessage(new Event(PlayerName, GetPrimaryUserData(), nameof(PairHandlerAdapter), EventSeverity.Informational,
                        $"Initializing User For Character {descriptor.Value.Name}")));
                }

                RefreshTrackedHandler(descriptor.Value);
                TryHandleVisibilityUpdate();
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to initialize {handler} from tracked actor", GetLogIdentifier());
        }
        finally
        {
            ActorInitializationLimiter.Release();
            lock (_actorInitializationGate)
            {
                _actorInitializationInProgress = false;
                if (_pendingActorDescriptor.HasValue)
                {
                    _actorInitializationInProgress = true;
                    _ = Task.Run(InitializeFromTrackedAsync);
                }
            }
        }
    }

    private void RefreshTrackedHandler(ActorObjectService.ActorDescriptor descriptor)
    {
        if (_charaHandler is null)
            return;

        if (descriptor.Address == nint.Zero)
            return;

        if (_charaHandler.Address == descriptor.Address)
            return;

        _charaHandler.Refresh();
    }

    private bool TryConstructHandlerFromTracking()
    {
        if (_charaHandler is not null && PlayerCharacter != IntPtr.Zero)
            return true;

        if (string.IsNullOrEmpty(Ident))
            return false;

        ActorObjectService.ActorDescriptor descriptor;
        if (!_actorObjectService.TryGetVisibleActorByHash(Ident, out descriptor)
            && !_actorObjectService.TryGetTrackedActorByHash(Ident, out descriptor))
            return false;

        if (!TryResolveDescriptorHashFromAddressLive(descriptor, out var liveHash)
            || !string.Equals(liveHash, Ident, StringComparison.Ordinal))
            return false;

        Logger.LogDebug("Constructinjg handler for {handler} from tracked actor addr=0x{addr:X}", GetLogIdentifier(), descriptor.Address);
        Initialize(descriptor.Name, descriptor.Address);
        UpdateLastKnownActor(descriptor);

        return _charaHandler is not null && PlayerCharacter != IntPtr.Zero;
    }

    private bool TryResolveDescriptorHashFromAddress(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Player || descriptor.Address == nint.Zero)
            return false;

        if ((_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved)
            || _actorObjectService.TryGetHashedCidFromAddress(descriptor.Address, out resolved))
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        hashedCid = descriptor.HashedContentId ?? string.Empty;
        return !string.IsNullOrEmpty(hashedCid);
    }

    private bool TryResolveDescriptorHashFromAddressLive(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        hashedCid = string.Empty;
        if (descriptor.ObjectKind != DalamudObjectKind.Player || descriptor.Address == nint.Zero)
            return false;

        if (_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        if (_actorObjectService.TryGetHashedCidFromAddress(descriptor.Address, out resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        return false;
    }

    private bool TryResolveDescriptorHash(ActorObjectService.ActorDescriptor descriptor, out string hashedCid)
    {
        if (descriptor.ObjectKind != DalamudObjectKind.Player || descriptor.Address == nint.Zero)
        {
            hashedCid = string.Empty;
            return false;
        }

        if (_dalamudUtil.TryGetHashedCIDFromAddress(descriptor.Address, out var resolved)
            && !string.IsNullOrEmpty(resolved))
        {
            hashedCid = resolved;
            return true;
        }

        hashedCid = descriptor.HashedContentId ?? string.Empty;
        return !string.IsNullOrEmpty(hashedCid);
    }

    private void UpdateLastKnownActor(ActorObjectService.ActorDescriptor descriptor)
    {
        _currentTrackedAddress = descriptor.Address;
        _lastKnownAddress = descriptor.Address;
        _lastKnownObjectIndex = descriptor.ObjectIndex;
        if (!string.IsNullOrEmpty(descriptor.Name))
        {
            _lastKnownName = descriptor.Name;
        }
    }

    private void UpdateLastKnownActor(nint address, string? name)
    {
        if (address != nint.Zero)
        {
            _currentTrackedAddress = address;
            _lastKnownAddress = address;
        }

        if (!string.IsNullOrEmpty(name))
        {
            _lastKnownName = name;
        }
    }

    private void RefreshPapBlockCacheIfAnimSettingsChanged()
    {
        var cfg = _configService.Current;

        if (cfg.AnimationValidationMode != _lastAnimMode
            || cfg.AnimationAllowOneBasedShift != _lastAllowOneBasedShift
            || cfg.AnimationAllowNeighborIndexTolerance != _lastAllowNeighborTolerance)
        {
            _lastAnimMode = cfg.AnimationValidationMode;
            _lastAllowOneBasedShift = cfg.AnimationAllowOneBasedShift;
            _lastAllowNeighborTolerance = cfg.AnimationAllowNeighborIndexTolerance;

            _blockedPapHashes.Clear();
            _dumpedRemoteSkeletonForHash.Clear();

            Logger.LogDebug("{handler}: Cleared blocked PAP cache due to animation setting change (mode={mode}, shift={shift}, neigh={neigh})",
                GetLogIdentifier(), _lastAnimMode, _lastAllowOneBasedShift, _lastAllowNeighborTolerance);
        }
    }

    private static void SplitPapMappings(
        Dictionary<(string GamePath, string? Hash), string> moddedPaths,
        out Dictionary<(string GamePath, string? Hash), string> withoutPap,
        out Dictionary<(string GamePath, string? Hash), string> papOnly)
    {
        withoutPap = new(moddedPaths.Comparer);
        papOnly = new(moddedPaths.Comparer);

        foreach (var kv in moddedPaths)
        {
            var gamePath = kv.Key.GamePath;
            if (gamePath.EndsWith(".pap", StringComparison.OrdinalIgnoreCase))
                papOnly[kv.Key] = kv.Value;
            else
                withoutPap[kv.Key] = kv.Value;
        }
    }

    private async Task<int> StripIncompatiblePapAsync(
        GameObjectHandler handlerForApply,
        CharacterData charaData,
        Dictionary<(string GamePath, string? Hash), string> papOnly,
        CancellationToken token)
    {
        RefreshPapBlockCacheIfAnimSettingsChanged();

        var mode = _configService.Current.AnimationValidationMode;
        var allowBasedShift = _configService.Current.AnimationAllowOneBasedShift;
        var allowNeighborIndex = _configService.Current.AnimationAllowNeighborIndexTolerance;

        if (papOnly.Count == 0)
            return 0;

        int removed = 0;

        var nullHashKeys = papOnly.Keys.Where(k => string.IsNullOrEmpty(k.Hash)).ToList();
        foreach (var k in nullHashKeys)
        {
            papOnly.Remove(k);
            removed++;
        }

        // In Unsafe mode, don't attempt to parse PAPs, validate bones, etc.
        if (mode == AnimationValidationMode.Unsafe || papOnly.Count == 0)
            return removed;

        var groups = papOnly
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key.Hash))
            .GroupBy(kvp => kvp.Key.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parsedByHash = new Dictionary<string, Dictionary<string, List<ushort>>>(StringComparer.OrdinalIgnoreCase);

        foreach (var grp in groups)
        {
            token.ThrowIfCancellationRequested();

            var hash = grp.Key;

            void RemoveAndBlock(string reason, string? papPathForLog = null)
            {
                var keysToRemove = grp.Select(x => x.Key).ToList();
                foreach (var k in keysToRemove)
                    papOnly.Remove(k);

                removed += keysToRemove.Count;

                if (_blockedPapHashes.TryAdd(hash, 0))
                    Logger.LogWarning("Blocked remote PAP (hash {hash}) for {handler}: {reason} (pap={pap})",
                        hash, GetLogIdentifier(), reason, papPathForLog ?? "<none>");

                if (charaData.FileReplacements.TryGetValue(ObjectKind.Player, out var list))
                {
                    list.RemoveAll(r =>
                        string.Equals(r.Hash, hash, StringComparison.OrdinalIgnoreCase) &&
                        r.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));
                }
            }

            var papPath = grp.Select(x => x.Value)
                .FirstOrDefault(p => !string.IsNullOrEmpty(p) && File.Exists(p));

            if (string.IsNullOrEmpty(papPath))
            {
                RemoveAndBlock("PAP file missing on disk");
                continue;
            }

            var fi = new FileInfo(papPath);
            if (fi.Length < 512)
            {
                RemoveAndBlock($"PAP too small ({fi.Length} bytes)", papPath);
                continue;
            }

            byte[]? havokBytes;
            try
            {
                havokBytes = await Task.Run(() => XivDataAnalyzer.ReadHavokBytesFromPap(papPath), token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RemoveAndBlock($"HKX extract threw: {ex.GetType().Name}", papPath);
                continue;
            }

            if (havokBytes is not { Length: > 64 })
            {
                Logger.LogDebug("Skipping PAP bone validation (hash {hash}) for {handler}: HKX extract returned empty/invalid payload (pap={pap})",
                    hash, GetLogIdentifier(), papPath);
                continue;
            }

            Dictionary<string, List<ushort>>? papIndices;

            await _papParseLimiter.WaitAsync(token).ConfigureAwait(false);
            try
            {
                papIndices = await _dalamudUtil.RunOnFrameworkThread(
                        () => _modelAnalyzer.ParseHavokBytesOnFrameworkThread(havokBytes, hash, persistToConfig: false))
                    .ConfigureAwait(false);
            }
            finally
            {
                _papParseLimiter.Release();
            }

            if (papIndices == null)
            {
                Logger.LogDebug("Skipping PAP bone validation (hash {hash}) for {handler}: HKX parse produced no animation container/indices (pap={pap})",
                    hash, GetLogIdentifier(), papPath);
                continue;
            }

            if (papIndices.All(k => k.Value == null || k.Value.Count == 0 || k.Value.Max() <= 105))
                continue;

            parsedByHash[hash] = papIndices;
        }

        var boneIndices = await _dalamudUtil.RunOnFrameworkThread(() => _modelAnalyzer.GetSkeletonBoneIndices(handlerForApply))
            .ConfigureAwait(false);

        if (boneIndices == null || boneIndices.Count == 0)
        {
            if (mode == AnimationValidationMode.Safest)
            {
                Logger.LogWarning("No bone indices for {handler}, blocking all {count} remaining PAPs (Safest mode)",
                    GetLogIdentifier(), papOnly.Count);
                removed += papOnly.Count;
                papOnly.Clear();
            }
            else
            {
                Logger.LogDebug("No bone indices for {handler}, skipping PAP bone validation for {count} remaining PAPs",
                    GetLogIdentifier(), papOnly.Count);
            }

            return removed;
        }

        var localBoneSets = new Dictionary<string, HashSet<ushort>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawKey, list) in boneIndices)
        {
            var key = XivDataAnalyzer.CanonicalizeSkeletonKey(rawKey);
            if (string.IsNullOrEmpty(key) || list == null || list.Count == 0) continue;
            if (!localBoneSets.TryGetValue(key, out var set))
                localBoneSets[key] = set = new HashSet<ushort>();
            foreach (var v in list) set.Add(v);
        }

        if (localBoneSets.Count == 0)
        {
            if (mode == AnimationValidationMode.Safest)
            {
                Logger.LogWarning("No local bone sets for {handler}, blocking all {count} remaining PAPs (Safest mode)",
                    GetLogIdentifier(), papOnly.Count);
                removed += papOnly.Count;
                papOnly.Clear();
            }
            else
            {
                Logger.LogDebug("No local bone sets for {handler}, skipping PAP bone validation for {count} remaining PAPs",
                    GetLogIdentifier(), papOnly.Count);
            }

            return removed;
        }

        var remainingGroups = papOnly
            .Where(kvp => !string.IsNullOrEmpty(kvp.Key.Hash))
            .GroupBy(kvp => kvp.Key.Hash!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var grp in remainingGroups)
        {
            token.ThrowIfCancellationRequested();

            var hash = grp.Key;
            if (!parsedByHash.TryGetValue(hash, out var papIndices))
                continue;

            if (papIndices.All(k => k.Value == null || k.Value.Count == 0 || k.Value.Max() <= 105))
                continue;

            if (XivDataAnalyzer.IsPapCompatible(localBoneSets, papIndices, mode, allowBasedShift, allowNeighborIndex, out var reason))
                continue;

            var keysToRemove = grp.Select(x => x.Key).ToList();
            foreach (var k in keysToRemove) papOnly.Remove(k);
            removed += keysToRemove.Count;

            if (_blockedPapHashes.TryAdd(hash, 0))
                Logger.LogWarning("Blocked remote object PAP (hash {hash}) for {handler}: {reason}",
                    hash, GetLogIdentifier(), reason);

            if (charaData.FileReplacements.TryGetValue(ObjectKind.Player, out var list))
            {
                list.RemoveAll(r =>
                    string.Equals(r.Hash, hash, StringComparison.OrdinalIgnoreCase) &&
                    r.GamePaths.Any(p => p.EndsWith(".pap", StringComparison.OrdinalIgnoreCase)));
            }
        }

        return removed;
    }


    private List<Guid> SnapshotCustomizeIds()
    {
        lock (_customizeIdsGate)
        {
            return _customizeIds.Values.Where(id => id.HasValue)
                .Select(id => id!.Value)
                .Distinct()
                .ToList();
        }
    }

    private HashSet<ObjectKind> SnapshotCustomizeKinds()
    {
        lock (_customizeIdsGate)
        {
            return new HashSet<ObjectKind>(_customizeIds.Keys);
        }
    }

    private bool TryGetCustomizeId(ObjectKind kind, out Guid? customizeId)
    {
        lock (_customizeIdsGate)
        {
            return _customizeIds.TryGetValue(kind, out customizeId);
        }
    }

    private bool TryTakeCustomizeId(ObjectKind kind, out Guid? customizeId)
    {
        lock (_customizeIdsGate)
        {
            if (!_customizeIds.TryGetValue(kind, out customizeId))
            {
                return false;
            }

            _customizeIds.Remove(kind);
            return true;
        }
    }

    private void SetCustomizeId(ObjectKind kind, Guid? customizeId)
    {
        lock (_customizeIdsGate)
        {
            _customizeIds[kind] = customizeId;
        }
    }

    private void RemoveCustomizeId(ObjectKind kind)
    {
        lock (_customizeIdsGate)
        {
            _customizeIds.Remove(kind);
        }
    }

    private async Task ApplyCustomizeAsync(nint address, string customizeData, ObjectKind kind)
    {
        var customizeId = await _ipcManager.CustomizePlus.SetBodyScaleAsync(address, customizeData).ConfigureAwait(false);
        SetCustomizeId(kind, customizeId);
    }

    private async Task RevertCustomizeAsync(Guid? customizeId, ObjectKind kind)
    {
        if (!customizeId.HasValue)
            return;

        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId.Value).ConfigureAwait(false);
        RemoveCustomizeId(kind);
    }
}
