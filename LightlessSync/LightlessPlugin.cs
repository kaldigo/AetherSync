using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.Utils;
using LightlessSync.UtilsEnum.Enum;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Reflection;

namespace LightlessSync;

#pragma warning disable S125 // Sections of code should not be commented out
/*
                                                                    (..,,...,,,,,+/,                ,,.....,,+
                                                              ..,,+++/((###%%%&&%%#(+,,.,,,+++,,,,//,,#&@@@@%+.
                                                          ...+//////////(/,,,,++,.,(###((//////////,..  .,#@@%/./
                                                       ,..+/////////+///,.,. ,&@@@@,,/////////////+,..    ,(##+,.
                                                    ,,.+//////////++++++..     ./#%#,+/////////////+,....,/((,..,
                                                  +..////////////+++++++...  .../##(,,////////////////++,,,+/(((+,
                                                +,.+//////////////+++++++,.,,,/(((+.,////////////////////////((((#/,,
                                              /+.+//////////++++/++++++++++,,...,++///////////////////////////((((##,
                                             /,.////////+++++++++++++++++++++////////+++//////++/+++++//////////((((#(+,
                                           /+.+////////+++++++++++++++++++++++++++++++++++++++++++++++++++++/////((((##+
                                          +,.///////////////+++++++++++++++++++++++++++++++++++++++++++++++++++///((((%/
                                         /.,/////////////////+++++++++++++++++++++++++++++++++++++++++++++++++++///+/(#+
                                        +,./////////////////+++++++++++++++++++++++++++++++++++++++++++++++,,+++++///((,
                                       ...////////++/++++++++++++++++++++++++,,++++++++++++++++++++++++++++++++++++//(,,
                                       ..//+,+///++++++++++++++++++,,,,+++,,,,,,,,,,,,++++++++,,+++++++++++++++++++//,,+
                                      ..,++,.++++++++++++++++++++++,,,,,,,,,,,,,,,,,,,++++++++,,,,,,,,,,++++++++++...
                                      ..+++,.+++++++++++++++++++,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,++,..,.
                                     ..,++++,,+++++++++++,+,,,,,,,,,,..,+++++++++,,,,,,.....................,//+,+
                                 ....,+++++,.,+++++++++++,,,,,,,,.+///(((((((((((((///////////////////////(((+,,,
                          .....,++++++++++..,+++++++++++,,.,,,.////////(((((((((((((((////////////////////+,,/
                      .....,++++++++++++,..,,+++++++++,,.,../////////////////((((((((((//////////////////,,+
                   ...,,+++++++++++++,.,,.,,,+++++++++,.,/////////////////(((//++++++++++++++//+++++++++/,,
                ....,++++++++++++++,.,++.,++++++++++++.,+////////////////////+++++++++++++++++++++++++///,,..
              ...,++++++++++++++++..+++..+++++++++++++.,//////////////////////////++++++++++++///////++++......
            ...++++++++++++++++++..++++.,++,++++++++++.+///////////////////////////////////////////++++++..,,,..
          ...+++++++++++++++++++..+++++..,+,,+++++++++.+//////////////////////////////////////////+++++++...,,,,..
         ..++++++++++++++++++++..++++++..,+,,+++++++++.+//////////////////////////////////////++++++++++,....,,,,..
       ...+++//(//////+++++++++..++++++,.,+++++++++++++,..,....,,,+++///////////////////////++++++++++++..,,,,,,,,...
      ..,++/(((((//////+++++++,.,++++++,,.,,,+++++++++++++++++++++++,.++////////////////////+++++++++++.....,,,,,,,...
     ..,//#(((((///////+++++++..++++++++++,...,++,++++++++++++++++,...+++/////////////////////+,,,+++...  ....,,,,,,...
   ...+//(((((//////////++++++..+++++++++++++++,......,,,,++++++,,,..+++////////////////////////+,....     ...,,,,,,,...
   ..,//((((////////////++++++..++++++/+++++++++++++,,...,,........,+/+//////////////////////((((/+,..     ....,.,,,,..
  ...+/////////////////////+++..++++++/+///+++++++++++++++++++++///+/+////////////////////////(((((/+...   .......,,...
  ..++////+++//////////////++++.+++++++++///////++++++++////////////////////////////////////+++/(((((/+..    .....,,...
  .,++++++++///////////////++++..++++//////////////////////////////////////////////////////++++++/((((++..    ........
  .+++++++++////////////////++++,.+++/////////////////////////////////////////////////////+++++++++/((/++..
 .,++++++++//////////////////++++,.+++//////////////////////////////////////////////////+++++++++++++//+++..
 .++++++++//////////////////////+/,.,+++////((((////////////////////////////////////////++++++++++++++++++...
 .++++++++///////////////////////+++..++++//((((((((///////////////////////////////////++++++++++++++++++++ .
 .++++++///////////////////////////++,.,+++++/(((((((((/////////////////////////////+++++++++++++++++++++++,..
 .++++++////////////////////////////+++,.,+++++++/((((((((//////////////////////////++++++++++++++++++++++++..
 .+++++++///////////////////++////////++++,.,+++++++++///////////+////////////////+++++++++++++++++++++++++,..
 ..++++++++++//////////////////////+++++++..+...,+++++++++++++++/++++++++++++++++++++++++++++++++++++++++++,...
  ..++++++++++++///////////////+++++++,...,,,,,.,....,,,,+++++++++++++++++++++++++++++++++++++++++++++++,,,,...
  ...++++++++++++++++++++++++++,,,,...,,,,,,,,,..,,++,,,.,,,,,,,,,,,,,,,,,,+++++++++++++++++++++++++,,,,,,,,..
   ...+++++++++++++++,,,,,,,,....,,,,,,,,,,,,,,,..,,++++++,,,,,,,,,,,,,,,,+++++++++++++++++++++++++,,,,,,,,,..
     ...++++++++++++,,,,,,,,,,,,,,,,,,,,,,,,,,,,,,...,++++++++++++++++++++++++++++++++++++++++++++,,,,,,,,,,...
       ,....,++++++++++++++,,,+++++++,,,,,,,,,,,,,,,,,.,++++++++++++++++++++++++++++++++++++++++++++,,,,,,,,..

*/
#pragma warning restore S125 // Sections of code should not be commented out
// thank you dark 🙏

internal class LightlessPlugin : MediatorSubscriberBase, IHostedService
{
    private static readonly Version MinimumStorageValidationVersion = new(3, 1, 0);

    private readonly ApiController _apiController;
    private readonly IClientState _clientState;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly FileCacheManager _fileCacheManager;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly PairManager _pairManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly PairPerformanceMetricsCache _pairPerformanceMetricsCache;
    private readonly IUiBuilder _uiBuilder;
    private readonly TitleScreenUi _titleScreenUi;
    private readonly WindowSystem _titleScreenWindowSystem;
    private readonly Lock _runtimeLock = new();
    private readonly Lock _shutdownLock = new();
    private UiService? _uiService;
    private IServiceScope? _runtimeServiceScope;
    private Task? _shutdownTask;
    private Task? _launchTask = null;
    private UiOpenRequest? _pendingUiOpenRequest;
    private bool _titleScreenWindowSystemActive;

    public LightlessPlugin(ILogger<LightlessPlugin> logger, LightlessConfigService lightlessConfigService,
        ApiController apiController,
        ServerConfigurationManager serverConfigurationManager,
        IClientState clientState,
        DalamudUtilService dalamudUtil,
        FileCacheManager fileCacheManager,
        IServiceScopeFactory serviceScopeFactory,
        PairManager pairManager,
        PairPerformanceMetricsCache pairPerformanceMetricsCache,
        IUiBuilder uiBuilder,
        TitleScreenUi titleScreenUi,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _apiController = apiController;
        _serverConfigurationManager = serverConfigurationManager;
        _clientState = clientState;
        _dalamudUtil = dalamudUtil;
        _fileCacheManager = fileCacheManager;
        _serviceScopeFactory = serviceScopeFactory;
        _pairManager = pairManager;
        _pairPerformanceMetricsCache = pairPerformanceMetricsCache;
        _uiBuilder = uiBuilder;
        _titleScreenUi = titleScreenUi;
        _titleScreenWindowSystem = new WindowSystem("LightlessTitleScreen");
        _titleScreenWindowSystem.AddWindow(_titleScreenUi);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version!;
        Logger.LogInformation("Launching {name} {major}.{minor}.{build}", "Lightless Sync", version.Major, version.Minor, version.Build);
        Mediator.Publish(new EventMessage(new Services.Events.Event(nameof(LightlessPlugin), Services.Events.EventSeverity.Informational,
            $"Starting Lightless Sync {version.Major}.{version.Minor}.{version.Build}")));

        Mediator.Subscribe<SwitchToMainUiMessage>(this, (_) => StartCharacterManager());
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());

        UIColors.Initialize(_lightlessConfigService);
        Mediator.StartQueueProcessing();

        _uiBuilder.OpenConfigUi += OnOpenConfigUi;
        _uiBuilder.OpenMainUi += OnOpenMainUi;
        _uiBuilder.Draw += OnDrawTitleScreen;
        if (_clientState.IsLoggedIn)
        {
            StartCharacterManager();
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
        => PrepareForPluginUnloadAsync(PluginShutdownMode.LocalOnly, cancellationToken);

    public Task PrepareForPluginUnloadAsync(PluginShutdownMode shutdownMode, CancellationToken cancellationToken)
    {
        lock (_shutdownLock)
        {
            return _shutdownTask ??= StopCoreAsync(shutdownMode, cancellationToken);
        }
    }

    private async Task StopCoreAsync(PluginShutdownMode shutdownMode, CancellationToken cancellationToken)
    {
        Logger.LogDebug("Halting LightlessPlugin");
        _uiBuilder.OpenConfigUi -= OnOpenConfigUi;
        _uiBuilder.OpenMainUi -= OnOpenMainUi;
        _uiBuilder.Draw -= OnDrawTitleScreen;

        UnsubscribeAll();

        try
        {
            await _apiController.ShutdownAsync(
                ServerState.Disconnected,
                ConnectionDisconnectReason.PluginUnload).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to disconnect during plugin unload");
        }

        try
        {
            if (shutdownMode == PluginShutdownMode.RestoreExternalState)
            {
                await _pairManager.ClearAllPairRuntimeDataAsync("plugin unload", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning("External plugin unload cleanup was canceled");
        }
        finally
        {
            DalamudUtilOnLogOut();
        }
    }
    
    private void CheckVersion()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        var currentVersion = ver == null ? new Version(0, 0, 0) : NormalizeVersion(ver);
        var currentVersionText = FormatVersion(currentVersion);
        var minimumValidationVersionText = FormatVersion(MinimumStorageValidationVersion);
        var lastSeen = _lightlessConfigService.Current.LastSeenVersion ?? string.Empty;
        var lastValidated = _lightlessConfigService.Current.LastValidatedVersion ?? string.Empty;
        var skippedValidation = _lightlessConfigService.Current.SkippedInitialValidation;
        Logger.LogInformation("Last seen version: {lastSeen}, current version: {currentVersion}", lastSeen, currentVersionText);
        Logger.LogInformation("Last validated version: {lastValidated}, skipped validation: {skippedValidation}, minimum validation version: {minimumValidationVersion}",
            lastValidated, skippedValidation, minimumValidationVersionText);
        Logger.LogInformation("User has valid setup: {hasValidSetup}", _lightlessConfigService.Current.HasValidSetup());
        Logger.LogInformation("Server has valid config: {hasValidConfig}", _serverConfigurationManager.HasValidConfig());

        if (!_lightlessConfigService.Current.HasValidSetup() || !_serverConfigurationManager.HasValidConfig())
            return;

        if (ShouldPromptStorageValidation(lastValidated, skippedValidation, currentVersion))
        {
            Logger.LogInformation("Storage validation is required for minimum version {minimumValidationVersion}, triggering storage validation", minimumValidationVersionText);
            Mediator.Publish(new StartStorageValidationMessage());
        }

        // Show update notes if version has changed and user has valid setup
        if (!string.Equals(lastSeen, currentVersionText, StringComparison.Ordinal))
        {
            Mediator.Publish(new UiToggleMessage(typeof(UpdateNotesUi)));
        }
    }

    private static bool ShouldPromptStorageValidation(string lastValidatedVersion, bool skippedValidation, Version currentVersion)
    {
        if (currentVersion.CompareTo(MinimumStorageValidationVersion) < 0)
        {
            return false;
        }

        return !TryParseVersion(lastValidatedVersion, out var validatedVersion)
            || validatedVersion.CompareTo(MinimumStorageValidationVersion) < 0
            || (skippedValidation && validatedVersion.CompareTo(currentVersion) != 0);
    }

    private static bool TryParseVersion(string versionText, out Version version)
    {
        if (Version.TryParse(versionText, out var parsed) && parsed != null)
        {
            version = NormalizeVersion(parsed);
            return true;
        }

        version = new Version(0, 0, 0);
        return false;
    }

    private static Version NormalizeVersion(Version version)
        => new(version.Major, version.Minor, Math.Max(version.Build, 0));

    private static string FormatVersion(Version version)
        => $"{version.Major}.{version.Minor}.{Math.Max(version.Build, 0)}";

    private void DalamudUtilOnLogIn()
    {
        Logger?.LogDebug("Client login");
        _titleScreenUi.IsOpen = false;
        StartCharacterManager();
    }

    private void DalamudUtilOnLogOut()
    {
        Logger?.LogDebug("Client logout");

        DisposeRuntimeScope();
    }

    private void OnOpenConfigUi()
        => OpenUi(UiOpenRequest.Config);

    private void OnOpenMainUi()
        => OpenUi(UiOpenRequest.Main);

    private void OpenUi(UiOpenRequest request)
    {
        if (!_clientState.IsLoggedIn)
        {
            lock (_runtimeLock)
            {
                _pendingUiOpenRequest = null;
            }

            ToggleTitleScreenUi();
            return;
        }

        lock (_runtimeLock)
        {
            if (_uiService is { } uiService)
            {
                OpenUi(uiService, request);
                return;
            }

            _pendingUiOpenRequest = request;
        }

        StartCharacterManager();
    }

    private void OnDrawTitleScreen()
    {
        if (_titleScreenWindowSystemActive)
        {
            _titleScreenWindowSystem.Draw();
        }
    }

    private void ToggleTitleScreenUi()
    {
        _titleScreenWindowSystemActive = true;
        _titleScreenUi.Toggle();
    }

    private void DisposeRuntimeScope()
    {
        IServiceScope? runtimeScope;
        lock (_runtimeLock)
        {
            _pendingUiOpenRequest = null;
            _uiService = null;
            runtimeScope = _runtimeServiceScope;
            _runtimeServiceScope = null;
        }

        _pairPerformanceMetricsCache.ClearAll();
        runtimeScope?.Dispose();
    }

    private void StartCharacterManager()
    {
        lock (_runtimeLock)
        {
            if (_launchTask is { IsCompleted: false })
            {
                return;
            }

            _launchTask = Task.Run(WaitForPlayerAndLaunchCharacterManager);
        }
    }

    private async Task WaitForPlayerAndLaunchCharacterManager()
    {
        try
        {
            while (!await _dalamudUtil.GetIsPlayerPresentAsync().ConfigureAwait(false))
            {
                await Task.Delay(100).ConfigureAwait(false);
            }

            Logger?.LogDebug("Launching Managers");
            await _fileCacheManager.WaitForInitializationAsync().ConfigureAwait(false);
            if (!_clientState.IsLoggedIn)
            {
                return;
            }

            if (_runtimeServiceScope != null)
            {
                DisposeRuntimeScope();
            }

            _runtimeServiceScope = _serviceScopeFactory.CreateScope();
            SetUiService(_runtimeServiceScope.ServiceProvider.GetRequiredService<UiService>());
            _runtimeServiceScope.ServiceProvider.GetRequiredService<CommandManagerService>();
            if (!_lightlessConfigService.Current.HasValidSetup() || !_serverConfigurationManager.HasValidConfig())
            {
                Mediator.Publish(new SwitchToIntroUiMessage());
                return;
            }

            _runtimeServiceScope.ServiceProvider.GetRequiredService<TransientResourceManager>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<LocalOutboundChangeService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<VisibleUserDataDistributor>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<NotificationService>();
            _runtimeServiceScope.ServiceProvider.GetRequiredService<NameplateService>();
            CheckVersion();

#if !DEBUG
            if (_lightlessConfigService.Current.LogLevel != LogLevel.Information)
            {
                Mediator.Publish(new NotificationMessage("Abnormal Log Level",
                    $"Your log level is set to '{_lightlessConfigService.Current.LogLevel}' which is not recommended for normal usage. Set it to '{LogLevel.Information}' in \"Lightless Settings -> Debug\" unless instructed otherwise.",
                    LightlessConfiguration.Models.NotificationType.Error, TimeSpan.FromSeconds(15000)));
            }
#endif
        }
        catch (Exception ex)
        {
            Logger?.LogCritical(ex, "Error during launch of managers");
        }
    }

    private void SetUiService(UiService uiService)
    {
        UiOpenRequest? pendingRequest;
        lock (_runtimeLock)
        {
            _uiService = uiService;
            pendingRequest = _pendingUiOpenRequest;
            _pendingUiOpenRequest = null;
        }

        if (pendingRequest.HasValue)
        {
            OpenUi(uiService, pendingRequest.Value);
        }
    }

    private static void OpenUi(UiService uiService, UiOpenRequest request)
    {
        if (request == UiOpenRequest.Config)
        {
            uiService.ToggleUi();
        }
        else
        {
            uiService.ToggleMainUi();
        }
    }

    private enum UiOpenRequest
    {
        Config,
        Main,
    }
}
