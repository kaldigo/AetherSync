using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Notifications;

internal sealed class ClientEnvironmentAlertService : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly NotificationMessage ModifiedGameFilesAlert = NotificationAlerts.Active(
        NotificationAlertIds.ModifiedGameFiles,
        "Modified Game Files detected",
        "Dalamud is reporting your FFXIV installation has modified game files. Any mods installed through TexTools will produce this message. " +
        "Lightless, Penumbra, and some other plugins assume your FFXIV installation is unmodified in order to work. " +
        "Synchronization with pairs/shells can break because of this. Exit the game, open XIVLauncher, click the arrow next to Log In " +
        "and select 'repair game files' to resolve this issue. Afterwards, do not install any mods with TexTools. Your plugin configurations will remain, as will mods enabled in Penumbra.",
        NotificationType.Error,
        TimeSpan.FromSeconds(15));
    private static readonly NotificationMessage ModelLodAlert = NotificationAlerts.Active(
        NotificationAlertIds.ModelLodEnabled,
        "Model LOD is enabled",
        "You have \"Use low-detail models on distant objects (LOD)\" enabled. Having model LOD enabled is known to be a reason to cause " +
        "random crashes when loading in or rendering modded pairs. Disabling LOD has a very low performance impact. Disable LOD while using Lightless: " +
        "Go to XIV Menu -> System Configuration -> Graphics Settings and disable the model LOD option.",
        NotificationType.Warning,
        TimeSpan.FromSeconds(15));

    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private (bool ShowWarnings, bool IsLodEnabled, bool HasModifiedGameFiles)? _lastState;

    public ClientEnvironmentAlertService(
        ILogger<ClientEnvironmentAlertService> logger,
        LightlessMediator mediator,
        LightlessConfigService configService,
        DalamudUtilService dalamudUtil) : base(logger, mediator)
    {
        _configService = configService;
        _dalamudUtil = dalamudUtil;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Mediator.Subscribe<DelayedFrameworkUpdateMessage>(this, _ => Reconcile());
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void Reconcile()
    {
        var state = (
            ShowWarnings: !_configService.Current.DebugStopWhining,
            IsLodEnabled: _dalamudUtil.IsLodEnabled,
            HasModifiedGameFiles: _dalamudUtil.HasModifiedGameFiles);
        if (_lastState == state)
        {
            return;
        }

        _lastState = state;
        PublishAlert(state.ShowWarnings && state.HasModifiedGameFiles, ModifiedGameFilesAlert);
        PublishAlert(state.ShowWarnings && state.IsLodEnabled, ModelLodAlert);
    }

    private void PublishAlert(bool active, NotificationMessage alert)
    {
        if (!active)
        {
            Mediator.Publish(NotificationAlerts.Resolved(alert.AlertKey!));
            return;
        }

        Logger.Log(alert.Type == NotificationType.Error ? LogLevel.Error : LogLevel.Warning, "{Alert}", alert.Title);
        Mediator.Publish(alert);
    }
}
