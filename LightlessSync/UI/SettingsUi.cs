using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin;
using Dalamud.Utility;
using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Factories;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.ActorTracking;
using LightlessSync.Services.Events;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using LightlessSync.UI.Settings;
using LightlessSync.UI.Settings.Tabs;

namespace LightlessSync.UI;

public class SettingsUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly CacheMonitor _cacheMonitor;
    private readonly LightlessConfigService _configService;
    private readonly UiThemeConfigService _themeConfigService;
    private readonly ConcurrentDictionary<GameObjectHandler, IReadOnlyDictionary<string, FileDownloadStatus>> _currentDownloads = new();
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly HttpClient _httpClient;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileCompactor _fileCompactor;
    private readonly FileUploadManager _fileTransferManager;
    private readonly FileTransferOrchestrator _fileTransferOrchestrator;
    private readonly ShardHealthTracker _shardHealthTracker;
    private readonly IpcManager _ipcManager;
    private readonly PairUiService _pairUiService;
    private readonly BlacklistService _blacklistService;
    private readonly PerformanceCollectorService _performanceCollector;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfigService;
    private readonly OptimizationSettingsPanel _optimizationSettingsPanel;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly EventAggregator _eventAggregator;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiShared;
    private readonly NameplateService _nameplateService;
    private readonly ActorObjectService _actorObjectService;
    private readonly AnimatedHeader _animatedHeader = new();

    private string _lastTab = string.Empty;
    private bool _selectGeneralTabOnNextDraw = false;
    private MainSettingsTab _selectedMainTab = MainSettingsTab.General;
    private static readonly UiSharedService.TabOption<MainSettingsTab>[] MainTabOptions = new[]
    {
        new UiSharedService.TabOption<MainSettingsTab>("General", MainSettingsTab.General),
        new UiSharedService.TabOption<MainSettingsTab>("Performance", MainSettingsTab.Performance),
        new UiSharedService.TabOption<MainSettingsTab>("Storage", MainSettingsTab.Storage),
        new UiSharedService.TabOption<MainSettingsTab>("Transfers", MainSettingsTab.Transfers),
        new UiSharedService.TabOption<MainSettingsTab>("Service Settings", MainSettingsTab.ServiceSettings),
        new UiSharedService.TabOption<MainSettingsTab>("Notifications", MainSettingsTab.Notifications),
        new UiSharedService.TabOption<MainSettingsTab>("Diagnostics", MainSettingsTab.Diagnostics),
        new UiSharedService.TabOption<MainSettingsTab>("Debug", MainSettingsTab.Debug),
    };


    private enum MainSettingsTab
    {
        General,
        Performance,
        Storage,
        Transfers,
        ServiceSettings,
        Notifications,
        Diagnostics,
        Debug,
    }

    private bool _wasOpen = false;

    private readonly SettingsContext _settingsContext;
    private readonly GeneralSettingsTab _generalTab;
    private readonly NotificationsSettingsTab _notificationsTab;
    private readonly StorageSettingsTab _storageTab;
    private readonly TransfersSettingsTab _transfersTab;
    private readonly DiagnosticsSettingsTab _diagnosticsTab;
    private readonly DebugSettingsTab _debugTab;
    private readonly PerformanceSettingsTab _performanceTab;
    private readonly ServiceSettingsTab _serviceTab;

    public SettingsUi(ILogger<SettingsUi> logger,
        UiSharedService uiShared, LightlessConfigService configService, UiThemeConfigService themeConfigService,
        IDalamudPluginInterface pluginInterface,
        PairUiService pairUiService,
        BlacklistService blacklistService,
        ServerConfigurationManager serverConfigurationManager,
        PlayerPerformanceConfigService playerPerformanceConfigService,
        PairProcessingLimiter pairProcessingLimiter,
        EventAggregator eventAggregator,
        LightlessMediator mediator, PerformanceCollectorService performanceCollector,
        FileUploadManager fileTransferManager,
        FileTransferOrchestrator fileTransferOrchestrator,
        ShardHealthTracker shardHealthTracker,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor, BtrfsCompressionManager btrfsCompressionManager,
        ApiController apiController,
        IpcManager ipcManager, CacheMonitor cacheMonitor,
        DalamudUtilService dalamudUtilService, HttpClient httpClient,
        NameplateService nameplateService,
        ActorObjectService actorObjectService) : base(logger, mediator, "Lightless Sync Settings",
        performanceCollector)
    {
        _configService = configService;
        _themeConfigService = themeConfigService;
        _pairUiService = pairUiService;
        _blacklistService = blacklistService;
        _serverConfigurationManager = serverConfigurationManager;
        _playerPerformanceConfigService = playerPerformanceConfigService;
        _pairProcessingLimiter = pairProcessingLimiter;
        _eventAggregator = eventAggregator;
        _performanceCollector = performanceCollector;
        _fileTransferManager = fileTransferManager;
        _fileTransferOrchestrator = fileTransferOrchestrator;
        _shardHealthTracker = shardHealthTracker;
        _fileCacheManager = fileCacheManager;
        _apiController = apiController;
        _ipcManager = ipcManager;
        _cacheMonitor = cacheMonitor;
        _dalamudUtilService = dalamudUtilService;
        _httpClient = httpClient;
        _fileCompactor = fileCompactor;
        _uiShared = uiShared;
        _optimizationSettingsPanel = new OptimizationSettingsPanel(_uiShared, _playerPerformanceConfigService, _pairUiService);
        _nameplateService = nameplateService;
        _actorObjectService = actorObjectService;
        _settingsContext = new SettingsContext
        {
            Logger = logger,
            Mediator = mediator,
            UiShared = uiShared,
            ConfigService = configService,
            ThemeConfigService = themeConfigService,
            ApiController = apiController,
            PairUiService = pairUiService,
            BlacklistService = blacklistService,
            ServerConfigurationManager = serverConfigurationManager,
            PlayerPerformanceConfigService = playerPerformanceConfigService,
            PairProcessingLimiter = pairProcessingLimiter,
            EventAggregator = eventAggregator,
            PerformanceCollector = performanceCollector,
            FileTransferManager = fileTransferManager,
            FileTransferOrchestrator = fileTransferOrchestrator,
            ShardHealthTracker = shardHealthTracker,
            FileCacheManager = fileCacheManager,
            FileCompactor = fileCompactor,
            BtrfsCompressionManager = btrfsCompressionManager,
            IpcManager = ipcManager,
            PluginInterface = pluginInterface,
            CacheMonitor = cacheMonitor,
            DalamudUtilService = dalamudUtilService,
            HttpClient = httpClient,
            NameplateService = nameplateService,
            ActorObjectService = actorObjectService,
            OptimizationSettingsPanel = _optimizationSettingsPanel,
            CurrentDownloads = _currentDownloads,
        };

        _generalTab = new GeneralSettingsTab(_settingsContext);
        _notificationsTab = new NotificationsSettingsTab(_settingsContext);
        _storageTab = new StorageSettingsTab(_settingsContext);
        _transfersTab = new TransfersSettingsTab(_settingsContext);
        _diagnosticsTab = new DiagnosticsSettingsTab(_settingsContext);
        _debugTab = new DebugSettingsTab(_settingsContext);
        _performanceTab = new PerformanceSettingsTab(_settingsContext);
        _serviceTab = new ServiceSettingsTab(_settingsContext);

        _animatedHeader.Height = 120f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 250f;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(900f, 400f), new Vector2(900f, 2000f))
            .AddTitleBarButton(FontAwesomeIcon.FileAlt, "View Update Notes", () => Mediator.Publish(new UiToggleMessage(typeof(UpdateNotesUi))))
            .Apply();

        Mediator.Subscribe<OpenSettingsUiMessage>(this, (_) => Toggle());
        Mediator.Subscribe<OpenLightfinderSettingsMessage>(this, (_) =>
        {
            IsOpen = true;
            _selectGeneralTabOnNextDraw = true;
            _generalTab.FocusSection("Lightfinder");
        });
        Mediator.Subscribe<OpenPerformanceSettingsMessage>(this, msg =>
        {
            IsOpen = true;
            _selectGeneralTabOnNextDraw = false;
            _selectedMainTab = MainSettingsTab.Performance;
            _performanceTab.FocusSection(msg.Section);
        });
        Mediator.Subscribe<SwitchToIntroUiMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => UiSharedService_GposeStart());
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => UiSharedService_GposeEnd());
        Mediator.Subscribe<CharacterDataCreatedMessage>(this, (msg) => _settingsContext.LastCreatedCharacterData = msg.CharacterData);
        Mediator.Subscribe<DownloadStartedMessage>(this,
            (msg) => _currentDownloads[msg.DownloadId] = msg.DownloadStatus);
        Mediator.Subscribe<DownloadFinishedMessage>(this, (msg) => _currentDownloads.TryRemove(msg.DownloadId, out _));
        Mediator.Subscribe<DownloadClearedMessage>(this, _ => _currentDownloads.Clear());
    }

    public CharacterData? LastCreatedCharacterData { private get; set; }
    private ApiController ApiController => _uiShared.ApiController;

    public override void OnOpen()
    {
        _uiShared.ResetOAuthTasksState();
        _transfersTab.OnOpen();
        _diagnosticsTab.OnOpen();
    }

    public override void OnClose()
    {
        _animatedHeader.ClearParticles();
        _uiShared.EditTrackerPosition = false;
        _transfersTab.OnClose();
        _diagnosticsTab.OnClose();
        _serviceTab.OnClose();

        base.OnClose();
    }

    protected override void DrawInternal()
    {
        _animatedHeader.Draw(ImGui.GetContentRegionAvail().X, (_, _) => { });
        _ = _uiShared.DrawOtherPluginState();
        DrawSettingsContent();
    }
    private void DrawSettingsContent()
    {
        if (_apiController.ServerState is ServerState.Connected)
        {
            ImGui.TextUnformatted("Service " + _serverConfigurationManager.CurrentServer!.ServerName + ":");
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessBlue"), "Available");
            ImGui.SameLine();
            ImGui.TextUnformatted("(");
            ImGui.SameLine();
            ImGui.TextColored(UIColors.Get("LightlessBlue"),
                _apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture));
            ImGui.SameLine();
            ImGui.TextUnformatted(Resources.Resources.Users_Online);
            ImGui.SameLine();
            ImGui.TextUnformatted(")");
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Community and Support:");
        ImGui.SameLine();
        if (ImGui.Button("Lightless Sync Discord"))
        {
            Util.OpenLink("https://discord.gg/Lightless");
        }

        ImGui.Separator();

        if (_selectGeneralTabOnNextDraw)
        {
            _selectedMainTab = MainSettingsTab.General;
            _selectGeneralTabOnNextDraw = false;
        }

        UiSharedService.Tab("MainSettingsTabs", MainTabOptions, ref _selectedMainTab);
        ImGuiHelpers.ScaledDummy(5);

        switch (_selectedMainTab)
        {
            case MainSettingsTab.General:
                _generalTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Performance:
                _performanceTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Storage:
                _storageTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Transfers:
                _transfersTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.ServiceSettings:
                _serviceTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Notifications:
                _notificationsTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Diagnostics:
                _diagnosticsTab.Draw(ref _lastTab);
                break;
            case MainSettingsTab.Debug:
                _debugTab.Draw(ref _lastTab);
                break;
        }
    }

    private void UiSharedService_GposeEnd()
    {
        IsOpen = _wasOpen;
    }

    private void UiSharedService_GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }
}
