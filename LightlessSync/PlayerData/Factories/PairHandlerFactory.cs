using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Factories;

public sealed class PairHandlerFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly LightlessMediator _mediator;
    private readonly GameObjectHandlerFactory _gameObjectHandlerFactory;
    private readonly IpcManager _ipcManager;
    private readonly FileDownloadManager _downloadManager;
    private readonly PluginWarningNotificationService _pluginWarningNotificationManager;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly ActorObjectService _actorObjectService;
    private readonly ActorDrawReadinessService _actorDrawReadiness;
    private readonly IFramework _framework;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly FileCacheManager _fileCacheManager;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly PlayerPerformanceService _playerPerformanceService;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly ServerConfigurationManager _serverConfigManager;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly TextureDerivedCacheService _textureDerivedCacheService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly PairAssetResolutionScheduler _assetResolutionScheduler;
    private readonly PairAssetOptimizationScheduler _assetOptimizationScheduler;
    private readonly PairPerformanceMetricsCache _pairPerformanceMetricsCache;
    private readonly PenumbraTempCollectionJanitor _tempCollectionJanitor;
    private readonly PapAnimationService _papAnimationService;
    private readonly LightlessConfigService _configService;
    private readonly BlacklistService _blacklistService;
    private readonly SoundActivityMonitor _soundActivityMonitor;
    private readonly PairInboundFilterPolicy _inboundFilterPolicy;
    private readonly PairRedrawEventTracker _redrawEventTracker;
    internal PairHandlerFactory(
        ILoggerFactory loggerFactory,
        LightlessMediator mediator,
        GameObjectHandlerFactory gameObjectHandlerFactory,
        IpcManager ipcManager,
        FileDownloadManager downloadManager,
        PluginWarningNotificationService pluginWarningNotificationManager,
        DalamudUtilService dalamudUtilService,
        ActorObjectService actorObjectService,
        ActorDrawReadinessService actorDrawReadiness,
        IFramework framework,
        IHostApplicationLifetime lifetime,
        FileCacheManager fileCacheManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PlayerPerformanceService playerPerformanceService,
        PairProcessingLimiter pairProcessingLimiter,
        ServerConfigurationManager serverConfigManager,
        TextureDownscaleService textureDownscaleService,
        TextureDerivedCacheService textureDerivedCacheService,
        ModelDecimationService modelDecimationService,
        PairAssetResolutionScheduler assetResolutionScheduler,
        PairAssetOptimizationScheduler assetOptimizationScheduler,
        PairPerformanceMetricsCache pairPerformanceMetricsCache,
        PenumbraTempCollectionJanitor tempCollectionJanitor,
        PapAnimationService papAnimationService,
        LightlessConfigService configService,
        BlacklistService blacklistService,
        SoundActivityMonitor soundActivityMonitor,
        PairInboundFilterPolicy inboundFilterPolicy,
        PairRedrawEventTracker redrawEventTracker)
    {
        _loggerFactory = loggerFactory;
        _mediator = mediator;
        _gameObjectHandlerFactory = gameObjectHandlerFactory;
        _ipcManager = ipcManager;
        _downloadManager = downloadManager;
        _pluginWarningNotificationManager = pluginWarningNotificationManager;
        _dalamudUtilService = dalamudUtilService;
        _actorObjectService = actorObjectService;
        _actorDrawReadiness = actorDrawReadiness;
        _framework = framework;
        _lifetime = lifetime;
        _fileCacheManager = fileCacheManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _playerPerformanceService = playerPerformanceService;
        _pairProcessingLimiter = pairProcessingLimiter;
        _serverConfigManager = serverConfigManager;
        _textureDownscaleService = textureDownscaleService;
        _textureDerivedCacheService = textureDerivedCacheService;
        _modelDecimationService = modelDecimationService;
        _assetResolutionScheduler = assetResolutionScheduler;
        _assetOptimizationScheduler = assetOptimizationScheduler;
        _pairPerformanceMetricsCache = pairPerformanceMetricsCache;
        _tempCollectionJanitor = tempCollectionJanitor;
        _papAnimationService = papAnimationService;
        _configService = configService;
        _blacklistService = blacklistService;
        _soundActivityMonitor = soundActivityMonitor;
        _inboundFilterPolicy = inboundFilterPolicy;
        _redrawEventTracker = redrawEventTracker;
    }

    public IPairHandler Create(Pair pair)
    {
        ArgumentNullException.ThrowIfNull(pair);

        if (string.IsNullOrWhiteSpace(pair.Ident))
        {
            throw new InvalidOperationException($"Cannot create handler for pair {pair.UserData.UID}: ident is missing.");
        }

        return new PairHandler(
            _loggerFactory.CreateLogger<PairHandler>(),
            _mediator,
            pair,
            _gameObjectHandlerFactory,
            _ipcManager,
            _downloadManager,
            _pluginWarningNotificationManager,
            _dalamudUtilService,
            _framework,
            _actorObjectService,
            _actorDrawReadiness,
            _lifetime,
            _fileCacheManager,
            _playerPerformanceConfigService,
            _playerPerformanceService,
            _pairProcessingLimiter,
            _serverConfigManager,
            _textureDownscaleService,
            _textureDerivedCacheService,
            _modelDecimationService,
            _assetResolutionScheduler,
            _assetOptimizationScheduler,
            _pairPerformanceMetricsCache,
            _tempCollectionJanitor,
            _papAnimationService,
            _configService,
            _blacklistService,
            _soundActivityMonitor,
            _inboundFilterPolicy,
            _redrawEventTracker);
    }
}
