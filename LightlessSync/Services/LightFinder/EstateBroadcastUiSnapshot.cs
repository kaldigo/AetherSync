using LightlessSync.LightlessConfiguration.Models;

namespace LightlessSync.Services.LightFinder;

/// <summary>
/// Used by the settings UI.
/// </summary>
public sealed record EstateBroadcastUiSnapshot(
    bool Enabled,
    bool NotifyOnStart,
    bool NotifyOnStop,
    EstateLocationResolution CurrentLocation,
    IReadOnlyList<EstateBroadcastRegistration> Registrations,
    string StatusText);

public readonly record struct EstateRegistrationResult(bool Success, string Message)
{
    public static EstateRegistrationResult Ok(string message) => new(Success: true, message);
    public static EstateRegistrationResult Error(string message) => new(Success: false, message);
}