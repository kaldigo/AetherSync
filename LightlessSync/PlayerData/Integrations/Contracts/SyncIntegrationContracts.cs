using LightlessSync.API.Data.Enum;
using LightlessSync.Interop.Ipc.Framework;

namespace LightlessSync.PlayerData.Integrations;

internal sealed record OptionalPluginWarningDescriptor(string PluginName, PairChangeType TriggerTypes);

internal interface IOptionalPluginWarningIntegration
{
    OptionalPluginWarningDescriptor OptionalPluginWarning { get; }

    IpcConnectionState IpcState { get; }
}