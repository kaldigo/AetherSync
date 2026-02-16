namespace LightlessSync.Services.Profiles;

public readonly record struct ProfileColorsInfo(
    string? BackgroundColorHex,
    string? AccentColorHex)
{
    public bool IsEmpty => string.IsNullOrEmpty(BackgroundColorHex) && string.IsNullOrEmpty(AccentColorHex);
}
