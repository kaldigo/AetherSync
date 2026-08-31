using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.Notifications;

internal sealed class ClientEnvironmentAlertService : DisposableMediatorSubscriberBase, IHostedService
{
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtil;
    private EnvironmentAlertState? _lastState;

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
        var state = new EnvironmentAlertState(
            !_configService.Current.DebugStopWhining,
            _dalamudUtil.IsLodEnabled,
            _dalamudUtil.HasModifiedGameFiles);
        if (_lastState == state)
        {
            return;
        }

        _lastState = state;
        ReconcileModifiedFilesAlert(state.ShowWarnings && state.HasModifiedGameFiles);
        ReconcileModelLodAlert(state.ShowWarnings && state.IsLodEnabled);
    }

    private void ReconcileModifiedFilesAlert(bool active)
    {
        if (!active)
        {
            Mediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.ModifiedGameFiles));
            return;
        }

        Logger.LogError("Detected modified game files");
        Mediator.Publish(NotificationAlerts.Active(
            NotificationAlertIds.ModifiedGameFiles,
            "Modified Game Files detected",
            "Dalamud is reporting your FFXIV installation has modified game files. Any mods installed through TexTools will produce this message. " +
            "Lightless, Penumbra, and some other plugins assume your FFXIV installation is unmodified in order to work. " +
            "Synchronization with pairs/shells can break because of this. Exit the game, open XIVLauncher, click the arrow next to Log In " +
            "and select 'repair game files' to resolve this issue. Afterwards, do not install any mods with TexTools. Your plugin configurations will remain, as will mods enabled in Penumbra.",
            NotificationType.Error,
            TimeSpan.FromSeconds(15)));
    }

    private void ReconcileModelLodAlert(bool active)
    {
        if (!active)
        {
            Mediator.Publish(NotificationAlerts.Resolved(NotificationAlertIds.ModelLodEnabled));
            return;
        }

        Logger.LogWarning("Model LOD is enabled");
        Mediator.Publish(NotificationAlerts.Active(
            NotificationAlertIds.ModelLodEnabled,
            "Model LOD is enabled",
            "You have \"Use low-detail models on distant objects (LOD)\" enabled. Having model LOD enabled is known to be a reason to cause " +
            "random crashes when loading in or rendering modded pairs. Disabling LOD has a very low performance impact. Disable LOD while using Lightless: " +
            "Go to XIV Menu -> System Configuration -> Graphics Settings and disable the model LOD option.",
            NotificationType.Warning,
            TimeSpan.FromSeconds(15)));
    }

    private readonly record struct EnvironmentAlertState(
        bool ShowWarnings,
        bool IsLodEnabled,
        bool HasModifiedGameFiles);
}
