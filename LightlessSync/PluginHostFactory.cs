using Dalamud.Game;
using Dalamud.Game.ClientState.Objects;
using Dalamud.Interface;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.Interop;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Objects;
using LightlessSync.Objects.Api;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Assets.Cache;
using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Collections;
using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Filesystem.Layouts;
using LightlessSync.Objects.Filesystem.Storage;
using LightlessSync.Objects.Filesystem.Watching;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Rendering.Drawing;
using LightlessSync.Objects.Rendering.Primitives;
using LightlessSync.Objects.Resources;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.UI;
using LightlessSync.Objects.UI.Services;
using LightlessSync.Objects.UI.Services.Backdrop;
using LightlessSync.Objects.UI.Services.EdgeGlow;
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
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.Rendering;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.UI;
using LightlessSync.UI.Components;
using LightlessSync.UI.Components.Popup;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Handlers;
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
            var ui = new TitleScreenUi(sp.GetRequiredService<LightlessConfigService>());
            return ui;
        });
        services.AddSingleton<LightlessProfileManager>();
        services.AddSingleton<LightlessSync.Services.CommunityBoard.CommunityBoardManager>();
        services.AddSingleton<OptimizationQueueThresholdService>();
        services.AddSingleton<AssetReadinessService>();
        services.AddSingleton<TextureProcessingQueue>();
        services.AddSingleton<ModelProcessingQueue>();
        services.AddSingleton<GpuProcessingService>();
        services.AddSingleton<TextureCompressionService>();
        services.AddSingleton<XuastcTextureDecodePipeline>();
        services.AddSingleton<TextureDerivedCacheService>();
        services.AddSingleton<TextureDownscaleService>();
        services.AddSingleton<TextureDownloadOptimizationService>();
        services.AddSingleton<ModelDecimationService>();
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
        services.AddSingleton<PlayerPerformanceService>();
        services.AddSingleton<PenumbraTempCollectionJanitor>();
        services.AddSingleton<LocationShareService>();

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
        services.AddSingleton(sp => new CharaDataManager(
            sp.GetRequiredService<ILogger<CharaDataManager>>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<CharaDataFileHandler>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<IpcManager>(),
            sp.GetRequiredService<DalamudUtilService>(),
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
            sp.GetRequiredService<GameObjectHandlerFactory>(),
            sp.GetRequiredService<PlayerDataFactory>(),
            sp.GetRequiredService<NotificationService>()));
        services.AddSingleton<CharaDataCharacterHandler>();
        services.AddSingleton<CharaDataNearbyManager>();
        services.AddSingleton(sp => new CharaDataGposeTogetherManager(
            sp.GetRequiredService<ILogger<CharaDataGposeTogetherManager>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<IpcCallerBrio>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<VfxSpawnManager>(),
            sp.GetRequiredService<CharaDataFileHandler>(),
            sp.GetRequiredService<CharaDataManager>()));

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
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new PictomancyService(
            sp.GetRequiredService<ILogger<PictomancyService>>(),
            pluginInterface,
            framework));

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
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new ActorObjectService(
            sp.GetRequiredService<ILogger<ActorObjectService>>(),
            framework,
            gameInteropProvider,
            clientState,
            condition,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<DrawObjectTrackingService>()));

        services.AddSingleton(sp => new ActorDrawReadinessService(
            framework,
            clientState,
            sp.GetRequiredService<ActorObjectService>(),
            sp.GetRequiredService<DrawObjectTrackingService>()));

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
            sp.GetRequiredService<BlockedCharacterHandler>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>()));

        // Pairing and Dtr integration
        services.AddSingleton<PairManager>();
        services.AddSingleton<PairPauseService>();
        services.AddSingleton<PairPerformanceMetricsCache>();
        services.AddSingleton<PairRedrawEventTracker>();
        services.AddSingleton<PairUiService>();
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
            sp.GetRequiredService<PairPerformanceMetricsCache>(),
            sp.GetRequiredService<PenumbraTempCollectionJanitor>(),
            sp.GetRequiredService<PapAnimationService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<BlacklistService>(),
            sp.GetRequiredService<SoundActivityMonitor>(),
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

        services.AddSingleton(sp => new LightFinderPlateHandler(
            sp.GetRequiredService<ILogger<LightFinderPlateHandler>>(),
            addonLifecycle,
            gameGui,
            clientState,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            pluginInterface,
            sp.GetRequiredService<PictomancyService>()));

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

        services.AddSingleton(sp => new ContextMenuService(
            contextMenu,
            pluginInterface,
            gameData,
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
            chatGui,
            sp.GetRequiredService<NotificationService>())
            );

        // IPC callers / manager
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
            sp.GetRequiredService<ServerConfigurationManager>()));
        services.AddScoped<PairListFlyoutMenuRenderer>();
        services.AddScoped<UiFactory>();
        services.AddScoped<SelectTagForPairUi>();
        services.AddScoped<SelectTagForSyncshellUi>();
        services.AddScoped<DownloadUiNotificationController>();
        services.AddScoped<DownloadUiState>();
        services.AddScoped<TransferUiSnapshotBuilder>();
        services.AddSingleton<ObjectNativeBindings>();
        services.AddSingleton<ObjectHousingCullingService>();
        services.AddSingleton<IObjectHousingCullingService>(sp => sp.GetRequiredService<ObjectHousingCullingService>());
        services.AddSingleton<PrimitiveCallbackRenderer>();
        services.AddSingleton<PrimitiveService>();
        services.AddSingleton<FurnitureEmoteGuard>();
        services.AddSingleton<AnimationCacheMutationService>();
        services.AddSingleton<AnimationRuntimeCacheManager>();
        services.AddSingleton<PapHavokRuntimeService>();
        services.AddSingleton<PapAnimationService>();
        services.AddSingleton<IGameInputSuppressionService, GameInputSuppressionService>();
        services.AddSingleton<ObjectSelectionGeometryCache>();
        services.AddScoped<ObjectStateLock>();
        services.AddScoped<ObjectHousingRuntimeContextResolver>();
        services.AddScoped<IObjectRuntimeLocationService, ObjectRuntimeLocationService>();
        services.AddScoped<IObjectHousingModePolicy, ObjectHousingModePolicy>();
        services.AddSingleton<NativePlacementCollisionQuery>();
        services.AddScoped<FurnitureMetadataResolver>();
        services.AddScoped<NativePlacementQuery>();
        services.AddScoped<PlacementSceneRaycaster>();
        services.AddScoped<SurfacePlacementService>();
        services.AddScoped<PlacementSurfaceResolver>();
        services.AddScoped<PlacementSurfaceContactValidator>();
        services.AddScoped<SurfaceAttachmentService>();
        services.AddScoped<PlacementFixService>();
        services.AddScoped<PlacementValidationContextBuilder>();
        services.AddScoped<PlacementEvaluationFactory>();
        services.AddScoped<IPlacementRule, HousingPolicyRule>();
        services.AddScoped<IPlacementRule, AreaContainmentRule>();
        services.AddScoped<IPlacementRule, SurfaceRule>();
        services.AddScoped<IPlacementRule, FootprintRule>();
        services.AddScoped<IPlacementRule, AttachedSurfaceRule>();
        services.AddScoped<PlacementRuleRunner>();
        services.AddScoped<AttachmentHierarchyRule>();
        services.AddScoped<PlacementValidationService>();
        services.AddScoped<PlacementFixExecutor>();
        services.AddScoped<IObjectLayoutManager, ObjectLayoutManager>();
        services.AddScoped<IObjectPlacementResolver, ObjectPlacementResolver>();
        services.AddSingleton<IObjectResolvedCollectionStore, ObjectResolvedCollectionStore>();
        services.AddSingleton<IObjectModDataSource, PenumbraObjectModDataSource>();
        services.AddSingleton<IObjectCollectionResolver, ObjectCollectionResolver>();
        services.AddSingleton<IObjectCollectionManager, ObjectCollectionManager>();
        services.AddSingleton<IObjectTemporarySourceBuilder, ObjectTemporarySourceBuilder>();
        services.AddSingleton<ObjectTextureLodService>();
        services.AddSingleton<ObjectResourceLoadScope>();
        services.AddSingleton<IObjectMemoryResourceService, ObjectMemoryResourceService>();
        services.AddSingleton<Func<IObjectMemoryResourceService>>(sp => () => sp.GetRequiredService<IObjectMemoryResourceService>());
        services.AddSingleton<IObjectFileReadService, ObjectFileReadService>();
        services.AddSingleton<Func<IObjectFileReadService>>(sp => () => sp.GetRequiredService<IObjectFileReadService>());
        services.AddSingleton<IObjectResourceTracker, ObjectResourceTracker>();
        services.AddSingleton<IObjectResourceLoader, ObjectResourceLoader>();
        services.AddSingleton<Func<IObjectResourceLoader>>(sp => () => sp.GetRequiredService<IObjectResourceLoader>());
        services.AddSingleton<IObjectPathResolver, ObjectPathResolver>();
        services.AddSingleton<IObjectStoragePathService, ObjectStoragePathService>();
        services.AddSingleton<IObjectFileSystem, ObjectFileSystem>();
        services.AddSingleton<IObjectFileWatcherService, ObjectFileWatcherService>();
        services.AddSingleton<IObjectConfigurationService, ObjectConfigurationService>();
        services.AddSingleton<IObjectAssetGameVersionService, ObjectAssetGameVersionService>();
        services.AddSingleton<ISqpackIndexFingerprintService, SqpackIndexFingerprintService>();
        services.AddSingleton<IObjectAssetCacheInvalidationService, ObjectAssetCacheInvalidationService>();
        services.AddSingleton<ObjectAssetCacheSerializer>();
        services.AddSingleton<IObjectAssetCacheService, ObjectAssetCacheService>();
        services.AddSingleton<IObjectAssetIndex, ObjectAssetIndex>();
        services.AddSingleton<IObjectCatalogService, ObjectCatalogService>();
        services.AddSingleton<IFurnitureStainService, FurnitureStainService>();
        services.AddSingleton<ObjectStartup>();
        services.AddScoped<IObjectTemporaryScene, ObjectTemporaryScene>();
        services.AddScoped<IObjectLayoutStore, ObjectLayoutStore>();
        services.AddScoped<IObjectLayoutAutoSaveService, ObjectLayoutAutoSaveService>();
        services.AddScoped<IObjectLayoutRecoveryService, ObjectLayoutRecoveryService>();
        services.AddScoped<IObjectTemporaryCollectionService, ObjectTemporaryCollectionService>();
        services.AddScoped<Func<IObjectTemporaryCollectionService>>(sp => () => sp.GetRequiredService<IObjectTemporaryCollectionService>());
        services.AddScoped<IObjectSceneState, ObjectSceneState>();
        services.AddScoped<IObjectFolderService, ObjectFolderService>();
        services.AddScoped<IObjectPersistenceState, ObjectPersistenceState>();
        services.AddScoped<IObjectSceneSnapshotResolver, ObjectSceneSnapshotResolver>();
        services.AddScoped<IObjectRevisionTracker, ObjectRevisionTracker>();
        services.AddScoped<IObjectMutationService, ObjectMutationService>();
        services.AddScoped<IObjectScene, ObjectScene>();
        services.AddScoped<IObjectSceneView, ObjectSceneView>();
        services.AddScoped<IObjectSelectionService, ObjectSelectionService>();
        services.AddScoped<IObjectSurfaceTargetService, ObjectSurfaceTargetService>();
        services.AddScoped<IObjectHistoryManager, ObjectHistoryManager>();
        services.AddScoped<IHistoryCoordinator, HistoryCoordinator>();
        services.AddScoped<IClipboardExportService, ClipboardExportService>();
        services.AddScoped<CatalogPreviewService>();
        services.AddScoped<IRenderer, NativeRenderer>();
        services.AddScoped<EdgeGlowRenderer>();
        services.AddSingleton(sp => new BackdropEffectRegistrationService()
            .Register(static renderer => new BlurEffect(renderer))
            .Register(static renderer => new GlassEffect(renderer))
            .Register(static renderer => new SplashScreenBannerEffect(renderer)));
        services.AddScoped<BackdropRenderer>();
        services.AddScoped<ObjectPluginStateApi>();
        services.AddScoped<ObjectLayoutApi>();
        services.AddScoped<ObjectTemporaryLayoutApi>();
        services.AddScoped<ObjectTemporaryObjectApi>();
        services.AddScoped<ObjectTemporaryCollectionApi>();
        services.AddScoped<ObjectTemporarySourceBuildApi>();
        services.AddScoped<ObjectQueryApi>();
        services.AddScoped<ObjectMutationApi>();
        services.AddScoped<ObjectRuntimeApi>();
        services.AddScoped<ObjectApi>();
        services.AddScoped<ObjectMakePlaceImportMapper>();
        services.AddScoped<IObjectLayoutFileService, ObjectLayoutFileService>();
        services.AddScoped<IObjectKindService, ObjectKindService>();
        services.AddScoped<ISceneObjectFactory, SceneObjectFactory>();
        services.AddScoped<Func<ISceneObjectFactory>>(sp => () => sp.GetRequiredService<ISceneObjectFactory>());
        services.AddScoped<IObjectManager, ObjectManager>();
        services.AddScoped<ObjectIpcProviders>();
        services.AddScoped<WindowMediatorSubscriberBase, SettingsUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
        services.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PopoutProfileUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DataAnalysisUi>();
#if DEBUG
        services.AddScoped<EditorWindow>();
#endif
        services.AddScoped<WindowMediatorSubscriberBase, AnimationValidationExplorerWindow>();
        services.AddScoped<WindowMediatorSubscriberBase, JoinSyncshellUI>();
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
            sp.GetRequiredService<ProfileTagService>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<NotificationService>()));

        services.AddScoped<WindowMediatorSubscriberBase, PopupHandler>();

        services.AddScoped<WindowMediatorSubscriberBase, LightFinderUI>(sp => new LightFinderUI(
            sp.GetRequiredService<ILogger<LightFinderUI>>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<LightFinderService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<UiSharedService>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<LightFinderScannerService>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<DalamudUtilService>(),
            sp.GetRequiredService<LightlessProfileManager>(),
            sp.GetRequiredService<LightFinderPlateHandler>()));

        services.AddScoped<IPopupHandler, BanUserPopupHandler>();
        services.AddScoped<IPopupHandler, CensusPopupHandler>();

        services.AddScoped<WindowMediatorSubscriberBase, LightlessNotificationUi>(sp =>
            new LightlessNotificationUi(
                sp.GetRequiredService<ILogger<LightlessNotificationUi>>(),
                sp.GetRequiredService<LightlessMediator>(),
                sp.GetRequiredService<PerformanceCollectorService>(),
                sp.GetRequiredService<LightlessConfigService>()));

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
        services.AddHostedService(sp => sp.GetRequiredService<PapRebuildTempCleanupService>());
        services.AddHostedService(sp => sp.GetRequiredService<AnimationRuntimeCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<LightlessPlugin>());
        services.AddHostedService(sp => sp.GetRequiredService<ContextMenuService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderPlateHandler>());
        services.AddHostedService(sp => sp.GetRequiredService<PlayerPerformanceService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightFinderNativePlateHandler>());
        services.AddHostedService(sp => sp.GetRequiredService<ObjectHousingCullingService>());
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
