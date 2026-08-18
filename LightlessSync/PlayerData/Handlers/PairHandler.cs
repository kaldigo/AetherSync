using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Events;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;
using FileReplacementDataComparer = LightlessSync.PlayerData.Data.FileReplacementDataComparer;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal sealed partial class PairHandler : DisposableMediatorSubscriberBase, IPairHandler
{
    private enum PairLifecycleState
    {
        Online = 0,
        Rendered = 1,
        Unrendered = 2,
        Reloading = 3,
    }

    private sealed record DowntimeData(Guid ApplicationId, PairInboundUpdate InboundUpdate, IReadOnlyList<PairInboundDeltaHint> DeltaHints);
    private readonly record struct RevertActorSnapshot(nint Address, ushort ObjectIndex, string Name);

    /// <summary> tracks the active player customize id for cleanup and revert </summary>
    private sealed class PlayerCustomizeIdState
    {
        private readonly Lock _gate = new();
        private Guid? _value;

        public List<Guid> SnapshotIds()
        {
            lock (_gate)
            {
                return _value.HasValue ? [_value.Value] : [];
            }
        }

        public bool HasValue()
        {
            lock (_gate)
                return _value.HasValue;
        }

        public bool TryGet(out Guid? customizeId)
        {
            lock (_gate)
            {
                customizeId = _value;
                return _value.HasValue;
            }
        }

        public void Set(Guid customizeId)
        {
            lock (_gate)
                _value = customizeId;
        }

        public void Clear()
        {
            lock (_gate)
                _value = null;
        }

        public void ClearIfEquals(Guid customizeId)
        {
            lock (_gate)
            {
                if (_value == customizeId)
                    _value = null;
            }
        }
    }

    private readonly Pair                             _pair;
    private readonly IFramework                       _framework;
    private readonly IHostApplicationLifetime         _lifetime;
    private readonly DalamudUtilService               _dalamudUtil;
    private readonly ActorObjectService               _actorObjectService;
    private readonly ActorDrawReadinessService        _actorDrawReadiness;
    private readonly GameObjectHandlerFactory         _gameObjectHandlerFactory;
    private readonly IpcManager                       _ipcManager;
    private readonly FileDownloadManager              _downloadManager;
    private readonly FileCacheManager                 _fileDbManager;
    private readonly BlacklistService                 _blacklist;
    private readonly SoundActivityMonitor             _soundActivityMonitor;
    private readonly PlayerPerformanceConfigService   _playerPerformanceConfigService;
    private readonly LightlessConfigService           _lightlessConfigService;
    private readonly PlayerPerformanceService         _playerPerformanceService;
    private readonly PairProcessingLimiter            _pairProcessingLimiter;
    private readonly PairAssetResolutionScheduler     _assetResolutionScheduler;
    private readonly ServerConfigurationManager       _serverConfigManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly TextureDownscaleService          _textureDownscaleService;
    private readonly TextureDerivedCacheService       _textureDerivedCacheService;
    private readonly ModelDecimationService           _modelDecimationService;
    private readonly PairAssetOptimizationScheduler   _assetOptimizationScheduler;
    private readonly PairPerformanceMetricsCache      _performanceMetricsCache;
    private readonly PapAnimationService              _papAnimationService;
    private readonly PenumbraTempCollectionJanitor    _tempCollectionJanitor;

    private readonly PairCleanupService               _cleanupService;
    private readonly PairApplyQueue                   _applyQueue;
    private readonly PairApplyGuards                  _applyGuards;
    private readonly PairApplyPreconditions           _applyPreconditions;
    private readonly PairApplyDispatchPlanner         _applyDispatchPlanner;
    private readonly PairApplyResultApplier           _applyResultApplier;
    private readonly PairApplyState                   _applyState;
    private readonly PairAssetResolver                _assetResolver;
    private readonly PairApplyDownloadStage           _applyDownloadStage;
    private readonly PairApplyPenumbraStage           _applyPenumbraStage;
    private readonly PairApplyCustomizationStage      _applyCustomizationStage;
    private readonly IPairAnimationPolicy             _animationPolicy;
    private readonly IPairMetricsCoordinator          _metricsCoordinator;
    private readonly PairPlayerDesiredState           _playerDesiredState;
    private readonly PairPlayerApplyState             _playerApplyState;
    private readonly PairApplyChangeSetResolver       _applyChangeSetResolver;
    private readonly PairPlayerDispatchProjection     _playerDispatchProjection;
    private readonly PairRedrawManager                _pairRedrawManager;
    private readonly PairApplyMetricsTracker          _applyMetricsTracker;
    private readonly PairApplyReplayScheduler         _applyReplayScheduler;
    private readonly PairVisibleReplayCoordinator     _visibleReplayCoordinator;
    private readonly PairOwnedObjectSyncCoordinator   _ownedObjectSyncCoordinator;
    private readonly PairInboundFilterPolicy          _inboundFilterPolicy;
    private readonly IReadOnlyDictionary<ObjectKind, PairOwnedObjectHandler> _ownedObjectHandlers;
    private readonly PairFrameworkCustomizationApplicator                    _frameworkCustomizationApplicator;

    private static readonly ObjectKind[] OwnedObjectKinds = [ObjectKind.Companion, ObjectKind.MinionOrMount, ObjectKind.Pet, ObjectKind.FashionAccessory];

    private readonly Lock         _cleanupGate                  = new();
    private readonly Lock         _collectionGate               = new();
    private readonly Lock         _initializationGate           = new();
    private readonly Lock         _downloadGate                 = new();
    private readonly Lock         _applyPlanningGate            = new();
    private readonly Lock         _pauseTransitionGate          = new();
    private readonly Lock         _retirementRevertGate         = new();
    private readonly Lock         _moodlesSnapshotGate          = new();
    private readonly Lock         _persistentPetModLock         = new();

    private readonly SemaphoreSlim            _metricsComputeGate             = new(1, 1);
    private readonly SemaphoreSlim            _applicationDispatchGate        = new(1, 1);
    private readonly SemaphoreSlim            _collectionMutationGate         = new(1, 1);
    private readonly CancellationTokenSource  _disposeCancellationTokenSource = new();
    private readonly PlayerCustomizeIdState   _playerCustomizeId              = new();
    private readonly Dictionary<string, FileReplacementData> _persistentPetFileReplacements = new(StringComparer.OrdinalIgnoreCase);

    private nint _currentTrackedAddress;

    private bool _pendingLastKnownAdopt;
    private nint _lastKnownAddress = nint.Zero;
    private ushort _lastKnownObjectIndex = ushort.MaxValue;
    private string? _lastKnownName;

    private CancellationTokenSource? _applicationCancellationTokenSource;
    private CancellationTokenSource? _retirementRevertCancellationTokenSource;
    private Task _retirementRevertTask = Task.CompletedTask;
    private Guid _applicationId;
    private Task? _applicationTask;
    private int _applyDispatchPendingCount;
    private DowntimeData? _dataReceivedInDowntime;
    private GameObjectHandler? _charaHandler;
    private CancellationTokenSource? _downloadCancellationTokenSource;

    private PairLifecycleState _lifecycleState = PairLifecycleState.Online;
    private Guid _penumbraCollection;
    private long _penumbraCollectionGeneration;
    private Guid _lastAppliedManipulationCollection;
    private Task _pauseTransitionTask = Task.CompletedTask;
    private bool _wasRevertedOnPause;
    private volatile bool _isPaused;
    private int _pauseRevertInProgress;
    private int _disposing;
    private DateTime _nextActorLookupUtc = DateTime.MinValue;
    private DateTime _nextHookRepairAttemptUtc = DateTime.MinValue;
    private string? _lastVisibilityLossReason;
    private DateTime? _lastVisibilityLossAt;
    private DateTime? _lastDataReceivedAt;
    private PairInboundUpdateType _lastInboundUpdateType = PairInboundUpdateType.Full;
    private PairInboundDeltaHint[] _lastInboundDeltaHints = Array.Empty<PairInboundDeltaHint>();
    private DateTime? _lastApplyAttemptAt;
    private DateTime? _lastSuccessfulApplyAt;
    private string? _lastFailureReason;
    private IReadOnlyList<string> _lastBlockingConditions = Array.Empty<string>();
    private int _missingCriticalMods;
    private int _missingNonCriticalMods;
    private int _missingForbiddenMods;
    private int _missingInvalidMods;
    private bool _moodlesSnapshotCaptured;
    private string _lastAppliedManipulationData = string.Empty;
    private string _moodlesOriginalSnapshot = string.Empty;
    private string? _moodlesLastAppliedSnapshot;
    private Guid _lastAppliedModCollection;
    private Dictionary<string, string>? _lastAppliedModPaths;
    private AnimationValidationSnapshot? _lastAnimationValidationSnapshot;
    private AnimationValidationSnapshotBuilder? _pendingSnapshotBuilder;


    private const int DrawWaitTimeoutMsPlayer = 30000;
    private const int DrawWaitTimeoutMsOther = 5000;
    private const int FullyLoadedTimeoutMsPlayer = 30000;
    private const int FullyLoadedTimeoutMsOther = 5000;
    private const string ModsRefreshCancelReason = "newer mods update replaced active mods download";
    private static readonly TimeSpan HookRepairAttemptInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OwnedObjectRenderApplyPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan ActorLookupInterval = TimeSpan.FromSeconds(1);

    private int _downloadSequence;
    private int _activeDownloadSequence;
    private string? _lastDownloadCancelReason;
    private DateTime? _lastDownloadCancelAt;
    public string Ident { get; }
    public bool Initialized { get; private set; }
    public bool ScheduledForDeletion { get; set; }

    public bool IsVisible => _lifecycleState == PairLifecycleState.Rendered;

    public long LastAppliedDataBytes { get; private set; } = -1;
    public long LastAppliedDataTris { get; set; } = -1;
    public long LastAppliedApproximateEffectiveTris { get; set; } = -1;
    public long LastAppliedApproximateVRAMBytes { get; set; } = -1;
    public long LastAppliedApproximateEffectiveVRAMBytes { get; set; } = -1;
    public CharacterData? LastReceivedCharacterData => _pair.LastReceivedCharacterData;
    public int MissingCriticalMods => _missingCriticalMods;
    public int MissingNonCriticalMods => _missingNonCriticalMods;
    public int MissingForbiddenMods => _missingForbiddenMods;
    public int MissingInvalidMods => _missingInvalidMods;
    public DateTime? LastDataReceivedAt => _lastDataReceivedAt;
    public DateTime? LastApplyAttemptAt => _lastApplyAttemptAt;
    public DateTime? LastSuccessfulApplyAt => _lastSuccessfulApplyAt;
    public string? LastDownloadCancelReason => _lastDownloadCancelReason;
    public DateTime? LastDownloadCancelAt => _lastDownloadCancelAt;
    public string? LastVisibilityLossReason => _lastVisibilityLossReason;
    public DateTime? LastVisibilityLossAt => _lastVisibilityLossAt;
    public string? LastFailureReason => _lastFailureReason;
    public IReadOnlyList<string> LastBlockingConditions => _lastBlockingConditions;
    public bool IsApplying => Volatile.Read(ref _applyDispatchPendingCount) > 0 || _applicationTask is { IsCompleted: false };
    public bool IsDownloading => _downloadManager.IsDownloadingFor(GetDownloadOwnerKey());
    public int PendingDownloadCount
        => _downloadManager.GetPendingDownloadCount(GetDownloadOwnerKey());
    public int ForbiddenDownloadCount => _downloadManager.ForbiddenTransferCount;
    public PairApplyMetricsInfo GetApplyMetrics() => _applyMetricsTracker.GetSnapshot();
    public Dictionary<string, object?>? GetDownloadManagerDiagnostics() => _downloadManager.GetDiagnosticInfo();
    public AnimationValidationSnapshot? LastAnimationValidationSnapshot => _lastAnimationValidationSnapshot;

    public PairHeightThresholdDebugInfo GetHeightThresholdDebugInfo()
    {
        var diagnostic = _playerPerformanceService.GetHeightThresholdDiagnostic(GetPrimaryUserDataSafe().UID);
        return diagnostic is { } value
            ? new PairHeightThresholdDebugInfo(
                true,
                value.Status.ToString(),
                value.Disposition.ToString(),
                value.UnavailableReason == PlayerHeightUnavailableReason.None ? null : value.UnavailableReason.ToString(),
                string.IsNullOrEmpty(value.Details) ? null : value.Details,
                value.EvaluatedAtUtc,
                value.InputFingerprint)
            : PairHeightThresholdDebugInfo.Empty;
    }

    /// <summary>
    /// Captures rendered skeleton data and builds (or rebuilds) the animation validation snapshot.
    /// Called lazily from the debug animation validation explorer UI.
    /// </summary>
    public async Task RefreshRenderedSkeletonSnapshotAsync()
    {
        var handler = _charaHandler;
        if (handler == null || !IsVisible) return;

        var existingSnapshot = _lastAnimationValidationSnapshot;
        var builder = _pendingSnapshotBuilder;

        if (existingSnapshot == null && builder == null) return;

        try
        {
            var renderedPartials = await CaptureRenderedSkeletonDataAsync(handler)
                .ConfigureAwait(false);

            if (builder != null)
            {
                _lastAnimationValidationSnapshot = builder.Build(renderedPartials);
            }
            else if (existingSnapshot != null)
            {
                _lastAnimationValidationSnapshot = new AnimationValidationSnapshot
                {
                    PairDataSkeletons = existingSnapshot.PairDataSkeletons,
                    PairDataBodyBoneCount = existingSnapshot.PairDataBodyBoneCount,
                    PairDataBodyBucket = existingSnapshot.PairDataBodyBucket,
                    RenderedPartials = renderedPartials,
                    BlockedPaps = existingSnapshot.BlockedPaps,
                    ValidatedPaps = existingSnapshot.ValidatedPaps,
                    CapturedAtUtc = DateTime.UtcNow,
                };
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to refresh rendered skeleton for {handler}", GetLogIdentifier());
        }
    }

    private async Task<List<RenderedPartialSkeleton>> CaptureRenderedSkeletonDataAsync(
        GameObjectHandler handler)
    {
        var partials = await _dalamudUtil
            .RunOnFrameworkThread(() => AnimationSkeletonUtility.GetRenderedPartialSkeletons(handler))
            .ConfigureAwait(false);

        return partials ?? [];
    }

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
        ActorDrawReadinessService actorDrawReadiness,
        IHostApplicationLifetime lifetime,
        FileCacheManager fileDbManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        PairProcessingLimiter pairProcessingLimiter,
        ServerConfigurationManager serverConfigManager,
        TextureDownscaleService textureDownscaleService,
        TextureDerivedCacheService textureDerivedCacheService,
        ModelDecimationService modelDecimationService,
        PairAssetResolutionScheduler assetResolutionScheduler,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        PairPerformanceMetricsCache performanceMetricsCache,
        PenumbraTempCollectionJanitor tempCollectionJanitor,
        PapAnimationService papAnimationService,
        LightlessConfigService configService,
        BlacklistService blacklist,
        SoundActivityMonitor soundActivityMonitor,
        PairInboundFilterPolicy inboundFilterPolicy,
        PairRedrawEventTracker redrawEventTracker) : base(logger, mediator)
    {
        // core services
        _pair                             = pair;
        Ident                             = pair.Ident;
        _isPaused                         = pair.IsEffectivelyPaused;
        _gameObjectHandlerFactory         = gameObjectHandlerFactory;
        _ipcManager                       = ipcManager;
        _downloadManager                  = transferManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtil                      = dalamudUtil;
        _framework                        = framework;
        _actorObjectService               = actorObjectService;
        _actorDrawReadiness               = actorDrawReadiness;
        _lifetime                         = lifetime;
        _fileDbManager                    = fileDbManager;
        _playerPerformanceConfigService   = playerPerformanceConfigService;
        _lightlessConfigService           = configService;
        _playerPerformanceService         = playerPerformanceService;
        _pairProcessingLimiter            = pairProcessingLimiter;
        _serverConfigManager              = serverConfigManager;
        _textureDownscaleService          = textureDownscaleService;
        _textureDerivedCacheService       = textureDerivedCacheService;
        _modelDecimationService           = modelDecimationService;
        _assetResolutionScheduler         = assetResolutionScheduler;
        _assetOptimizationScheduler       = assetOptimizationScheduler;
        _performanceMetricsCache          = performanceMetricsCache;
        _tempCollectionJanitor            = tempCollectionJanitor;
        _papAnimationService              = papAnimationService;
        _blacklist                        = blacklist;
        _soundActivityMonitor             = soundActivityMonitor;
        _inboundFilterPolicy              = inboundFilterPolicy;

        // pair runtime
        _playerDesiredState       = new PairPlayerDesiredState();
        _playerApplyState         = new PairPlayerApplyState();
        _playerDispatchProjection = new PairPlayerDispatchProjection();
        _applyMetricsTracker      = new PairApplyMetricsTracker(Logger, GetLogIdentifier, () => configService.Current.LogPerformance);
        _cleanupService           = new PairCleanupService(this);
        _assetResolver            = new PairAssetResolver(
            Logger,
            _fileDbManager,
            _downloadManager,
            _textureDerivedCacheService,
            _textureDownscaleService,
            _modelDecimationService,
            _assetResolutionScheduler,
            configService,
            (hash, gamePath) => _pair.ShouldUseOriginalAsset(hash, gamePath));
        _animationPolicy = new PairAnimationPolicy(Logger, _papAnimationService, configService, GetLogIdentifier);
        _pairRedrawManager = new PairRedrawManager(
            Logger,
            _ipcManager,
            _dalamudUtil,
            redrawEventTracker);

        // apply pipeline
        _applyGuards            = CreateApplyGuards();
        _applyPreconditions     = CreateApplyPreconditions();
        _applyChangeSetResolver = CreateApplyChangeSetResolver();
        _applyDispatchPlanner   = CreateApplyDispatchPlanner();
        _applyResultApplier     = CreateApplyResultApplier();
        _applyState             = CreateApplyState();
        _applyReplayScheduler   = new PairApplyReplayScheduler(
            Logger,
            GetLogIdentifier,
            CanDispatchDeferredApplyReplay,
            CreateDesiredFullInboundUpdate,
            ApplyCharacterDataInternal,
            SignalApplyIdleStateChanged);

        // owned object sync
        _ownedObjectHandlers = CreateOwnedObjectHandlers();
        _ownedObjectSyncCoordinator = new PairOwnedObjectSyncCoordinator(
            _ownedObjectHandlers,
            () => IsVisible,
            IsPauseBlockingRuntimeWork,
            () => _charaHandler is not null && _charaHandler.Address != nint.Zero);
        _visibleReplayCoordinator = new PairVisibleReplayCoordinator(
            Logger,
            _dalamudUtil,
            _actorObjectService,
            IsPauseBlockingRuntimeWork,
            () => IsVisible,
            () => _playerDesiredState.HasState,
            () => _pair.HasReceivedState,
            () => _charaHandler?.Address ?? nint.Zero,
            GetLogIdentifier,
            () => CreateDesiredFullInboundUpdate(PairApplyIntent.FromForcedReplay(true)),
            ApplyCharacterDataInternal,
            () => ApplyLastReceivedData(forced: true),
            WaitForApplyReplayIdleAsync,
            _ownedObjectSyncCoordinator.RequestBootstrap,
            () => CreateOperationLinkedTokenSource(),
            OwnedObjectRenderApplyPollInterval,
            FullyLoadedTimeoutMsPlayer);
        _applyQueue = new PairApplyQueue(
            Logger,
            () => Ident,
            EnsureInitialized,
            IsPauseBlockingRuntimeWork,
            () => BlockIfBlacklisted(nameof(ApplyLastReceivedData)),
            _visibleReplayCoordinator.RequestReplay,
            BuildLastReceivedInboundUpdate,
            ApplyInboundUpdateToOwnedObjects,
            () => IsVisible,
            _visibleReplayCoordinator.ShouldDeferVisibleApply,
            CacheSanitizedData,
            ApplyCharacterDataCore,
            LoadCachedCharacterDataCore);

        // stage setup
        _frameworkCustomizationApplicator = CreateFrameworkCustomizationApplicator();
        _applyDownloadStage      = CreateApplyDownloadStage();
        _applyPenumbraStage      = CreateApplyPenumbraStage();
        _applyCustomizationStage = CreateApplyCustomizationStage();
        _metricsCoordinator = new PairMetricsCoordinator(FetchPerformanceMetricsFromCacheInternal, EnsurePerformanceMetricsInternalAsync);

        // startup
        _soundActivityMonitor.Register(this);
        EnsureInitialized();
    }

    public async Task InitializeAsync()
    {
        EnsureInitialized();
        await _dalamudUtil.RunOnFrameworkThread(TryBootstrapActorBindingForOnlineInit).ConfigureAwait(false);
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

            Initialized = true;
        }
    }

    private Dictionary<ObjectKind, PairOwnedObjectHandler> CreateOwnedObjectHandlers()
    {
        Dictionary<ObjectKind, PairOwnedObjectHandler> handlers = [];
        foreach (var objectKind in OwnedObjectKinds)
        {
            handlers.Add(objectKind, CreateOwnedObjectHandler(objectKind));
        }

        return handlers;
    }

    private PairOwnedObjectHandler CreateOwnedObjectHandler(ObjectKind objectKind)
    {
        return new PairOwnedObjectHandler(
            Logger,
            Mediator,
            objectKind,
            GetLogIdentifier,
            _actorObjectService,
            _dalamudUtil,
            _ipcManager,
            () => IsVisible,
            IsPauseBlockingRuntimeWork,
            () => _charaHandler?.Address ?? nint.Zero,
            playerAddress => PairOwnedObjectAddressResolver.ResolveAddressAsync(_dalamudUtil, objectKind, playerAddress),
            CanApplyNow,
            () => HasActiveOwnedModState(objectKind));
    }

    private bool HasActiveOwnedModState(ObjectKind objectKind)
    {
        if (objectKind == ObjectKind.Player)
        {
            return false;
        }

        foreach (var kind in _playerApplyState.GetFileReplacementKinds())
        {
            if (kind == objectKind)
            {
                return true;
            }
        }

        return false;
    }

    private PairApplyGuards CreateApplyGuards()
    {
        return new PairApplyGuards(
            Logger,
            Mediator,
            new PairApplyGuards.Runtime(
                () => PlayerName,
                GetLogIdentifier,
                () => _dalamudUtil.IsInCombat,
                () => _dalamudUtil.IsPerforming,
                () => _dalamudUtil.IsInCutscene,
                () => _dalamudUtil.IsInGpose,
                () => _dalamudUtil.ShouldBlockPairApplyDuringLoadScreen,
                () => _ipcManager.Penumbra.APIAvailable,
                () => _ipcManager.Glamourer.APIAvailable,
                SetDowntimeData,
                SetUploading,
                (reason, condition) => RecordFailure(reason, condition),
                () => _charaHandler == null,
                () => PlayerCharacter == IntPtr.Zero,
                LogApplyCheckState,
                CaptureDeferredApplyState));
    }

    private PairApplyPreconditions CreateApplyPreconditions()
    {
        return new PairApplyPreconditions(
            Logger,
            new PairApplyPreconditions.Runtime(
                GetPrimaryUserData,
                (operation, applicationBase) => BlockIfBlacklisted(operation, applicationBase),
                () => _lastApplyAttemptAt = DateTime.UtcNow,
                ClearFailureState,
                TryValidateInboundUpdateForApply,
                TryDeferForRuntimeState,
                () => _charaHandler is not null && PlayerCharacter != IntPtr.Zero,
                () => !_actorObjectService.HooksActive,
                TryConstructHandlerFromTracking,
                HasTrackedActorCandidate,
                GetLogIdentifier,
                () => _applyState.ForceApplyMods,
                () => _playerApplyState.CurrentDataHash));
    }

    private PairApplyChangeSetResolver CreateApplyChangeSetResolver()
    {
        return new PairApplyChangeSetResolver(
            Logger,
            this,
            data => GetCharacterDataForDiff(data),
            () => GetCachedDataForDiff());
    }

    private PairApplyDispatchPlanner CreateApplyDispatchPlanner()
    {
        return new PairApplyDispatchPlanner(
            new PairApplyDispatchPlanner.Runtime(
                () => _applyState.ForceApplyCustomization,
                () => _applyState.ForceApplyMods,
                SetForceApplyCustomization,
                SetForceApplyMods,
                ConsumeForceApplyMods,
                () => _playerApplyState.CurrentDataHash,
                inboundUpdate => _playerApplyState.ComputeProjectedDataHash(inboundUpdate),
                () => _pairRedrawManager.HasPendingNextApplyPlayerRedraw,
                ResolveChangeSetForApply),
            _playerDispatchProjection);
    }

    private PairApplyResultApplier CreateApplyResultApplier()
    {
        return new PairApplyResultApplier(
            Logger,
            _playerPerformanceService,
            this,
            new PairApplyResultApplier.Runtime(
                GetLogIdentifier,
                data => _playerApplyState.ReplaceWith(data),
                ResetMissingModCounts,
                SetForceApplyCustomization,
                SetForceApplyMods,
                ShouldRecomputePerformanceMetrics,
                MarkPerformanceMetricsClean,
                StorePerformanceMetrics,
                NotifyPerformanceMetricsChanged,
                timestamp => _lastSuccessfulApplyAt = timestamp,
                ClearFailureState,
                (reason, condition) => RecordFailure(reason, condition)));
    }

    private PairApplyState CreateApplyState()
    {
        return new PairApplyState(new PairApplyState.Runtime(
            ResetTransientApplyStateCore,
            () => LastAppliedApproximateVRAMBytes,
            () => LastAppliedApproximateEffectiveVRAMBytes,
            () => LastAppliedDataTris,
            () => LastAppliedApproximateEffectiveTris));
    }

    private PairApplyDownloadStage CreateApplyDownloadStage()
    {
        return new PairApplyDownloadStage(
            Logger,
            Mediator,
            _downloadManager,
            _pairProcessingLimiter,
            new PairApplyDownloadStage.Runtime(
                GetLogIdentifier,
                () => PlayerName,
                GetPrimaryUserData,
                GetDownloadOwnerKey,
                GetDownloadPriority,
                ShouldSkipTextureDownscaleForPreferredPair,
                ShouldSkipModelDecimationForPreferredPair,
                CreateApplyAssetResolutionSession,
                RealizeApplyAssetsAsync,
                PersistDownloadRawSizes,
                CheckDownloadVramThresholds,
                CheckAppliedThresholdsAsync,
                (reason, condition) => RecordFailure(reason, condition),
                CacheApplyState,
                RestoreApplyIntent,
                () => _charaHandler,
                ClearDownloadState,
                SchedulePairAssetOptimization,
                () => _playerPerformanceConfigService.Current.OptimizeTexturesBeforeApply,
                (hashes, token) => _textureDownscaleService.WaitForPendingJobsAsync(hashes, token),
                _playerPerformanceService.InvalidateEffectiveTextureSizes));
    }

    private PairAssetOptimizationScheduleResult SchedulePairAssetOptimization(
        CharacterData data,
        bool optimizeTextures,
        bool optimizeModels,
        CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;
        optimizeTextures &= PairOptimizationService.IsTextureOptimizationEnabled(config);
        optimizeModels &= config.EnableModelDecimation;
        if ((!optimizeTextures && !optimizeModels) || cancellationToken.IsCancellationRequested)
            return PairAssetOptimizationScheduleResult.Empty;

        var targets = _assetOptimizationScheduler.CollectTargets(data, optimizeTextures, optimizeModels);
        return _assetOptimizationScheduler.Schedule(
            targets,
            optimizeTextures,
            optimizeModels,
            forceRebuild: false,
            _pair.ShouldUseOriginalTexture,
            _pair.ShouldUseOriginalModel,
            priority: AssetProcessingPriority.Foreground,
            cancellationToken: _lifetime.ApplicationStopping);
    }

    private PairApplyPenumbraStage CreateApplyPenumbraStage()
    {
        return new PairApplyPenumbraStage(
            Logger,
            _dalamudUtil,
            _ipcManager,
            _animationPolicy,
            new PairApplyPenumbraStage.Runtime(
                GetLogIdentifier,
                CacheApplyState,
                SplitPapMappings,
                IsModStateAlreadyApplied,
                StoreAppliedModState,
                IsManipulationAlreadyApplied,
                StoreAppliedManipulation));
    }

    private PairFrameworkCustomizationApplicator CreateFrameworkCustomizationApplicator()
    {
        return new PairFrameworkCustomizationApplicator(
            Logger,
            _dalamudUtil,
            _ipcManager,
            new PairFrameworkCustomizationApplicator.Runtime(
                GetLogIdentifier,
                GetPlayerCustomizeId,
                StorePlayerCustomizeId,
                TryApplyMoodlesOnFrameworkThread));
    }

    private PairApplyCustomizationStage CreateApplyCustomizationStage()
    {
        return new PairApplyCustomizationStage(
            Logger,
            new PairApplyCustomizationStage.Runtime(
                GetLogIdentifier,
                ApplyCustomizationBatchAsync));
    }

    private Guid? GetPlayerCustomizeId()
        => _playerCustomizeId.TryGet(out var customizeId) ? customizeId : null;

    private void StorePlayerCustomizeId(Guid? customizeId)
    {
        if (customizeId.HasValue)
            _playerCustomizeId.Set(customizeId.Value);
        else
            _playerCustomizeId.Clear();
    }

    private DownloadPriority GetDownloadPriority()
    {
        if (!_lightlessConfigService.Current.PrioritizeDirectAndPreferredPairDownloads)
            return DownloadPriority.Normal;

        return _pair.IsDirectlyPaired || _pair.UserPair.OwnPermissions.IsSticky()
            ? DownloadPriority.High
            : DownloadPriority.Normal;
    }

    private bool ShouldSkipTextureDownscaleForPreferredPair()
    {
        return _playerPerformanceConfigService.Current.SkipTextureDownscaleForPreferredPairs
            && _pair.IsDirectlyPaired
            && _pair.UserPair.OwnPermissions.IsSticky();
    }

    private bool ShouldSkipModelDecimationForPreferredPair()
    {
        return _playerPerformanceConfigService.Current.SkipModelDecimationForPreferredPairs
            && _pair.IsDirectlyPaired
            && _pair.UserPair.OwnPermissions.IsSticky();
    }

    private PairAssetResolutionSession CreateApplyAssetResolutionSession(Guid applicationBase, PairModApplyState modApplyState)
    {
        return _assetResolver.CreateResolutionSession(applicationBase, modApplyState);
    }

    private async Task<PairAssetResolutionResult> RealizeApplyAssetsAsync(PairAssetResolutionSession session, CancellationToken token)
    {
        var result = await _assetResolver.RealizePendingAsync(session, token).ConfigureAwait(false);
        UpdateMissingModCounts(result);
        return result;
    }

    private void UpdateMissingModCounts(PairAssetResolutionResult result)
    {
        _missingCriticalMods = result.MissingCriticalMods;
        _missingNonCriticalMods = result.MissingNonCriticalMods;
        _missingForbiddenMods = result.MissingForbiddenMods;
        _missingInvalidMods = result.MissingInvalidMods;
    }

    private bool CheckDownloadVramThresholds(PairModApplyState modApplyState, List<DownloadFileTransfer> toDownloadFiles)
    {
        return _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, modApplyState, toDownloadFiles, commitMetrics: false);
    }

    private Task<HeightThresholdCheckOutcome> CheckHeightThresholdsAsync(CharacterData desiredData, CancellationToken cancellationToken)
    {
        return _playerPerformanceService.CheckHeightUsageThresholdsAsync(this, desiredData, cancellationToken);
    }

    private Task<bool> CheckAppliedThresholdsAsync(PairModApplyState modApplyState)
    {
        return _playerPerformanceService.CheckPerformanceThresholds(this, modApplyState);
    }

    private void ClearDownloadState()
    {
        var ownerKey = GetDownloadOwnerKey();
        if (!string.IsNullOrWhiteSpace(ownerKey))
            _downloadManager.ClearDownload(ownerKey);
    }

    private string? GetDownloadOwnerKey()
    {
        var uid = GetPrimaryUserDataSafe().UID;
        if (!string.IsNullOrWhiteSpace(uid))
        {
            return uid;
        }

        return !string.IsNullOrWhiteSpace(Ident) ? Ident : null;
    }

    private bool IsModStateAlreadyApplied(
        Guid penumbraCollection,
        IReadOnlyDictionary<string, string> moddedPaths)
    {
        lock (_collectionGate)
        {
            if (_lastAppliedModCollection != penumbraCollection)
            {
                return false;
            }

            var lastAppliedModPaths = _lastAppliedModPaths;
            if (lastAppliedModPaths == null || lastAppliedModPaths.Count != moddedPaths.Count)
            {
                return false;
            }

            foreach (var (gamePath, value) in moddedPaths)
            {
                if (!lastAppliedModPaths.TryGetValue(gamePath, out var existing)
                    || !string.Equals(existing, value, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private void StoreAppliedModState(
        Guid penumbraCollection,
        IReadOnlyDictionary<string, string> moddedPaths)
    {
        long total = 0;
        var any = false;
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> appliedPaths = new(moddedPaths.Count, StringComparer.Ordinal);

        foreach (var (gamePath, filePath) in moddedPaths)
        {
            appliedPaths[gamePath] = filePath;
            if (!seenPaths.Add(filePath))
            {
                continue;
            }

            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists)
                {
                    continue;
                }

                total += fi.Length;
                any = true;
            }
            catch
            {
                // skip inaccessible paths
            }
        }

        LastAppliedDataBytes = any ? total : -1;
        lock (_collectionGate)
        {
            _lastAppliedModCollection = penumbraCollection;
            _lastAppliedModPaths = appliedPaths;
        }
    }

    private async Task<Guid> EnsurePenumbraCollectionAsync(CancellationToken token)
    {
        if (!CanCreatePenumbraCollection())
        {
            return Guid.Empty;
        }

        var current = PenumbraCollectionId;
        if (current != Guid.Empty)
        {
            return current;
        }

        await _collectionMutationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            current = PenumbraCollectionId;
            if (current != Guid.Empty)
            {
                return current;
            }

            if (!CanCreatePenumbraCollection())
            {
                return Guid.Empty;
            }

            long generation;
            lock (_collectionGate)
            {
                generation = _penumbraCollectionGeneration;
            }

            Guid collection;
            try
            {
                var currentUser = GetPrimaryUserDataSafe();
                var uid = !string.IsNullOrEmpty(currentUser.UID) ? currentUser.UID : Ident;
                collection = await _ipcManager.Penumbra
                    .CreateTemporaryCollectionAsync(Logger, uid)
                    .ConfigureAwait(false);

                if (collection == Guid.Empty)
                {
                    return Guid.Empty;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to create temporary Penumbra collection for {handler}", GetLogIdentifier());
                return Guid.Empty;
            }

            _tempCollectionJanitor.Register(collection);
            lock (_collectionGate)
            {
                if (_penumbraCollectionGeneration == generation && _penumbraCollection == Guid.Empty)
                {
                    _penumbraCollection = collection;
                    _lastAppliedManipulationCollection = collection;
                    _lastAppliedManipulationData = string.Empty;
                    _lastAppliedModCollection = collection;
                    _lastAppliedModPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                    return collection;
                }
            }

            try
            {
                if (!await TryRemovePenumbraCollectionAsync(collection, token).ConfigureAwait(false))
                {
                    _tempCollectionJanitor.MarkInactive(collection);
                }
            }
            catch
            {
                _tempCollectionJanitor.MarkInactive(collection);
                throw;
            }

            return Guid.Empty;
        }
        finally
        {
            _collectionMutationGate.Release();
        }
    }

    private bool CanCreatePenumbraCollection()
    {
        var user = GetPrimaryUserDataSafe();
        var blacklistKey = !string.IsNullOrWhiteSpace(user.UID) ? user.UID : Ident;
        return _ipcManager.Penumbra.APIAvailable
            && !_blacklist.IsBlacklisted(blacklistKey)
            && !_blacklist.IsBlacklisted(Ident);
    }

    private async Task<bool> ReleasePenumbraCollectionAsync(CancellationToken token = default)
    {
        await _collectionMutationGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var collection = PenumbraCollectionId;
            if (collection == Guid.Empty)
            {
                return true;
            }

            if (!await TryRemovePenumbraCollectionAsync(collection, token).ConfigureAwait(false))
            {
                return false;
            }

            DetachPenumbraCollection(collection);
            return true;
        }
        finally
        {
            _collectionMutationGate.Release();
        }
    }

    private async Task<bool> TryRemovePenumbraCollectionAsync(Guid collection, CancellationToken token)
    {
        if (collection == Guid.Empty)
        {
            return true;
        }

        if (!_ipcManager.Penumbra.APIAvailable)
        {
            return false;
        }

        try
        {
            var result = await _ipcManager.Penumbra
                .RemoveTemporaryCollectionAsync(Logger, Guid.NewGuid(), collection, token)
                .ConfigureAwait(false);
            if (result is not (PenumbraApiEc.Success or PenumbraApiEc.CollectionMissing))
            {
                Logger.LogDebug("Failed to remove temporary Penumbra collection {collection} for {handler}: {result}",
                    collection, GetLogIdentifier(), result);
                return false;
            }

            _tempCollectionJanitor.Unregister(collection);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Failed to remove temporary Penumbra collection {collection} for {handler}",
                collection, GetLogIdentifier());
            return false;
        }
    }

    private Guid DetachPenumbraCollection(Guid? expectedCollection = null, bool collectionRemoved = true)
    {
        Guid toRelease;
        lock (_collectionGate)
        {
            if (expectedCollection.HasValue && _penumbraCollection != expectedCollection.Value)
            {
                return Guid.Empty;
            }

            _penumbraCollectionGeneration++;
            toRelease = _penumbraCollection;
            if (toRelease != Guid.Empty)
            {
                _penumbraCollection = Guid.Empty;
                _lastAppliedManipulationCollection = Guid.Empty;
                _lastAppliedManipulationData = string.Empty;
                _lastAppliedModCollection = Guid.Empty;
                _lastAppliedModPaths = null;
            }
        }

        if (toRelease != Guid.Empty)
        {
            if (collectionRemoved)
            {
                _tempCollectionJanitor.Unregister(toRelease);
            }
            else
            {
                _tempCollectionJanitor.MarkInactive(toRelease);
            }
        }

        return toRelease;
    }

    private bool IsManipulationAlreadyApplied(Guid penumbraCollection, string manipulationData)
    {
        lock (_collectionGate)
        {
            return _lastAppliedManipulationCollection == penumbraCollection
                && string.Equals(_lastAppliedManipulationData, manipulationData, StringComparison.Ordinal);
        }
    }

    private void StoreAppliedManipulation(Guid penumbraCollection, string manipulationData)
    {
        lock (_collectionGate)
        {
            _lastAppliedManipulationCollection = penumbraCollection;
            _lastAppliedManipulationData = manipulationData;
        }
    }

    private bool TryGetAppliedModPaths(Guid penumbraCollection, out Dictionary<string, string> modPaths)
    {
        lock (_collectionGate)
        {
            if (_lastAppliedModCollection != penumbraCollection || _lastAppliedModPaths == null)
            {
                modPaths = [];
                return false;
            }

            modPaths = new Dictionary<string, string>(_lastAppliedModPaths, StringComparer.Ordinal);
            return true;
        }
    }

    bool IPairPerformanceSubject.IsPaused => IsPaused();

    bool IPairPerformanceSubject.IsDirectlyPaired => _pair.IsDirectlyPaired;

    bool IPairPerformanceSubject.HasStickyPermissions => _pair.UserPair.OwnPermissions.HasFlag(UserPermissions.Sticky);

    UserData IPairPerformanceSubject.UserData => GetPrimaryUserData();

    string IPairPerformanceSubject.PlayerName => PlayerName ?? GetPrimaryAliasOrUidSafe();

    bool IPairPerformanceSubject.IsCurrentHeightThresholdState(string? inputFingerprint)
    {
        if (ScheduledForDeletion
            || IsHandlerDisposing()
            || !_pair.IsCurrentRuntimeHandler(this)
            || !_playerDesiredState.HasState)
        {
            return false;
        }

        if (inputFingerprint is null)
        {
            return true;
        }

        var currentFingerprint = PlayerHeightThresholdService.CreateInputFingerprint(
            _playerDesiredState.CreateCompatibilitySnapshot());
        return string.Equals(currentFingerprint, inputFingerprint, StringComparison.Ordinal);
    }

    bool IPairPerformanceSubject.ShouldUseOriginalTexture(string hash) => _pair.ShouldUseOriginalTexture(hash);

    bool IPairPerformanceSubject.ShouldUseOriginalModel(string hash) => _pair.ShouldUseOriginalModel(hash);
    public nint PlayerCharacter => _charaHandler?.Address ?? nint.Zero;
    public uint PlayerCharacterId => _charaHandler?.EntityId ?? uint.MaxValue;
    public ulong PlayerObjectId => _charaHandler?.GameObjectId ?? ulong.MaxValue;
    public Guid PenumbraCollectionId
    {
        get
        {
            lock (_collectionGate)
            {
                return _penumbraCollection;
            }
        }
    }
    public ushort LastKnownObjectIndex => _lastKnownObjectIndex;
    public IReadOnlyDictionary<string, string>? LastAppliedModPaths => _lastAppliedModPaths;
    public string? LastAppliedManipulationData => _lastAppliedManipulationData;
    public string? PlayerName { get; private set; }
    public string PlayerNameHash => Ident;
    internal GameObjectHandler? CurrentGameObjectHandler => _charaHandler;


    private void ApplyCharacterDataInternal(Guid applicationBase, PairInboundUpdate inboundUpdate)
        => ApplyCharacterDataInternal(applicationBase, inboundUpdate, null);

    private void ApplyCharacterDataInternal(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        EnsureInitialized();
        if (!TryValidateInboundUpdateForApply(applicationBase, inboundUpdate))
        {
            _applyMetricsTracker.RecordDrop(PairApplyLane.Full, "invalid character data", applicationBase);
            return;
        }

        ApplyCharacterDataCore(applicationBase, inboundUpdate, deltaHints);
    }

    private void ApplyCharacterDataCore(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        var effectiveDeltaHints = GetDeltaHintsOrEmpty(deltaHints);
        var preparedInboundUpdate = inboundUpdate.CharacterData is not null
            ? new PairInboundUpdate(
                inboundUpdate.Type,
                PrepareApplyCharacterData(inboundUpdate.CharacterData),
                null,
                inboundUpdate.Intent)
            : inboundUpdate;
        IngestDesiredState(preparedInboundUpdate);

        var applyInboundUpdate = ShouldUseDesiredFullState(preparedInboundUpdate.Type, preparedInboundUpdate.Intent, effectiveDeltaHints)
            ? CreateDesiredFullInboundUpdate(preparedInboundUpdate.Intent) ?? preparedInboundUpdate
            : preparedInboundUpdate;

        if (!_applyPreconditions.TryPrepare(applicationBase, applyInboundUpdate, effectiveDeltaHints, out var user))
        {
            _applyMetricsTracker.RecordDrop(PairApplyLane.Full, "preconditions failed", applicationBase);
            return;
        }

        var readyState = _applyPreconditions.EnsureHandlerReady();
        if (readyState != PairApplyHandlerReadyState.Ready)
        {
            if (readyState == PairApplyHandlerReadyState.NotReady)
            {
                HandleNotReadyHandlerApply(applicationBase, applyInboundUpdate, effectiveDeltaHints, user);
                return;
            }

            HandleInvalidHandlerApply(applicationBase, applyInboundUpdate, effectiveDeltaHints, user);
            return;
        }

        lock (_applyPlanningGate)
        {
            if (HasActiveApplyWork())
            {
                QueueDeferredReplayAfterActiveWork(applicationBase, applyInboundUpdate.Intent, consumedForceApplyMods: false);
                _applyMetricsTracker.RecordDrop(PairApplyLane.Full, "queued behind active apply before dispatch planning", applicationBase);
                return;
            }

            SetUploading(false);
            _applyPreconditions.LogApplyCharacterDataState(applicationBase, applyInboundUpdate);

            if (!_applyDispatchPlanner.TryPlanDispatch(applicationBase, applyInboundUpdate, effectiveDeltaHints, out var dispatchPlan))
            {
                _applyMetricsTracker.RecordDrop(PairApplyLane.Full, "dispatch planner returned empty plan", applicationBase);
                return;
            }
            var changeSet = dispatchPlan.ChangeSet;
            var lane = ResolveApplyLane(applyInboundUpdate, changeSet);
            _pairRedrawManager.BeginPlayerScope();
            var pendingRedrawDecision = _pairRedrawManager.QueuePendingPlayerRedraw(changeSet);
            switch (pendingRedrawDecision)
            {
                case PairRedrawDecision.HardRedraw:
                    _applyMetricsTracker.RecordDrop(lane, "pending redraw queued as full redraw", applicationBase);
                    break;
                case PairRedrawDecision.DeferredSoftReapply:
                    _applyMetricsTracker.RecordDrop(lane, "pending redraw converted to delayed glamourer reapply", applicationBase);
                    break;
                case PairRedrawDecision.SoftReapply:
                    _applyMetricsTracker.RecordDrop(lane, "pending redraw converted to glamourer reapply", applicationBase);
                    break;
            }
            _applyMetricsTracker.RecordDispatchStart(lane, applicationBase, applyInboundUpdate.Type);
            var updatedData = changeSet.UpdatedData;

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
                CreateRealizationRequest(
                    applicationBase,
                    applyInboundUpdate,
                    changeSet,
                    lane,
                    dispatchPlan.ConsumedForceApplyMods),
                CancellationToken.None,
                DownloadSequence: 0);
            DownloadAndApplyCharacter(applyContext);
        }
    }

    private static PairApplyLane ResolveApplyLane(PairInboundUpdate inboundUpdate, PairApplyChangeSet changeSet)
    {
        if (changeSet.HasModChanges || inboundUpdate.Type == PairInboundUpdateType.Mods)
        {
            return PairApplyLane.Mods;
        }

        if (changeSet.HasCustomizationChanges
            || inboundUpdate.Type is PairInboundUpdateType.VisualBatch or PairInboundUpdateType.VisualSingle)
        {
            return PairApplyLane.Visual;
        }

        return PairApplyLane.Full;
    }

    private PairApplyChangeSet ResolveChangeSetForApply(
        Guid applicationBase,
        PairInboundUpdate inboundUpdate,
        IReadOnlyList<PairInboundDeltaHint>? deltaHints,
        bool forceApplyCustomization,
        bool forceApplyMods)
    {
        return _applyChangeSetResolver.Resolve(
            applicationBase,
            inboundUpdate,
            deltaHints,
            forceApplyCustomization,
            forceApplyMods);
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
        var ownerKey = GetDownloadOwnerKey();
        if (string.IsNullOrWhiteSpace(ownerKey) && _charaHandler is null)
            return;

        Mediator.Publish(new PlayerUploadingMessage(ownerKey ?? Ident, _charaHandler, uploading, ownerKey));
    }

    private bool IsPaused()
        => _isPaused;

    private bool IsPauseBlockingRuntimeWork()
    {
        return IsPaused() || Volatile.Read(ref _pauseRevertInProgress) != 0;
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

        _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(sanitized));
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
                _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(sanitized));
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
            NotifyPerformanceMetricsChanged();
            _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(sanitized));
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

        var sanitized = CloneCharacterData(LastReceivedCharacterData);
        _inboundFilterPolicy.Apply(sanitized, GetCombinedPermissions(), PlayerCharacterId);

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

    private bool HasPreparedModStateDrifted(PlayerRealizationRequest realization)
    {
        if (!_playerDesiredState.HasState)
        {
            return false;
        }

        return !MatchesDesiredModState(realization.DesiredData, _playerDesiredState.CreateCompatibilitySnapshot());
    }

    private static bool MatchesDesiredModState(CharacterData preparedData, CharacterData currentDesiredData)
    {
        return string.Equals(preparedData.ManipulationData, currentDesiredData.ManipulationData, StringComparison.Ordinal)
            && AreModFileReplacementMapsEqual(preparedData.FileReplacements, currentDesiredData.FileReplacements);
    }

    private static bool AreModFileReplacementMapsEqual(
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> left,
        IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> right)
    {
        foreach (var objectKind in Enum.GetValues<ObjectKind>())
        {
            left.TryGetValue(objectKind, out var leftReplacements);
            right.TryGetValue(objectKind, out var rightReplacements);
            if (!AreFileReplacementListsEquivalent(leftReplacements, rightReplacements))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreFileReplacementListsEquivalent(
        IReadOnlyList<FileReplacementData>? left,
        IReadOnlyList<FileReplacementData>? right)
    {
        var leftCount = left?.Count ?? 0;
        var rightCount = right?.Count ?? 0;
        if (leftCount == 0 && rightCount == 0)
        {
            return true;
        }

        if (left is null || right is null || leftCount != rightCount)
        {
            return false;
        }

        var comparer = FileReplacementDataComparer.Instance;
        return new HashSet<FileReplacementData>(left, comparer).SetEquals(right);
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
        NotifyPerformanceMetricsChanged();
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

    private void NotifyPerformanceMetricsChanged()
        => Mediator.Publish(new PairPerformanceMetricsChangedMessage());

    private static CharacterData CloneCharacterData(CharacterData data)
    {
        var clone = new PairLiveState();
        clone.ReplaceWith(data);
        return clone.CreateCharacterDataSnapshot();
    }

    private CharacterData GetCharacterDataForDiff(CharacterData data, bool clone = true)
    {
        var comparableData = clone ? CloneCharacterData(data) : data;
        StripBlockedPapFromDiffData(comparableData);
        return comparableData;
    }

    private CharacterData PrepareApplyCharacterData(CharacterData sourceData, bool includePersistentPetMods = true)
    {
        if (!includePersistentPetMods)
        {
            return sourceData;
        }

        sourceData.FileReplacements.TryGetValue(ObjectKind.Pet, out var currentPetReplacements);

        Dictionary<string, FileReplacementData>? persistentPetSnapshot = null;
        lock (_persistentPetModLock)
        {
            if (currentPetReplacements is not null)
            {
                foreach (var replacement in currentPetReplacements.Where(static replacement => string.IsNullOrEmpty(replacement.FileSwapPath)))
                {
                    foreach (var gamePath in replacement.GamePaths)
                    {
                        _persistentPetFileReplacements[gamePath] = CloneFileReplacementForGamePath(replacement, gamePath);
                    }
                }
            }

            if (_persistentPetFileReplacements.Count != 0)
            {
                persistentPetSnapshot = _persistentPetFileReplacements
                    .ToDictionary(static kvp => kvp.Key, static kvp => kvp.Value, StringComparer.OrdinalIgnoreCase);
            }
        }

        if (persistentPetSnapshot is null)
        {
            return sourceData;
        }

        var preparedData = CloneCharacterData(sourceData);
        preparedData.FileReplacements.TryGetValue(ObjectKind.Pet, out var preparedPetReplacements);
        var mergedPetReplacements = preparedPetReplacements is null
            ? new List<FileReplacementData>(persistentPetSnapshot.Count)
            : new List<FileReplacementData>(preparedPetReplacements.Count + persistentPetSnapshot.Count);
        var currentCoveredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (preparedPetReplacements is not null)
        {
            foreach (var replacement in preparedPetReplacements)
            {
                mergedPetReplacements.Add(replacement);
                foreach (var gamePath in replacement.GamePaths)
                {
                    currentCoveredPaths.Add(gamePath);
                }
            }
        }

        foreach (var (gamePath, replacement) in persistentPetSnapshot.OrderBy(static kvp => kvp.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (currentCoveredPaths.Contains(gamePath))
            {
                continue;
            }

            mergedPetReplacements.Add(CloneFileReplacementForGamePath(replacement, gamePath));
        }

        if (mergedPetReplacements.Count == 0)
        {
            preparedData.FileReplacements.Remove(ObjectKind.Pet);
        }
        else
        {
            preparedData.FileReplacements[ObjectKind.Pet] = mergedPetReplacements;
        }

        return preparedData;
    }

    private static FileReplacementData CloneFileReplacementForGamePath(FileReplacementData replacement, string gamePath)
    {
        return new FileReplacementData
        {
            Hash = replacement.Hash,
            FileSwapPath = replacement.FileSwapPath,
            GamePaths = [gamePath],
        };
    }

    private CharacterData GetCachedDataForDiff()
    {
        return _playerApplyState.HasState
            ? _playerApplyState.CreateComparableSnapshot(StripBlockedPapFromDiffData)
            : new CharacterData();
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
        return !_dalamudUtil.ShouldBlockPairApplyDuringLoadScreen
               && !_dalamudUtil.IsInCombat
               && !_dalamudUtil.IsPerforming
               && !_dalamudUtil.IsInCutscene
               && !_dalamudUtil.IsInGpose
               && _ipcManager.Penumbra.APIAvailable
               && _ipcManager.Glamourer.APIAvailable;
    }

    private bool HasActiveApplyWork()
    {
        return IsDownloading
               || Volatile.Read(ref _applyDispatchPendingCount) > 0
               || _applicationTask is { IsCompleted: false };
    }

    private void SignalApplyIdleStateChanged()
        => _applyQueue.SignalIdleStateChanged();

    private bool CanDispatchDeferredApplyReplay()
        => !HasActiveApplyWork()
           && !IsPauseBlockingRuntimeWork()
           && IsVisible
           && CanApplyNow();

    private void QueueDeferredReplayAfterActiveWork(Guid applicationBase, PairApplyIntent intent, bool consumedForceApplyMods)
    {
        RestoreApplyIntent(consumedForceApplyMods);
        _applyState.AccumulateRetryIntent(intent.ForceApplyCustomization, intent.ForceApplyMods);
        _applyReplayScheduler.Request(applicationBase, intent);
    }

    private void TryDispatchDeferredReplayAfterActiveWork()
        => _applyReplayScheduler.TryDispatch();

    private async Task WaitForApplyReplayIdleAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!HasActiveApplyWork() && _applyReplayScheduler.IsIdle)
            {
                return;
            }

            var applicationTask = _applicationTask;
            if (applicationTask is { IsCompleted: false })
            {
                await _applyQueue.WaitForTaskOrIdleStateChangeAsync(applicationTask, token).ConfigureAwait(false);
                continue;
            }

            await Task.Delay(OwnedObjectRenderApplyPollInterval, token).ConfigureAwait(false);
        }
    }

    private async Task StopRuntimeOperationsAsync(string reason, CancellationToken token)
    {
        CancelRuntimeOperations(reason);
        await Task.WhenAll(
            WaitForApplyReplayIdleAsync(token),
            _ownedObjectSyncCoordinator.StopOperationsAsync(token)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }

    private void ScheduleDeferredReplayDispatchIfNeeded()
        => _applyReplayScheduler.ScheduleDispatchIfReady();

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

    private async Task<bool> ApplyCustomizationDataAsync(CustomizationApplyContext customizationContext)
    {
        var applicationId = customizationContext.ApplicationId;
        var changes = customizationContext.Changes;
        var realization = customizationContext.Realization;
        var token = customizationContext.Token;
        var requiresFullyLoadedTarget = changes.Changes.RequiresFullyLoadedTarget();

        if (changes.ObjectKind is not ObjectKind.Player
            || PlayerCharacter == nint.Zero
            || _charaHandler is null)
        {
            return true;
        }

        var handler = _charaHandler;
        if (handler.Address == nint.Zero)
        {
            return false;
        }

        if (requiresFullyLoadedTarget && !customizationContext.PreparedTarget.Matches(handler))
        {
            var fullyLoaded = await WaitForDrawAndFullyLoadedAsync(applicationId, handler, token).ConfigureAwait(false);
            if (!fullyLoaded)
            {
                return false;
            }
        }

        var penumbraAssignedObjectIndex = customizationContext.PreparedTarget.Matches(handler)
            ? customizationContext.PenumbraAssignedObjectIndex
            : null;

        token.ThrowIfCancellationRequested();
        return await ApplyPlayerCustomizationBatchAsync(
            handler,
            changes.ObjectKind,
            changes.Changes,
            realization,
            applicationId,
            token,
            penumbraAssignedObjectIndex).ConfigureAwait(false);
    }

    private async Task<bool> ApplyPlayerCustomizationBatchAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PairApplyObjectChanges customizationChanges,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        if (customizationChanges.Has(PlayerChanges.ModManip))
        {
            var glamourerApplied = await _frameworkCustomizationApplicator.ApplyAsync(
                handler,
                objectKind,
                customizationChanges,
                realization,
                applicationId,
                token,
                penumbraAssignedObjectIndex,
                PairFrameworkCustomizationApplicator.Pass.BeforeManipulation).ConfigureAwait(false);
            if (!glamourerApplied)
            {
                return false;
            }

            _pairRedrawManager.CaptureHardRedrawBaselineBeforeManipulationIfQueued(handler);
            if (!await ApplyCustomizationLaneManipulationAsync(
                handler,
                realization,
                applicationId,
                token,
                penumbraAssignedObjectIndex).ConfigureAwait(false))
            {
                return false;
            }

            return await _frameworkCustomizationApplicator.ApplyAsync(
                handler,
                objectKind,
                customizationChanges,
                realization,
                applicationId,
                token,
                penumbraAssignedObjectIndex,
                PairFrameworkCustomizationApplicator.Pass.AfterManipulation).ConfigureAwait(false);
        }
        else
        {
            return await _frameworkCustomizationApplicator.ApplyAsync(
                handler,
                objectKind,
                customizationChanges,
                realization,
                applicationId,
                token,
                penumbraAssignedObjectIndex).ConfigureAwait(false);
        }
    }

    private bool TryApplyMoodlesOnFrameworkThread(nint address, string moodlesData)
    {
        if (!_ipcManager.Moodles.APIAvailable || address == nint.Zero)
            return false;

        bool needsCapture;
        lock (_moodlesSnapshotGate)
        {
            needsCapture = !_moodlesSnapshotCaptured;
        }

        if (needsCapture)
        {
            var snapshot = _ipcManager.Moodles.GetStatusOnFrameworkThread(address);
            if (snapshot == null)
                return false;

            lock (_moodlesSnapshotGate)
            {
                if (!_moodlesSnapshotCaptured)
                {
                    _moodlesOriginalSnapshot = snapshot;
                    _moodlesSnapshotCaptured = true;
                }
            }
        }

        if (!_ipcManager.Moodles.SetStatusOnFrameworkThread(address, moodlesData))
            return false;

        var appliedSnapshot = _ipcManager.Moodles.GetStatusOnFrameworkThread(address);
        lock (_moodlesSnapshotGate)
        {
            _moodlesLastAppliedSnapshot = appliedSnapshot ?? moodlesData;
        }

        return true;
    }

    private async Task<bool> ApplyCustomizationLaneManipulationAsync(
        GameObjectHandler handler,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        token.ThrowIfCancellationRequested();

        var penumbraCollection = await EnsurePenumbraCollectionAsync(token).ConfigureAwait(false);
        if (penumbraCollection == Guid.Empty)
        {
            Logger.LogTrace("[{applicationId}] Skipping manipulation apply for {handler}: temp collection unavailable",
                applicationId,
                GetLogIdentifier());
            return false;
        }

        var manipulationData = realization.GetSharedValue(PairChangeType.Manipulation);
        var updateManipulationData = !IsManipulationAlreadyApplied(penumbraCollection, manipulationData);
        if (!updateManipulationData)
        {
            Logger.LogTrace("[{applicationId}] Skipping manipulation data rewrite for {handler}: data already applied to current temp collection",
                applicationId,
                GetLogIdentifier());
            if (penumbraAssignedObjectIndex.HasValue)
            {
                return true;
            }
        }

        Dictionary<string, string> appliedModPaths = [];
        if (updateManipulationData && !TryGetAppliedModPaths(penumbraCollection, out appliedModPaths))
        {
            Logger.LogTrace("[{applicationId}] Skipping manipulation apply for {handler}: current temp file state unavailable",
                applicationId,
                GetLogIdentifier());
            return false;
        }

        int? objectIndex = penumbraAssignedObjectIndex;
        if (!objectIndex.HasValue)
        {
            objectIndex = await _dalamudUtil
                .RunOnFrameworkThread<int?>(() => IpcTargetResolver.TryGetGameObjectIndex(handler, out var index) ? index : null, token)
                .ConfigureAwait(false);
            if (!objectIndex.HasValue)
            {
                Logger.LogTrace("[{applicationId}] Skipping manipulation apply for {handler}: game object unavailable",
                    applicationId,
                    handler);
                return false;
            }
        }

        token.ThrowIfCancellationRequested();
        bool applied;
        using (OperationTimingProfile.MeasureCurrent("penumbra.ipc_meta"))
        {
            applied = await _ipcManager.Penumbra.ApplyTemporaryCollectionStateAsync(
                Logger,
                applicationId,
                new PenumbraTemporaryCollectionState(
                    penumbraCollection,
                    objectIndex.Value,
                    AssignCollection: !penumbraAssignedObjectIndex.HasValue,
                    ModPaths: appliedModPaths,
                    ManipulationData: manipulationData,
                    UpdateState: updateManipulationData),
                token).ConfigureAwait(false);
        }

        if (!applied)
        {
            return false;
        }

        if (updateManipulationData)
        {
            StoreAppliedManipulation(penumbraCollection, manipulationData);
        }

        return true;
    }

    private async Task RevertMoodlesAsync(nint address, CancellationToken cancellationToken = default)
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
                await _ipcManager.Moodles.SetStatusAsync(address, string.Empty, cancellationToken).ConfigureAwait(false);
            }

            ResetMoodlesSnapshot();
            return;
        }

        if (lastAppliedSnapshot == null)
        {
            ResetMoodlesSnapshot();
            return;
        }

        var currentSnapshot = await _ipcManager.Moodles.GetStatusAsync(address, cancellationToken).ConfigureAwait(false);
        if (currentSnapshot == null)
        {
            Logger.LogTrace("Could not read current Moodles state for {handler}; restoring baseline snapshot directly", GetLogIdentifier());
            await _ipcManager.Moodles.SetStatusAsync(address, originalSnapshot, cancellationToken).ConfigureAwait(false);
            ResetMoodlesSnapshot();
            return;
        }

        if (string.Equals(currentSnapshot, lastAppliedSnapshot, StringComparison.Ordinal))
        {
            await _ipcManager.Moodles.SetStatusAsync(address, originalSnapshot, cancellationToken).ConfigureAwait(false);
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

    private async Task<bool> RevertCustomizationDataAsync(
        ObjectKind objectKind,
        RevertActorSnapshot? actor,
        Guid applicationId,
        CancellationToken cancelToken)
    {
        switch (objectKind)
        {
            case ObjectKind.Player:
                _ = _playerCustomizeId.TryGet(out var customizeId);
                return actor.HasValue
                    ? await RevertPlayerCustomizationAsync(actor.Value, customizeId, applicationId, cancelToken).ConfigureAwait(false)
                    : await RevertPlayerCustomizeByIdAsync(customizeId, cancelToken).ConfigureAwait(false);
            case ObjectKind.MinionOrMount:
            case ObjectKind.Pet:
            case ObjectKind.Companion:
            case ObjectKind.FashionAccessory:
                await _ownedObjectSyncCoordinator.RevertCustomizationAsync(objectKind, applicationId, cancelToken).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    private async Task<bool> RevertPlayerCustomizationAsync(
        RevertActorSnapshot actor,
        Guid? customizeId,
        Guid applicationId,
        CancellationToken cancelToken)
    {
        var reverted = false;
        using GameObjectHandler tempHandler = await _gameObjectHandlerFactory
            .CreateAsync(ObjectKind.Player, () => actor.Address, isPlayerRelated: false, cancellationToken: cancelToken)
            .ConfigureAwait(false);
        if (!await TryValidatePlayerRevertTargetAsync(tempHandler, actor.Name, applicationId, "before Glamourer revert", cancelToken).ConfigureAwait(false))
            return await RevertPlayerCustomizeByIdAsync(customizeId, cancelToken).ConfigureAwait(false);

        await _ipcManager.Heels.RestoreOffsetForPlayerAsync(actor.Address, cancelToken).ConfigureAwait(false);

        await PairVisualApplyHelper
            .ApplyGlamourerOrRevertAsync(Logger, _ipcManager, tempHandler, null, applicationId, cancelToken)
            .ConfigureAwait(false);
        reverted = true;
        if (!await TryValidatePlayerRevertTargetAsync(tempHandler, actor.Name, applicationId, "after Glamourer revert", cancelToken).ConfigureAwait(false))
        {
            var customizeReverted = await RevertPlayerCustomizeByIdAsync(customizeId, cancelToken).ConfigureAwait(false);
            return reverted || customizeReverted;
        }

        reverted |= await RevertPlayerCustomizeByIdAsync(customizeId, cancelToken).ConfigureAwait(false);
        if (!await TryValidatePlayerRevertTargetAsync(tempHandler, actor.Name, applicationId, "after C+ revert", cancelToken).ConfigureAwait(false))
            return reverted;

        await _ipcManager.Honorific.ClearTitleAsync(actor.Address, cancelToken).ConfigureAwait(false);
        await RevertMoodlesAsync(actor.Address, cancelToken).ConfigureAwait(false);
        await _ipcManager.PetNames.ClearPlayerData(actor.Address, cancelToken).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RevertPlayerCustomizeByIdAsync(Guid? customizeId, CancellationToken token)
    {
        if (!customizeId.HasValue)
            return false;

        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId.Value, token).ConfigureAwait(false);
        _playerCustomizeId.ClearIfEquals(customizeId.Value);
        return true;
    }

    private async Task<bool> TryValidatePlayerRevertTargetAsync(
        GameObjectHandler handler,
        string expectedName,
        Guid applicationId,
        string step,
        CancellationToken token)
    {
        await handler.RefreshAsync(token).ConfigureAwait(false);
        if (handler.Address == nint.Zero)
        {
            Logger.LogTrace("[{applicationId}] Stopping player revert for {handler} at {step} because the actor disappeared", applicationId, GetLogIdentifier(), step);
            return false;
        }

        if (!string.Equals(handler.Name, expectedName, StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogTrace("[{applicationId}] Stopping player revert for {handler} at {step} because the actor changed", applicationId, GetLogIdentifier(), step);
            return false;
        }

        return true;
    }

    private HashSet<ObjectKind> CollectCustomizationCleanupKinds()
    {
        var kinds = new HashSet<ObjectKind>();
        if (_playerCustomizeId.HasValue())
        {
            kinds.Add(ObjectKind.Player);
        }

        _ownedObjectSyncCoordinator.AppendCleanupKinds(kinds);
        foreach (var kind in _playerDesiredState.GetFileReplacementKinds())
        {
            kinds.Add(kind);
        }

        foreach (var kind in _playerApplyState.GetFileReplacementKinds())
        {
            kinds.Add(kind);
        }

        kinds.Add(ObjectKind.Player);
        return kinds;
    }

    private static void SplitPapMappings(
        IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths,
        out Dictionary<string, string> withoutPap,
        out Dictionary<(string GamePath, string? Hash), string> papOnly)
    {
        // apply non pap first so pap or sklb validation can prune risky animation files later
        withoutPap = new(moddedPaths.Count, StringComparer.Ordinal);
        papOnly = new(moddedPaths.Count);

        foreach (var kv in moddedPaths)
        {
            var gamePath = kv.Key.GamePath;
            if (AssetPathClassifier.IsPapPath(gamePath) || AssetPathClassifier.IsSklbPath(gamePath))
                papOnly[kv.Key] = kv.Value;
            else
                withoutPap[gamePath] = kv.Value;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Volatile.Write(ref _disposing, 1);
            _disposeCancellationTokenSource.Cancel();
            _ = CancelRetirementRevert();
        }

        _soundActivityMonitor.Unregister(this);
        base.Dispose(disposing);
        _cleanupService.RunCleanup();
    }

    private bool IsHandlerDisposing()
        => Volatile.Read(ref _disposing) != 0;

    private bool IsPluginUnloadActive()
        => FrameworkUnloadUtility.IsPluginUnloadActive(_framework);

    private bool IsGameFrameworkExiting()
        => FrameworkUnloadUtility.IsGameFrameworkExiting();

    private bool IsExpectedOperationCancellation(CancellationToken token)
        => token.IsCancellationRequested || IsHandlerDisposing() || IsPluginUnloadActive() || IsGameFrameworkExiting();

    private bool BlockIfBlacklisted(string where, Guid? appBase = null)
    {
        var user = GetPrimaryUserDataSafe();
        var blacklistKey = !string.IsNullOrWhiteSpace(user.UID) ? user.UID : Ident;
        if (!_blacklist.IsBlacklisted(blacklistKey) && !_blacklist.IsBlacklisted(Ident))
        {
            return false;
        }

        if (appBase.HasValue)
        {
            Logger.LogInformation("[BASE-{appBase}] {handler}: Blocked ({where}) - UID is blacklisted: {uid}", appBase.Value, GetLogIdentifier(), where, blacklistKey);
        }
        else
        {
            Logger.LogInformation("{handler}: Blocked ({where}) - UID is blacklisted: {uid}", GetLogIdentifier(), where, blacklistKey);
        }

        // stop any in flight work and prevent retries from spinning
        DisableSync($"blacklist ({where})");

        RecordFailure("User is blacklisted", "Blacklisted");
        SetUploading(false);

        return true;
    }

    private UserData GetPrimaryUserData()
        => _pair.UserData;

    private string GetPrimaryAliasOrUid()
        => string.IsNullOrEmpty(_pair.UserData.AliasOrUID) ? Ident : _pair.UserData.AliasOrUID;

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

    private void LogDownloadCancellation(string reason)
    {
        if (_downloadCancellationTokenSource is null)
        {
            return;
        }

        _lastDownloadCancelReason = reason;
        _lastDownloadCancelAt = DateTime.UtcNow;

        var inFlight = _downloadManager.IsDownloadingFor(GetDownloadOwnerKey());
        if (inFlight)
        {
            Logger.LogTrace("{handler}: Cancelling in-flight download ({reason})",
                GetLogIdentifier(), reason);
        }
    }

    private void CancelDownloadOperation(string? reason = null)
    {
        if (reason is not null)
        {
            LogDownloadCancellation(reason);
        }

        _downloadCancellationTokenSource?.CancelDispose();
        _downloadCancellationTokenSource = null;
    }

    private void CancelApplicationOperation()
    {
        _applicationCancellationTokenSource?.CancelDispose();
        _applicationCancellationTokenSource = null;
    }

    private void CancelRuntimeOperations(string downloadReason)
    {
        _visibleReplayCoordinator.CancelInFlightReplay();
        CancelDownloadOperation(downloadReason);
        CancelApplicationOperation();
        _applyReplayScheduler.Clear();
    }

    private Task CancelRetirementRevert()
    {
        CancellationTokenSource? revertCts;
        Task revertTask;
        lock (_retirementRevertGate)
        {
            revertCts = _retirementRevertCancellationTokenSource;
            _retirementRevertCancellationTokenSource = null;
            revertTask = _retirementRevertTask;
        }

        try
        {
            revertCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already disposed by the revert task
        }

        return revertTask;
    }

    private CancellationTokenSource CreateOperationLinkedTokenSource(CancellationToken upstreamToken = default)
    {
        if (IsHandlerDisposing())
        {
            var canceled = new CancellationTokenSource();
            canceled.Cancel();
            return canceled;
        }

        return upstreamToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(upstreamToken, _disposeCancellationTokenSource.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(_disposeCancellationTokenSource.Token);
    }

    private void HandlePenumbraInitialized()
    {
        DetachPenumbraCollection();
        if (!IsVisible && _charaHandler is not null)
        {
            PlayerName = string.Empty;
            _charaHandler.Dispose();
            _charaHandler = null;
        }

        EnableSync();
    }

    private void HandleZoneSwitchEnd()
    {
        if (_lifecycleState == PairLifecycleState.Reloading || IsPauseBlockingRuntimeWork())
        {
            return;
        }

        if (IsVisible)
        {
            _ownedObjectSyncCoordinator.RequestBindCurrentAddress();
            if (_visibleReplayCoordinator.TryStartReplay())
            {
                return;
            }

            _ownedObjectSyncCoordinator.RequestBootstrap();

            return;
        }

        if (_actorObjectService.HooksActive)
        {
            if (TryBootstrapFromTrackerSnapshot())
            {
                return;
            }

            if (DateTime.UtcNow < _nextHookRepairAttemptUtc)
            {
                return;
            }

            _nextHookRepairAttemptUtc = DateTime.UtcNow + HookRepairAttemptInterval;
            if (_actorObjectService.TryRepairTrackedPlayerByHashOnFrameworkThread(Ident, out var repaired))
            {
                _ = HandleActorTracked(repaired);
            }
            return;
        }

        TryAdoptLastKnownAddress();
        TryResolveActorOnDemand();
    }

    private void HandleClassJobChanged(ClassJobChangedMessage message)
    {
        if (message.GameObjectHandler == _charaHandler)
        {
            _pairRedrawManager.QueueNextApplyPlayerRedraw(PairRedrawDecision.HardRedraw);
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
            ApplyCharacterDataInternal(delayedData.ApplicationId, delayedData.InboundUpdate, delayedData.DeltaHints);
        }

        _dataReceivedInDowntime = null;
    }

    private void HandleDelayedFrameworkUpdate()
    {
        if (_dalamudUtil.IsZoning)
        {
            return;
        }

        _visibleReplayCoordinator.TryStartReplay();

        if (_actorObjectService.HooksActive)
        {
            return;
        }

        TryAdoptLastKnownAddress();
        TryResolveActorOnDemand();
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
        UpdateResolvedPlayerName(name);
        UpdateLastKnownActor(address, name);
        _charaHandler?.Dispose();
        _charaHandler = null;
        _charaHandler = _gameObjectHandlerFactory.CreateOnFramework(ObjectKind.Player, GetValidatedActorAddress, isPlayerRelated: false);
        var resolvedName = !string.IsNullOrWhiteSpace(_charaHandler.Name) ? _charaHandler.Name : name;
        UpdateResolvedPlayerName(resolvedName);
        UpdateLastKnownActor(_charaHandler.Address, resolvedName);

        var user = GetPrimaryUserData();
        if (!string.IsNullOrEmpty(user.UID))
        {
            _serverConfigManager.AutoPopulateNoteForUid(user.UID, name);
        }
    }

    private void SetForceApplyCustomization(bool value)
        => _applyState.SetForceApplyCustomization(value);

    private void SetForceApplyMods(bool value)
        => _applyState.SetForceApplyMods(value);

    private bool ConsumeForceApplyMods()
        => _applyState.ConsumeForceApplyMods();

    private void ResetApplyState()
        => _applyState.ResetApplyState();

    private void ResetTransientApplyStateCore()
    {
        _visibleReplayCoordinator.CancelInFlightReplay();
        _pairRedrawManager.Reset();
        _ownedObjectSyncCoordinator.Reset();
        lock (_persistentPetModLock)
        {
            _persistentPetFileReplacements.Clear();
        }
        _dataReceivedInDowntime = null;
        ResetMissingModCounts();
    }

    private void ResetMissingModCounts()
    {
        _missingCriticalMods = 0;
        _missingNonCriticalMods = 0;
        _missingForbiddenMods = 0;
        _missingInvalidMods = 0;
    }

    internal void RouteZoneSwitchStart()
        => HandleVisibilityLoss(cancellationReason: "zone switch start");

    internal void RouteZoneSwitchEnd()
        => HandleZoneSwitchEnd();

    internal void RoutePenumbraInitialized()
        => HandlePenumbraInitialized();

    internal void RouteClassJobChanged(ClassJobChangedMessage message)
        => HandleClassJobChanged(message);

    internal void RouteCombatOrPerformanceStart()
        => HandleCombatOrPerformanceStart();

    internal void RouteCombatOrPerformanceEnd()
        => HandleCombatOrPerformanceEnd();

    internal void RouteDisableSync()
        => DisableSync();

    internal void RouteEnableSync()
        => EnableSync();

    internal void RouteCustomizationServiceReady()
    {
        if (!IsVisible || IsPauseBlockingRuntimeWork())
            return;

        ApplyLastReceivedData(PairApplyIntent.FromForceCustomization(true));
    }

    internal async Task RouteHeightThresholdPolicyChangedAsync(CancellationToken cancellationToken)
    {
        if (!_playerDesiredState.HasState)
        {
            return;
        }

        await CheckHeightThresholdsAsync(
            _playerDesiredState.CreateCompatibilitySnapshot(),
            cancellationToken).ConfigureAwait(false);
    }

    internal void RouteFrameworkUpdate()
        => FrameworkUpdateCore();

    private readonly record struct PairReadyWaitTimeouts(int DrawWaitMs, int FullyLoadedWaitMs);

    private static PairReadyWaitTimeouts GetReadyWaitTimeouts(ObjectKind objectKind, bool deferredRedraw)
    {
        if (objectKind == ObjectKind.Player)
        {
            return new PairReadyWaitTimeouts(DrawWaitTimeoutMsPlayer, FullyLoadedTimeoutMsPlayer);
        }

        return deferredRedraw
            ? new PairReadyWaitTimeouts(DrawWaitTimeoutMsPlayer, FullyLoadedTimeoutMsPlayer)
            : new PairReadyWaitTimeouts(DrawWaitTimeoutMsOther, FullyLoadedTimeoutMsOther);
    }

    private async Task<bool> WaitForDrawAndFullyLoadedAsync(Guid applicationId, GameObjectHandler handler, CancellationToken token)
    {
        var timeouts = GetReadyWaitTimeouts(handler.ObjectKind, deferredRedraw: false);
        return await WaitForHandlerReadyAsync(
            applicationId,
            handler,
            timeouts.DrawWaitMs + timeouts.FullyLoadedWaitMs,
            timeouts.DrawWaitMs,
            timeouts.FullyLoadedWaitMs,
            requireFullyLoaded: true,
            "initial apply",
            token).ConfigureAwait(false);
    }

    private async Task<bool> WaitForHandlerReadyAsync(
        Guid applicationId,
        GameObjectHandler handler,
        int totalTimeoutMs,
        int drawTimeoutMs,
        int fullyLoadedTimeoutMs,
        bool requireFullyLoaded,
        string context,
        CancellationToken token)
    {
        return await PairActorReadyWait.WaitAsync(
            Logger,
            _dalamudUtil,
            _actorObjectService,
            _actorDrawReadiness,
            new PairActorReadyWaitRequest(
                applicationId,
                handler,
                totalTimeoutMs,
                drawTimeoutMs,
                fullyLoadedTimeoutMs,
                requireFullyLoaded,
                context,
                OwnedObjectRenderApplyPollInterval,
                WaitWhileZoning: requireFullyLoaded,
                CanContinue: null),
            token).ConfigureAwait(false);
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

    private bool TryValidateInboundUpdateForApply(Guid applicationBase, PairInboundUpdate inboundUpdate)
    {
        return inboundUpdate.CharacterData is null
            ? true
            : TryValidateCharacterDataForApply(applicationBase, inboundUpdate.CharacterData);
    }

    private void MarkPerformanceMetricsDirty()
        => _applyState.MarkPerformanceMetricsDirty();

    private void MarkPerformanceMetricsClean()
        => _applyState.MarkPerformanceMetricsClean();

    private bool ShouldRecomputePerformanceMetrics(bool metricsReady = false)
        => _applyState.ShouldRecomputePerformanceMetrics(metricsReady);

    private bool TryDeferForRuntimeState(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
        => _applyGuards.TryDeferForRuntimeState(applicationBase, inboundUpdate, deltaHints, user);

    private void HandleInvalidHandlerApply(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
        => _applyGuards.HandleInvalidHandlerApply(applicationBase, inboundUpdate, deltaHints, user);

    private void HandleNotReadyHandlerApply(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, UserData user)
        => _applyGuards.HandleNotReadyHandlerApply(applicationBase, inboundUpdate, deltaHints, user);

    private void SetDowntimeData(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        _dataReceivedInDowntime = new DowntimeData(applicationBase, inboundUpdate, GetDeltaHintsOrEmpty(deltaHints));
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
            _playerDesiredState.HasState,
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

    private void CaptureDeferredApplyState(Guid applicationBase, PairInboundUpdate inboundUpdate, IReadOnlyList<PairInboundDeltaHint>? deltaHints, string failureCondition, string failureReason)
    {
        _visibleReplayCoordinator.RequestReplay();

        var intent = inboundUpdate.Intent;
        var changeSet = _playerDispatchProjection.ProjectForDispatch(ResolveChangeSetForApply(
            applicationBase,
            inboundUpdate,
            deltaHints,
            intent.ForceApplyCustomization,
            intent.ForceApplyMods));

        if (!changeSet.HasChanges)
        {
            RecordFailure(failureReason, failureCondition);
            SetUploading(false);

            if (_playerDesiredState.HasState)
            {
                Logger.LogTrace("[BASE-{appBase}] Keeping cached retry data without player retry flags: {hash}",
                    applicationBase,
                    _playerDesiredState.CurrentDataHash ?? "NODATA");
            }
            else
            {
                Logger.LogTrace("[BASE-{appBase}] Ignoring deferred player retry state because inbound update has no player changes",
                    applicationBase);
            }

            return;
        }

        _applyState.AccumulateRetryIntent(
            intent.ForceApplyCustomization || changeSet.HasCustomizationChanges,
            intent.ForceApplyMods || changeSet.HasModChanges);
        RecordFailure(failureReason, failureCondition);
        SetUploading(false);

        if (_playerDesiredState.HasState)
        {
            Logger.LogTrace("[BASE-{appBase}] Setting cached retry data: {hash}, forceApplyMods: {forceMods}, forceApplyCustomization: {forceCustomization}",
                applicationBase,
                _playerDesiredState.CurrentDataHash ?? "NODATA",
                _applyState.ForceApplyMods,
                _applyState.ForceApplyCustomization);
        }
        else
        {
            Logger.LogTrace("[BASE-{appBase}] Keeping typed retry data only, forceApplyMods: {forceMods}, forceApplyCustomization: {forceCustomization}",
                applicationBase,
                _applyState.ForceApplyMods,
                _applyState.ForceApplyCustomization);
        }
    }

    public void ApplyCurrentReceivedState(PairInboundUpdateType updateType, IReadOnlyList<PairInboundDeltaHint>? deltaHints, bool forceApplyCustomization = false)
    {
        _lastInboundUpdateType = updateType;
        _lastInboundDeltaHints = NormalizeDeltaHints(deltaHints);
        if (!forceApplyCustomization)
        {
            _lastDataReceivedAt = DateTime.UtcNow;
        }

        var desiredReplayUpdate = BuildLastReceivedInboundUpdate(
            _lastInboundUpdateType,
            PairApplyIntent.FromForcedReplay(forceApplyCustomization),
            _lastInboundDeltaHints);
        if (desiredReplayUpdate is not null)
        {
            IngestDesiredState(desiredReplayUpdate.Value);
            _applyQueue.ApplyInboundUpdate(desiredReplayUpdate.Value, _lastInboundDeltaHints);
            return;
        }

        _applyQueue.ApplyLastReceivedData(
            _lastInboundUpdateType,
            PairApplyIntent.FromForcedReplay(forceApplyCustomization),
            _lastInboundDeltaHints);
    }

    public void LoadCachedCharacterData(CharacterData data)
        => _applyQueue.LoadCachedCharacterData(data);

    private PairInboundUpdate? BuildLastReceivedInboundUpdate(
        PairInboundUpdateType inboundType,
        PairApplyIntent intent,
        IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        if (!_pair.HasReceivedState)
        {
            return null;
        }

        if (ShouldUseDesiredFullState(inboundType, intent, deltaHints))
        {
            var desiredData = CloneAndSanitizeLastReceived(out _);
            if (desiredData is null)
            {
                Logger.LogTrace("Sanitized data null for {Ident}", Ident);
                return null;
            }

            return PairInboundUpdate.FromFull(PrepareApplyCharacterData(desiredData), intent);
        }

        if (deltaHints is { Count: > 0 })
        {
            var deltaState = _pair.CreateReceivedDeltaSnapshot(deltaHints);
            _inboundFilterPolicy.Apply(deltaState, GetCombinedPermissions(), PlayerCharacterId);
            if (!deltaState.IsEmpty)
            {
                return new PairInboundUpdate(inboundType, null, deltaState, intent);
            }
        }

        var sanitized = CloneAndSanitizeLastReceived(out _);
        if (sanitized is null)
        {
            Logger.LogTrace("Sanitized data null for {Ident}", Ident);
            return null;
        }

        return PairInboundUpdate.FromFull(PrepareApplyCharacterData(sanitized), intent);
    }

    private void IngestDesiredState(PairInboundUpdate inboundUpdate)
    {
        if (inboundUpdate.CharacterData is null && inboundUpdate.DeltaState is not { IsEmpty: false })
        {
            return;
        }

        _playerDesiredState.ApplyInboundUpdate(inboundUpdate);
    }

    private PairInboundUpdate? CreateDesiredFullInboundUpdate(PairApplyIntent intent)
    {
        if (_playerDesiredState.HasState)
        {
            return PairInboundUpdate.FromFull(
                PrepareApplyCharacterData(_playerDesiredState.CreateCompatibilitySnapshot()),
                intent);
        }

        var desiredData = CloneAndSanitizeLastReceived(out _);
        if (desiredData is null)
        {
            Logger.LogTrace("Sanitized data null for {Ident}", Ident);
            return null;
        }

        return PairInboundUpdate.FromFull(PrepareApplyCharacterData(desiredData), intent);
    }

    private CharacterData CreateDesiredSnapshotForRealization()
    {
        if (_playerDesiredState.HasState)
        {
            return PrepareApplyCharacterData(_playerDesiredState.CreateCompatibilitySnapshot());
        }

        var desiredData = CloneAndSanitizeLastReceived(out _);
        if (desiredData is not null)
        {
            return PrepareApplyCharacterData(desiredData);
        }

        return new CharacterData();
    }

    private PlayerRealizationRequest CreateRealizationRequest(
        Guid applicationBase,
        PairInboundUpdate inboundUpdate,
        PairApplyChangeSet changeSet,
        PairApplyLane lane,
        bool consumedForceApplyMods)
    {
        var desiredData = inboundUpdate.CharacterData is not null
            ? CloneCharacterData(inboundUpdate.CharacterData)
            : CreateDesiredSnapshotForRealization();
        var desiredModState = changeSet.RequiresModdedPathUpdate
            ? PairModApplyState.FromCharacterData(desiredData)
            : null;
        return new PlayerRealizationRequest(
            applicationBase,
            lane,
            inboundUpdate.Intent,
            desiredData,
            desiredModState,
            changeSet,
            consumedForceApplyMods);
    }

    private static bool ShouldUseDesiredFullState(
        PairInboundUpdateType inboundType,
        PairApplyIntent intent,
        IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        if (inboundType == PairInboundUpdateType.Full || intent.ForceApplyMods)
        {
            return true;
        }

        if (inboundType == PairInboundUpdateType.Mods)
        {
            return true;
        }

        if (deltaHints is not { Count: > 0 })
        {
            return false;
        }

        foreach (var hint in deltaHints)
        {
            if (hint.Type == PairChangeType.ModdedPaths)
            {
                return true;
            }
        }

        return false;
    }

    private void CacheSanitizedData(CharacterData data)
        => _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(data));

    private void ApplyInboundUpdateToOwnedObjects(PairInboundUpdate inboundUpdate)
        => _ownedObjectSyncCoordinator.ApplyInboundUpdate(inboundUpdate);

    private static PairInboundDeltaHint[] NormalizeDeltaHints(IReadOnlyList<PairInboundDeltaHint>? deltaHints)
    {
        if (deltaHints is not { Count: > 0 })
        {
            return Array.Empty<PairInboundDeltaHint>();
        }

        if (deltaHints is PairInboundDeltaHint[] array)
        {
            return array;
        }

        var normalized = new List<PairInboundDeltaHint>(deltaHints.Count);
        var seen = new HashSet<PairInboundDeltaHint>();
        foreach (var hint in deltaHints)
        {
            if (seen.Add(hint))
            {
                normalized.Add(hint);
            }
        }

        return normalized.Count == 0 ? Array.Empty<PairInboundDeltaHint>() : [.. normalized];
    }

    private static IReadOnlyList<PairInboundDeltaHint> GetDeltaHintsOrEmpty(IReadOnlyList<PairInboundDeltaHint>? deltaHints)
        => deltaHints ?? Array.Empty<PairInboundDeltaHint>();

    private void LoadCachedCharacterDataCore(CharacterData data)
    {
        _pair.ReplaceReceivedCharacterData(data);
        _lastInboundUpdateType = PairInboundUpdateType.Full;
        _lastInboundDeltaHints = Array.Empty<PairInboundDeltaHint>();
        ApplyInboundUpdateToOwnedObjects(PairInboundUpdate.FromFull(data, PairApplyIntent.None));
        _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(CloneCharacterData(data)));
        _playerApplyState.Clear();
        SetForceApplyMods(true);
        lock (_collectionGate)
        {
            _lastAppliedModCollection = Guid.Empty;
            _lastAppliedModPaths = null;
        }
        LastAppliedDataBytes = -1;
        LastAppliedDataTris = -1;
        LastAppliedApproximateEffectiveTris = -1;
        LastAppliedApproximateVRAMBytes = -1;
        LastAppliedApproximateEffectiveVRAMBytes = -1;
        MarkPerformanceMetricsDirty();
    }

    public void ApplyLastReceivedData(bool forced = false)
        => ApplyLastReceivedData(PairApplyIntent.FromForcedReplay(forced));

    private void ApplyLastReceivedData(PairApplyIntent intent)
        => _applyQueue.ApplyLastReceivedData(_lastInboundUpdateType, intent, _lastInboundDeltaHints);

    public Task ClearRetainedCharacterDataAsync(string reason, CancellationToken cancellationToken)
        => _cleanupService.ClearRetainedCharacterDataAsync(reason, cancellationToken);

    public void PrepareForDetachedDisposal()
    {
        var startImmediateRevert = IsVisible && _charaHandler is { Address: not 0 };
        ScheduledForDeletion = true;
        HandleVisibilityLossCore(
            "runtime retired",
            invalidateHandler: !startImmediateRevert,
            resetOwnedBindings: !startImmediateRevert);
        DisableSync("runtime retired");
        if (startImmediateRevert)
        {
            StartRetirementRevert();
        }
    }

    public Task CancelDetachedDisposal()
    {
        ScheduledForDeletion = false;
        return CancelRetirementRevert();
    }

    /// <summary> immutable input for one download or apply attempt </summary>
    private readonly record struct ApplyContext(
        PlayerRealizationRequest Realization,
        CancellationToken Token,
        int DownloadSequence);

    /// <summary> apply context + resolved handler and calculated modded path dictionary </summary>
    private readonly record struct ApplyExecutionContext(
        ApplyContext ApplyContext,
        GameObjectHandler HandlerForApply,
        IReadOnlyDictionary<(string GamePath, string? Hash), string> ModdedPaths,
        PairAssetOptimizationScheduleResult Optimization,
        bool PerformanceMetricsReady);

    /// <summary> per object customization batch used after heavy download </summary>
    private readonly record struct CustomizationApplyContext(
        Guid ApplicationId,
        PairApplyObjectChangeEntry Changes,
        PlayerRealizationRequest Realization,
        CancellationToken Token,
        PairApplyTargetReadiness PreparedTarget,
        int? PenumbraAssignedObjectIndex);

    private void DownloadAndApplyCharacter(ApplyContext applyContext)
    {
        var realization = applyContext.Realization;
        var applicationBase = realization.ApplicationBase;
        var lane = realization.Lane;
        var changeSet = realization.ChangeSet;
        var consumedForceApplyMods = realization.ConsumedForceApplyMods;

        if (BlockIfBlacklisted(nameof(DownloadAndApplyCharacter), applicationBase))
        {
            _applyMetricsTracker.RecordDrop(lane, "blacklisted", applicationBase);
            _pairRedrawManager.AbortPlayerScope();
            return;
        }

        if (!changeSet.HasChanges)
        {
            RestoreApplyIntent(consumedForceApplyMods);
            _applyMetricsTracker.RecordDrop(lane, "no changes", applicationBase);
            _pairRedrawManager.AbortPlayerScope();
            return;
        }

        if (HasActiveApplyWork())
        {
            QueueDeferredReplayAfterActiveWork(applicationBase, realization.Intent, consumedForceApplyMods);
            if (lane == PairApplyLane.Mods && IsDownloading)
            {
                _applyMetricsTracker.RecordCancellation(PairApplyLane.Mods, ModsRefreshCancelReason, applicationBase);
                CancelPendingApply(ModsRefreshCancelReason);
            }

            _applyMetricsTracker.RecordDrop(lane, "queued behind active apply", applicationBase);
            _pairRedrawManager.AbortPlayerScope();
            return;
        }

        var (operationToken, downloadSequence) = PrepareApplyExecution(changeSet.RequiresModdedPathUpdate);
        var downloadContext = applyContext with
        {
            Token = operationToken,
            DownloadSequence = downloadSequence
        };

        Interlocked.Increment(ref _applyDispatchPendingCount);
        _applyQueue.SignalIdleStateChanged();
        _ = Task.Run(() => DownloadAndApplyCharacterAsync(downloadContext));
    }

    private (CancellationToken OperationToken, int DownloadSequence) PrepareApplyExecution(bool tracksDownloadState)
    {
        lock (_downloadGate)
        {
            var downloadSequence = 0;
            if (tracksDownloadState)
            {
                // sequence id lets us clear only the active heavy download state in finally blocks
                downloadSequence = Interlocked.Increment(ref _downloadSequence);
                _activeDownloadSequence = downloadSequence;
                _applyQueue.SignalIdleStateChanged();
            }

            CancelDownloadOperation();
            _downloadCancellationTokenSource = CreateOperationLinkedTokenSource();
            return (_downloadCancellationTokenSource.Token, downloadSequence);
        }
    }

    internal void CancelPendingApply(string reason)
    {
        CancelDownloadOperation(reason);
        CancelApplicationOperation();
        _applyQueue.SignalIdleStateChanged();
    }

    private async Task DownloadAndApplyCharacterAsync(ApplyContext applyContext)
    {
        var realization = applyContext.Realization;
        var applicationBase = realization.ApplicationBase;
        var lane = realization.Lane;
        var operationToken = applyContext.Token;
        var downloadSequence = applyContext.DownloadSequence;
        var consumedForceApplyMods = realization.ConsumedForceApplyMods;

        using var applyProfile = _applyMetricsTracker.BeginProfile(lane, applicationBase);
        IAsyncDisposable? applicationLease = null;
        var applyTaskDispatched = false;
        Task? dispatchedApplicationTask = null;
        try
        {
            var heightThresholdOutcome = await CheckHeightThresholdsAsync(
                realization.DesiredData,
                operationToken).ConfigureAwait(false);
            if (heightThresholdOutcome == HeightThresholdCheckOutcome.Blocked)
            {
                RecordFailure("Auto pause triggered by height threshold", "HeightThreshold");
                RestoreApplyIntent(consumedForceApplyMods);
                _applyMetricsTracker.RecordDrop(lane, "height threshold auto pause", applicationBase);
                return;
            }

            if (heightThresholdOutcome == HeightThresholdCheckOutcome.Obsolete)
            {
                RestoreApplyIntent(consumedForceApplyMods);
                _applyMetricsTracker.RecordDrop(lane, "height threshold check became obsolete", applicationBase);
                return;
            }

            PairApplyDownloadStageResult downloadStageResult;
            using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Download))
            {
                downloadStageResult = await _applyDownloadStage.ExecuteAsync(new PairApplyDownloadStageRequest(
                    realization,
                    operationToken)).ConfigureAwait(false);
            }
            if (!downloadStageResult.ContinueDispatch)
            {
                _applyMetricsTracker.RecordDrop(lane, "download stage stopped dispatch", applicationBase);
                return;
            }

            if (_applyReplayScheduler.HasPendingReplay && HasPreparedModStateDrifted(realization))
            {
                RestoreApplyIntent(consumedForceApplyMods);
                _applyMetricsTracker.RecordDrop(lane, "desired mod state changed before live apply", applicationBase);
                return;
            }

            var moddedPaths = downloadStageResult.ModdedPaths;
            var dispatchToken = operationToken;

            if (operationToken.IsCancellationRequested)
            {
                operationToken.ThrowIfCancellationRequested();
            }

            QueuePapMetadataPrewarm(moddedPaths, dispatchToken);

            await _applicationDispatchGate.WaitAsync(dispatchToken).ConfigureAwait(false);

            try
            {
                while (_applicationTask is { IsCompleted: false } activeApplicationTask && !dispatchToken.IsCancellationRequested)
                {
                    await _applyQueue.WaitForTaskOrIdleStateChangeAsync(activeApplicationTask, dispatchToken).ConfigureAwait(false);
                }

                if (dispatchToken.IsCancellationRequested)
                {
                    CacheApplyState(consumedForceApplyMods);
                    _applyMetricsTracker.RecordCancellation(lane, "operation canceled before apply dispatch", applicationBase);
                    return;
                }

                using (OperationTimingProfile.MeasureCurrent("apply.wait_pair_slot"))
                {
                    applicationLease = await _pairProcessingLimiter
                        .AcquireApplicationAsync(dispatchToken)
                        .ConfigureAwait(false);
                }
                dispatchToken.ThrowIfCancellationRequested();

                if (_applyReplayScheduler.HasPendingReplay && HasPreparedModStateDrifted(realization))
                {
                    RestoreApplyIntent(consumedForceApplyMods);
                    _applyMetricsTracker.RecordDrop(lane, "desired mod state changed while waiting to apply", applicationBase);
                    return;
                }

                var handlerForApply = _charaHandler;
                if (handlerForApply is null || handlerForApply.Address == nint.Zero)
                {
                    CacheApplyState(consumedForceApplyMods, "Handler not available for application", "HandlerUnavailable");
                    _applyMetricsTracker.RecordDrop(lane, "handler unavailable", applicationBase);
                    return;
                }

                CancelApplicationOperation();
                _applicationCancellationTokenSource = CreateOperationLinkedTokenSource(dispatchToken);
                var token = _applicationCancellationTokenSource.Token;
                var applyStageContext = applyContext with { Token = token };

                var executionContext = new ApplyExecutionContext(
                    applyStageContext,
                    handlerForApply,
                    moddedPaths,
                    downloadStageResult.Optimization,
                    downloadStageResult.PerformanceMetricsReady);
                _applicationTask = Task.Run(() => ApplyCharacterDataAsync(executionContext));
                dispatchedApplicationTask = _applicationTask;
                applyTaskDispatched = true;
                _applyQueue.SignalIdleStateChanged();
                _ = _applicationTask.ContinueWith(
                    _ =>
                    {
                        _applyQueue.SignalIdleStateChanged();
                        TryDispatchDeferredReplayAfterActiveWork();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            finally
            {
                _applicationDispatchGate.Release();
            }

            if (dispatchedApplicationTask is not null)
            {
                await dispatchedApplicationTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
            CacheApplyState(consumedForceApplyMods);
            _applyMetricsTracker.RecordCancellation(lane, "operation canceled", applicationBase);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "[BASE-{appBase}] Download/apply failed for {handler}", applicationBase, GetLogIdentifier());
            CacheApplyState(consumedForceApplyMods, $"Download/apply failed: {ex.Message}", "Exception");
            _applyMetricsTracker.RecordDrop(lane, "download or dispatch exception", applicationBase);
        }
        finally
        {
            if (Interlocked.Decrement(ref _applyDispatchPendingCount) < 0)
            {
                Interlocked.Exchange(ref _applyDispatchPendingCount, 0);
            }

            _applyQueue.SignalIdleStateChanged();
            if (applicationLease is not null)
            {
                await applicationLease.DisposeAsync().ConfigureAwait(false);
            }

            ClearActiveDownloadState(downloadSequence);
            if (!applyTaskDispatched)
            {
                _pairRedrawManager.AbortPlayerScope();
                TryDispatchDeferredReplayAfterActiveWork();
            }
        }
    }

    private void QueuePapMetadataPrewarm(
        IReadOnlyDictionary<(string GamePath, string? Hash), string> moddedPaths,
        CancellationToken token)
    {
        Dictionary<string, string>? papPathsByHash = null;
        foreach (var ((gamePath, hash), resolvedPath) in moddedPaths)
        {
            if (string.IsNullOrWhiteSpace(hash)
                || string.IsNullOrWhiteSpace(resolvedPath)
                || !AssetPathClassifier.IsPapPath(gamePath)
                || !File.Exists(resolvedPath))
            {
                continue;
            }

            papPathsByHash ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            papPathsByHash.TryAdd(hash, resolvedPath);
        }

        if (papPathsByHash is null)
            return;

        _ = PrewarmPapMetadataAsync(papPathsByHash, token);
    }

    private async Task PrewarmPapMetadataAsync(
        IReadOnlyDictionary<string, string> papPathsByHash,
        CancellationToken token)
    {
        await Task.Yield();

        foreach (var (hash, papPath) in papPathsByHash)
        {
            if (token.IsCancellationRequested)
                return;

            try
            {
                await _papAnimationService
                    .GetOrParsePapMetadataAsync(hash, papPath, token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Best effort PAP metadata prewarm failed for {hash} at {path}", hash, papPath);
            }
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

    private void ScheduleOptimizationCompletionReapply(
        Guid applicationBase,
        CharacterData charaData,
        PairAssetOptimizationScheduleResult optimization,
        CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;

        var textureOptimizationEnabled = PairOptimizationService.IsTextureOptimizationEnabled(config)
            && !config.OptimizeTexturesBeforeApply; // skip reapply if we optimize before apply
        var modelOptimizationEnabled = config.EnableModelDecimation;

        var textureWork = textureOptimizationEnabled ? optimization.TextureWork : [];
        var modelWork = modelOptimizationEnabled ? optimization.ModelWork : [];
        if (textureWork.Count == 0 && modelWork.Count == 0)
        {
            return;
        }

        var dataHash = charaData.DataHash.Value;
        _ = WaitForOptimizationAndReapplyAsync(applicationBase, textureWork, modelWork, dataHash, cancellationToken);
    }

    private async Task WaitForOptimizationAndReapplyAsync(
        Guid applicationBase,
        IReadOnlyList<PairAssetOptimizationWork> textureWork,
        IReadOnlyList<PairAssetOptimizationWork> modelWork,
        string dataHash,
        CancellationToken token)
    {
        try
        {
            await Task.WhenAll(
                    _textureDownscaleService.WaitForPendingJobsAsync(textureWork.Select(static work => work.Hash), token),
                    _modelDecimationService.WaitForPendingJobsAsync(modelWork.Select(static work => work.Hash), token))
                .ConfigureAwait(false);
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

        var completedTextureHashes = textureWork
            .Where(work => _textureDownscaleService.GetOutputVersion(work.Hash) > work.OutputVersion)
            .Select(static work => work.Hash)
            .ToArray();
        var completedModelHashes = modelWork
            .Where(work => _modelDecimationService.GetOutputVersion(work.Hash) > work.OutputVersion)
            .Select(static work => work.Hash)
            .ToArray();
        if (completedTextureHashes.Length == 0 && completedModelHashes.Length == 0)
        {
            return;
        }

        if (completedTextureHashes.Length > 0)
        {
            _playerPerformanceService.InvalidateEffectiveTextureSizes(completedTextureHashes);
        }

        if (completedModelHashes.Length > 0)
        {
            _playerPerformanceService.InvalidateEffectiveModelMetrics(completedModelHashes);
        }

        MarkPerformanceMetricsDirty();

        if (token.IsCancellationRequested
            || !IsVisible
            || IsPauseBlockingRuntimeWork()
            || !CanApplyNow())
        {
            return;
        }

        var currentDataHash = _playerApplyState.CurrentDataHash;
        if (string.IsNullOrEmpty(currentDataHash)
            || !string.Equals(currentDataHash, dataHash, StringComparison.Ordinal))
        {
            return;
        }

        Logger.LogTrace("[BASE-{appBase}] Optimization finished for {handler} hash {hash}; scheduling reapply",
            applicationBase,
            GetLogIdentifier(),
            dataHash);
        ApplyLastReceivedData(PairApplyIntent.FromOptimizationCompletion());
    }

    private void CacheApplyState(
        bool consumedForceApplyMods = false,
        string? failureReason = null,
        string? failureCondition = null)
    {
        if (!string.IsNullOrWhiteSpace(failureReason))
        {
            RecordFailure(failureReason, string.IsNullOrWhiteSpace(failureCondition) ? "Unknown" : failureCondition);
        }

        RestoreApplyIntent(consumedForceApplyMods);
    }

    private void RestoreApplyIntent(bool consumedForceApplyMods)
    {
        _applyResultApplier.RestoreApplyIntent(consumedForceApplyMods);
    }

    private async Task ApplyCharacterDataAsync(ApplyExecutionContext executionContext)
    {
        var applyContext = executionContext.ApplyContext;
        var realization = applyContext.Realization;
        var applicationBase = realization.ApplicationBase;
        var lane = realization.Lane;
        var handlerForApply = executionContext.HandlerForApply;
        var changeSet = realization.ChangeSet;
        var moddedPaths = executionContext.ModdedPaths;
        var optimization = executionContext.Optimization;
        var performanceMetricsReady = executionContext.PerformanceMetricsReady;
        var token = applyContext.Token;
        var consumedForceApplyMods = realization.ConsumedForceApplyMods;
        var requiresPenumbraState = changeSet.RequiresModdedPathUpdate;
        var requiresFullyLoadedTarget = changeSet.RequiresModdedPathUpdate || changeSet.RequiresFullyLoadedTarget();

        var applyCompletedSuccessfully = false;
        var deferCommitUntilAfterRedraw = false;
        CharacterData? committedData = null;
        try
        {
            _applicationId = Guid.NewGuid();
            var targetPreparation = await TryPrepareApplyTargetAsync(
                applicationBase,
                handlerForApply,
                requiresPenumbraState,
                requiresFullyLoadedTarget,
                consumedForceApplyMods,
                token).ConfigureAwait(false);
            if (!targetPreparation.Success)
            {
                _applyMetricsTracker.RecordDrop(lane, "target preparation failed", applicationBase);
                return;
            }

            if (changeSet.RequiresModdedPathUpdate && HasPreparedModStateDrifted(realization))
            {
                Logger.LogDebug(
                    "[BASE-{appBase}] Restarting stale prepared mods apply for {handler} because desired mod state changed before live apply",
                    applicationBase,
                    GetLogIdentifier());
                QueueDeferredReplayAfterActiveWork(applicationBase, realization.Intent, consumedForceApplyMods);
                _applyMetricsTracker.RecordDrop(lane, "desired mod state changed before live apply", applicationBase);
                return;
            }

            var redrawQueueResult = _pairRedrawManager.QueueModRedraws(GetCachedDataForDiff(), changeSet, realization);
            if (redrawQueueResult.QueuedHardRedraw)
            {
                _applyMetricsTracker.RecordDrop(lane, "queued full redraw", applicationBase);
            }
            else if (redrawQueueResult.QueuedSoftReapply)
            {
                _applyMetricsTracker.RecordDrop(lane, "mod changes queued as player reapply", applicationBase);
            }

            deferCommitUntilAfterRedraw = redrawQueueResult.RequiresRedrawBeforeCommit;
            _pairRedrawManager.CaptureHardRedrawBaselineBeforePenumbraIfQueued(handlerForApply);

            // Install Penumbra mods before customization, so that Glamourer picks up the
            // correct mods. The other order has an issue: if Glamourer does a race swap
            // before mods have been updated, we can end up using a vanilla skeleton
            // for a brief moment, which can cause crashes if an animation is playing.
            PairApplyPenumbraStageResult penumbraStageResult;
            using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Penumbra))
            {
                penumbraStageResult = await _applyPenumbraStage.ExecuteAsync(new PairApplyPenumbraStageRequest(
                    _applicationId,
                    realization,
                    handlerForApply,
                    moddedPaths,
                    targetPreparation.PenumbraCollection,
                    targetPreparation.FullyLoadedTarget,
                    token)).ConfigureAwait(false);
            }
            if (!penumbraStageResult.ContinueApply)
            {
                _applyMetricsTracker.RecordDrop(lane, "penumbra stage stopped apply", applicationBase);
                return;
            }

            if (changeSet.HasCustomizationChanges)
            {
                _pairRedrawManager.CaptureHardRedrawBaselineBeforeCustomizationIfQueued(handlerForApply);
                PairApplyCustomizationStageResult customizationStageResult;
                using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Customization))
                {
                    customizationStageResult = await _applyCustomizationStage.ExecuteAsync(new PairApplyCustomizationStageRequest(
                        _applicationId,
                        realization,
                        token,
                        targetPreparation.FullyLoadedTarget,
                        penumbraStageResult.AssignedObjectIndex)).ConfigureAwait(false);
                }
                if (!customizationStageResult.AllApplied)
                {
                    CacheApplyState(consumedForceApplyMods, "Customization apply failed", "CustomizationApplyFailed");
                    _applyMetricsTracker.RecordDrop(lane, "customization apply failed", applicationBase);
                    return;
                }
            }

            if (!deferCommitUntilAfterRedraw)
            {
                using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Commit))
                {
                    var commitData = CloneCharacterData(realization.DesiredData);
                    committedData = commitData;
                    await CommitApplySuccessAsync(
                        commitData,
                        performanceMetricsReady)
                        .ConfigureAwait(false);
                }
            }

            applyCompletedSuccessfully = true;
        }
        catch (OperationCanceledException)
        {
            Logger.LogTrace("[{applicationId}] Application cancelled for {handler}", _applicationId, GetLogIdentifier());
            CacheApplyState(consumedForceApplyMods);
            _applyMetricsTracker.RecordCancellation(lane, "application canceled", applicationBase);
        }
        catch (Exception ex)
        {
            RestoreApplyIntent(consumedForceApplyMods);
            if (ex is AggregateException aggr && aggr.InnerExceptions.Any(e => e is ArgumentNullException))
            {
                TransitionLifecycleState(PairLifecycleState.Unrendered, "application target became invalid");
                SetForceApplyMods(true);
                Logger.LogTrace("[{applicationId}] Cancelled, player turned null during application", _applicationId);
            }
            else
            {
                Logger.LogWarning(ex, "[{applicationId}] Cancelled", _applicationId);
            }
            CacheApplyState(failureReason: $"Application failed: {ex.Message}", failureCondition: "Exception");
            _applyMetricsTracker.RecordDrop(lane, "application exception", applicationBase);
        }
        finally
        {
            if (!applyCompletedSuccessfully)
            {
                RestoreApplyIntent(consumedForceApplyMods);
            }

            try
            {
                if (applyCompletedSuccessfully)
                {
                    PairRedrawDecision redrawDecision;
                    using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Redraw))
                    {
                        redrawDecision = await _pairRedrawManager.CompletePlayerScopeAsync(
                            handlerForApply,
                            _ownedObjectSyncCoordinator,
                            applicationBase,
                            applyCompletedSuccessfully: true,
                            token).ConfigureAwait(false);
                    }

                    await _frameworkCustomizationApplicator.ReapplyLivePoseAfterApplyAsync(
                        handlerForApply,
                        realization.Intent,
                        redrawDecision,
                        applicationBase,
                        token).ConfigureAwait(false);

                    // Stash the snapshot builder for lazy building when the explorer is opened
                    _pendingSnapshotBuilder = _animationPolicy.LastSnapshotBuilder;
                    _lastAnimationValidationSnapshot = null;

                    if (deferCommitUntilAfterRedraw)
                    {
                        using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Commit))
                        {
                            var commitData = CloneCharacterData(realization.DesiredData);
                            committedData = commitData;
                            await CommitApplySuccessAsync(
                                commitData,
                                performanceMetricsReady)
                                .ConfigureAwait(false);
                        }
                    }

                    if (committedData is not null && (optimization.TextureWork.Count > 0 || optimization.ModelWork.Count > 0))
                    {
                        ScheduleOptimizationCompletionReapply(
                            applicationBase,
                            committedData,
                            optimization,
                            token);
                    }
                }
                else
                {
                    await _pairRedrawManager.CompletePlayerScopeAsync(
                        handlerForApply,
                        _ownedObjectSyncCoordinator,
                        applicationBase,
                        applyCompletedSuccessfully: false,
                        CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Logger.LogTrace("[{applicationId}] Deferred redraw cancelled for {handler}", _applicationId, GetLogIdentifier());
                CacheApplyState(consumedForceApplyMods);
                _applyMetricsTracker.RecordCancellation(lane, "deferred redraw canceled", applicationBase);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[{applicationId}] Deferred redraw failed for {handler}", _applicationId, GetLogIdentifier());
                if (deferCommitUntilAfterRedraw && committedData is null)
                {
                    CacheApplyState(consumedForceApplyMods, "Deferred redraw failed", "DeferredRedrawFailed");
                }
            }
        }
    }

    private async Task<PairApplyTargetPreparationResult> TryPrepareApplyTargetAsync(
        Guid applicationBase,
        GameObjectHandler handlerForApply,
        bool requiresPenumbraState,
        bool requiresFullyLoadedTarget,
        bool consumedForceApplyMods,
        CancellationToken token)
    {
        PairApplyTargetReadiness fullyLoadedTarget = default;
        if (requiresFullyLoadedTarget)
        {
            Logger.LogTrace("[{applicationId}] Waiting for initial draw for {handler}", _applicationId, handlerForApply);
            bool fullyLoaded;
            using (OperationTimingProfile.MeasureCurrent("apply.target_ready"))
            {
                fullyLoaded = await WaitForDrawAndFullyLoadedAsync(_applicationId, handlerForApply, token).ConfigureAwait(false);
            }
            if (!fullyLoaded)
            {
                Logger.LogTrace("[BASE-{applicationId}] Timed out waiting for {handler} to fully load, caching data for later application",
                    applicationBase, GetLogIdentifier());
                CacheApplyState(consumedForceApplyMods, "Actor not fully loaded within timeout", "FullyLoadedTimeout");
                _visibleReplayCoordinator.RequestReplay();
                return new PairApplyTargetPreparationResult(false, Guid.Empty, default);
            }

            fullyLoadedTarget = PairApplyTargetReadiness.Capture(handlerForApply);
        }

        token.ThrowIfCancellationRequested();

        if (!requiresPenumbraState)
        {
            return new PairApplyTargetPreparationResult(true, Guid.Empty, fullyLoadedTarget);
        }

        Guid penumbraCollection;
        using (OperationTimingProfile.MeasureCurrent("apply.ensure_penumbra"))
        {
            penumbraCollection = await EnsurePenumbraCollectionAsync(token).ConfigureAwait(false);
        }
        if (penumbraCollection == Guid.Empty)
        {
            CacheApplyState(consumedForceApplyMods, "Penumbra collection unavailable", "PenumbraUnavailable");
            return new PairApplyTargetPreparationResult(false, Guid.Empty, fullyLoadedTarget);
        }

        return new PairApplyTargetPreparationResult(true, penumbraCollection, fullyLoadedTarget);
    }

    private Task<bool> ApplyCustomizationBatchAsync(
        PairApplyObjectChangeEntry changes,
        PlayerRealizationRequest realization,
        CancellationToken token,
        Guid applicationId,
        PairApplyTargetReadiness preparedTarget,
        int? penumbraAssignedObjectIndex)
    {
        var customizationContext = new CustomizationApplyContext(
            applicationId,
            changes,
            realization,
            token,
            preparedTarget,
            penumbraAssignedObjectIndex);
        return ApplyCustomizationDataAsync(customizationContext);
    }

    private Task CommitApplySuccessAsync(CharacterData charaData, bool performanceMetricsReady)
    {
        return _applyResultApplier.CommitApplySuccessAsync(_applicationId, charaData, performanceMetricsReady);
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

    private static bool IsVisibleLifecycleState(PairLifecycleState state)
        => state == PairLifecycleState.Rendered;

    private void TransitionLifecycleState(PairLifecycleState nextState, string reason)
    {
        var currentState = _lifecycleState;
        if (currentState == nextState)
        {
            return;
        }

        var wasVisible = IsVisibleLifecycleState(currentState);
        var isVisible = IsVisibleLifecycleState(nextState);
        _lifecycleState = nextState;

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("{handler}: lifecycle {from} -> {to} ({reason})",
                GetLogIdentifier(),
                currentState,
                nextState,
                reason);
        }

        if (wasVisible == isVisible)
        {
            return;
        }

        if (!isVisible)
        {
            DisableSync();
        }

        var user = GetPrimaryUserData();
        Mediator.Publish(new EventMessage(new Event(PlayerName, user, nameof(PairHandler),
            EventSeverity.Informational, "User Visibility Changed, now: " + (isVisible ? "Is Visible" : "Is not Visible"))));
        Mediator.Publish(new RefreshUiMessage());
        Mediator.Publish(new VisibilityChange());
    }

    public Task SetPaused(bool paused)
    {
        lock (_pauseTransitionGate)
        {
            if (_isPaused == paused)
            {
                return _pauseTransitionTask;
            }

            _isPaused = paused;
            _pauseTransitionTask = _pauseTransitionTask
                .ContinueWith(_ => paused ? PauseInternalAsync() : ResumeInternalAsync(), TaskScheduler.Default)
                .Unwrap();
            return _pauseTransitionTask;
        }
    }

    public bool TryGetPendingPauseTransition(out Task transitionTask)
    {
        lock (_pauseTransitionGate)
        {
            transitionTask = _pauseTransitionTask;
            return !transitionTask.IsCompleted;
        }
    }

    private void FrameworkUpdateCore()
    {
        if (_lifecycleState == PairLifecycleState.Reloading)
        {
            return;
        }

        if (!_actorObjectService.HooksActive
            && string.IsNullOrEmpty(PlayerName)
            && _charaHandler is null)
        {
            var now = DateTime.UtcNow;
            if (now < _nextActorLookupUtc)
            {
                return;
            }

            _nextActorLookupUtc = now + ActorLookupInterval;
            _ = TryResolveActorOnDemand();
        }

        TryHandleVisibilityUpdate();
        ScheduleDeferredReplayDispatchIfNeeded();
    }

    private void TryHandleVisibilityUpdate()
    {
        if (_lifecycleState == PairLifecycleState.Reloading)
        {
            return;
        }

        if (_actorObjectService.HooksActive)
        {
            return;
        }

        if (!_actorObjectService.HooksActive)
        {
            if (_charaHandler?.Address != nint.Zero && !IsVisible && !IsPauseBlockingRuntimeWork())
            {
                HandleVisibilityGain(Guid.NewGuid());
            }
            else if (_charaHandler?.Address == nint.Zero && IsVisible)
            {
                HandleVisibilityLoss();
            }
        }

    }

    private void HandleVisibilityGain(Guid appData)
    {
        HandleVisibilityGainCore(appData);
    }

    private void HandleVisibilityGainCore(Guid appData)
    {
        if (_lifecycleState == PairLifecycleState.Reloading)
        {
            return;
        }

        if (BlockIfBlacklisted(nameof(TryHandleVisibilityUpdate)))
            return;

        TransitionLifecycleState(PairLifecycleState.Rendered, _dalamudUtil.IsZoning ? "visibility gain while zoning" : "visibility gain");
        _ownedObjectSyncCoordinator.RequestBindCurrentAddress();
        _visibleReplayCoordinator.RequestReplay();

        if (_dalamudUtil.IsZoning)
        {
            return;
        }

        if (!_visibleReplayCoordinator.TryStartReplay(appData))
        {
            _ownedObjectSyncCoordinator.RequestBootstrap();
        }
    }

    private void HandleVisibilityLoss(string? cancellationReason = null)
    {
        HandleVisibilityLossCore(cancellationReason);
    }

    private void HandleVisibilityLossCore(
        string? cancellationReason = null,
        bool invalidateHandler = true,
        bool resetOwnedBindings = true)
    {
        if (_lifecycleState == PairLifecycleState.Reloading)
        {
            return;
        }

        TransitionLifecycleState(PairLifecycleState.Unrendered, cancellationReason ?? "visibility loss");
        _visibleReplayCoordinator.ClearReplay();
        _lastVisibilityLossReason = cancellationReason;
        _lastVisibilityLossAt = DateTime.UtcNow;
        CancelRuntimeOperations(cancellationReason ?? "visibility lost");
        if (invalidateHandler)
        {
            _charaHandler?.Invalidate();
        }
        _currentTrackedAddress = nint.Zero;
        _pendingLastKnownAdopt = _lastKnownAddress != nint.Zero;
        _lastAnimationValidationSnapshot = null;
        _pendingSnapshotBuilder = null;
        if (resetOwnedBindings)
        {
            _ownedObjectSyncCoordinator.Reset();
        }
    }

    private void StartRetirementRevert()
    {
        if (_charaHandler is not { Address: not 0 } || IsPluginUnloadActive() || IsGameFrameworkExiting())
        {
            return;
        }

        var previousRevert = CancelRetirementRevert();
        var revertCts = CreateOperationLinkedTokenSource();
        var applicationId = Guid.NewGuid();

        lock (_retirementRevertGate)
        {
            _retirementRevertCancellationTokenSource = revertCts;
            _retirementRevertTask = Task.Run(async () =>
            {
                try
                {
                    await previousRevert.ConfigureAwait(false);
                    await StopRuntimeOperationsAsync("retirement", revertCts.Token).ConfigureAwait(false);
                    await RevertToRestoredAsync(applicationId, revertCts.Token, "retirement").ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (IsExpectedOperationCancellation(revertCts.Token))
                {
                    Logger.LogTrace("[{applicationId}] Retirement revert canceled for {handler}", applicationId, GetLogIdentifier());
                }
                catch (Exception ex)
                {
                    Logger.LogDebug(ex, "[{applicationId}] Retirement revert failed for {handler}", applicationId, GetLogIdentifier());
                }
                finally
                {
                    _ownedObjectSyncCoordinator.Reset();
                    lock (_retirementRevertGate)
                    {
                        if (ReferenceEquals(_retirementRevertCancellationTokenSource, revertCts))
                        {
                            _retirementRevertCancellationTokenSource = null;
                        }
                    }

                    revertCts.Dispose();
                }
            });
        }
    }

    private async Task PauseInternalAsync()
    {
        try
        {
            Logger.LogTrace("Pausing handler {handler}", GetLogIdentifier());
            _wasRevertedOnPause = false;
            await StopRuntimeOperationsAsync("pause", _lifetime.ApplicationStopping).ConfigureAwait(false);

            if (_charaHandler is null || _charaHandler.Address == nint.Zero)
            {
                if (IsPaused())
                {
                    TransitionLifecycleState(PairLifecycleState.Unrendered, "pause without rendered handler");
                }
                return;
            }

            var applicationId = Guid.NewGuid();
            _applicationCancellationTokenSource = CreateOperationLinkedTokenSource();
            var revertToken = _applicationCancellationTokenSource.Token;
            Interlocked.Exchange(ref _pauseRevertInProgress, 1);
            try
            {
                _wasRevertedOnPause = await RevertToRestoredAsync(applicationId, revertToken, "pause").ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Exchange(ref _pauseRevertInProgress, 0);
                _applyQueue.SignalIdleStateChanged();
            }

            if (IsPaused())
            {
                TransitionLifecycleState(PairLifecycleState.Unrendered, "pause");
            }
        }
        catch (OperationCanceledException ex) when (IsExpectedOperationCancellation(_applicationCancellationTokenSource?.Token ?? default))
        {
            Logger.LogTrace(ex, "Pause canceled for handler {handler}", GetLogIdentifier());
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
                TransitionLifecycleState(PairLifecycleState.Rendered, "resume");
            }

            var forceApply = _wasRevertedOnPause;
            _wasRevertedOnPause = false;

            if (_playerDesiredState.HasState || _pair.HasReceivedState)
            {
                _visibleReplayCoordinator.RequestReplay();
                _visibleReplayCoordinator.TryStartReplay(forceApply ? Guid.NewGuid() : null);
            }
            else
            {
                _ownedObjectSyncCoordinator.RequestBootstrap();
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to resume handler {handler}", GetLogIdentifier());
        }
    }

    private async Task<bool> RevertToRestoredAsync(Guid applicationId, CancellationToken cancelToken, string reason)
    {
        var handler = _charaHandler;
        if (handler is null || handler.Address == nint.Zero)
        {
            return false;
        }

        try
        {
            var reverted = false;
            var clearedOwnedPenumbraState = false;
            var kinds = CollectCustomizationCleanupKinds();
            var actorSnapshot = await _dalamudUtil.RunOnFrameworkThread<RevertActorSnapshot?>(() =>
            {
                if (!IpcTargetResolver.TryGetCharacter(handler, out var character))
                    return null;

                var characterName = character.Name.TextValue;
                if (string.IsNullOrEmpty(characterName))
                {
                    characterName = character.Name.ToString();
                }

                return string.IsNullOrEmpty(characterName)
                    ? null
                    : new RevertActorSnapshot(character.Address, character.ObjectIndex, characterName);
            }, cancelToken).ConfigureAwait(false);
            if (!actorSnapshot.HasValue)
            {
                foreach (var kind in kinds)
                {
                    cancelToken.ThrowIfCancellationRequested();
                    reverted |= await RevertCustomizationDataAsync(kind, null, applicationId, cancelToken).ConfigureAwait(false);
                }

                return reverted;
            }
            cancelToken.ThrowIfCancellationRequested();

            if (_ipcManager.Penumbra.APIAvailable)
            {
                var penumbraCollection = await EnsurePenumbraCollectionAsync(cancelToken).ConfigureAwait(false);
                if (penumbraCollection != Guid.Empty)
                {
                    var emptyModPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                    var cleared = await _ipcManager.Penumbra.ApplyTemporaryCollectionStateAsync(
                        Logger,
                        applicationId,
                        new PenumbraTemporaryCollectionState(
                            penumbraCollection,
                            actorSnapshot.Value.ObjectIndex,
                            AssignCollection: true,
                            ModPaths: emptyModPaths,
                            ManipulationData: string.Empty,
                            UpdateState: true),
                        cancelToken).ConfigureAwait(false);
                    if (cleared)
                    {
                        StoreAppliedModState(penumbraCollection, emptyModPaths);
                        StoreAppliedManipulation(penumbraCollection, string.Empty);
                        clearedOwnedPenumbraState = true;
                        reverted = true;
                    }
                }
            }

            foreach (var kind in kinds)
            {
                cancelToken.ThrowIfCancellationRequested();
                reverted |= await RevertCustomizationDataAsync(kind, actorSnapshot, applicationId, cancelToken).ConfigureAwait(false);
            }

            if (clearedOwnedPenumbraState)
            {
                await RedrawRenderedOwnedObjectsAfterCollectionRevertAsync(kinds, applicationId, cancelToken).ConfigureAwait(false);
            }

            return reverted;
        }
        catch (OperationCanceledException) when (IsExpectedOperationCancellation(cancelToken))
        {
            Logger.LogTrace("[{applicationId}] Revert canceled for {handler} during {reason}", applicationId, GetLogIdentifier(), reason);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to revert handler {handler} during {reason}", GetLogIdentifier(), reason);
        }

        return false;
    }

    private async Task RedrawRenderedOwnedObjectsAfterCollectionRevertAsync(
        IReadOnlySet<ObjectKind> cleanupKinds,
        Guid applicationId,
        CancellationToken token)
    {
        if (!_ipcManager.Penumbra.APIAvailable)
        {
            return;
        }

        foreach (var kind in OwnedObjectKinds)
        {
            if (!cleanupKinds.Contains(kind))
            {
                continue;
            }

            var (hasObjectIndex, objectIndex) = await _ownedObjectSyncCoordinator.TryGetRenderedObjectIndexAsync(kind).ConfigureAwait(false);
            if (!hasObjectIndex || objectIndex == 0)
            {
                continue;
            }

            token.ThrowIfCancellationRequested();
            await _dalamudUtil.RunOnFrameworkThread(() =>
            {
                Logger.LogDebug(
                    "[{applicationId}] Calling on IPC: PenumbraRedrawDirectOwnedCleanup {objectKind} for {handler}",
                    applicationId,
                    kind,
                    GetLogIdentifier());
                _ipcManager.Penumbra.RequestImmediateRedraw(objectIndex, RedrawType.Redraw);
            }, token).ConfigureAwait(false);
        }
    }

    private void DisableSync(string downloadReason = "sync disabled")
    {
        CancelRuntimeOperations(downloadReason);
    }

    private void EnableSync()
    {
        if (!IsVisible || LastReceivedCharacterData is null)
        {
            return;
        }

        if (IsApplying || !CanApplyNow())
        {
            _visibleReplayCoordinator.RequestReplay();
            return;
        }

        _visibleReplayCoordinator.RequestReplay();
        _visibleReplayCoordinator.TryStartReplay();
    }
}
