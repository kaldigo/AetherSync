using Dalamud.Plugin.Services;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Data.Extensions;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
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
    private readonly record struct RevertActorSnapshot(ushort ObjectIndex, string Name);

    private delegate Task CustomizationLaneOperation(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex);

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
    private readonly PlayerPerformanceService         _playerPerformanceService;
    private readonly PairProcessingLimiter            _pairProcessingLimiter;
    private readonly ServerConfigurationManager       _serverConfigManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly TextureDownscaleService          _textureDownscaleService;
    private readonly TextureDerivedCacheService       _textureDerivedCacheService;
    private readonly ModelDecimationService           _modelDecimationService;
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
    private readonly IReadOnlyDictionary<ObjectKind, PairOwnedObjectHandler> _ownedObjectHandlers;
    private readonly PairOwnedObjectSyncCoordinator   _ownedObjectSyncCoordinator;
    private readonly IReadOnlyDictionary<PlayerChanges, CustomizationLaneOperation> _customizationLaneOperations;
    private static readonly ObjectKind[] OwnedObjectKinds = [ObjectKind.Companion, ObjectKind.MinionOrMount, ObjectKind.Pet, ObjectKind.FashionAccessory];

    private readonly Lock         _cleanupGate                  = new();
    private readonly Lock         _collectionGate               = new();
    private readonly Lock         _initializationGate           = new();
    private readonly Lock         _downloadGate                 = new();
    private readonly Lock         _applyPlanningGate            = new();
    private readonly Lock         _pauseTransitionGate          = new();
    private readonly Lock         _moodlesSnapshotGate          = new();
    private readonly Lock         _persistentPetModLock         = new();

    private readonly SemaphoreSlim            _metricsComputeGate             = new(1, 1);
    private readonly SemaphoreSlim            _applicationDispatchGate        = new(1, 1);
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
    private Guid _applicationId;
    private Task? _applicationTask;
    private int _applyDispatchPendingCount;
    private DowntimeData? _dataReceivedInDowntime;
    private GameObjectHandler? _charaHandler;
    private CancellationTokenSource? _downloadCancellationTokenSource;

    private PairLifecycleState _lifecycleState = PairLifecycleState.Online;
    private Guid _penumbraCollection;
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
    public int ForbiddenDownloadCount => _downloadManager.ForbiddenTransfers.Count;
    public PairApplyMetricsInfo GetApplyMetrics() => _applyMetricsTracker.GetSnapshot();
    public Dictionary<string, object?>? GetDownloadManagerDiagnostics() => _downloadManager.GetDiagnosticInfo();
    public AnimationValidationSnapshot? LastAnimationValidationSnapshot => _lastAnimationValidationSnapshot;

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
        PairPerformanceMetricsCache performanceMetricsCache,
        PenumbraTempCollectionJanitor tempCollectionJanitor,
        PapAnimationService papAnimationService,
        LightlessConfigService configService,
        BlacklistService blacklist,
        SoundActivityMonitor soundActivityMonitor,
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
        _playerPerformanceService         = playerPerformanceService;
        _pairProcessingLimiter            = pairProcessingLimiter;
        _serverConfigManager              = serverConfigManager;
        _textureDownscaleService          = textureDownscaleService;
        _textureDerivedCacheService       = textureDerivedCacheService;
        _modelDecimationService           = modelDecimationService;
        _performanceMetricsCache          = performanceMetricsCache;
        _tempCollectionJanitor            = tempCollectionJanitor;
        _papAnimationService              = papAnimationService;
        _blacklist                        = blacklist;
        _soundActivityMonitor             = soundActivityMonitor;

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
        _applyDownloadStage      = CreateApplyDownloadStage();
        _applyPenumbraStage      = CreateApplyPenumbraStage();
        _applyCustomizationStage = CreateApplyCustomizationStage();
        _metricsCoordinator = new PairMetricsCoordinator(FetchPerformanceMetricsFromCacheInternal, EnsurePerformanceMetricsInternalAsync);
        _customizationLaneOperations = new Dictionary<PlayerChanges, CustomizationLaneOperation>
        {
            [PlayerChanges.ModManip] = ApplyCustomizationLaneManipulationAsync,
            [PlayerChanges.Customize] = ApplyCustomizationLaneCustomizeAsync,
            [PlayerChanges.Heels] = ApplyCustomizationLaneHeelsAsync,
            [PlayerChanges.Honorific] = ApplyCustomizationLaneHonorificAsync,
            [PlayerChanges.Glamourer] = ApplyCustomizationLaneGlamourerAsync,
            [PlayerChanges.Moodles] = ApplyCustomizationLaneMoodlesAsync,
            [PlayerChanges.PetNames] = ApplyCustomizationLanePetNamesAsync,
        };

        // startup
        _soundActivityMonitor.Register(this);
        Initialize();
    }

    public void Initialize()
    {
        EnsureInitialized();
        TryBootstrapActorBindingForOnlineInit();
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
            new PairApplyDownloadStage.Runtime(
                GetLogIdentifier,
                () => PlayerName,
                GetPrimaryUserData,
                GetDownloadOwnerKey,
                ShouldSkipTextureDownscaleForPreferredPair,
                ShouldSkipModelDecimationForPreferredPair,
                CreateApplyAssetResolutionSession,
                RealizeApplyAssets,
                PersistDownloadRawSizes,
                CheckHeightThresholds,
                CheckDownloadVramThresholds,
                CheckAppliedThresholdsAsync,
                (reason, condition) => RecordFailure(reason, condition),
                CacheApplyState,
                RestoreApplyIntent,
                () => _charaHandler,
                ClearDownloadState,
                () => _playerPerformanceConfigService.Current.OptimizeTexturesBeforeApply,
                (hashes, token) => _textureDownscaleService.WaitForPendingJobsAsync(hashes, token),
                _playerPerformanceService.InvalidateEffectiveTextureSizes));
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
                StoreAppliedModState));
    }

    private PairApplyCustomizationStage CreateApplyCustomizationStage()
    {
        return new PairApplyCustomizationStage(
            Logger,
            new PairApplyCustomizationStage.Runtime(
                GetLogIdentifier,
                ApplyCustomizationBatchAsync));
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

    private PairAssetResolutionResult RealizeApplyAssets(PairAssetResolutionSession session, CancellationToken token)
    {
        var result = _assetResolver.RealizePending(session, token);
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

    private bool CheckHeightThresholds(CharacterData desiredData)
    {
        return _playerPerformanceService.CheckHeightUsageThresholds(this, desiredData);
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

    private Guid EnsurePenumbraCollection()
    {
        var user = GetPrimaryUserDataSafe();
        var blacklistKey = !string.IsNullOrWhiteSpace(user.UID) ? user.UID : Ident;
        if (_blacklist.IsBlacklisted(blacklistKey) || _blacklist.IsBlacklisted(Ident) || !_ipcManager.Penumbra.APIAvailable)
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
                var currentUser = GetPrimaryUserDataSafe();
                var uid = !string.IsNullOrEmpty(currentUser.UID) ? currentUser.UID : Ident;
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
                _lastAppliedManipulationCollection = Guid.Empty;
                _lastAppliedManipulationData = string.Empty;
                _lastAppliedModCollection = Guid.Empty;
                _lastAppliedModPaths = null;
                return _penumbraCollection;
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Failed to create temporary Penumbra collection for {handler}", GetLogIdentifier());
                return Guid.Empty;
            }
        }
    }

    private void ResetPenumbraCollection(bool releaseFromPenumbra = true, bool awaitIpc = true)
    {
        Guid toRelease = Guid.Empty;
        bool hadCollection = false;
        lock (_collectionGate)
        {
            if (_penumbraCollection != Guid.Empty)
            {
                toRelease = _penumbraCollection;
                _penumbraCollection = Guid.Empty;
                _lastAppliedManipulationCollection = Guid.Empty;
                _lastAppliedManipulationData = string.Empty;
                _lastAppliedModCollection = Guid.Empty;
                _lastAppliedModPaths = null;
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


    bool IPairPerformanceSubject.IsPaused => IsPaused();

    bool IPairPerformanceSubject.IsDirectlyPaired => _pair.IsDirectlyPaired;

    bool IPairPerformanceSubject.HasStickyPermissions => _pair.UserPair.OwnPermissions.HasFlag(UserPermissions.Sticky);

    UserData IPairPerformanceSubject.UserData => GetPrimaryUserData();

    string IPairPerformanceSubject.PlayerName => PlayerName ?? GetPrimaryAliasOrUidSafe();

    bool IPairPerformanceSubject.ShouldUseOriginalTexture(string hash) => _pair.ShouldUseOriginalTexture(hash);

    bool IPairPerformanceSubject.ShouldUseOriginalModel(string hash) => _pair.ShouldUseOriginalModel(hash);
    public nint PlayerCharacter => _charaHandler?.Address ?? nint.Zero;
    public uint PlayerCharacterId => _charaHandler?.EntityId ?? uint.MaxValue;
    public ulong PlayerObjectId => _charaHandler?.GameObjectId ?? ulong.MaxValue;
    public Guid PenumbraCollectionId => _penumbraCollection;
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
    {
        return _isPaused;
    }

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

        _playerPerformanceService.CheckHeightUsageThresholds(this, sanitized);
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
                _playerPerformanceService.CheckHeightUsageThresholds(this, sanitized);
                _playerDesiredState.ReplaceWith(PrepareApplyCharacterData(sanitized));
                return;
            }

            _playerPerformanceService.CheckHeightUsageThresholds(this, sanitized);

            if (LastAppliedApproximateVRAMBytes < 0 || LastAppliedApproximateEffectiveVRAMBytes < 0)
            {
                _playerPerformanceService.ComputeAndAutoPauseOnVRAMUsageThresholds(this, sanitized, []);
            }

            if (LastAppliedDataTris < 0 || LastAppliedApproximateEffectiveTris < 0)
            {
                await _playerPerformanceService.CheckTriangleUsageThresholds(this, sanitized).ConfigureAwait(false);
            }

            StorePerformanceMetrics(sanitized);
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

        var sanitized = RemoveNotSyncedFiles(CloneCharacterData(LastReceivedCharacterData));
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

    private static CharacterData CloneCharacterData(CharacterData data)
    {
        var clone = new PairLiveState();
        clone.ReplaceWith(data);
        return clone.CreateCharacterDataSnapshot();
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

        List<KeyValuePair<ObjectKind, List<FileReplacementData>>>? filteredReplacements = null;
        foreach (var (objectKind, replacements) in data.FileReplacements)
        {
            var filtered = FilterFileReplacementsIfNeeded(replacements, disableAnimations, disableVfx, disableSounds);
            if (filtered is null)
            {
                continue;
            }

            filteredReplacements ??= [];
            filteredReplacements.Add(new KeyValuePair<ObjectKind, List<FileReplacementData>>(objectKind, filtered));
        }

        if (filteredReplacements is null)
        {
            return data;
        }

        foreach (var (objectKind, filtered) in filteredReplacements)
        {
            data.FileReplacements[objectKind] = filtered;
        }

        return data;
    }

    private void SanitizeDeltaState(PairInboundDeltaState deltaState)
    {
        var permissions = GetCombinedPermissions();
        bool disableAnimations = permissions.IsDisableAnimations();
        bool disableVfx = permissions.IsDisableVFX();
        bool disableSounds = permissions.IsDisableSounds();

        if (!(disableAnimations || disableVfx || disableSounds))
        {
            return;
        }

        List<KeyValuePair<ObjectKind, List<FileReplacementData>>>? filteredReplacements = null;
        foreach (var (objectKind, replacements) in deltaState.FileReplacements)
        {
            var filtered = FilterFileReplacementsIfNeeded(replacements, disableAnimations, disableVfx, disableSounds);
            if (filtered is null)
            {
                continue;
            }

            filteredReplacements ??= [];
            filteredReplacements.Add(new KeyValuePair<ObjectKind, List<FileReplacementData>>(objectKind, filtered));
        }

        if (filteredReplacements is null)
        {
            return;
        }

        foreach (var (objectKind, filtered) in filteredReplacements)
        {
            deltaState.FileReplacements[objectKind] = filtered;
        }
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

    private static List<FileReplacementData>? FilterFileReplacementsIfNeeded(
        IReadOnlyList<FileReplacementData> replacements,
        bool disableAnimations,
        bool disableVfx,
        bool disableSounds)
    {
        List<FileReplacementData>? filtered = null;
        for (var i = 0; i < replacements.Count; i++)
        {
            var replacement = replacements[i];
            var shouldFilter = false;
            foreach (var path in replacement.GamePaths)
            {
                if (!ShouldFilterPath(path, disableAnimations, disableVfx, disableSounds))
                {
                    continue;
                }

                shouldFilter = true;
                break;
            }

            if (!shouldFilter)
            {
                filtered?.Add(replacement);
                continue;
            }

            if (filtered is not null)
            {
                continue;
            }

            filtered = new List<FileReplacementData>(replacements.Count - 1);
            for (var existingIndex = 0; existingIndex < i; existingIndex++)
            {
                filtered.Add(replacements[existingIndex]);
            }
        }

        return filtered;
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
        await ApplyPlayerCustomizationBatchAsync(
            handler,
            changes.ObjectKind,
            changes.Changes,
            realization,
            applicationId,
            token,
            penumbraAssignedObjectIndex).ConfigureAwait(false);

        return true;
    }

    private async Task ApplyPlayerCustomizationBatchAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PairApplyObjectChanges customizationChanges,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        foreach (var change in customizationChanges.EnumerateCustomizationChangesInOrder())
        {
            if (!_customizationLaneOperations.TryGetValue(change, out var customizationLaneOperation))
            {
                Logger.LogTrace("[{applicationId}] No lane operation mapped for {change} on {handler}", applicationId, change, GetLogIdentifier());
                continue;
            }

            await customizationLaneOperation(
                handler,
                objectKind,
                realization,
                applicationId,
                token,
                penumbraAssignedObjectIndex).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }

    private async Task ApplyCustomizationLaneCustomizeAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        realization.TryGetObjectValue(PairChangeType.CustomizePlus, objectKind, out var customizePlusData);

        _ = _playerCustomizeId.TryGet(out var customizeId);

        var nextCustomizeId = await PairVisualApplyHelper
            .ApplyCustomizeOrRevertAsync(_ipcManager, handler.Address, customizePlusData, customizeId)
            .ConfigureAwait(false);
        if (nextCustomizeId.HasValue)
        {
            _playerCustomizeId.Set(nextCustomizeId.Value);
        }
        else
        {
            _playerCustomizeId.Clear();
        }
    }

    private async Task ApplyCustomizationLaneHeelsAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        await _ipcManager.Heels.SetOffsetForPlayerAsync(handler.Address, realization.GetSharedValue(PairChangeType.Heels)).ConfigureAwait(false);
    }

    private async Task ApplyCustomizationLaneHonorificAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        await _ipcManager.Honorific.SetTitleAsync(handler.Address, realization.GetSharedValue(PairChangeType.Honorific)).ConfigureAwait(false);
    }

    private async Task ApplyCustomizationLaneGlamourerAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        realization.TryGetObjectValue(PairChangeType.Glamourer, objectKind, out var glamourerData);
        await PairVisualApplyHelper
            .ApplyGlamourerOrRevertDirectAsync(Logger, _ipcManager, handler, glamourerData, applicationId, token, penumbraAssignedObjectIndex)
            .ConfigureAwait(false);
    }

    private async Task ApplyCustomizationLaneManipulationAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        token.ThrowIfCancellationRequested();

        var penumbraCollection = EnsurePenumbraCollection();
        if (penumbraCollection == Guid.Empty)
        {
            Logger.LogTrace("[{applicationId}] Skipping manipulation apply for {handler}: temp collection unavailable",
                applicationId,
                GetLogIdentifier());
            return;
        }

        var manipulationData = realization.GetSharedValue(PairChangeType.Manipulation);
        var updateManipulationData = !IsManipulationAlreadyApplied(penumbraCollection, manipulationData);
        if (!updateManipulationData)
        {
            Logger.LogTrace("[{applicationId}] Skipping manipulation data rewrite for {handler}: data already applied to current temp collection",
                applicationId,
                GetLogIdentifier());
        }

        int? objectIndex = penumbraAssignedObjectIndex;
        if (!objectIndex.HasValue)
        {
            objectIndex = await _dalamudUtil
                .RunOnFrameworkThread<int?>(() => handler.GetGameObject() is { } gameObject ? gameObject.ObjectIndex : null)
                .ConfigureAwait(false);
            if (!objectIndex.HasValue)
            {
                Logger.LogTrace("[{applicationId}] Skipping manipulation apply for {handler}: game object unavailable",
                    applicationId,
                    handler);
                return;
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
                    ModPaths: null,
                    UpdateModPaths: false,
                    ManipulationData: manipulationData,
                    UpdateManipulationData: updateManipulationData)).ConfigureAwait(false);
        }

        if (!applied)
        {
            return;
        }

        if (updateManipulationData)
        {
            StoreAppliedManipulation(penumbraCollection, manipulationData);
        }
    }

    private async Task ApplyCustomizationLaneMoodlesAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        var address = handler.Address;
        var moodlesData = realization.GetSharedValue(PairChangeType.Moodles);
        if (!await TryApplyMoodlesAsync(address, moodlesData).ConfigureAwait(false))
        {
            Logger.LogTrace("[{applicationId}] Skipping Moodles apply for {handler}: target unavailable or failed to capture baseline snapshot", applicationId, handler);
            return;
        }
    }

    private async Task ApplyCustomizationLanePetNamesAsync(
        GameObjectHandler handler,
        ObjectKind objectKind,
        PlayerRealizationRequest realization,
        Guid applicationId,
        CancellationToken token,
        int? penumbraAssignedObjectIndex)
    {
        await _ipcManager.PetNames.SetPlayerData(handler.Address, realization.GetSharedValue(PairChangeType.PetNames)).ConfigureAwait(false);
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

    private async Task<bool> TryApplyMoodlesAsync(nint address, string moodlesData)
    {
        if (!await CaptureMoodlesSnapshotAsync(address).ConfigureAwait(false))
        {
            return false;
        }

        if (!_ipcManager.Moodles.APIAvailable)
        {
            return false;
        }

        await _ipcManager.Moodles.SetStatusAsync(address, moodlesData).ConfigureAwait(false);
        var appliedSnapshot = await _ipcManager.Moodles.GetStatusAsync(address).ConfigureAwait(false);
        lock (_moodlesSnapshotGate)
        {
            _moodlesLastAppliedSnapshot = appliedSnapshot ?? moodlesData;
        }

        return true;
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

    private async Task<bool> RevertCustomizationDataAsync(ObjectKind objectKind, string? name, Guid applicationId, CancellationToken cancelToken)
    {
        switch (objectKind)
        {
            case ObjectKind.Player:
                _ = _playerCustomizeId.TryGet(out var customizeId);
                return !string.IsNullOrEmpty(name)
                    ? await RevertPlayerCustomizationAsync(name, customizeId, applicationId, cancelToken).ConfigureAwait(false)
                    : await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);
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
        string name,
        Guid? customizeId,
        Guid applicationId,
        CancellationToken cancelToken)
    {
        var reverted = false;
        var address = GetValidatedActorAddress();
        if (address == nint.Zero)
        {
            Logger.LogTrace("[{applicationId}] skipping player revert for {handler} because the actor is no longer alive", applicationId, GetLogIdentifier());
            return await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);
        }

        using GameObjectHandler tempHandler = await _gameObjectHandlerFactory.Create(ObjectKind.Player, () => address, isPlayerRelated: false).ConfigureAwait(false);
        if (!TryValidatePlayerRevertTarget(tempHandler, name, applicationId, "before Glamourer revert"))
            return await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);

        await PairVisualApplyHelper
            .ApplyGlamourerOrRevertAsync(Logger, _ipcManager, tempHandler, null, applicationId, cancelToken)
            .ConfigureAwait(false);
        reverted = true;
        if (!TryValidatePlayerRevertTarget(tempHandler, name, applicationId, "after Glamourer revert"))
        {
            var customizeReverted = await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);
            return reverted || customizeReverted;
        }

        await _ipcManager.Heels.RestoreOffsetForPlayerAsync(address).ConfigureAwait(false);
        reverted = true;
        if (!TryValidatePlayerRevertTarget(tempHandler, name, applicationId, "after Heels revert"))
        {
            var customizeReverted = await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);
            return reverted || customizeReverted;
        }

        reverted |= await RevertPlayerCustomizeByIdAsync(customizeId).ConfigureAwait(false);
        if (!TryValidatePlayerRevertTarget(tempHandler, name, applicationId, "after C+ revert"))
            return reverted;

        await _ipcManager.Honorific.ClearTitleAsync(address).ConfigureAwait(false);
        await RevertMoodlesAsync(address).ConfigureAwait(false);
        await _ipcManager.PetNames.ClearPlayerData(address).ConfigureAwait(false);
        return true;
    }

    private async Task<bool> RevertPlayerCustomizeByIdAsync(Guid? customizeId)
    {
        if (!customizeId.HasValue)
            return false;

        await _ipcManager.CustomizePlus.RevertByIdAsync(customizeId.Value).ConfigureAwait(false);
        _playerCustomizeId.ClearIfEquals(customizeId.Value);
        return true;
    }

    private bool TryValidatePlayerRevertTarget(GameObjectHandler handler, string expectedName, Guid applicationId, string step)
    {
        handler.Refresh();
        if (handler.Address == nint.Zero)
        {
            Logger.LogTrace("[{applicationId}] Stopping player revert for {handler} at {step} because the actor disappeared", applicationId, GetLogIdentifier(), step);
            return false;
        }

        if (!string.Equals(handler.Name, expectedName, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Player name not equal to requested name");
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
            CancelRetirementRevert();
        }

        _soundActivityMonitor.Unregister(this);
        base.Dispose(disposing);
        _cleanupService.RunCleanup();

        if (_penumbraCollection == Guid.Empty)
        {
            (_animationPolicy as IDisposable)?.Dispose();
        }

        _ownedObjectSyncCoordinator.Dispose();

        if (disposing)
        {
            _disposeCancellationTokenSource.Dispose();
        }
    }

    private bool IsHandlerDisposing()
        => Volatile.Read(ref _disposing) != 0;

    private bool IsPluginUnloadActive()
        => FrameworkUnloadUtility.IsPluginUnloadActive(_framework);

    private bool IsGameFrameworkDestroying()
        => FrameworkUnloadUtility.IsGameFrameworkDestroying();

    private bool IsExpectedOperationCancellation(CancellationToken token)
        => token.IsCancellationRequested || IsHandlerDisposing() || IsPluginUnloadActive() || IsGameFrameworkDestroying();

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

    private void CancelRetirementRevert()
    {
        var revertCts = _retirementRevertCancellationTokenSource;
        _retirementRevertCancellationTokenSource = null;

        try
        {
            revertCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // already disposed by the revert task
        }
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
        ResetPenumbraCollection(releaseFromPenumbra: false, awaitIpc: false);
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
        _charaHandler = _gameObjectHandlerFactory.Create(ObjectKind.Player, GetValidatedActorAddress, isPlayerRelated: false).GetAwaiter().GetResult();
        var resolvedName = !string.IsNullOrWhiteSpace(_charaHandler.Name) ? _charaHandler.Name : name;
        UpdateResolvedPlayerName(resolvedName);
        UpdateLastKnownActor(_charaHandler.Address, resolvedName);

        var user = GetPrimaryUserData();
        if (!string.IsNullOrEmpty(user.UID))
        {
            _serverConfigManager.AutoPopulateNoteForUid(user.UID, name);
        }
    }

    private async Task ReapplyHonorificAsync(string honorificData)
    {
        await _ipcManager.Honorific.SetTitleAsync(PlayerCharacter, honorificData).ConfigureAwait(false);
    }

    private async Task ReapplyMoodlesAsync(string moodlesData)
    {
        await TryApplyMoodlesAsync(PlayerCharacter, moodlesData).ConfigureAwait(false);
    }

    private async Task ReapplyPetNamesAsync(string petNamesData)
    {
        await _ipcManager.PetNames.SetPlayerData(PlayerCharacter, petNamesData).ConfigureAwait(false);
    }

    private bool TryGetLatestDesiredSharedValue(PairChangeType type, out string data)
    {
        if (_playerDesiredState.TryGetSharedValue(type, out data))
        {
            return true;
        }

        var inboundUpdate = BuildLastReceivedInboundUpdate(_lastInboundUpdateType, PairApplyIntent.None, _lastInboundDeltaHints);
        if (inboundUpdate is null)
        {
            data = string.Empty;
            return false;
        }

        data = inboundUpdate.Value.GetSharedValue(type);
        return !string.IsNullOrEmpty(data);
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

    internal void RouteHonorificReady()
    {
        if (!TryGetLatestDesiredSharedValue(PairChangeType.Honorific, out var honorificData))
        {
            return;
        }

        _ = ReapplyHonorificAsync(honorificData);
    }

    internal void RouteMoodlesReady()
    {
        if (!TryGetLatestDesiredSharedValue(PairChangeType.Moodles, out var moodlesData))
        {
            return;
        }

        _ = ReapplyMoodlesAsync(moodlesData);
    }

    internal void RoutePetNamesReady()
    {
        if (!TryGetLatestDesiredSharedValue(PairChangeType.PetNames, out var petNamesData))
        {
            return;
        }

        _ = ReapplyPetNamesAsync(petNamesData);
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

    private bool ShouldRecomputePerformanceMetrics(bool forceRecompute = false)
        => _applyState.ShouldRecomputePerformanceMetrics(forceRecompute);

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
    {
        _applyQueue.LoadCachedCharacterData(data);
    }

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
            SanitizeDeltaState(deltaState);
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
    {
        _applyQueue.ApplyLastReceivedData(_lastInboundUpdateType, PairApplyIntent.FromForcedReplay(forced), _lastInboundDeltaHints);
    }

    public void PrepareForDetachedDisposal()
    {
        var startImmediateRevert = IsVisible && _charaHandler is { Address: not 0 };
        ScheduledForDeletion = true;
        if (startImmediateRevert)
        {
            StartRetirementRevert();
        }

        HandleVisibilityLossCore("runtime retired", invalidateHandler: !startImmediateRevert);
        DisableSync("runtime retired");
    }

    public void CancelDetachedDisposal()
    {
        ScheduledForDeletion = false;
        CancelRetirementRevert();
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
        Dictionary<(string GamePath, string? Hash), string> ModdedPaths,
        IReadOnlyCollection<string> DownloadedTextureHashes,
        IReadOnlyCollection<string> DownloadedModelHashes);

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
        IAsyncDisposable? concurrencyLease = null;
        var applyTaskDispatched = false;
        Task? dispatchedApplicationTask = null;
        try
        {
            concurrencyLease = await _pairProcessingLimiter.AcquireAsync(operationToken).ConfigureAwait(false);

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

            if (_applyReplayScheduler.HasPendingReplay)
            {
                RestoreApplyIntent(consumedForceApplyMods);
                _applyMetricsTracker.RecordDrop(lane, "superseded before live apply", applicationBase);
                return;
            }

            var moddedPaths = downloadStageResult.ModdedPaths;
            var dispatchToken = operationToken;

            if (operationToken.IsCancellationRequested)
            {
                operationToken.ThrowIfCancellationRequested();
            }

            var handlerForApply = _charaHandler;
            if (handlerForApply is null || handlerForApply.Address == nint.Zero)
            {
                CacheApplyState(consumedForceApplyMods, "Handler not available for application", "HandlerUnavailable");
                _applyMetricsTracker.RecordDrop(lane, "handler unavailable", applicationBase);
                return;
            }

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

                CancelApplicationOperation();
                _applicationCancellationTokenSource = CreateOperationLinkedTokenSource(dispatchToken);
                var token = _applicationCancellationTokenSource.Token;
                var applyStageContext = applyContext with { Token = token };

                var executionContext = new ApplyExecutionContext(
                    applyStageContext,
                    handlerForApply,
                    moddedPaths,
                    downloadStageResult.DownloadedTextureHashes,
                    downloadStageResult.DownloadedModelHashes);
                _applicationTask = Task.Run(() => ApplyCharacterDataAsync(executionContext));
                dispatchedApplicationTask = _applicationTask;
                applyTaskDispatched = true;
                QueuePapMetadataPrewarm(moddedPaths, token);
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
            if (concurrencyLease is not null)
            {
                await concurrencyLease.DisposeAsync().ConfigureAwait(false);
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
        Dictionary<string, string> papPathsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var ((gamePath, hash), resolvedPath) in moddedPaths)
        {
            if (string.IsNullOrWhiteSpace(hash)
                || string.IsNullOrWhiteSpace(resolvedPath)
                || !AssetPathClassifier.IsPapPath(gamePath)
                || !File.Exists(resolvedPath))
            {
                continue;
            }

            papPathsByHash.TryAdd(hash, resolvedPath);
        }

        if (papPathsByHash.Count == 0)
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

    private void ScheduleOptimizationCompletionReapply(Guid applicationBase, CharacterData charaData, IReadOnlyCollection<string> textureHashes, IReadOnlyCollection<string> modelHashes, CancellationToken cancellationToken)
    {
        var config = _playerPerformanceConfigService.Current;

        var textureOptimizationEnabled = PairOptimizationService.IsTextureOptimizationEnabled(config)
            && !config.OptimizeTexturesBeforeApply; // skip reapply if we optimize before apply
        var modelOptimizationEnabled = config.EnableModelDecimation;

        if (!textureOptimizationEnabled && !modelOptimizationEnabled)
        {
            return;
        }

        var safeTextureHashes = textureOptimizationEnabled
            ? textureHashes.Where(static hash => !string.IsNullOrWhiteSpace(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var safeModelHashes = modelOptimizationEnabled
            ? modelHashes.Where(static hash => !string.IsNullOrWhiteSpace(hash)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (safeTextureHashes.Count == 0 && safeModelHashes.Count == 0)
        {
            return;
        }

        CollectOptimizationHashesFromCharacterData(charaData, safeTextureHashes, safeModelHashes, collectTextureHashes: textureOptimizationEnabled);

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

        if (token.IsCancellationRequested || !IsVisible || IsPauseBlockingRuntimeWork() || !CanApplyNow())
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
        ApplyLastReceivedData(forced: true);
    }

    private static void CollectOptimizationHashesFromCharacterData(
        CharacterData charaData,
        HashSet<string> textureHashes,
        HashSet<string> modelHashes,
        bool collectTextureHashes)
    {
        foreach (var replacements in charaData.FileReplacements.Values)
        {
            foreach (var replacement in replacements)
            {
                if (string.IsNullOrWhiteSpace(replacement.Hash))
                {
                    continue;
                }

                var hasTexturePath = false;
                var hasModelPath = false;
                foreach (var gamePath in replacement.GamePaths)
                {
                    if (!hasTexturePath && AssetPathClassifier.IsTexturePath(gamePath))
                    {
                        hasTexturePath = true;
                    }

                    if (!hasModelPath && AssetPathClassifier.IsModelPath(gamePath))
                    {
                        hasModelPath = true;
                    }

                    if (hasTexturePath && hasModelPath)
                    {
                        break;
                    }
                }

                if (hasTexturePath && collectTextureHashes)
                {
                    textureHashes.Add(replacement.Hash);
                }

                if (hasModelPath)
                {
                    modelHashes.Add(replacement.Hash);
                }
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
        var downloadedTextureHashes = executionContext.DownloadedTextureHashes;
        var downloadedModelHashes = executionContext.DownloadedModelHashes;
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

            deferCommitUntilAfterRedraw = redrawQueueResult.QueuedModFileRedraw;
            _pairRedrawManager.CaptureHardRedrawBaselineIfQueued(handlerForApply);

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
                        forceRecomputeMetrics: changeSet.RequiresModdedPathUpdate)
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
                    using (_applyMetricsTracker.BeginStage(lane, applicationBase, PairApplyMetricStage.Redraw))
                    {
                        await _pairRedrawManager.CompletePlayerScopeAsync(
                            handlerForApply,
                            _ownedObjectSyncCoordinator,
                            applicationBase,
                            applyCompletedSuccessfully: true,
                            CancellationToken.None).ConfigureAwait(false);
                    }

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
                                forceRecomputeMetrics: changeSet.RequiresModdedPathUpdate)
                                .ConfigureAwait(false);
                        }
                    }

                    if (committedData is not null && (downloadedTextureHashes.Count > 0 || downloadedModelHashes.Count > 0))
                    {
                        ScheduleOptimizationCompletionReapply(
                            applicationBase,
                            committedData,
                            downloadedTextureHashes,
                            downloadedModelHashes,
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
            penumbraCollection = EnsurePenumbraCollection();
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

    private void HandleVisibilityLossCore(string? cancellationReason = null, bool invalidateHandler = true)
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
        _ownedObjectSyncCoordinator.Reset();
    }

    private void StartRetirementRevert()
    {
        if (_charaHandler is not { Address: not 0 } || IsPluginUnloadActive() || IsGameFrameworkDestroying())
        {
            return;
        }

        CancelRetirementRevert();
        var revertCts = CreateOperationLinkedTokenSource();
        _retirementRevertCancellationTokenSource = revertCts;
        var applicationId = Guid.NewGuid();

        _ = Task.Run(async () =>
        {
            try
            {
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
                if (ReferenceEquals(_retirementRevertCancellationTokenSource, revertCts))
                {
                    _retirementRevertCancellationTokenSource = null;
                }

                revertCts.Dispose();
            }
        });
    }

    private async Task PauseInternalAsync()
    {
        try
        {
            Logger.LogTrace("Pausing handler {handler}", GetLogIdentifier());
            DisableSync("pause");
            _wasRevertedOnPause = false;

            if (_charaHandler is null || _charaHandler.Address == nint.Zero)
            {
                if (IsPaused())
                {
                    TransitionLifecycleState(PairLifecycleState.Unrendered, "pause without rendered handler");
                }
                return;
            }

            var applicationId = Guid.NewGuid();
            CancelApplicationOperation();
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
                if (handler.Address == nint.Zero)
                {
                    return null;
                }

                if (handler.GetGameObject() is not Dalamud.Game.ClientState.Objects.Types.ICharacter character)
                {
                    return null;
                }

                var characterName = character.Name.TextValue;
                if (string.IsNullOrEmpty(characterName))
                {
                    characterName = character.Name.ToString();
                }

                return string.IsNullOrEmpty(characterName)
                    ? null
                    : new RevertActorSnapshot(character.ObjectIndex, characterName);
            }).ConfigureAwait(false);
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
                var penumbraCollection = EnsurePenumbraCollection();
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
                            UpdateModPaths: true,
                            ManipulationData: string.Empty,
                            UpdateManipulationData: true)).ConfigureAwait(false);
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
                reverted |= await RevertCustomizationDataAsync(kind, actorSnapshot.Value.Name, applicationId, cancelToken).ConfigureAwait(false);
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
            }).ConfigureAwait(false);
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
