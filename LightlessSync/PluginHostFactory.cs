using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.Interop;
using LightlessSync.Interop.Ipc;
using LightlessSync.Interop.Ipc.Penumbra;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.Chat;
using LightlessSync.Services.Events;
using LightlessSync.Services.GpuProcessing;
using LightlessSync.Services.Images;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.RuntimeCompatibility;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TemporarySync;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.UI.CommunityBoard;
using LightlessSync.UI.Components;
using LightlessSync.UI.Components.Popup;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Optimization.Rows;
using LightlessSync.UI.PairList;
using LightlessSync.UI.Services;
using LightlessSync.UI.Tags;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NReco.Logging.File;
using System.Net; 
using System.Net.Http.Headers;
using System.Reflection;

namespace LightlessSync;

internal static class PluginHostFactory
{
    public static IHost Build(string traceDirectory, PluginHostDependencies dependencies, Action<LightlessPlugin> trackLightlessPlugin)
    {
        return new HostBuilder()
            .UseContentRoot(dependencies.PluginInterface.ConfigDirectory.FullName)
            .ConfigureLogging(logging => ConfigureLogging(logging, traceDirectory, dependencies))
            .ConfigureServices(services => ConfigureServices(services, dependencies, trackLightlessPlugin))
            .Build();
    }

    private static void ConfigureLogging(ILoggingBuilder logging, string traceDirectory, PluginHostDependencies dependencies)
    {
        logging.ClearProviders();
        logging.AddDalamudLogging(dependencies.PluginLog, dependencies.GameData.HasModifiedGameDataFiles);
        logging.AddFile(Path.Combine(traceDirectory, $"lightless-trace-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log"), options =>
        {
            options.Append = true;
            options.RollingFilesConvention = FileLoggerOptions.FileRollingConvention.Ascending;
            options.MinLevel = LogLevel.Trace;
            options.FileSizeLimitBytes = 50 * 1024 * 1024;
        });
        logging.SetMinimumLevel(LogLevel.Trace);
    }

    private static void ConfigureServices(IServiceCollection services, PluginHostDependencies dependencies, Action<LightlessPlugin> trackLightlessPlugin)
    {
        var pluginInterface     = dependencies.PluginInterface;
        var commandManager      = dependencies.CommandManager;
        var gameData            = dependencies.GameData;
        var framework           = dependencies.Framework;
        var objectTable         = dependencies.ObjectTable;
        var clientState         = dependencies.ClientState;
        var condition           = dependencies.Condition;
        var chatGui             = dependencies.ChatGui;
        var gameGui             = dependencies.GameGui;
        var dtrBar              = dependencies.DtrBar;
        var targetManager       = dependencies.TargetManager;
        var notificationManager = dependencies.NotificationManager;
        var textureProvider     = dependencies.TextureProvider;
        var contextMenu         = dependencies.ContextMenu;
        var gameInteropProvider = dependencies.GameInteropProvider;
        var gameConfig          = dependencies.GameConfig;
        var sigScanner          = dependencies.SigScanner;
        var addonLifecycle      = dependencies.AddonLifecycle;
        var playerState         = dependencies.PlayerState;

        var configDir = pluginInterface.ConfigDirectory.FullName;

        // Core infrastructure
        services.AddSingleton(new WindowSystem("LightlessSync"));
        services.AddSingleton<FileDialogManager>();
        services.AddSingleton(new Dalamud.Localization("LightlessSync.Localization.", string.Empty, useEmbedded: true));
        services.AddSingleton(framework);
        services.AddSingleton(gameData);
        services.AddSingleton(clientState);
        services.AddSingleton(gameGui);
        services.AddSingleton(gameInteropProvider);
        services.AddSingleton(addonLifecycle);
        services.AddSingleton(contextMenu);
        services.AddSingleton(sigScanner);
        services.AddSingleton(pluginInterface);
        services.AddSingleton<IUiBuilder>(pluginInterface.UiBuilder);
        services.AddSingleton(textureProvider);

        // Core singletons
        services.AddSingleton<LightlessMediator>();
        services.AddSingleton<FileCacheMutationService>();
        services.AddSingleton<FileCacheHashService>();
        services.AddSingleton<FileCacheManager>();
        services.AddSingleton<CacheSizeTracker>();
        services.AddSingleton<ServerConfigurationManager>();
        services.AddSingleton<Services.OAuth.OAuth2TokenInspector>();
        services.AddSingleton<Services.OAuth.OAuth2CapabilityProbe>();
        services.AddSingleton<Services.OAuth.OAuth2SignInCoordinator>();
        services.AddSingleton<Services.OAuth.OAuth2UidDirectory>();
        services.AddSingleton<Services.OAuth.OAuth2StateService>();
        services.AddTransient<OAuth2StatusPanel>();
        services.AddSingleton<ProfileTagService>();
        services.AddSingleton<ApiController>();
        services.AddSingleton<PerformanceCollectorService>();
        services.AddSingleton<NameplateUpdateHookService>();
        services.AddSingleton<CacheMonitor>();
        services.AddSingleton<HubFactory>();
        services.AddSingleton<FileUploadManager>();
        services.AddSingleton<FileTransferOrchestrator>();
        services.AddSingleton(sp =>
        {
            var plugin = ActivatorUtilities.CreateInstance<LightlessPlugin>(sp);
            trackLightlessPlugin(plugin);
            return plugin;
        });
        services.AddSingleton<TitleScreenUi>(sp =>
        {
            var ui = new TitleScreenUi(
                sp.GetRequiredService<LightlessConfigService>(),
                sp.GetRequiredService<IClientState>());
            return ui;
        });
        services.AddSingleton<ImageAssetService>();
        services.AddSingleton<LightlessProfileManager>();
        services.AddSingleton<LightlessSync.Services.CommunityBoard.CommunityBoardManager>();
        services.AddSingleton<OptimizationQueueThresholdService>();
        services.AddSingleton<AssetReadinessService>();
        services.AddSingleton<TextureProcessingQueue>();
        services.AddSingleton<ModelProcessingQueue>();
        services.AddSingleton<GpuProcessingService>();
        services.AddSingleton<TextureCompressionService>();
        services.AddSingleton<Xubc7TextureDecodePipeline>();
        services.AddSingleton<TextureDerivedCacheService>();
        services.AddSingleton<TextureDownscaleService>();
        services.AddSingleton<TextureDownloadOptimizationService>();
        services.AddSingleton<MdlDecimationPipeline>();
        services.AddSingleton<ModelDecimationService>();
        services.AddSingleton<PairAssetOptimizationScheduler>();
        services.AddSingleton<PairOptimizationService>();
        services.AddSingleton<LocalCharacterDataSnapshotTracker>();
        services.AddSingleton<ILocalCharacterDataSnapshotProvider>(sp => sp.GetRequiredService<LocalCharacterDataSnapshotTracker>());
        services.AddSingleton<GameObjectHandlerFactory>();
        services.AddSingleton<FileDownloadDeduplicator>();
        services.AddSingleton<ShardHealthTracker>();
        services.AddSingleton<DownloadSessionStats>();
        services.AddSingleton<FileDownloadManager>();
        services.AddSingleton<PairProcessingLimiter>();
        services.AddSingleton<PapRebuildTempCleanupService>();
        services.AddSingleton<XivDataAnalyzer>();
        services.AddSingleton<CharacterAnalyzer>();
        services.AddSingleton<TokenProvider>();
        services.AddSingleton<PluginWarningNotificationService>();
        services.AddSingleton<ICompactorContext, PluginCompactorContext>();
        services.AddSingleton<ICompactionExecutor, ExternalCompactionExecutor>();
        services.AddSingleton<FileCompactor>();
        services.AddSingleton<BtrfsCompressionManager>();
        services.AddSingleton<TagHandler>();
        services.AddSingleton<PairRequestService>();
        services.AddSingleton<ZoneChatService>();
        services.AddSingleton<ChatEmoteService>();
        services.AddSingleton<IdDisplayHandler>();
        services.AddSingleton<PlayerHeightCalculationService>();
        services.AddSingleton<PlayerHeightThresholdService>();
        services.AddSingleton<PlayerPerformanceService>();
        services.AddSingleton<PenumbraTempCollectionJanitor>();
        services.AddSingleton<LocationShareService>();
        services.AddSingleton<IClientPartyRosterReader, ClientStructsPartyRosterReader>();
        services.AddSingleton<ITemporarySyncSource, PartyTemporarySyncSource>();
        services.AddSingleton<ITemporarySyncTransport, TemporarySyncTransport>();
        services.AddSingleton<ITemporarySyncPairSink, TemporarySyncPairSink>();
        services.AddSingleton<TemporarySyncCoordinator>();

        services.AddSingleton(sp => new TextureMaterialLookupService(
            sp.GetRequiredService<ILogger<TextureMaterialLookupService>>(),
            gameData));
        services.AddSingleton<TextureMetadataHelper>();

        services.AddSingleton(sp => new Lazy<ApiController>(() => sp.GetRequiredService<ApiController>()));
        services.AddSingleton<PairRuntimeDisposalService>();

        services.AddSingleton(sp => new PairFactory(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<PairHandlerFactory>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairRuntimeDisposalService>(),
            sp.GetRequiredService<RuntimeCompatibilityService>(),
            sp.GetRequiredService<ServerConfigurationManager>()));

        services.AddSingleton(sp => new TransientResourceManager(
            sp.GetRequiredService<ILogger<TransientResourceManager>>(),
            sp.GetRequiredService<TransientConfigService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<GameObjectHandlerFactory>()));

        services.AddSingleton(sp => new SoundActivityMonitor(
            sp.GetRequiredService<ILogger<SoundActivityMonitor>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<IFramework>()));

        // Lightless Chara data
        services.AddSingleton<GposeActorService>();
        services.AddSingleton<GposeActorUpdateService>();
        services.AddSingleton<GposeAppearanceService>();
        services.AddSingleton<GposeLobbyMarkerService>();
        services.AddSingleton<GposeLobbyPublisher>();
        services.AddSingleton<GposeLobbyTransport>();
        services.AddSingleton(sp => new CharaDataManager(
            sp.GetRequiredService<ILogger<CharaDataManager>>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<CharaDataFileHandler>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<GposeActorService>(),
            sp.GetRequiredService<ActorDrawReadinessService>(),
            sp.GetRequiredService<CharaDataConfigService>(),
            sp.GetRequiredService<CharaDataNearbyManager>(),
            sp.GetRequiredService<CharaDataCharacterHandler>(),
            sp.GetRequiredService<PairUiService>()));
        services.AddSingleton(sp => new CharaDataFileHandler(
            sp.GetRequiredService<ILogger<CharaDataFileHandler>>(),
            sp.GetRequiredService<FileDownloadManager>(),
            sp.GetRequiredService<FileUploadManager>(),
            sp.GetRequiredService<FileCacheManager>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<GposeActorService>(),
            sp.GetRequiredService<GameObjectHandlerFactory>(),
            sp.GetRequiredService<PlayerDataFactory>(),
            sp.GetRequiredService<NotificationService>()));
        services.AddSingleton<CharaDataCharacterHandler>();
        services.AddSingleton<CharaDataNearbyManager>();
        services.AddSingleton<CharaDataGposeTogetherManager>();

        // Game / VFX / IPC
        services.AddSingleton(sp => new VfxSpawnManager(
            sp.GetRequiredService<ILogger<VfxSpawnManager>>(),
            gameInteropProvider,
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new BlockedCharacterHandler(
            sp.GetRequiredService<ILogger<BlockedCharacterHandler>>()));

        services.AddSingleton(sp => new IpcProvider(
            sp.GetRequiredService<ILogger<IpcProvider>>(),
            pluginInterface,
            sp.GetRequiredService<CharaDataManager>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<RuntimeCompatibilityService>()));

        // Tag (Groups) UIs
        services.AddSingleton<SelectPairForTagUi>();
        services.AddSingleton<RenamePairTagUi>();
        services.AddSingleton<SelectSyncshellForTagUi>();
        services.AddSingleton<RenameSyncshellTagUi>();

        // Eventing / utilities
        services.AddSingleton(sp => new EventAggregator(
            configDir,
            sp.GetRequiredService<ILogger<EventAggregator>>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new DrawObjectTrackingService(
            sp.GetRequiredService<ILogger<DrawObjectTrackingService>>(),
            framework,
            gameInteropProvider,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<LightlessConfigService>()));

        services.AddSingleton(sp => new ActorObjectService(
            sp.GetRequiredService<ILogger<ActorObjectService>>(),
            framework,
            gameInteropProvider,
            clientState,
            condition,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<DrawObjectTrackingService>(),
            sp.GetRequiredService<LightlessConfigService>()));

        services.AddSingleton(sp => new ActorDrawReadinessService(
            framework,
            clientState,
            sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<DrawObjectTrackingService>(),
            sp.GetRequiredService<BlockedCharacterHandler>(),
            sp.GetRequiredService<PerformanceCollectorService>()));

        services.AddSingleton(sp => new DalamudUtilService(
            sp.GetRequiredService<ILogger<DalamudUtilService>>(),
            clientState,
            objectTable,
            framework,
            gameGui,
            condition,
            gameData,
            targetManager,
            gameConfig,
            playerState,
            sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>()));

        // Pairing and Dtr integration
        services.AddSingleton<PairManager>();
        services.AddSingleton<PairRuntimeCompatibilityCoordinator>();
        services.AddSingleton<RuntimeCompatibilityMonitor>();
        services.AddSingleton<PairPauseService>();
        services.AddSingleton<PairPerformanceMetricsCache>();
        services.AddSingleton<PairRedrawEventTracker>();
        services.AddSingleton<PairInboundFilterPolicy>();
        services.AddSingleton<PairUiService>();
        services.AddSingleton(_ => new PluginCompatibilitySource(pluginInterface));
        services.AddSingleton<IRuntimeCompatibilitySource>(sp => sp.GetRequiredService<PluginCompatibilitySource>());
        services.AddSingleton(sp => new IncompatiblePluginService(
            sp.GetRequiredService<ILogger<IncompatiblePluginService>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<Lazy<ApiController>>(),
            sp.GetRequiredService<PluginCompatibilitySource>()));

        services.AddSingleton(sp => new RuntimeCompatibilityService(
            sp.GetRequiredService<ILogger<RuntimeCompatibilityService>>(),
            sp.GetRequiredService<LightlessMediator>()));
        services.AddSingleton<TextureIconService>();
        services.AddSingleton(sp => new PairHandlerFactory(
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<GameObjectHandlerFactory>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<FileDownloadManager>(),
            sp.GetRequiredService<PluginWarningNotificationService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<ActorDrawReadinessService>(),
            framework,
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<FileCacheManager>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>(),
            sp.GetRequiredService<PlayerPerformanceService>(),
            sp.GetRequiredService<PairProcessingLimiter>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<TextureDownscaleService>(),
            sp.GetRequiredService<TextureDerivedCacheService>(),
            sp.GetRequiredService<ModelDecimationService>(),
            sp.GetRequiredService<PairAssetOptimizationScheduler>(),
            sp.GetRequiredService<PairPerformanceMetricsCache>(),
            sp.GetRequiredService<PenumbraTempCollectionJanitor>(),
            sp.GetRequiredService<PapAnimationService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<BlacklistService>(),
            sp.GetRequiredService<SoundActivityMonitor>(),
            sp.GetRequiredService<PairInboundFilterPolicy>(),
            sp.GetRequiredService<PairRedrawEventTracker>()));

        services.AddSingleton(sp => new DtrEntry(
            sp.GetRequiredService<ILogger<DtrEntry>>(),
            dtrBar,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<PairRequestService>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<LightFinderService>(),
            sp.GetRequiredService<LightFinderScannerService>(),
            sp.GetRequiredService<DalamudUtilService>()));

        // Light finder / redraw / context menu
        services.AddSingleton<RedrawManager>();
        services.AddSingleton<LightFinderService>();
        services.AddSingleton<LightFinderSyncshellService>();

        services.AddSingleton(sp => new LightFinderPlateHandler(
            sp.GetRequiredService<ILogger<LightFinderPlateHandler>>(),
            addonLifecycle,
            gameGui,
            clientState,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            pluginInterface));

        services.AddSingleton(sp => new LightFinderNativePlateHandler(
            sp.GetRequiredService<ILogger<LightFinderNativePlateHandler>>(),
            clientState,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<NameplateUpdateHookService>()));

        services.AddSingleton(sp => new LightFinderScannerService(
            sp.GetRequiredService<ILogger<LightFinderScannerService>>(),
            framework,
            sp.GetRequiredService<LightFinderService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<LightFinderPlateHandler>(),
            sp.GetRequiredService<LightFinderNativePlateHandler>(),
            sp.GetRequiredService<ActorObjectService>()));
        services.AddSingleton<LightFinderPlayerService>();

        services.AddSingleton(sp => new ContextMenuService(
            contextMenu,
            pluginInterface,
            sp.GetRequiredService<ILogger<ContextMenuService>>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<PairRequestService>(),
            sp.GetRequiredService<PairUiService>(),
            clientState,
            sp.GetRequiredService<LightFinderScannerService>(),
            sp.GetRequiredService<LightFinderService>(),
            sp.GetRequiredService<LightlessProfileManager>(),
            sp.GetRequiredService<LightlessMediator>(),
            chatGui)
            );

        // IPC callers / manager
        services.AddSingleton(sp => new PenumbraRuntimeFiles(
            sp.GetRequiredService<ILogger<PenumbraRuntimeFiles>>()));
        services.AddSingleton(sp => new PenumbraRuntimePolicy(
            sp.GetRequiredService<ILogger<PenumbraRuntimePolicy>>(),
            sp.GetRequiredService<PairRuntimeCompatibilityCoordinator>(),
            sp.GetRequiredService<PenumbraRuntimeFiles>(),
            framework));
        services.AddSingleton<IRuntimeCompatibilitySource>(sp =>
            sp.GetRequiredService<PenumbraRuntimePolicy>());
        services.AddSingleton(sp => new PenumbraRuntimeMonitor(
            sp.GetRequiredService<ILogger<PenumbraRuntimeMonitor>>(),
            pluginInterface,
            sp.GetRequiredService<PenumbraRuntimePolicy>(),
            sp.GetRequiredService<PenumbraRuntimeFiles>()));

        services.AddSingleton(sp => new IpcCallerPenumbra(
            sp.GetRequiredService<ILogger<IpcCallerPenumbra>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<RedrawManager>()));

        services.AddSingleton(sp => new IpcCallerGlamourer(
            sp.GetRequiredService<ILogger<IpcCallerGlamourer>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<RedrawManager>()));

        services.AddSingleton(sp => new IpcCallerCustomize(
            sp.GetRequiredService<ILogger<IpcCallerCustomize>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerHeels(
            sp.GetRequiredService<ILogger<IpcCallerHeels>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerHonorific(
            sp.GetRequiredService<ILogger<IpcCallerHonorific>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerMoodles(
            sp.GetRequiredService<ILogger<IpcCallerMoodles>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerPetNames(
            sp.GetRequiredService<ILogger<IpcCallerPetNames>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerBrio(
            sp.GetRequiredService<ILogger<IpcCallerBrio>>(),
            pluginInterface,
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new IpcCallerLifestream(
            pluginInterface,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<ILogger<IpcCallerLifestream>>()));

        services.AddSingleton(sp => new IpcManager(
            sp.GetRequiredService<ILogger<IpcManager>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<IpcCallerPenumbra>(),
            sp.GetRequiredService<IpcCallerGlamourer>(),
            sp.GetRequiredService<IpcCallerCustomize>(),
            sp.GetRequiredService<IpcCallerHeels>(),
            sp.GetRequiredService<IpcCallerHonorific>(),
            sp.GetRequiredService<IpcCallerMoodles>(),
            sp.GetRequiredService<IpcCallerPetNames>(),
            sp.GetRequiredService<IpcCallerBrio>(),
            sp.GetRequiredService<IpcCallerLifestream>(),
            pluginInterface,
            sp.GetRequiredService<PerformanceCollectorService>()
            ));

        services.AddSingleton(sp => new BlacklistService(
            sp.GetRequiredService<ILogger<BlacklistService>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<Lazy<ApiController>>())
        );

        // Notifications / HTTP
        services.AddSingleton(sp => new NotificationService(
            sp.GetRequiredService<ILogger<NotificationService>>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            notificationManager,
            chatGui,
            condition,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairRequestService>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<BlacklistService>()));

        services.AddSingleton(sp =>
        {
            var handler = new SocketsHttpHandler
            {
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            };
            var httpClient = new HttpClient(handler)
            {
                // Warning: this doesn't apply to SendAsync for whatever reason,
                // as documented here: https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultrequestversion?view=net-10.0
                // "The DefaultRequestVersion property doesn't apply to the SendAsync method"
                DefaultRequestVersion = HttpVersion.Version30,
            };
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            httpClient.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("LightlessSync", $"{ver!.Major}.{ver.Minor}.{ver.Build}"));
            return httpClient;
        });

        // Lightless Config services
        services.AddSingleton(sp => new UiThemeConfigService(configDir));
        services.AddSingleton(sp => new ChatConfigService(configDir));
        services.AddSingleton(sp =>
        {
            var cfg = new LightlessConfigService(configDir);
            var theme = sp.GetRequiredService<UiThemeConfigService>();
            LightlessSync.UI.Style.MainStyle.Init(cfg, theme);
            return cfg;
        });
        services.AddSingleton(sp => new TempCollectionConfigService(configDir));
        services.AddSingleton(sp => new ServerConfigService(configDir));
        services.AddSingleton(sp => new NotesConfigService(configDir));
        services.AddSingleton(sp => new PairTagConfigService(configDir));
        services.AddSingleton(sp => new SyncshellTagConfigService(configDir));
        services.AddSingleton(sp => new TransientConfigService(configDir));
        services.AddSingleton(sp => new XivDataStorageService(configDir));
        services.AddSingleton(sp => new PlayerPerformanceConfigService(configDir));
        services.AddSingleton(sp => new CharaDataConfigService(configDir));

        // Config adapters
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<LightlessConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<UiThemeConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<ChatConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<TempCollectionConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<ServerConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<NotesConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<PairTagConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<SyncshellTagConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<TransientConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<XivDataStorageService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<PlayerPerformanceConfigService>());
        services.AddSingleton<IConfigService<ILightlessConfiguration>>(sp => sp.GetRequiredService<CharaDataConfigService>());

        services.AddSingleton<ConfigurationMigrator>();
        services.AddSingleton<ConfigurationSaveService>();

        // Scoped factories / UI
        services.AddScoped(sp => new PairUiEntryFactory(
            sp.GetRequiredService<ILogger<PairUiEntryFactory>>(),
            sp.GetRequiredService<LocationShareService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>(),
            sp.GetRequiredService<PlayerPerformanceService>(),
            sp.GetRequiredService<ServerConfigurationManager>()));
        services.AddScoped<PairLocationIndicatorRenderer>();
        services.AddScoped<PairListFlyoutMenuRenderer>();
        services.AddScoped<PairUiEntryRowRenderer>();
        services.AddScoped<LightFinderPlayerRowRenderer>();
        services.AddScoped<LightFinderSyncshellCardRenderer>();
        services.AddScoped<LightFinderSyncshellRowRenderer>();
        services.AddScoped<CommunityBoardPromotionUi>();
        services.AddScoped<UiFactory>();
        services.AddScoped<SelectTagForPairUi>();
        services.AddScoped<SelectTagForSyncshellUi>();
        services.AddScoped<DownloadUiNotificationController>();
        services.AddScoped<DownloadUiState>();
        services.AddScoped<TransferUiSnapshotBuilder>();
        services.AddSingleton<AnimationCacheMutationService>();
        services.AddSingleton<AnimationRuntimeCacheManager>();
        services.AddSingleton<AnimationCacheSafetyService>();
        services.AddSingleton<SkeletonResourceGuardService>();
        services.AddSingleton<SkeletonMappingGuardService>();
        services.AddSingleton<PapHavokRuntimeService>();
        services.AddSingleton<PapAnimationService>();
        services.AddScoped<LightFinderPanel>();
        services.AddScoped<JoinSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, SettingsUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
        services.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PopoutProfileUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DataAnalysisUi>();
        services.AddScoped<WindowMediatorSubscriberBase, AnimationValidationExplorerWindow>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<JoinSyncshellUI>());
        services.AddScoped<WindowMediatorSubscriberBase, CreateSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, EventViewerUI>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.CommunityBoardUi>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.CreatePostingUi>();
        services.AddScoped<WindowMediatorSubscriberBase, LightlessSync.UI.CommunityBoard.EditPostingUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PerformanceGraphUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CharaDataHubUi>();
        services.AddScoped<WindowMediatorSubscriberBase, UpdateNotesUi>();
        services.AddScoped<WindowMediatorSubscriberBase, StorageValidationUi>();
        services.AddScoped<ZoneChatUi>();
        services.AddScoped<WindowMediatorSubscriberBase>(sp => sp.GetRequiredService<ZoneChatUi>());

        services.AddScoped<WindowMediatorSubscriberBase, EditProfileUi>(sp => new EditProfileUi(
            sp.GetRequiredService<ILogger<EditProfileUi>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<UiSharedService>(),
            sp.GetRequiredService<FileDialogManager>(),
            sp.GetRequiredService<LightlessProfileManager>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<ImageAssetService>()));

        services.AddScoped<WindowMediatorSubscriberBase, PopupHandler>();

        services.AddScoped<IPopupHandler, BanUserPopupHandler>();
        services.AddScoped<IPopupHandler, CensusPopupHandler>();

        services.AddScoped<WindowMediatorSubscriberBase, LightlessNotificationUi>(sp =>
            new LightlessNotificationUi(
                sp.GetRequiredService<ILogger<LightlessNotificationUi>>(),
                sp.GetRequiredService<LightlessMediator>(),
                sp.GetRequiredService<PerformanceCollectorService>(),
                sp.GetRequiredService<LightlessConfigService>(),
                sp.GetRequiredService<LightlessProfileManager>(),
                sp.GetRequiredService<ImageAssetService>()));

        services.AddScoped(sp => new PlayerDataFactory(
            sp.GetRequiredService<ILogger<PlayerDataFactory>>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<TransientResourceManager>(),
            sp.GetRequiredService<DrawObjectTrackingService>(),
            sp.GetRequiredService<ActorDrawReadinessService>(),
            sp.GetRequiredService<FileCacheManager>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<AnimationRuntimeCacheManager>(),
            sp.GetRequiredService<PapAnimationService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<LightlessConfigService>()));
        services.AddScoped<LocalPairModStateCache>();
        services.AddScoped(sp => new CacheCreationService(
            sp.GetRequiredService<ILogger<CacheCreationService>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<GameObjectHandlerFactory>(),
            sp.GetRequiredService<PlayerDataFactory>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<LocalPairModStateCache>(),
            sp.GetRequiredService<TransientResourceManager>()));
        services.AddScoped(sp => new LocalOutboundChangeService(
            sp.GetRequiredService<ILogger<LocalOutboundChangeService>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<CacheCreationService>(),
            sp.GetRequiredService<DalamudUtilService>()));
        services.AddScoped<IPairOutboundUpdateIngestor, PairOutboundUpdateIngestor>();
        services.AddScoped<IPairOutboundDistributionCoordinator, PairOutboundDistributionCoordinator>();
        services.AddScoped<PairOutboundUpdateService>();
        services.AddScoped<VisibleUserDataDistributor>();

        services.AddScoped(sp => new UiService(
            sp.GetRequiredService<ILogger<UiService>>(),
            pluginInterface.UiBuilder,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<WindowSystem>(),
            sp.GetServices<WindowMediatorSubscriberBase>(),
            sp.GetRequiredService<UiFactory>(),
            sp.GetRequiredService<FileDialogManager>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddScoped(sp => new CommandManagerService(
            commandManager,
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<CacheMonitor>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<LightlessConfigService>()));

        services.AddScoped(sp => new UiSharedService(
            sp.GetRequiredService<ILogger<UiSharedService>>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<CacheMonitor>(),
            sp.GetRequiredService<FileDialogManager>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            pluginInterface,
            textureProvider,
            sp.GetRequiredService<Dalamud.Localization>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>()));

        services.AddScoped(sp => new NameplateService(
            sp.GetRequiredService<ILogger<NameplateService>>(),
            sp.GetRequiredService<LightlessConfigService>(),
            clientState,
            gameGui,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<NameplateUpdateHookService>()));

        // Hosted services
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationSaveService>());
        services.AddHostedService(sp => sp.GetRequiredService<ActorObjectService>());
        services.AddHostedService(sp => sp.GetRequiredService<DrawObjectTrackingService>());
        services.AddHostedService(sp => sp.GetRequiredService<ActorDrawReadinessService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightlessMediator>());
        services.AddHostedService(sp => sp.GetRequiredService<TemporarySyncCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<ZoneChatService>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<FileCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheSizeTracker>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationMigrator>());
        services.AddHostedService(sp => sp.GetRequiredService<PenumbraTempCollectionJanitor>());
        services.AddHostedService(sp => sp.GetRequiredService<DalamudUtilService>());
        services.AddHostedService(sp => sp.GetRequiredService<PerformanceCollectorService>());
        services.AddHostedService(sp => sp.GetRequiredService<DtrEntry>());
        services.AddHostedService(sp => sp.GetRequiredService<EventAggregator>());
        services.AddHostedService(sp => sp.GetRequiredService<IpcProvider>());
        services.AddHostedService(sp => sp.GetRequiredService<PairRuntimeCompatibilityCoordinator>());
        services.AddHostedService(sp => sp.GetRequiredService<RuntimeCompatibilityMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<IncompatiblePluginService>());
        services.AddHostedService(sp => sp.GetRequiredService<PenumbraRuntimeMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<PapRebuildTempCleanupService>());
        services.AddHostedService(sp => sp.GetRequiredService<AnimationCacheSafetyService>());
        services.AddHostedService(sp => sp.GetRequiredService<SkeletonResourceGuardService>());
        services.AddHostedService(sp => sp.GetRequiredService<SkeletonMappingGuardService>());
        services.AddHostedService(sp => sp.GetRequiredService<AnimationRuntimeCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<LightlessPlugin>());
        services.AddHostedService(sp => sp.GetRequiredService<ContextMenuService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderPlateHandler>());
        services.AddHostedService(sp => sp.GetRequiredService<PlayerPerformanceService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderNativePlateHandler>());
    }
}

internal sealed record PluginHostDependencies(
    IDalamudPluginInterface PluginInterface,
    ICommandManager CommandManager,
    IDataManager GameData,
    IFramework Framework,
    IObjectTable ObjectTable,
    IClientState ClientState,
    ICondition Condition,
    IChatGui ChatGui,
    IGameGui GameGui,
    IDtrBar DtrBar,
    IPluginLog PluginLog,
    ITargetManager TargetManager,
    INotificationManager NotificationManager,
    ITextureProvider TextureProvider,
    IContextMenu ContextMenu,
    IGameInteropProvider GameInteropProvider,
    IGameConfig GameConfig,
    ISigScanner SigScanner,
    IAddonLifecycle AddonLifecycle,
    IPlayerState PlayerState);
