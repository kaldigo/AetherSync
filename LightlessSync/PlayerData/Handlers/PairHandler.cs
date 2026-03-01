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

internal sealed partial class PairHandler : DisposableMediatorSubscriberBase, IPairHandler
{
    private readonly Lock _actorInitializationGate = new();
    private readonly Lock _addressTrackingGate = new();
    private readonly Lock _readyMessageSubscriptionGate = new();
    private readonly Lock _cleanupGate = new();

    private ActorObjectService.ActorDescriptor? _pendingActorDescriptor;
    private bool _actorInitializationInProgress;
    private bool _frameworkUpdateSubscribed;
    private bool _addressTrackingSubscribed;
    private bool _readyMessageSubscriptionsRegistered;
    private nint _currentTrackedAddress;

    private bool _pendingLastKnownAdopt;
    private nint _lastKnownAddress = nint.Zero;
    private ushort _lastKnownObjectIndex = ushort.MaxValue;
    private string? _lastKnownName;

    private sealed record DowntimeData(Guid ApplicationId, CharacterData CharacterData, bool Forced);

    private delegate Task RevertCustomizationOperation(
        PairHandler owner,
        nint playerAddress,
        string name,
        string alias,
        Guid? customizeId,
        Guid applicationId,
        CancellationToken cancelToken);

    private static readonly IReadOnlyDictionary<ObjectKind, RevertCustomizationOperation> _revertCustomizationOperations =
        new Dictionary<ObjectKind, RevertCustomizationOperation>
        {
            [ObjectKind.Player] = static (owner, playerAddress, name, alias, customizeId, applicationId, cancelToken)
                => owner.RevertPlayerCustomizationAsync(playerAddress, name, alias, customizeId, applicationId, cancelToken),
            [ObjectKind.MinionOrMount] = static (owner, playerAddress, _, _, customizeId, applicationId, cancelToken)
                => owner.RevertOwnedObjectCustomizationAsync(ObjectKind.MinionOrMount, playerAddress, customizeId, applicationId, cancelToken),
            [ObjectKind.Pet] = static (owner, playerAddress, _, _, customizeId, applicationId, cancelToken)
                => owner.RevertOwnedObjectCustomizationAsync(ObjectKind.Pet, playerAddress, customizeId, applicationId, cancelToken),
            [ObjectKind.Companion] = static (owner, playerAddress, _, _, customizeId, applicationId, cancelToken)
                => owner.RevertOwnedObjectCustomizationAsync(ObjectKind.Companion, playerAddress, customizeId, applicationId, cancelToken),
        };

    /// <summary> centralizes customize id bookkeeping with one lock and typed helpers </summary>
    private sealed class CustomizeIdStore
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<ObjectKind, Guid?> _values = [];

        public List<Guid> SnapshotIds()
        {
            lock (_gate)
            {
                return _values.Values.Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .Distinct()
                    .ToList();
            }
        }

        public HashSet<ObjectKind> SnapshotKinds()
        {
            lock (_gate)
            {
                return new HashSet<ObjectKind>(_values.Keys);
            }
        }

        public bool TryGet(ObjectKind kind, out Guid? customizeId)
        {
            lock (_gate)
            {
                return _values.TryGetValue(kind, out customizeId);
            }
        }

        public bool TryTake(ObjectKind kind, out Guid? customizeId)
        {
            lock (_gate)
            {
                if (!_values.TryGetValue(kind, out customizeId))
                {
                    return false;
                }

                _values.Remove(kind);
                return true;
            }
        }

        public void Set(ObjectKind kind, Guid? customizeId)
        {
            lock (_gate)
            {
                _values[kind] = customizeId;
            }
        }

        public void Remove(ObjectKind kind)
        {
            lock (_gate)
            {
                _values.Remove(kind);
            }
        }
    }

    private readonly DalamudUtilService               _dalamudUtil;
    private readonly ActorObjectService               _actorObjectService;
    private readonly FileDownloadManager              _downloadManager;
    private readonly FileCacheManager                 _fileDbManager;
    private readonly BlacklistService                 _blacklist;
    private readonly PlayerPerformanceConfigService   _playerPerformanceConfigService;
    private readonly GameObjectHandlerFactory         _gameObjectHandlerFactory;
    private readonly IpcManager                       _ipcManager;
    private readonly IHostApplicationLifetime         _lifetime;
    private readonly PlayerPerformanceService         _playerPerformanceService;
    private readonly PairProcessingLimiter            _pairProcessingLimiter;
    private readonly ServerConfigurationManager       _serverConfigManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly TextureDownscaleService          _textureDownscaleService;
    private readonly ModelDecimationService           _modelDecimationService;
    private readonly PairPerformanceMetricsCache      _performanceMetricsCache;
    private readonly XivDataAnalyzer                  _modelAnalyzer;
    private readonly PenumbraTempCollectionJanitor    _tempCollectionJanitor;
    private readonly PairCleanupService               _cleanupService;
    private readonly IPairRuntimeCoordinator          _runtimeCoordinator;
    private readonly IPairApplyCoordinator            _applyCoordinator;
    private readonly IPairApplyQueue                  _applyQueue;
    private readonly IPairApplyGuards                 _applyGuards;
    private readonly IPairApplyPreconditions          _applyPreconditions;
    private readonly IPairApplyDispatchPlanner        _applyDispatchPlanner;
    private readonly IPairApplyResultApplier          _applyResultApplier;
    private readonly IPairApplyState                  _applyState;
    private readonly IPairAssetResolver               _assetResolver;
    private readonly IPairApplyDownloadStage          _applyDownloadStage;
    private readonly IPairApplyPenumbraStage          _applyPenumbraStage;
    private readonly IPairApplyCustomizationStage     _applyCustomizationStage;
    private readonly IPairAnimationPolicy             _animationPolicy;
    private readonly IPairMetricsCoordinator          _metricsCoordinator;
    private readonly SemaphoreSlim                    _metricsComputeGate      = new(1, 1);
    private readonly SemaphoreSlim                    _applicationDispatchGate = new(1, 1);
    private readonly Pair                             _pair;
    private readonly IFramework                       _framework;
    private CancellationTokenSource? _applicationCancellationTokenSource;
    private Guid _applicationId;
    private Task? _applicationTask;
    private CharacterData? _cachedData = null;
    private DowntimeData? _dataReceivedInDowntime;
    private GameObjectHandler? _charaHandler;
    private readonly CustomizeIdStore _customizeIds = new();
    private CancellationTokenSource? _downloadCancellationTokenSource;

    private bool _forceApplyCustomization;
    private bool _forceApplyMods;

    private bool _isVisible;
    private Guid _penumbraCollection;
    private readonly Lock _collectionGate = new();
    private readonly Lock _initializationGate = new();
    private readonly Lock _downloadGate = new();
    private bool _wasRevertedOnPause;
    private DateTime? _lastDataReceivedAt;
    private DateTime? _lastApplyAttemptAt;
    private DateTime? _lastSuccessfulApplyAt;
    private string? _lastFailureReason;
    private IReadOnlyList<string> _lastBlockingConditions = Array.Empty<string>();
    private int _missingCriticalMods;
    private int _missingNonCriticalMods;
    private int _missingForbiddenMods;
    private readonly Lock _moodlesSnapshotGate = new();
    private bool _moodlesSnapshotCaptured;
    private string _moodlesOriginalSnapshot = string.Empty;
    private string? _moodlesLastAppliedSnapshot;
    private bool _redrawOnNextApplication;


    private const int DrawWaitTimeoutMsPlayer = 30000;
    private const int DrawWaitTimeoutMsOther = 5000;
    private const int FullyLoadedTimeoutMsPlayer = 30000;
    private const int FullyLoadedTimeoutMsOther = 5000;

    private static readonly Func<IFramework, bool>? _isFrameworkUnloadingGetter = ResolveFrameworkUnloadingGetter();

    private static Func<IFramework, bool>? ResolveFrameworkUnloadingGetter()
    {
        var prop = typeof(IFramework).GetProperty("IsFrameworkUnloading")
                   ?? typeof(IFramework).Assembly.GetTypes()
                       .Where(t => typeof(IFramework).IsAssignableFrom(t))
                       .SelectMany(t => t.GetProperties())
                       .FirstOrDefault(p => string.Equals(p.Name, "IsFrameworkUnloading", StringComparison.Ordinal) && p.PropertyType == typeof(bool));
        if (prop is null)
            return null;

        // Build a compiled getter so there is zero reflection cost at runtime.
        return fw =>
        {
            try { return (bool)prop.GetValue(fw)!; }
            catch { return false; }
        };
    }

    private static readonly SemaphoreSlim ActorInitializationLimiter = new(1, 1);
    private int _downloadSequence;
    private int _activeDownloadSequence;
    private string? _lastDownloadCancelReason;
    private DateTime? _lastDownloadCancelAt;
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
            Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandler),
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
    public int MissingCriticalMods => _missingCriticalMods;
    public int MissingNonCriticalMods => _missingNonCriticalMods;
    public int MissingForbiddenMods => _missingForbiddenMods;
    public DateTime? LastDataReceivedAt => _lastDataReceivedAt;
    public DateTime? LastApplyAttemptAt => _lastApplyAttemptAt;
    public DateTime? LastSuccessfulApplyAt => _lastSuccessfulApplyAt;
    public string? LastDownloadCancelReason => _lastDownloadCancelReason;
    public DateTime? LastDownloadCancelAt => _lastDownloadCancelAt;
    public string? LastVisibilityLossReason => _runtimeCoordinator.LastVisibilityLossReason;
    public DateTime? LastVisibilityLossAt => _runtimeCoordinator.LastVisibilityLossAt;
    public string? LastFailureReason => _lastFailureReason;
    public IReadOnlyList<string> LastBlockingConditions => _lastBlockingConditions;
    public bool IsApplying => _applicationTask is { IsCompleted: false };
    public bool IsDownloading => _downloadManager.IsDownloadingFor(_charaHandler);
    public int PendingDownloadCount => _downloadManager.GetPendingDownloadCount(_charaHandler);
    public int ForbiddenDownloadCount => _downloadManager.ForbiddenTransfers.Count;

    public PairHandler(
        ILogger<PairHandler> logger,
        LightlessMediator mediator,
        Pair pair,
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
        PairPerformanceMetricsCache performanceMetricsCache,
        PenumbraTempCollectionJanitor tempCollectionJanitor,
        XivDataAnalyzer modelAnalyzer,
        LightlessConfigService configService,
        BlacklistService blacklist) : base(logger, mediator)
    {
        _pair                             = pair;
        Ident                             = pair.Ident;
        _gameObjectHandlerFactory         = gameObjectHandlerFactory;
        _ipcManager                       = ipcManager;
        _downloadManager                  = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil                      = dalamudUtil;
        _framework                        = framework;
        _actorObjectService               = actorObjectService;
        _lifetime                         = lifetime;
        _fileDbManager                    = fileDbManager;
        _playerPerformanceConfigService   = playerPerformanceConfigService;
        _playerPerformanceService         = playerPerformanceService;
        _pairProcessingLimiter            = pairProcessingLimiter;
        _serverConfigManager              = serverConfigManager;
        _textureDownscaleService          = textureDownscaleService;
        _modelDecimationService           = modelDecimationService;
        _performanceMetricsCache          = performanceMetricsCache;
        _tempCollectionJanitor            = tempCollectionJanitor;
        _modelAnalyzer                    = modelAnalyzer;
        _blacklist                        = blacklist;
        _cleanupService                   = new PairCleanupService(this);
        _runtimeCoordinator               = new PairRuntimeCoordinator(
            EnsureInitialized,
            PauseInternalAsync,
            ResumeInternalAsync,
            FrameworkUpdateCore,
            HandleVisibilityGainCore,
            HandleVisibilityLossCore);
        _applyCoordinator                 = new PairApplyCoordinator(ApplyCharacterDataInternal);
        _applyQueue                       = new PairApplyQueue(
            Logger,
            () => Ident,
            _runtimeCoordinator.EnsureInitialized,
            IsPaused,
            () => BlockIfBlacklisted(nameof(ApplyData)),
            StoreIncomingCharacterData,
            () => LastReceivedCharacterData,
            CloneAndSanitizeLastReceivedData,
            () => IsVisible,
            CacheSanitizedData,
            IsApplyHandlerUnavailable,
            TryResolveActorOnDemand,
            ApplyCharacterDataCore,
            LoadCachedCharacterDataCore);
        _applyGuards                      = new PairApplyGuards(
            Logger,
            Mediator,
            () => PlayerName,
            GetLogIdentifier,
            () => _dalamudUtil.IsInCombat,
            () => _dalamudUtil.IsPerforming,
            () => _dalamudUtil.IsInCutscene,
            () => _dalamudUtil.IsInGpose,
            () => _ipcManager.Penumbra.APIAvailable,
            () => _ipcManager.Glamourer.APIAvailable,
            SetDowntimeData,
            SetUploading,
            (reason, condition) => RecordFailure(reason, condition),
            () => _charaHandler == null,
            () => PlayerCharacter == IntPtr.Zero,
            LogApplyCheckState,
            CaptureDeferredApplyState);
        _applyPreconditions               = new PairApplyPreconditions(
            GetPrimaryUserData,
            (operation, applicationBase) => BlockIfBlacklisted(operation, applicationBase),
            () => _lastApplyAttemptAt = DateTime.UtcNow,
            ClearFailureState,
            TryValidateCharacterDataForApply,
            TryDeferForRuntimeState,
            () => _charaHandler is not null && PlayerCharacter != IntPtr.Zero,
            TryConstructHandlerFromTracking,
            HasTrackedActorCandidate,
            Logger,
            GetLogIdentifier,
            () => _forceApplyMods,
            () => _cachedData?.DataHash.Value);
        _applyDispatchPlanner             = new PairApplyDispatchPlanner(
            () => _forceApplyCustomization,
            () => _forceApplyMods,
            SetForceApplyCustomization,
            SetForceApplyMods,
            ConsumeForceApplyMods,
            () => _cachedData?.DataHash.Value,
            () => _redrawOnNextApplication,
            ResolveUpdatedDataForApply);
        _applyResultApplier               = new PairApplyResultApplier(
            Logger,
            GetLogIdentifier,
            data => _cachedData = data,
            ResetMissingModCounts,
            SetForceApplyCustomization,
            SetForceApplyMods,
            ShouldRecomputePerformanceMetrics,
            _playerPerformanceService,
            this,
            MarkPerformanceMetricsClean,
            StorePerformanceMetrics,
            timestamp => _lastSuccessfulApplyAt = timestamp,
            ClearFailureState,
            (reason, condition) => RecordFailure(reason, condition));
        _applyState                       = new PairApplyState(
            () => _forceApplyCustomization,
            value => _forceApplyCustomization = value,
            () => _forceApplyMods,
            value => _forceApplyMods = value,
            ResetTransientApplyStateCore,
            () => LastAppliedApproximateVRAMBytes,
            () => LastAppliedApproximateEffectiveVRAMBytes,
            () => LastAppliedDataTris,
            () => LastAppliedApproximateEffectiveTris);
        _assetResolver                    = new PairAssetResolver(
            Logger,
            _fileDbManager,
            _downloadManager,
            _textureDownscaleService,
            _modelDecimationService,
            configService,
            (hash, gamePath) => _pair.ShouldUseOriginalAsset(hash, gamePath));
        _animationPolicy                  = new PairAnimationPolicy(Logger, _dalamudUtil, _modelAnalyzer, configService, GetLogIdentifier);
        _applyDownloadStage               = new PairApplyDownloadStage(
            Logger,
            Mediator,
            _downloadManager,
            _applyQueue,
            GetLogIdentifier,
            () => PlayerName,
            GetPrimaryUserData,
            GetPrimaryUserDataSafe,
            () => Ident,
            ShouldSkipDownscale,
            ShouldSkipDecimation,
            ResolveAssetPathsForDownload,
            SnapshotForbiddenHashes,
            IsForbiddenHash,
            () => _pairDownloadTask,
            task => _pairDownloadTask = task,
            () => _lastDownloadCancelReason,
            () => _lastDownloadCancelAt,
            PersistDownloadRawSizes,
            (charaData, toDownloadFiles) => _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, charaData, toDownloadFiles, commitMetrics: false),
            charaData => _playerPerformanceService.CheckBothThresholds(this, charaData),
            (reason, condition) => RecordFailure(reason, condition),
            CacheApplyState,
            RestoreApplyIntent,
            ScheduleOptimizationCompletionReapply,
            () => _charaHandler,
            () => _downloadManager.ClearDownload());
        _applyPenumbraStage               = new PairApplyPenumbraStage(
            Logger,
            _dalamudUtil,
            _ipcManager,
            _animationPolicy,
            GetLogIdentifier,
            CacheApplyState,
            SplitPapMappings,
            UpdateLastAppliedDataBytes);
        _applyCustomizationStage          = new PairApplyCustomizationStage(
            Logger,
            GetLogIdentifier,
            ApplyCustomizationBatchAsync);
        _metricsCoordinator               = new PairMetricsCoordinator(FetchPerformanceMetricsFromCacheInternal, EnsurePerformanceMetricsInternalAsync);

        EnsurePenumbraCollection();
        _runtimeCoordinator.EnsureInitialized();
    }

    public void Initialize()
    {
        _runtimeCoordinator.EnsureInitialized();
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
                SetForceApplyMods(true);
            }

            // hooks missing means we rely on framework polling for actor updates
            var useFrameworkUpdate = !_actorObjectService.HooksActive;
            if (useFrameworkUpdate)
            {
                Mediator.Subscribe<FrameworkUpdateMessage>(this, _ => FrameworkUpdate());
                _frameworkUpdateSubscribed = true;
            }
            SubscribeRuntimeStateMessages();
            SubscribeActorTrackingMessages();
            SubscribeApplyMessages();

            Initialized = true;
        }

    }

    private void ValidateVisibleAddress()
    {
        // only validate tracked hash when hooks are active and this pair is currently visible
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
            && !IsIdentHash(resolvedHash))
        {
            HandleVisibilityLoss(logChange: true, cancellationReason: "hash mismatch");
        }
    }

    private Guid EnsurePenumbraCollection()
    {
        if (IsBlacklistedNow() || !_ipcManager.Penumbra.APIAvailable)
        {
            return Guid.Empty;
        }

        if (_penumbraCollection != Guid.Empty)
        {
            return _penumbraCollection;
        }

        lock (_collectionGate)
        {
            if (_penumbraCollection != Guid.Empty)
            {
                return _penumbraCollection;
            }

            try
            {
                var user = GetPrimaryUserDataSafe();
                var uid = !string.IsNullOrEmpty(user.UID) ? user.UID : Ident;
                var collection = _ipcManager.Penumbra
                    .CreateTemporaryCollectionAsync(Logger, uid)
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();

                if (collection == Guid.Empty)
                {
                    return Guid.Empty;
                }

                _tempCollectionJanitor.Register(collection);
                _penumbraCollection = collection;
                return _penumbraCollection;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to create temporary Penumbra collection for {handler}", GetLogIdentifier());
                return Guid.Empty;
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

                await _ipcManager.Penumbra.RemoveTemporaryCollectionAsync(Logger, applicationId, toRelease).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to remove temporary Penumbra collection for {handler}", GetLogIdentifier());
            }
        });
    }


    bool IPairPerformanceSubject.IsPaused => IsPaused();

    bool IPairPerformanceSubject.IsDirectlyPaired => _pair.IsDirectlyPaired;

    bool IPairPerformanceSubject.HasStickyPermissions => _pair.UserPair.OwnPermissions.HasFlag(UserPermissions.Sticky);

    UserData IPairPerformanceSubject.UserData => GetPrimaryUserData();

    string IPairPerformanceSubject.PlayerName => PlayerName ?? GetPrimaryAliasOrUidSafe();

    bool IPairPerformanceSubject.ShouldUseOriginalTexture(string hash) => _pair.ShouldUseOriginalTexture(hash);

    bool IPairPerformanceSubject.ShouldUseOriginalModel(string hash) => _pair.ShouldUseOriginalModel(hash);
    public nint PlayerCharacter => _charaHandler?.Address ?? nint.Zero;
    public uint PlayerCharacterId => _charaHandler?.EntityId ?? uint.MaxValue;
    public string? PlayerName { get; private set; }
    public string PlayerNameHash => Ident;


    private HashSet<string> SnapshotForbiddenHashes()
        => _assetResolver.SnapshotForbiddenHashes();

    private bool IsForbiddenHash(string hash, HashSet<string>? forbiddenHashes)
        => _assetResolver.IsForbiddenHash(hash, forbiddenHashes);


    public void ApplyCharacterData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false)
    {
        _applyCoordinator.ApplyCharacterData(applicationBase, characterData, forceApplyCustomization);
    }

    private void ApplyCharacterDataInternal(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false)
    {
        _runtimeCoordinator.EnsureInitialized();
        if (!TryValidateCharacterDataForApply(applicationBase, characterData))
        {
            return;
        }

        ApplyCharacterDataCore(applicationBase, characterData, forceApplyCustomization);
    }

    private void ApplyCharacterDataCore(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization = false)
    {
        if (!_applyPreconditions.TryPrepare(applicationBase, characterData, forceApplyCustomization, out var user))
        {
            return;
        }

        var readyState = _applyPreconditions.EnsureHandlerReady();
        if (readyState != PairApplyHandlerReadyState.Ready)
        {
            if (readyState == PairApplyHandlerReadyState.NotReady)
            {
                HandleNotReadyHandlerApply(applicationBase, characterData, forceApplyCustomization, user);
                return;
            }

            HandleInvalidHandlerApply(applicationBase, characterData, forceApplyCustomization, user);
            return;
        }

        SetUploading(false);
        _applyPreconditions.LogApplyCharacterDataState(applicationBase, characterData, forceApplyCustomization);

        if (!_applyDispatchPlanner.TryPlanDispatch(applicationBase, characterData, forceApplyCustomization, out var dispatchPlan))
        {
            return;
        }
        var updatedData = dispatchPlan.UpdatedData;

        Mediator.Publish(new EventMessage(new Event(
            PlayerName,
            user,
            nameof(PairHandler),
            EventSeverity.Informational,
            "Applying Character Data")));

        if (updatedData.TryGetValue(ObjectKind.Player, out var playerChanges))
        {
            _pluginWarningNotificationManager.NotifyForMissingPlugins(user, PlayerName!, playerChanges);
        }


        var applyContext = new ApplyContext(
            applicationBase,
            characterData,
            updatedData,
            dispatchPlan.UpdateModdedPaths,
            dispatchPlan.UpdateManip,
            CancellationToken.None,
            DownloadSequence: 0,
            ConsumedForceApplyMods: dispatchPlan.ConsumedForceApplyMods);
        DownloadAndApplyCharacter(applyContext);
    }

    private Dictionary<ObjectKind, HashSet<PlayerChanges>> ResolveUpdatedDataForApply(
        Guid applicationBase,
        CharacterData characterData,
        bool forceApplyCustomization,
        bool forceApplyMods)
    {
        var updatedData = GetCharacterDataForDiff(characterData).CheckUpdatedData(
            applicationBase,
            GetCachedDataForDiff(),
            Logger,
            this,
            forceApplyCustomization,
            forceApplyMods);

        if (_redrawOnNextApplication && updatedData.TryGetValue(ObjectKind.Player, out var redrawPlayerChanges))
        {
            redrawPlayerChanges.Add(PlayerChanges.ForcedRedraw);
            _redrawOnNextApplication = false;
        }

        return updatedData;
    }

    private bool IsIdentHash(string? hash)
        => string.Equals(hash, Ident, StringComparison.OrdinalIgnoreCase);

    public override string ToString()
    {
        var alias = GetPrimaryAliasOrUidSafe();
        return $"{alias}:{PlayerName ?? string.Empty}:{(PlayerCharacter != nint.Zero ? "HasChar" : "NoChar")}";
    }

    public void SetUploading(bool uploading)
    {
        if (_charaHandler != null)
        {
            Mediator.Publish(new PlayerUploadingMessage(_charaHandler, uploading));
        }
    }




    private bool IsPreferredDirectPair()
    {
        return _pair.IsDirectlyPaired && _pair.UserPair.OwnPermissions.IsSticky();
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
        return _runtimeCoordinator.IsPaused;
    }

    private UserPermissions GetCombinedPermissions()
    {
        return _pair.UserPair.OwnPermissions | _pair.UserPair.OtherPermissions;
    }

    public bool FetchPerformanceMetricsFromCache()
    {
        return _metricsCoordinator.FetchPerformanceMetricsFromCache();
    }

    private bool FetchPerformanceMetricsFromCacheInternal()
    {
        if (BlockIfBlacklisted(nameof(FetchPerformanceMetricsFromCache)))
            return false;

        _runtimeCoordinator.EnsureInitialized();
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
        return true;
    }

    public Task EnsurePerformanceMetricsAsync(CancellationToken cancellationToken)
    {
        return _metricsCoordinator.EnsurePerformanceMetricsAsync(cancellationToken);
    }

    private async Task EnsurePerformanceMetricsInternalAsync(CancellationToken cancellationToken)
    {
        if (BlockIfBlacklisted(nameof(EnsurePerformanceMetricsAsync)))
            return;

        _runtimeCoordinator.EnsureInitialized();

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

    private string BuildPerformanceMetricsPolicyKey()
    {
        var config = _playerPerformanceConfigService.Current;
        return $"{_pair.OriginalAssetOverrideVersion}|{(config.EnableIndexTextureDownscale ? 1 : 0)}|{(config.EnableNonIndexTextureMipTrim ? 1 : 0)}|{(config.EnableUncompressedTextureCompression ? 1 : 0)}|{(config.EnableModelDecimation ? 1 : 0)}";
    }

    private bool TryApplyCachedMetrics(string? dataHash)
    {
        if (string.IsNullOrEmpty(dataHash))
        {
            return false;
        }

        var policyKey = BuildPerformanceMetricsPolicyKey();
        if (!_performanceMetricsCache.TryGetMetrics(Ident, dataHash, policyKey, out var metrics))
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
            BuildPerformanceMetricsPolicyKey(),
            new PairPerformanceMetrics(LastAppliedDataTris, LastAppliedApproximateVRAMBytes, LastAppliedApproximateEffectiveVRAMBytes, LastAppliedApproximateEffectiveTris));
    }

    private CharacterData? RemoveNotSyncedFiles(CharacterData? data)
    {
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

        foreach (var objectKind in data.FileReplacements.Select(k => k.Key).ToList())
        {
            data.FileReplacements[objectKind] = data.FileReplacements[objectKind]
                .Where(f => !f.GamePaths.Any(p => ShouldFilterPath(p, disableAnimations, disableVfx, disableSounds)))
                .ToList();
        }

        return data;
    }

    private static bool ShouldFilterPath(string path, bool disableAnimations, bool disableVfx, bool disableSounds)
    {
        if (disableSounds && path.EndsWith("scd", StringComparison.OrdinalIgnoreCase))
            return true;
        if (disableAnimations && (path.EndsWith("tmb", StringComparison.OrdinalIgnoreCase) || path.EndsWith("pap", StringComparison.OrdinalIgnoreCase)))
            return true;
        if (disableVfx && (path.EndsWith("atex", StringComparison.OrdinalIgnoreCase) || path.EndsWith("avfx", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private CharacterData GetCharacterDataForDiff(CharacterData data, bool clone = true)
    {
        var comparableData = clone ? data.DeepClone() : data;
        StripBlockedPapFromDiffData(comparableData);
        return comparableData;
    }

    private CharacterData GetCachedDataForDiff(bool clone = true)
    {
        var cached = _cachedData;
        if (cached is null) return new();
        var comparableData = clone ? cached.DeepClone() : cached;
        StripBlockedPapFromDiffData(comparableData);
        return comparableData;
    }

    private void StripBlockedPapFromDiffData(CharacterData data)
    {
        if (!data.FileReplacements.TryGetValue(ObjectKind.Player, out var replacements) || replacements.Count == 0)
        {
            return;
        }

        replacements.RemoveAll(replacement =>
            !string.IsNullOrWhiteSpace(replacement.Hash)
            && _animationPolicy.IsBlockedPapHash(replacement.Hash)
            && replacement.GamePaths.Any(AssetPathClassifier.IsPapPath));
    }

    private bool CanApplyNow()
    {
        return !_dalamudUtil.IsInCombat
               && !_dalamudUtil.IsPerforming
               && !_dalamudUtil.IsInCutscene
               && !_dalamudUtil.IsInGpose
               && _ipcManager.Penumbra.APIAvailable
               && _ipcManager.Glamourer.APIAvailable;
    }

    private void RecordFailure(string reason, params string[] conditions)
    {
        _lastFailureReason = reason;
        _lastBlockingConditions = conditions.Length == 0 ? Array.Empty<string>() : conditions;
    }

    private void ClearFailureState()
    {
        _lastFailureReason = null;
        _lastBlockingConditions = Array.Empty<string>();
    }


    private bool TryGetOwnedObjectResolvers(ObjectKind objectKind, out Func<nint, nint> resolvePointer, out Func<nint, Task<nint>> resolveAddressAsync)
    {
        switch (objectKind)
        {
            case ObjectKind.Companion:
                resolvePointer = address => _dalamudUtil.GetCompanionPtr(address);
                resolveAddressAsync = address => _dalamudUtil.GetCompanionAsync(address);
                return true;
            case ObjectKind.MinionOrMount:
                resolvePointer = address => _dalamudUtil.GetMinionOrMountPtr(address);
                resolveAddressAsync = address => _dalamudUtil.GetMinionOrMountAsync(address);
                return true;
            case ObjectKind.Pet:
                resolvePointer = address => _dalamudUtil.GetPetPtr(address);
                resolveAddressAsync = address => _dalamudUtil.GetPetAsync(address);
                return true;
            default:
                resolvePointer = _ => nint.Zero;
                resolveAddressAsync = _ => Task.FromResult(nint.Zero);
                return false;
        }
    }

    private async Task<GameObjectHandler> ResolveCustomizationHandlerAsync(ObjectKind objectKind, nint playerAddress)
    {
        if (objectKind == ObjectKind.Player)
        {
            return _charaHandler!;
        }

        if (!TryGetOwnedObjectResolvers(objectKind, out var resolvePointer, out _))
        {
            throw new NotSupportedException("ObjectKind not supported: " + objectKind);
        }

        return await _gameObjectHandlerFactory.Create(objectKind, () => resolvePointer(playerAddress), isWatched: false).ConfigureAwait(false);
    }

    private async Task<nint> ResolveOwnedObjectAddressAsync(ObjectKind objectKind, nint playerAddress)
    {
        return TryGetOwnedObjectResolvers(objectKind, out _, out var resolveAddressAsync)
            ? await resolveAddressAsync(playerAddress).ConfigureAwait(false)
            : nint.Zero;
    }

    private async Task<bool> ApplyCustomizationDataAsync(CustomizationApplyContext customizationContext)
    {
        var applicationId = customizationContext.ApplicationId;
        var changes = customizationContext.Changes;
        var charaData = customizationContext.CharacterData;
        var token = customizationContext.Token;

        if (PlayerCharacter == nint.Zero) return false;
        var ptr = PlayerCharacter;
        var handler = await ResolveCustomizationHandlerAsync(changes.Key, ptr).ConfigureAwait(false);

        try
        {
            if (handler.Address == nint.Zero)
            {
                return false;
            }

            await handler.IsBeingDrawnRunOnFrameworkAsync().ConfigureAwait(false);
            if (handler.ObjectKind != ObjectKind.Player
                && handler.CurrentDrawCondition == GameObjectHandler.DrawCondition.DrawObjectZero)
            {
                return false;
            }

            var fullyLoaded = await WaitForDrawAndFullyLoadedAsync(applicationId, handler, token).ConfigureAwait(false);
            if (!fullyLoaded)
            {
                return false;
            }

            token.ThrowIfCancellationRequested();
            foreach (var change in changes.Value.OrderBy(static p => (int)p))
            {
                switch (change)
                {
                    case PlayerChanges.Customize:
                        if (charaData.CustomizePlusData.TryGetValue(changes.Key, out var customizePlusData))
                        {
                            await ApplyCustomizeAsync(handler.Address, customizePlusData, changes.Key).ConfigureAwait(false);
                        }
                        else if (_customizeIds.TryGet(changes.Key, out var customizeId))
                        {
                            await RevertCustomizeAsync(customizeId, changes.Key).ConfigureAwait(false);
                        }
                        break;
                    case PlayerChanges.Heels:
                        await _ipcManager.Heels.SetOffsetForPlayerAsync(handler.Address, charaData.HeelsData).ConfigureAwait(false);
                        break;
                    case PlayerChanges.Honorific:
                        await _ipcManager.Honorific.SetTitleAsync(handler.Address, charaData.HonorificData).ConfigureAwait(false);
                        break;
                    case PlayerChanges.Glamourer:
                        if (charaData.GlamourerData.TryGetValue(changes.Key, out var glamourerData))
                        {
                            await _ipcManager.Glamourer.ApplyAllAsync(Logger, handler, glamourerData, applicationId, token).ConfigureAwait(false);
                        }
                        break;
                    case PlayerChanges.Moodles:
                        if (!await CaptureMoodlesSnapshotAsync(handler.Address).ConfigureAwait(false))
                        {
                            Logger.LogTrace("[{applicationId}] Skipping Moodles apply for {handler}: failed to capture baseline snapshot", applicationId, handler);
                            break;
                        }

                        await ApplyMoodlesAsync(handler.Address, charaData.MoodlesData).ConfigureAwait(false);
                        break;
                    case PlayerChanges.PetNames:
                        await _ipcManager.PetNames.SetPlayerData(handler.Address, charaData.PetNamesData).ConfigureAwait(false);
                        break;
                    case PlayerChanges.ForcedRedraw:
                        await _ipcManager.Penumbra.RedrawAsync(Logger, handler, applicationId, token).ConfigureAwait(false);
                        break;
                }

                token.ThrowIfCancellationRequested();
            }

            return true;
        }
        finally
        {
            if (handler != _charaHandler) handler.Dispose();
        }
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
                Logger.LogTrace("No Moodles baseline snapshot for {handler}; clearing applied Moodles state", GetLogIdentifier());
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
            Logger.LogTrace("Could not read current Moodles state for {handler}; restoring baseline snapshot directly", GetLogIdentifier());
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
            Logger.LogTrace("Skipping Moodles restore for {handler} because current data differs from applied snapshot", GetLogIdentifier());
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

    private async Task RevertCustomizationDataAsync(ObjectKind objectKind, string name, Guid applicationId, CancellationToken cancelToken)
    {
        nint address = PlayerCharacter != nint.Zero ? PlayerCharacter : GetValidatedActorAddress();
        if (address == nint.Zero) return;

        var alias = GetPrimaryAliasOrUid();


        _customizeIds.TryTake(objectKind, out var customizeId);

        if (_revertCustomizationOperations.TryGetValue(objectKind, out var operation))
        {
            await operation(this, address, name, alias, customizeId, applicationId, cancelToken).ConfigureAwait(false);
        }
    }

    private async Task RevertPlayerCustomizationAsync(
        nint address,
        string name,
        string alias,
        Guid? customizeId,
        Guid applicationId,
        CancellationToken cancelToken)
    {
        using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () => address, isWatched: false).ConfigureAwait(false);
        tempHandler.CompareNameAndThrow(name);
        await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
        tempHandler.CompareNameAndThrow(name);
        await _ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
        tempHandler.CompareNameAndThrow(name);
        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
        tempHandler.CompareNameAndThrow(name);
        await _ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
        await RevertMoodlesAsync(address).ConfigureAwait(false);
        await _ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
    }

    private async Task RevertOwnedObjectCustomizationAsync(
        ObjectKind objectKind,
        nint playerAddress,
        Guid? customizeId,
        Guid applicationId,
        CancellationToken cancelToken)
    {
        var objectAddress = await ResolveOwnedObjectAddressAsync(objectKind, playerAddress).ConfigureAwait(false);
        if (objectAddress == nint.Zero)
        {
            return;
        }

        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId).ConfigureAwait(false);
        using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(objectKind, () => objectAddress, isWatched: false).ConfigureAwait(false);
        await _ipcManager.Glamourer.RevertAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
        await _ipcManager.Penumbra.RedrawAsync(Logger, tempHandler, applicationId, cancelToken).ConfigureAwait(false);
    }

    private async Task ApplyCustomizeAsync(nint address, string customizeData, ObjectKind kind)
    {
        var customizeId = await _ipcManager.CustomizePlus.SetBodyScaleAsync(address, customizeData).ConfigureAwait(false);
        _customizeIds.Set(kind, customizeId);
    }

    private async Task RevertCustomizeAsync(Guid? customizeId, ObjectKind kind)
    {
        if (!customizeId.HasValue)
            return;

        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId.Value).ConfigureAwait(false);
        _customizeIds.Remove(kind);
    }

    private PairAssetResolutionResult ResolveAssetPathsForDownload(Guid applicationBase, CharacterData charaData, CancellationToken token)
    {
        var result = _assetResolver.TryCalculateModdedDictionary(applicationBase, charaData, token);
        _missingCriticalMods = result.MissingCriticalMods;
        _missingNonCriticalMods = result.MissingNonCriticalMods;
        _missingForbiddenMods = result.MissingForbiddenMods;
        return result;
    }

    private static void SplitPapMappings(
        Dictionary<(string GamePath, string? Hash), string> moddedPaths,
        out Dictionary<(string GamePath, string? Hash), string> withoutPap,
        out Dictionary<(string GamePath, string? Hash), string> papOnly)
    {
        // apply non pap first so pap validation can prune risky animation files later
        withoutPap = new(moddedPaths.Comparer);
        papOnly = new(moddedPaths.Comparer);

        foreach (var kv in moddedPaths)
        {
            var gamePath = kv.Key.GamePath;
            if (AssetPathClassifier.IsPapPath(gamePath))
                papOnly[kv.Key] = kv.Value;
            else
                withoutPap[kv.Key] = kv.Value;
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _cleanupService.RunCleanup();
    }

    private bool IsFrameworkUnloading()
    {
        return _isFrameworkUnloadingGetter?.Invoke(_framework) ?? false;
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

        // stop any in flight work and prevent retries from spinning
        DisableSync();
        LogDownloadCancellation($"blacklist ({where})", appBase);
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;

        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;

        RecordFailure("User is blacklisted", "Blacklisted");
        SetUploading(false);

        return true;
    }

    private UserData GetPrimaryUserData()
    {
        return _pair.UserData;
    }

    private string GetPrimaryAliasOrUid()
    {
        return string.IsNullOrEmpty(_pair.UserData.AliasOrUID) ? Ident : _pair.UserData.AliasOrUID;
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
            Logger.LogTrace("{handler}: Cancelling in-flight download ({reason})",
                GetLogIdentifier(), reason);
        }
    }

    private CancellationTokenSource CreateOperationLinkedTokenSource(CancellationToken upstreamToken = default)
    {
        return upstreamToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(upstreamToken)
            : new CancellationTokenSource();
    }

    private void SubscribeRuntimeStateMessages()
    {
        Mediator.Subscribe<ZoneSwitchStartMessage>(this, _ => HandleVisibilityLoss(logChange: false, cancellationReason: "zone switch start"));
        Mediator.Subscribe<PenumbraInitializedMessage>(this, _ => HandlePenumbraInitialized());
        Mediator.Subscribe<ClassJobChangedMessage>(this, HandleClassJobChanged);

        Mediator.Subscribe<CombatStartMessage>(this, _ => HandleCombatOrPerformanceStart());
        Mediator.Subscribe<PerformanceStartMessage>(this, _ => HandleCombatOrPerformanceStart());
        Mediator.Subscribe<CombatEndMessage>(this, _ => HandleCombatOrPerformanceEnd());
        Mediator.Subscribe<PerformanceEndMessage>(this, _ => HandleCombatOrPerformanceEnd());
        SubscribeSyncToggleMessages<CutsceneStartMessage, CutsceneEndMessage>();
        SubscribeSyncToggleMessages<GposeStartMessage, GposeEndMessage>();
    }

    private void SubscribeActorTrackingMessages()
    {
        SubscribeAddressTracking();
        Mediator.Subscribe<ActorAddressUntrackedMessage>(this, HandleActorAddressUntracked);
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => HandleDelayedFrameworkUpdate());
    }

    private void SubscribeApplyMessages()
    {
        Mediator.Subscribe<DownloadFinishedMessage>(this, HandleDownloadFinished);
    }

    private void SubscribeSyncToggleMessages<TStart, TEnd>()
        where TStart : MessageBase
        where TEnd : MessageBase
    {
        Mediator.Subscribe<TStart>(this, _ => DisableSync());
        Mediator.Subscribe<TEnd>(this, _ => EnableSync());
    }

    private void HandlePenumbraInitialized()
    {
        ResetPenumbraCollection(releaseFromPenumbra: false, reason: "penumbra initialized", awaitIpc: false);
        EnsurePenumbraCollection();
        if (!IsVisible && _charaHandler is not null)
        {
            PlayerName = string.Empty;
            _charaHandler.Dispose();
            _charaHandler = null;
        }

        EnableSync();
    }

    private void HandleClassJobChanged(ClassJobChangedMessage message)
    {
        if (message.GameObjectHandler == _charaHandler)
        {
            _redrawOnNextApplication = true;
        }
    }

    private void HandleCombatOrPerformanceStart()
    {
        _dataReceivedInDowntime = null;
        CancelPendingApply("combat or performance start");
    }

    private void HandleCombatOrPerformanceEnd()
    {
        var delayedData = _dataReceivedInDowntime;
        if (IsVisible && delayedData is not null)
        {
            ApplyCharacterData(delayedData.ApplicationId, delayedData.CharacterData, delayedData.Forced);
        }

        _dataReceivedInDowntime = null;
    }

    private void HandleDelayedFrameworkUpdate()
    {
        ValidateVisibleAddress();
        TryAdoptLastKnownAddress();
        TryResolveActorOnDemand();
    }

    private void HandleDownloadFinished(DownloadFinishedMessage message)
    {
        if (_charaHandler is null || !ReferenceEquals(message.DownloadId, _charaHandler))
        {
            return;
        }

        _applyQueue.SignalIdleStateChanged();
    }

    [Flags]
    /// <summary> controls which fallback sources are allowed when resolving descriptor hashes </summary>
    private enum DescriptorHashResolution
    {
        None = 0,
        AllowActorCacheFallback = 1 << 0,
        AllowDescriptorFallback = 1 << 1,
    }

    private void Initialize(string name, nint address)
    {
        // initialize from a tracked descriptor and bind a fresh handler to validated address resolution
        PlayerName = name;
        UpdateLastKnownActor(address, name);
        _charaHandler?.Dispose();
        _charaHandler = null;
        _charaHandler = _gameObjectHandlerFactory.Create(ObjectKind.Player, GetValidatedActorAddress, isWatched: false).GetAwaiter().GetResult();
        UpdateLastKnownActor(_charaHandler.Address, name);

        var user = GetPrimaryUserData();
        if (!string.IsNullOrEmpty(user.UID))
        {
            _serverConfigManager.AutoPopulateNoteForUid(user.UID, name);
        }

        EnsureReadyMessageSubscriptions();

        var handlerForAssign = _charaHandler;
        if (handlerForAssign is null)
        {
            return;
        }

        var penumbraCollection = EnsurePenumbraCollection();
        if (penumbraCollection == Guid.Empty)
        {
            return;
        }

        var objIndex = _dalamudUtil.RunOnFrameworkThread(() => handlerForAssign.GetGameObject()?.ObjectIndex)
            .ConfigureAwait(false)
            .GetAwaiter()
            .GetResult();
        if (objIndex.HasValue)
        {
            _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, penumbraCollection, objIndex.Value)
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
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
        await _ipcManager.Honorific.SetTitleAsync(PlayerCharacter, honorificData).ConfigureAwait(false);
    }

    private async Task ReapplyPetNamesAsync(string petNamesData)
    {
        await _ipcManager.PetNames.SetPlayerData(PlayerCharacter, petNamesData).ConfigureAwait(false);
    }

    private void SetForceApplyCustomization(bool value)
    {
        _applyState.SetForceApplyCustomization(value);
    }

    private void SetForceApplyMods(bool value)
    {
        _applyState.SetForceApplyMods(value);
    }

    private bool ConsumeForceApplyMods()
    {
        return _applyState.ConsumeForceApplyMods();
    }

    private void ResetApplyState()
    {
        _applyState.ResetApplyState();
    }

    private void ResetTransientApplyStateCore()
    {
        _redrawOnNextApplication = false;
        _dataReceivedInDowntime = null;
        ResetMissingModCounts();
    }

    private void ResetMissingModCounts()
    {
        _missingCriticalMods = 0;
        _missingNonCriticalMods = 0;
        _missingForbiddenMods = 0;
    }

    private int GetDrawWaitTimeoutMs(ObjectKind objectKind)
    {
        return objectKind == ObjectKind.Player ? DrawWaitTimeoutMsPlayer : DrawWaitTimeoutMsOther;
    }

    private int GetFullyLoadedTimeoutMs(ObjectKind objectKind)
    {
        return objectKind == ObjectKind.Player ? FullyLoadedTimeoutMsPlayer : FullyLoadedTimeoutMsOther;
    }

    private async Task<bool> WaitForDrawAndFullyLoadedAsync(Guid applicationId, GameObjectHandler handler, CancellationToken token)
    {
        await _dalamudUtil
            .WaitWhileCharacterIsDrawing(Logger, handler, applicationId, GetDrawWaitTimeoutMs(handler.ObjectKind), token)
            .ConfigureAwait(false);

        if (handler.Address == nint.Zero)
        {
            return true;
        }

        return await _actorObjectService
            .WaitForFullyLoadedAsync(handler.Address, token, GetFullyLoadedTimeoutMs(handler.ObjectKind))
            .ConfigureAwait(false);
    }

    private bool TryValidateCharacterDataForApply(Guid applicationBase, CharacterData? characterData)
    {
        if (characterData is not null)
        {
            return true;
        }

        RecordFailure("Received null character data", "InvalidData");
        Logger.LogWarning(
            "[BASE-{appBase}] Received null character data, skipping application for {handler}",
            applicationBase,
            GetLogIdentifier());
        SetUploading(false);
        return false;
    }

    private void MarkPerformanceMetricsDirty()
    {
        _applyState.MarkPerformanceMetricsDirty();
    }

    private void MarkPerformanceMetricsClean()
    {
        _applyState.MarkPerformanceMetricsClean();
    }

    private bool ShouldRecomputePerformanceMetrics(string dataHash, bool forceRecompute = false)
    {
        return _applyState.ShouldRecomputePerformanceMetrics(dataHash, forceRecompute);
    }

    private bool TryDeferForRuntimeState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        return _applyGuards.TryDeferForRuntimeState(applicationBase, characterData, forceApplyCustomization, user);
    }

    private void HandleInvalidHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        _applyGuards.HandleInvalidHandlerApply(applicationBase, characterData, forceApplyCustomization, user);
    }

    private void HandleNotReadyHandlerApply(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, UserData user)
    {
        _applyGuards.HandleNotReadyHandlerApply(applicationBase, characterData, forceApplyCustomization, user);
    }

    private void SetDowntimeData(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization)
    {
        _dataReceivedInDowntime = new DowntimeData(applicationBase, characterData, forceApplyCustomization);
    }

    private void LogApplyCheckState(Guid applicationBase, string stage)
    {
        if (!Logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        Logger.LogDebug("[BASE-{appBase}] Apply gate {stage} for {handler}: visible={visible} paused={paused} applying={applying} downloading={downloading} hasCached={cached} charaHandlerNull={charaNull} playerPtrZero={ptrZero} canApplyNow={canApplyNow} combat={combat} performing={performing} instance={instance} cutscene={cutscene} gpose={gpose} zoning={zoning} penumbra={penumbra} glamourer={glamourer} hooks={hooks} tracked=0x{tracked:X} lastKnown=0x{lastKnown:X}",
            applicationBase,
            stage,
            GetLogIdentifier(),
            IsVisible,
            IsPaused(),
            IsApplying,
            IsDownloading,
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

    private void CaptureDeferredApplyState(Guid applicationBase, CharacterData characterData, bool forceApplyCustomization, string failureCondition, string failureReason)
    {
        var updatedData = GetCharacterDataForDiff(characterData)
            .CheckUpdatedData(applicationBase, GetCachedDataForDiff(), Logger, this, forceApplyCustomization, forceApplyMods: false);

        var hasDiffMods = updatedData.Any(p => p.Value.Contains(PlayerChanges.ModManip) || p.Value.Contains(PlayerChanges.ModFiles));
        var hasDiffCustomization = updatedData.Any(p => p.Value.Any(change => change is PlayerChanges.Glamourer
            or PlayerChanges.Customize
            or PlayerChanges.Heels
            or PlayerChanges.Honorific
            or PlayerChanges.Moodles
            or PlayerChanges.PetNames));

        SetForceApplyCustomization(forceApplyCustomization || hasDiffCustomization || _forceApplyCustomization);
        SetForceApplyMods(hasDiffMods || _forceApplyMods || _cachedData == null);
        _cachedData = characterData;
        RecordFailure(failureReason, failureCondition);
        SetUploading(false);

        Logger.LogTrace("[BASE-{appBase}] Setting data: {hash}, forceApplyMods: {forceMods}, forceApplyCustomization: {forceCustomization}",
            applicationBase,
            characterData.DataHash.Value,
            _forceApplyMods,
            _forceApplyCustomization);
    }

    public void ApplyData(CharacterData data)
    {
        _applyQueue.ApplyData(data);
    }

    private void StoreIncomingCharacterData(CharacterData data)
    {
        LastReceivedCharacterData = data;
        _lastDataReceivedAt = DateTime.UtcNow;
    }

    public void LoadCachedCharacterData(CharacterData data)
    {
        _applyQueue.LoadCachedCharacterData(data);
    }

    private CharacterData? CloneAndSanitizeLastReceivedData()
    {
        return CloneAndSanitizeLastReceived(out _);
    }

    private void CacheSanitizedData(CharacterData data)
    {
        _cachedData = data;
    }

    private bool IsApplyHandlerUnavailable()
    {
        return _charaHandler is null || _charaHandler.Address == nint.Zero;
    }

    private void LoadCachedCharacterDataCore(CharacterData data)
    {
        LastReceivedCharacterData = data;
        _cachedData = null;
        SetForceApplyMods(true);
        LastAppliedDataBytes = -1;
        LastAppliedDataTris = -1;
        LastAppliedApproximateEffectiveTris = -1;
        LastAppliedApproximateVRAMBytes = -1;
        LastAppliedApproximateEffectiveVRAMBytes = -1;
        MarkPerformanceMetricsDirty();
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        _applyQueue.ApplyLastReceivedData(forced);
    }

    /// <summary> immutable input for one download or apply attempt </summary>
    private readonly record struct ApplyContext(
        Guid ApplicationBase,
        CharacterData CharacterData,
        Dictionary<ObjectKind, HashSet<PlayerChanges>> UpdatedData,
        bool UpdateModdedPaths,
        bool UpdateManip,
        CancellationToken Token,
        int DownloadSequence,
        bool ConsumedForceApplyMods);

    /// <summary> apply context + resolved handler and calculated modded path dictionary </summary>
    private readonly record struct ApplyExecutionContext(
        ApplyContext ApplyContext,
        GameObjectHandler HandlerForApply,
        Dictionary<(string GamePath, string? Hash), string> ModdedPaths);

    /// <summary> per object customization batch used after heavy download </summary>
    private readonly record struct CustomizationApplyContext(
        Guid ApplicationId,
        KeyValuePair<ObjectKind, HashSet<PlayerChanges>> Changes,
        CharacterData CharacterData,
        CancellationToken Token);

    private void DownloadAndApplyCharacter(ApplyContext applyContext)
    {
        var applicationBase = applyContext.ApplicationBase;
        var updatedData = applyContext.UpdatedData;
        var consumedForceApplyMods = applyContext.ConsumedForceApplyMods;

        if (BlockIfBlacklisted(nameof(DownloadAndApplyCharacter), applicationBase))
            return;

        if (!updatedData.Any())
        {

            RestoreApplyIntent(consumedForceApplyMods);
            return;
        }

        var (downloadToken, downloadSequence) = PrepareHeavyDownloadExecution(applyContext.UpdateModdedPaths);
        var downloadContext = applyContext with
        {
            Token = downloadToken,
            DownloadSequence = downloadSequence
        };

        _ = DownloadAndApplyCharacterAsync(downloadContext).ConfigureAwait(false);
    }

    private (CancellationToken DownloadToken, int DownloadSequence) PrepareHeavyDownloadExecution(bool updateModdedPaths)
    {
        if (!updateModdedPaths)
        {
            return (CancellationToken.None, 0);
        }

        lock (_downloadGate)
        {
            // sequence id lets us clear only the active heavy download state in finally blocks
            var downloadSequence = Interlocked.Increment(ref _downloadSequence);
            _activeDownloadSequence = downloadSequence;
            _applyQueue.SignalIdleStateChanged();

            _downloadCancellationTokenSource?.Dispose();
            _downloadCancellationTokenSource = CreateOperationLinkedTokenSource();
            return (_downloadCancellationTokenSource.Token, downloadSequence);
        }
    }

    internal void CancelPendingApply(string reason)
    {
        LogDownloadCancellation(reason);
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;
        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;
        _applyQueue.SignalIdleStateChanged();
    }

    private Task? _pairDownloadTask;

    private async Task DownloadAndApplyCharacterAsync(ApplyContext applyContext)
    {
        var applicationBase = applyContext.ApplicationBase;
        var charaData = applyContext.CharacterData;
        var updatedData = applyContext.UpdatedData;
        var updateModdedPaths = applyContext.UpdateModdedPaths;
        var updateManip = applyContext.UpdateManip;
        var downloadToken = applyContext.Token;
        var downloadSequence = applyContext.DownloadSequence;
        var consumedForceApplyMods = applyContext.ConsumedForceApplyMods;
        var requiresHeavyLimiter = updateModdedPaths || updateManip;

        IAsyncDisposable? concurrencyLease = null;
        try
        {
            if (requiresHeavyLimiter)
            {
                concurrencyLease = await _pairProcessingLimiter.AcquireAsync(downloadToken).ConfigureAwait(false);
            }

            var downloadStageResult = await _applyDownloadStage.ExecuteAsync(new PairApplyDownloadStageRequest(
                applicationBase,
                charaData,
                updatedData,
                updateModdedPaths,
                downloadToken,
                consumedForceApplyMods)).ConfigureAwait(false);
            if (!downloadStageResult.ContinueDispatch)
            {
                return;
            }
            var moddedPaths = downloadStageResult.ModdedPaths;

            downloadToken.ThrowIfCancellationRequested();

            var handlerForApply = _charaHandler;
            if (handlerForApply is null || handlerForApply.Address == nint.Zero)
            {

                CacheApplyState(charaData, consumedForceApplyMods, "Handler not available for application", "HandlerUnavailable");
                return;
            }

            await _applicationDispatchGate.WaitAsync(downloadToken).ConfigureAwait(false);

            try
            {
                while (_applicationTask is { IsCompleted: false } activeApplicationTask && !downloadToken.IsCancellationRequested)
                {
                    await _applyQueue.WaitForTaskOrIdleStateChangeAsync(activeApplicationTask, downloadToken).ConfigureAwait(false);
                }

                if (downloadToken.IsCancellationRequested)
                {
                    CacheApplyState(charaData, consumedForceApplyMods);
                    return;
                }

                _applicationCancellationTokenSource?.Dispose();
                _applicationCancellationTokenSource = CreateOperationLinkedTokenSource(downloadToken);
                var token = _applicationCancellationTokenSource.Token;
                var applyStageContext = applyContext with { Token = token };

                _applicationTask = ApplyCharacterDataAsync(new ApplyExecutionContext(applyStageContext, handlerForApply, moddedPaths));
                _applyQueue.SignalIdleStateChanged();
                _ = _applicationTask.ContinueWith(
                    _ => _applyQueue.SignalIdleStateChanged(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            finally
            {
                _applicationDispatchGate.Release();
            }
        }
        catch (OperationCanceledException) when (downloadToken.IsCancellationRequested)
        {
            CacheApplyState(charaData, consumedForceApplyMods);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[BASE-{appBase}] Download/apply failed for {handler}", applicationBase, GetLogIdentifier());
            CacheApplyState(charaData, consumedForceApplyMods, $"Download/apply failed: {ex.Message}", "Exception");
        }
        finally
        {
            if (concurrencyLease is not null)
            {
                await concurrencyLease.DisposeAsync().ConfigureAwait(false);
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

            _activeDownloadSequence = 0;
            _applyQueue.SignalIdleStateChanged();
        }
    }

    private void ScheduleOptimizationCompletionReapply(Guid applicationBase, CharacterData charaData, IReadOnlyCollection<string> textureHashes, IReadOnlyCollection<string> modelHashes, CancellationToken cancellationToken)
    {
        if (textureHashes.Count == 0 && modelHashes.Count == 0)
        {
            return;
        }

        var safeTextureHashes = textureHashes.Where(static hash => !string.IsNullOrWhiteSpace(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safeModelHashes = modelHashes.Where(static hash => !string.IsNullOrWhiteSpace(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        CollectOptimizationHashesFromCharacterData(charaData, safeTextureHashes, safeModelHashes);

        var dataHash = charaData.DataHash.Value;
        _ = WaitForOptimizationAndReapplyAsync(applicationBase, safeTextureHashes, safeModelHashes, dataHash, cancellationToken);
    }

    private async Task WaitForOptimizationAndReapplyAsync(
        Guid applicationBase,
        IReadOnlyCollection<string> textureHashes,
        IReadOnlyCollection<string> modelHashes,
        string dataHash,
        CancellationToken token)
    {
        try
        {
            await WaitForOptimizationStabilizationAsync(textureHashes, modelHashes, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "[BASE-{appBase}] Failed waiting for optimization completion for {handler}", applicationBase, GetLogIdentifier());
            return;
        }

        if (textureHashes.Count > 0)
        {
            _playerPerformanceService.InvalidateEffectiveTextureSizes(textureHashes);
        }

        if (modelHashes.Count > 0)
        {
            _playerPerformanceService.InvalidateEffectiveModelMetrics(modelHashes);
        }

        MarkPerformanceMetricsDirty();

        if (token.IsCancellationRequested || !IsVisible || IsPaused() || !CanApplyNow())
        {
            return;
        }

        var cachedData = _cachedData;
        if (cachedData is null || !string.Equals(cachedData.DataHash.Value, dataHash, StringComparison.Ordinal))
        {
            return;
        }

        Logger.LogTrace("[BASE-{appBase}] Optimization finished for {handler} hash {hash}; scheduling reapply",
            applicationBase,
            GetLogIdentifier(),
            dataHash);
        ApplyLastReceivedData(forced: true);
    }

    private static void CollectOptimizationHashesFromCharacterData(
        CharacterData charaData,
        HashSet<string> textureHashes,
        HashSet<string> modelHashes)
    {
        foreach (var replacement in charaData.FileReplacements.Values.SelectMany(static list => list))
        {
            if (string.IsNullOrWhiteSpace(replacement.Hash))
            {
                continue;
            }

            if (replacement.GamePaths.Any(AssetPathClassifier.IsTexturePath))
            {
                textureHashes.Add(replacement.Hash);
            }

            if (replacement.GamePaths.Any(AssetPathClassifier.IsModelPath))
            {
                modelHashes.Add(replacement.Hash);
            }
        }
    }

    private async Task WaitForOptimizationStabilizationAsync(
        IReadOnlyCollection<string> textureHashes,
        IReadOnlyCollection<string> modelHashes,
        CancellationToken token)
    {
        const int stabilizationPasses = 3;
        var stabilizationDelay = TimeSpan.FromMilliseconds(150);

        for (var pass = 0; pass < stabilizationPasses; pass++)
        {
            if (textureHashes.Count > 0)
            {
                await _textureDownscaleService.WaitForPendingJobsAsync(textureHashes, token).ConfigureAwait(false);
            }

            if (modelHashes.Count > 0)
            {
                await _modelDecimationService.WaitForPendingJobsAsync(modelHashes, token).ConfigureAwait(false);
            }

            if (pass + 1 >= stabilizationPasses)
            {
                break;
            }

            await Task.Delay(stabilizationDelay, token).ConfigureAwait(false);
        }
    }

    private void CacheApplyState(
        CharacterData charaData,
        bool consumedForceApplyMods = false,
        string? failureReason = null,
        string? failureCondition = null)
    {
        _applyResultApplier.CacheApplyState(charaData, consumedForceApplyMods, failureReason, failureCondition);
    }

    private void RestoreApplyIntent(bool consumedForceApplyMods)
    {
        _applyResultApplier.RestoreApplyIntent(consumedForceApplyMods);
    }

    private async Task ApplyCharacterDataAsync(ApplyExecutionContext executionContext)
    {
        var applyContext = executionContext.ApplyContext;
        var applicationBase = applyContext.ApplicationBase;
        var handlerForApply = executionContext.HandlerForApply;
        var charaData = applyContext.CharacterData;
        var updatedData = applyContext.UpdatedData;
        var updateModdedPaths = applyContext.UpdateModdedPaths;
        var updateManip = applyContext.UpdateManip;
        var moddedPaths = executionContext.ModdedPaths;
        var token = applyContext.Token;
        var consumedForceApplyMods = applyContext.ConsumedForceApplyMods;

        var applyCompletedSuccessfully = false;
        try
        {
            _applicationId = Guid.NewGuid();


            var requiresPenumbraState = updateModdedPaths || updateManip;
            var (targetReady, penumbraCollection) = await TryPrepareApplyTargetAsync(
                applicationBase,
                handlerForApply,
                charaData,
                requiresPenumbraState,
                consumedForceApplyMods,
                token).ConfigureAwait(false);
            if (!targetReady)
            {
                return;
            }

            var penumbraStageResult = await _applyPenumbraStage.ExecuteAsync(new PairApplyPenumbraStageRequest(
                applicationBase,
                _applicationId,
                handlerForApply,
                charaData,
                moddedPaths,
                updateModdedPaths,
                updateManip,
                penumbraCollection,
                consumedForceApplyMods,
                token)).ConfigureAwait(false);
            if (!penumbraStageResult.ContinueApply)
            {
                return;
            }

            var customizationStageResult = await _applyCustomizationStage.ExecuteAsync(new PairApplyCustomizationStageRequest(
                _applicationId,
                updatedData,
                charaData,
                token)).ConfigureAwait(false);
            if (!customizationStageResult.PlayerApplied)
            {
                CacheApplyState(charaData, consumedForceApplyMods, "Player customization apply failed", "PlayerApplyFailed");
                return;
            }

            await CommitApplySuccessAsync(
                charaData,
                forceRecomputeMetrics: updateModdedPaths)
                .ConfigureAwait(false);
            applyCompletedSuccessfully = true;
        }
        catch (OperationCanceledException)
        {
            Logger.LogTrace("[{applicationId}] Application cancelled for {handler}", _applicationId, GetLogIdentifier());
            CacheApplyState(charaData, consumedForceApplyMods);
        }
        catch (Exception ex)
        {
            RestoreApplyIntent(consumedForceApplyMods);
            if (ex is AggregateException aggr && aggr.InnerExceptions.Any(e => e is ArgumentNullException))
            {
                IsVisible = false;
                SetForceApplyMods(true);
                _cachedData = charaData;
                Logger.LogTrace("[{applicationId}] Cancelled, player turned null during application", _applicationId);
            }
            else
            {
                Logger.LogWarning(ex, "[{applicationId}] Cancelled", _applicationId);
            }
            CacheApplyState(charaData, failureReason: $"Application failed: {ex.Message}", failureCondition: "Exception");
        }
        finally
        {
            if (!applyCompletedSuccessfully)
            {
                RestoreApplyIntent(consumedForceApplyMods);
            }
        }
    }

    private async Task<(bool Success, Guid PenumbraCollection)> TryPrepareApplyTargetAsync(
        Guid applicationBase,
        GameObjectHandler handlerForApply,
        CharacterData charaData,
        bool requiresPenumbraState,
        bool consumedForceApplyMods,
        CancellationToken token)
    {
        Logger.LogTrace("[{applicationId}] Waiting for initial draw for for {handler}", _applicationId, handlerForApply);
        var fullyLoaded = await WaitForDrawAndFullyLoadedAsync(_applicationId, handlerForApply, token).ConfigureAwait(false);
        if (!fullyLoaded)
        {
            Logger.LogTrace("[BASE-{applicationId}] Timed out waiting for {handler} to fully load, caching data for later application",
                applicationBase, GetLogIdentifier());
            CacheApplyState(charaData, consumedForceApplyMods, "Actor not fully loaded within timeout", "FullyLoadedTimeout");
            return (false, Guid.Empty);
        }

        token.ThrowIfCancellationRequested();

        if (!requiresPenumbraState)
        {
            return (true, Guid.Empty);
        }

        var penumbraCollection = EnsurePenumbraCollection();
        if (penumbraCollection == Guid.Empty)
        {

            CacheApplyState(charaData, consumedForceApplyMods, "Penumbra collection unavailable", "PenumbraUnavailable");
            return (false, Guid.Empty);
        }

        return (true, penumbraCollection);
    }

    private void UpdateLastAppliedDataBytes(Dictionary<(string GamePath, string? Hash), string> moddedPaths)
    {
        long total = 0;
        bool any = false;
        foreach (var filePath in moddedPaths.Values.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Exists)
                {
                    total += fi.Length;
                    any = true;
                }
            }
            catch
            {
                // skip inaccessible paths
            }
        }

        LastAppliedDataBytes = any ? total : -1;
    }

    private Task<bool> ApplyCustomizationBatchAsync(
        KeyValuePair<ObjectKind, HashSet<PlayerChanges>> changes,
        CharacterData charaData,
        CancellationToken token,
        Guid applicationId)
    {
        var customizationContext = new CustomizationApplyContext(applicationId, changes, charaData, token);
        return ApplyCustomizationDataAsync(customizationContext);
    }

    private Task CommitApplySuccessAsync(CharacterData charaData, bool forceRecomputeMetrics)
    {
        return _applyResultApplier.CommitApplySuccessAsync(_applicationId, charaData, forceRecomputeMetrics);
    }

    private void PersistDownloadRawSizes(IEnumerable<DownloadFileTransfer> downloads)
    {
        foreach (var download in downloads)
        {
            if (string.IsNullOrWhiteSpace(download.Hash) || download.TotalRaw <= 0)
            {
                continue;
            }

            _fileDbManager.UpdateSizeInfo(download.Hash, original: download.TotalRaw);
        }
    }

    public void SetPaused(bool paused)
    {
        _runtimeCoordinator.SetPaused(paused);
    }

    private void FrameworkUpdate()
    {
        _runtimeCoordinator.FrameworkUpdate();
    }

    private void FrameworkUpdateCore()
    {
        if (string.IsNullOrEmpty(PlayerName) && _charaHandler is null)
        {
            var now = DateTime.UtcNow;
            if (!_runtimeCoordinator.TryBeginActorLookup(now))
            {
                return;
            }

            var pc = _dalamudUtil.FindPlayerByNameHash(Ident);
            if (pc == default((string, nint))) return;
            Initialize(pc.Name, pc.Address);
            Mediator.Publish(new EventMessage(new Event(PlayerName, GetPrimaryUserData(), nameof(PairHandler), EventSeverity.Informational,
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

    }

    private void HandleVisibilityGain(Guid appData)
    {
        _runtimeCoordinator.HandleVisibilityGain(appData);
    }

    private void HandleVisibilityGainCore(Guid appData)
    {
        if (BlockIfBlacklisted(nameof(TryHandleVisibilityUpdate)))
            return;

        IsVisible = true;
        if (_cachedData is not null)
        {
            if (!IsPaused())
            {
                ApplyCharacterData(appData, _cachedData!, forceApplyCustomization: true);
            }
        }
        else if (LastReceivedCharacterData is not null)
        {
            if (!IsPaused())
            {
                ApplyLastReceivedData(forced: true);
            }
        }
    }

    private void HandleVisibilityLoss(bool logChange, string? cancellationReason = null)
    {
        _runtimeCoordinator.HandleVisibilityLoss(logChange, cancellationReason);
    }

    private void HandleVisibilityLossCore(bool logChange, string? cancellationReason = null)
    {
        IsVisible = false;
        _runtimeCoordinator.RecordVisibilityLoss(cancellationReason);
        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;
        LogDownloadCancellation(cancellationReason ?? "visibility lost");
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;
        _charaHandler?.Invalidate();
        _currentTrackedAddress = nint.Zero;
        _pendingLastKnownAdopt = _lastKnownAddress != nint.Zero;
        SubscribeAddressTracking();
    }

    private async Task PauseInternalAsync()
    {
        try
        {
            if (!IsPaused())
            {
                return;
            }

            Logger.LogTrace("Pausing handler {handler}", GetLogIdentifier());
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
            _applicationCancellationTokenSource?.Dispose();
            _applicationCancellationTokenSource = CreateOperationLinkedTokenSource();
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
            if (IsPaused())
            {
                return;
            }

            Logger.LogTrace("Resuming handler {handler}", GetLogIdentifier());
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
                var penumbraCollection = EnsurePenumbraCollection();
                if (penumbraCollection != Guid.Empty)
                {
                    await _ipcManager.Penumbra.AssignTemporaryCollectionAsync(Logger, penumbraCollection, character.ObjectIndex).ConfigureAwait(false);
                    await _ipcManager.Penumbra.SetTemporaryModsAsync(Logger, applicationId, penumbraCollection, new Dictionary<string, string>(StringComparer.Ordinal)).ConfigureAwait(false);
                    await _ipcManager.Penumbra.SetManipulationDataAsync(Logger, applicationId, penumbraCollection, string.Empty).ConfigureAwait(false);
                    reverted = true;
                }
            }

            var kinds = _customizeIds.SnapshotKinds();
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
            Logger.LogTrace("[{applicationId}] Revert canceled for {handler}", applicationId, GetLogIdentifier());
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handler {handler} during pause", GetLogIdentifier());
        }

        return false;
    }

    private void DisableSync()
    {
        LogDownloadCancellation("sync disabled");
        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;
        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;
    }

    private void EnableSync()
    {
        if (!IsVisible || LastReceivedCharacterData is null)
        {
            return;
        }

        if (IsApplying || !CanApplyNow())
        {
            return;
        }

        ApplyLastReceivedData(forced: true);
    }
}
