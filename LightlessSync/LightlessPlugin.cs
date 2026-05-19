using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Objects;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.PlayerData.Services;
using LightlessSync.Objects.Runtime;
using LightlessSync.Objects.Utils;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.SignalR.Utils;
using Dalamud.Plugin.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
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
    private static readonly Version MinimumStorageValidationVersion = new(3, 0, 0);

    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly PairPerformanceMetricsCache _pairPerformanceMetricsCache;
    private readonly ObjectStartup _objectStartup;
    private readonly IUiBuilder _uiBuilder;
    private readonly TitleScreenUi _titleScreenUi;
    private readonly WindowSystem _titleScreenWindowSystem;
    private UiService? _uiService;
    private readonly IFramework _framework;
    private IServiceScope? _runtimeServiceScope;
    private Task? _launchTask = null;

    public LightlessPlugin(ILogger<LightlessPlugin> logger, LightlessConfigService lightlessConfigService,
        ApiController apiController,
        ServerConfigurationManager serverConfigurationManager,
        DalamudUtilService dalamudUtil,
        IFramework framework,
        IServiceScopeFactory serviceScopeFactory,
        PairPerformanceMetricsCache pairPerformanceMetricsCache,
        ObjectStartup objectStartup,
        IUiBuilder uiBuilder,
        TitleScreenUi titleScreenUi,
        LightlessMediator mediator) : base(logger, mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _apiController = apiController;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtil = dalamudUtil;
        _framework = framework;
        _serviceScopeFactory = serviceScopeFactory;
        _pairPerformanceMetricsCache = pairPerformanceMetricsCache;
        _objectStartup = objectStartup;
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

        Mediator.Subscribe<SwitchToMainUiMessage>(this, (msg) => { if (_launchTask == null || _launchTask.IsCompleted) _launchTask = Task.Run(WaitForPlayerAndLaunchCharacterManager); });
        Mediator.Subscribe<DalamudLoginMessage>(this, (_) => DalamudUtilOnLogIn());
        Mediator.Subscribe<DalamudLogoutMessage>(this, (_) => DalamudUtilOnLogOut());

        UIColors.Initialize(_lightlessConfigService);
        Mediator.StartQueueProcessing();

        _uiBuilder.OpenConfigUi += OnOpenConfigUi;
        _uiBuilder.OpenMainUi += OnOpenMainUi;
        _uiBuilder.Draw += OnDrawTitleScreen;

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Logger.LogDebug("Halting LightlessPlugin");

        _uiBuilder.OpenConfigUi -= OnOpenConfigUi;
        _uiBuilder.OpenMainUi -= OnOpenMainUi;
        _uiBuilder.Draw -= OnDrawTitleScreen;

        UnsubscribeAll();

        await _apiController.ShutdownAsync(ServerState.Disconnected).ConfigureAwait(false);
        DalamudUtilOnLogOut();
    }

    public void PrepareForPluginUnload()
    {
        Logger?.LogDebug("Preparing runtime scope for plugin unload");
        DisposeRuntimeScope();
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
        if (_launchTask == null || _launchTask.IsCompleted) _launchTask = Task.Run(WaitForPlayerAndLaunchCharacterManager);
    }

    private void DalamudUtilOnLogOut()
    {
        Logger?.LogDebug("Client logout");

        DisposeRuntimeScope();
    }

    private void OnOpenConfigUi()
    {
        if (_uiService != null)
        {
            _uiService.ToggleUi();
        }
        else
        {
            _titleScreenUi.Toggle();
        }
    }

    private void OnOpenMainUi()
    {
        if (_uiService != null)
        {
            _uiService.ToggleMainUi();
        }
        else
        {
            _titleScreenUi.Toggle();
        }
    }

    private void OnDrawTitleScreen()
    {
        _titleScreenWindowSystem.Draw();
    }

    private void DisposeRuntimeScope()
    {
        _uiService = null;
        _pairPerformanceMetricsCache.ClearAll();
        var runtimeScope = _runtimeServiceScope;
        _runtimeServiceScope = null;
        if (runtimeScope == null)
        {
            return;
        }

        var shouldClearActiveObjects = _objectStartup.HasCreatedRuntimeServices;
        _objectStartup.DisposeRuntimeScope();
        if (shouldClearActiveObjects)
        {
            TryClearActiveRuntimeObjects(runtimeScope);
        }

        runtimeScope.Dispose();
    }

    private void TryClearActiveRuntimeObjects(IServiceScope runtimeScope)
    {
        try
        {
            var mutationService = runtimeScope.ServiceProvider.GetService<IObjectMutationService>();
            if (mutationService is null)
            {
                return;
            }

            if (ObjectFrameworkUtility.TryRunOnFrameworkThread(_framework, () => mutationService.ClearAllActiveEntries(removePersistedState: false)))
            {
                return;
            }

            Logger?.LogWarning("Framework is unloading, skipping active object clear before runtime scope dispose");
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Error while clearing active object scene before runtime scope dispose");
        }
    }

    private async Task WaitForPlayerAndLaunchCharacterManager()
    {
        while (!await _dalamudUtil.GetIsPlayerPresentAsync().ConfigureAwait(false))
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        try
        {
            Logger?.LogDebug("Launching Managers");

            if (_runtimeServiceScope != null)
            {
                DisposeRuntimeScope();
            }

            _runtimeServiceScope = _serviceScopeFactory.CreateScope();
            _objectStartup.InitializeRuntimeScope(_runtimeServiceScope.ServiceProvider);
            _uiService = _runtimeServiceScope.ServiceProvider.GetRequiredService<UiService>();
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
}