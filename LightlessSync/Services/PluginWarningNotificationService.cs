using LightlessSync.API.Data;
using LightlessSync.API.Data.Comparer;
using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Integrations;
using LightlessSync.Services.Mediator;
using System.Collections.Concurrent;

namespace LightlessSync.PlayerData.Pairs;

internal sealed class PluginWarningNotificationService
{
    private readonly ConcurrentDictionary<UserData, OptionalPluginWarning> _cachedOptionalPluginWarnings =
        new(UserDataComparer.Instance);
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly LightlessMediator _mediator;
    private readonly IOptionalPluginWarningIntegration[] _optionalPluginWarningIntegrations;
    private readonly PairChangeType _optionalPluginWarningTypes;

    public PluginWarningNotificationService(LightlessConfigService lightlessConfigService,
        IntegrationRegistry registry, LightlessMediator mediator) : this(lightlessConfigService,
        registry.OptionalPluginWarnings, mediator)
    {
    }

    internal PluginWarningNotificationService(LightlessConfigService lightlessConfigService,
        IEnumerable<IOptionalPluginWarningIntegration> optionalPluginWarningIntegrations, LightlessMediator mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _mediator = mediator;
        _optionalPluginWarningIntegrations = optionalPluginWarningIntegrations.ToArray();
        _optionalPluginWarningTypes = _optionalPluginWarningIntegrations.Aggregate(PairChangeType.None,
            static (types, integration) => types | integration.OptionalPluginWarning.TriggerTypes);
    }

    internal void NotifyForMissingPlugins(UserData user, string playerName, PairChangeType changes)
    {
        if (!_cachedOptionalPluginWarnings.TryGetValue(user, out var warning))
        {
            _cachedOptionalPluginWarnings[user] = warning = new()
            {
                ShownWarnings = _lightlessConfigService.Current.DisableOptionalPluginWarnings
                    ? _optionalPluginWarningTypes
                    : PairChangeType.None
            };
        }

        List<string> missingPluginsForData = [];
        foreach (var integration in _optionalPluginWarningIntegrations)
        {
            var descriptor = integration.OptionalPluginWarning;
            var triggerTypes = descriptor.TriggerTypes;
            if (!changes.Has(triggerTypes) ||
                warning.ShownWarnings.Has(triggerTypes) ||
                integration.IpcState == IpcConnectionState.Available)
            {
                continue;
            }

            missingPluginsForData.Add(descriptor.PluginName);
            warning.ShownWarnings |= triggerTypes;
        }

        if (missingPluginsForData.Any())
        {
            _mediator.Publish(new NotificationMessage("Missing plugins for " + playerName,
                $"Received data for {playerName} that contained information for plugins you have not installed. Install {string.Join(", ", missingPluginsForData)} to experience their character fully.",
                NotificationType.Warning, TimeSpan.FromSeconds(10)));
        }
    }
}
