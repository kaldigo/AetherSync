using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary>
///     state of which optional plugin warnings were shown
/// </summary>
public record OptionalPluginWarning
{
    public PairChangeType ShownWarnings { get; set; }
}
