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
using LightlessSync.Objects.Assets.Cache;
using LightlessSync.Objects.Assets;
using LightlessSync.Objects.Filesystem.Configuration;
using LightlessSync.Objects.Filesystem.Storage;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.PlayerData.Sound;
using LightlessSync.Services;
using LightlessSync.Services.Chat;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Animation;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.Events;
using LightlessSync.Services.GpuProcessing;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Rendering;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Objects.UI;
using LightlessSync.UI;
using LightlessSync.UI.Components;
using LightlessSync.UI.Components.Popup;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Tags;
using LightlessSync.UI.Services;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NReco.Logging.File;
using System.Net.Http.Headers;
using System.Reflection;
using OtterTex;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Objects.Api;
using LightlessSync.Objects.Catalog;
using LightlessSync.Objects.Collections;
using LightlessSync.Objects.Interop;
using LightlessSync.Objects.Resources;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.UI.Services;

namespace LightlessSync;

public sealed class Plugin : IDalamudPlugin
{
    private readonly IHost _host;

    public Plugin(IDalamudPluginInterface pluginInterface, ICommandManager commandManager, IDataManager gameData,
        IFramework framework, IObjectTable objectTable, IClientState clientState, ICondition condition, IChatGui chatGui,
        IGameGui gameGui, IDtrBar dtrBar, IPluginLog pluginLog, ITargetManager targetManager, INotificationManager notificationManager,
        ITextureProvider textureProvider, IContextMenu contextMenu, IGameInteropProvider gameInteropProvider, IGameConfig gameConfig,
        ISigScanner sigScanner, INamePlateGui namePlateGui, IAddonLifecycle addonLifecycle, IPlayerState playerState)
    {
        NativeDll.Initialize(pluginInterface.AssemblyLocation.DirectoryName);
        Bc7fNativeModule.Initialize(pluginInterface.AssemblyLocation.DirectoryName);
        if (!Directory.Exists(pluginInterface.ConfigDirectory.FullName))
            Directory.CreateDirectory(pluginInterface.ConfigDirectory.FullName);
        var traceDir = Path.Join(pluginInterface.ConfigDirectory.FullName, "tracelog");
        if (!Directory.Exists(traceDir))
            Directory.CreateDirectory(traceDir);

        foreach (var file in Directory.EnumerateFiles(traceDir)
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc).Skip(9))
        {
            int attempts = 0;
            bool deleted = false;
            while (!deleted && attempts < 5)
            {
                try
                {
                    file.Delete();
                    deleted = true;
                }
                catch
                {
                    attempts++;
                    Thread.Sleep(500);
                }
            }
        }

        _host = new HostBuilder()
        .UseContentRoot(pluginInterface.ConfigDirectory.FullName)
        .ConfigureLogging(lb =>
        {
            lb.ClearProviders();
            lb.AddDalamudLogging(pluginLog, gameData.HasModifiedGameDataFiles);
            lb.AddFile(Path.Combine(traceDir, $"lightless-trace-{DateTime.Now:yyyy-MM-dd-HH-mm-ss}.log"), (opt) =>
            {
                opt.Append = true;
                opt.RollingFilesConvention = FileLoggerOptions.FileRollingConvention.Ascending;
                opt.MinLevel = LogLevel.Trace;
                opt.FileSizeLimitBytes = 50 * 1024 * 1024;
            });
            lb.SetMinimumLevel(LogLevel.Trace);
        })
    .ConfigureServices(services =>
    {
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
        services.AddSingleton<FileCacheManager>();
        services.AddSingleton<CacheSizeTracker>();
        services.AddSingleton<ServerConfigurationManager>();
        services.AddSingleton<ProfileTagService>();
        services.AddSingleton<ApiController>();
        services.AddSingleton<PerformanceCollectorService>();
        services.AddSingleton<NameplateUpdateHookService>();
        services.AddSingleton<CacheMonitor>();
        services.AddSingleton<HubFactory>();
        services.AddSingleton<FileUploadManager>();
        services.AddSingleton<FileTransferOrchestrator>();
        services.AddSingleton<LightlessPlugin>();
        services.AddSingleton<TitleScreenUi>(sp =>
        {
            var ui = new TitleScreenUi(sp.GetRequiredService<LightlessConfigService>());
            return ui;
        });
        services.AddSingleton<LightlessProfileManager>();
        services.AddSingleton<OptimizationQueueThresholdService>();
        services.AddSingleton<AssetReadinessService>();
        services.AddSingleton<TextureProcessingQueue>();
        services.AddSingleton<ModelProcessingQueue>();
        services.AddSingleton<GpuProcessingService>();
        services.AddSingleton<TextureCompressionService>();
        services.AddSingleton<TextureDownscaleService>();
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

        services.AddSingleton<TextureMetadataHelper>(sp =>
            new TextureMetadataHelper(sp.GetRequiredService<ILogger<TextureMetadataHelper>>(), gameData));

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
            sp.GetRequiredService<ILogger<BlockedCharacterHandler>>(),
            gameInteropProvider,
            objectTable));

        services.AddSingleton(sp => new IpcProvider(
            sp.GetRequiredService<ILogger<IpcProvider>>(),
            pluginInterface,
            sp.GetRequiredService<CharaDataManager>(),
            sp.GetRequiredService<LightlessMediator>()));

        services.AddSingleton(sp => new PictomancyService(
            sp.GetRequiredService<ILogger<PictomancyService>>(),
            pluginInterface));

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
            sp.GetRequiredService<DrawObjectTrackingService>(),
            sp.GetRequiredService<BlockedCharacterHandler>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>()));

        // Pairing and Dtr integration
        services.AddSingleton<PairManager>();
        services.AddSingleton<PairPauseService>();
        services.AddSingleton<PairPerformanceMetricsCache>();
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
            framework,
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<FileCacheManager>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>(),
            sp.GetRequiredService<PlayerPerformanceService>(),
            sp.GetRequiredService<PairProcessingLimiter>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<TextureDownscaleService>(),
            sp.GetRequiredService<ModelDecimationService>(),
            sp.GetRequiredService<PairPerformanceMetricsCache>(),
            sp.GetRequiredService<PenumbraTempCollectionJanitor>(),
            sp.GetRequiredService<PapAnimationService>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<BlacklistService>(),
            sp.GetRequiredService<SoundActivityMonitor>(),
            sp.GetRequiredService<DrawObjectTrackingService>()));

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
            objectTable,
            sp.GetRequiredService<PairUiService>(),
            pluginInterface,
            sp.GetRequiredService<PictomancyService>()));

        services.AddSingleton(sp => new LightFinderNativePlateHandler(
            sp.GetRequiredService<ILogger<LightFinderNativePlateHandler>>(),
            clientState,
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<LightlessMediator>(),
            objectTable,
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
            objectTable,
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
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairRequestService>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<BlacklistService>()));

        services.AddSingleton(sp =>
        {
            var httpClient = new HttpClient();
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
        services.AddScoped(sp => new DrawEntityFactory(
            sp.GetRequiredService<ILogger<DrawEntityFactory>>(),
            sp.GetRequiredService<ApiController>(),
            sp.GetRequiredService<IdDisplayHandler>(),
            sp.GetRequiredService<SelectTagForPairUi>(),
            sp.GetRequiredService<RenamePairTagUi>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<TagHandler>(),
            sp.GetRequiredService<SelectPairForTagUi>(),
            sp.GetRequiredService<ServerConfigurationManager>(),
            sp.GetRequiredService<LightlessConfigService>(),
            sp.GetRequiredService<UiSharedService>(),
            sp.GetRequiredService<PlayerPerformanceConfigService>(),
            sp.GetRequiredService<LocationShareService>(),
            sp.GetRequiredService<CharaDataManager>(),
            sp.GetRequiredService<PairOptimizationService>(),
            sp.GetRequiredService<SelectTagForSyncshellUi>(),
            sp.GetRequiredService<RenameSyncshellTagUi>(),
            sp.GetRequiredService<SelectSyncshellForTagUi>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<IpcCallerLifestream>(),
            sp.GetRequiredService<BlacklistService>()));
        services.AddScoped<UiFactory>();
        services.AddScoped<SelectTagForPairUi>();
        services.AddScoped<SelectTagForSyncshellUi>();
        services.AddScoped<DownloadUiNotificationController>();
        services.AddScoped<DownloadUiState>();
        services.AddScoped<TransferUiSnapshotBuilder>();
        services.AddSingleton<ObjectNativeBindings>();
        services.AddSingleton<FurnitureEmoteGuard>();
        services.AddSingleton<AnimationCacheMutationService>();
        services.AddSingleton<AnimationRuntimeCacheManager>();
        services.AddSingleton<PapHavokRuntimeService>();
        services.AddSingleton<PapAnimationService>();
        services.AddSingleton<IGameInputSuppressionService, GameInputSuppressionService>();
        services.AddSingleton<ObjectSelectionGeometryCache>();
        services.AddScoped<ObjectStateLock>();
        services.AddScoped<IObjectContextService, ObjectContextService>();
        services.AddScoped<IObjectLayoutManager, ObjectLayoutManager>();
        services.AddScoped<IObjectPlacementResolver, ObjectPlacementResolver>();
        services.AddSingleton<IObjectResolvedCollectionStore, ObjectResolvedCollectionStore>();
        services.AddSingleton<IObjectModDataSource, PenumbraObjectModDataSource>();
        services.AddSingleton<IObjectCollectionResolver, ObjectCollectionResolver>();
        services.AddSingleton<IObjectCollectionManager, ObjectCollectionManager>();
        services.AddSingleton<IObjectTemporarySourceBuilder, ObjectTemporarySourceBuilder>();
        services.AddSingleton<IObjectFileReadService, ObjectFileReadService>();
        services.AddSingleton<IObjectResourceTracker, ObjectResourceTracker>();
        services.AddSingleton<IObjectResourceLoader, ObjectResourceLoader>();
        services.AddSingleton<IObjectPathResolver, ObjectPathResolver>();
        services.AddSingleton<IObjectStoragePathService, ObjectStoragePathService>();
        services.AddSingleton<IObjectFileSystem, ObjectFileSystem>();
        services.AddSingleton<IObjectConfigurationService, ObjectConfigurationService>();
        services.AddSingleton<IObjectAssetGameVersionService, ObjectAssetGameVersionService>();
        services.AddSingleton<IObjectAssetCacheInvalidationService, ObjectAssetCacheInvalidationService>();
        services.AddSingleton<ObjectAssetCacheSerializer>();
        services.AddSingleton<IObjectAssetCacheService, ObjectAssetCacheService>();
        services.AddSingleton<IObjectAssetIndex, ObjectAssetIndex>();
        services.AddSingleton<IObjectCatalogService, ObjectCatalogService>();
        services.AddSingleton<IObjectFurnitureStainService, ObjectFurnitureStainService>();
        services.AddScoped<IObjectTemporaryScene, ObjectTemporaryScene>();
        services.AddScoped<IObjectTemporaryCollectionService, ObjectTemporaryCollectionService>();
        services.AddScoped<IObjectSceneState, ObjectSceneState>();
        services.AddScoped<IObjectFolderService, ObjectFolderService>();
        services.AddScoped<IObjectPersistenceState, ObjectPersistenceState>();
        services.AddScoped<IObjectSceneSnapshotResolver, ObjectSceneSnapshotResolver>();
        services.AddScoped<IObjectRevisionTracker, ObjectRevisionTracker>();
        services.AddScoped<IObjectMutationService, ObjectMutationService>();
        services.AddScoped<IObjectScene, ObjectScene>();
        services.AddScoped<IObjectSceneView, ObjectSceneView>();
        services.AddScoped<IObjectSelectionService, ObjectSelectionService>();
        services.AddScoped<IObjectHistoryManager, ObjectHistoryManager>();
        services.AddScoped<IObjectEditorHistoryCoordinator, ObjectEditorHistoryCoordinator>();
        services.AddScoped<ObjectCatalogPreviewService>();
        services.AddScoped<EdgeGlowRenderer>();
        services.AddSingleton(sp => new ObjectWindowBackdropEffectRegistrationService()
            .Register(static renderer => new ObjectWindowBlurEffect(renderer))
            .Register(static renderer => new ObjectWindowGlassEffect(renderer)));
        services.AddScoped<ObjectWindowBackdropRenderer>();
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
        services.AddScoped<IObjectManager, ObjectManager>();
        services.AddScoped<ObjectIpcProviders>();
        services.AddScoped<WindowMediatorSubscriberBase, SettingsUi>();
        services.AddScoped<WindowMediatorSubscriberBase, CompactUi>();
        services.AddScoped<WindowMediatorSubscriberBase, IntroUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DownloadUi>();
        services.AddScoped<WindowMediatorSubscriberBase, PopoutProfileUi>();
        services.AddScoped<WindowMediatorSubscriberBase, DataAnalysisUi>();
#if DEBUG
        services.AddScoped<WindowMediatorSubscriberBase, ObjectEditorWindow>();
#endif
        services.AddScoped<WindowMediatorSubscriberBase, AnimationValidationExplorerWindow>();
        services.AddScoped<WindowMediatorSubscriberBase, JoinSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, CreateSyncshellUI>();
        services.AddScoped<WindowMediatorSubscriberBase, EventViewerUI>();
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
            sp.GetRequiredService<ActorObjectService>(),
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
            sp.GetRequiredService<TokenProvider>(),
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PerformanceCollectorService>()));

        services.AddScoped(sp => new NameplateService(
            sp.GetRequiredService<ILogger<NameplateService>>(),
            sp.GetRequiredService<LightlessConfigService>(),
            clientState,
            gameGui,
            objectTable,
            sp.GetRequiredService<LightlessMediator>(),
            sp.GetRequiredService<PairUiService>(),
            sp.GetRequiredService<NameplateUpdateHookService>()));

        // Hosted services
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationSaveService>());
        services.AddHostedService(sp => sp.GetRequiredService<ActorObjectService>());
        services.AddHostedService(sp => sp.GetRequiredService<DrawObjectTrackingService>());
        services.AddHostedService(sp => sp.GetRequiredService<LightlessMediator>());
        services.AddHostedService(sp => sp.GetRequiredService<ZoneChatService>());
        services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
        services.AddHostedService(sp => sp.GetRequiredService<FileCacheManager>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheSizeTracker>());
        services.AddHostedService(sp => sp.GetRequiredService<CacheMonitor>());
        services.AddHostedService(sp => sp.GetRequiredService<ConfigurationMigrator>());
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
    }).Build();

        _ = _host.Services.GetRequiredService<FurnitureEmoteGuard>();
        _ = _host.Services.GetRequiredService<IObjectResourceLoader>();
        _host.Services.GetRequiredService<IObjectCatalogService>().EnsureWarmup();
        _host.Services.GetRequiredService<IObjectFurnitureStainService>().EnsureWarmup();
        _ = _host.StartAsync();
    }

    public void Dispose()
    {
        _host.Services.GetService<LightlessPlugin>()?.PrepareForPluginUnload();
        _host.StopAsync().GetAwaiter().GetResult();
        _host.Dispose();
        PairAnimationPolicy.CleanupAllPapRebuildTempFiles(null);
        Bc7fNativeModule.Unload();
    }
}
