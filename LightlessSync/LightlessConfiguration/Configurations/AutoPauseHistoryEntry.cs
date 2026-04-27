namespace LightlessSync.LightlessConfiguration.Configurations;

/// <summary>
/// Auto pause history entry representing a single instance of a player being auto-paused, including the player's name, UID, reason for auto-pausing, and the timestamp of when the auto-pause occurred.
/// </summary>
/// <param name="PlayerName">Character name of the player who was auto-paused.</param>
/// <param name="UID">Unique identifier of the player who was auto-paused.</param>
/// <param name="Reason">Reason for the auto-pause.</param>
/// <param name="Timestamp">Timestamp of when the auto-pause occurred.</param>
public record AutoPauseHistoryEntry(
    string PlayerName,
    string UID,
    string Reason,
    DateTime Timestamp);
