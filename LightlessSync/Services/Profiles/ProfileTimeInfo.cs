namespace LightlessSync.Services.Profiles;

public readonly record struct ProfileTimeInfo(
    int UtcOffsetMinutes,
    bool Use24Hour,
    bool HasPlayWindow,
    int PlayWindowStartMinutes,
    int PlayWindowEndMinutes,
    bool HasDayAvailability,
    byte AvailableDaysMask)
{
    public const int MinUtcOffsetMinutes = -12 * 60;
    public const int MaxUtcOffsetMinutes = 14 * 60;
    public const int MaxTimeMinutes = (24 * 60) - 1;
    public const byte AllDaysMask = 0x7F;

    public bool IsValid => UtcOffsetMinutes >= MinUtcOffsetMinutes && UtcOffsetMinutes <= MaxUtcOffsetMinutes;
    public bool HasValidPlayWindow => HasPlayWindow && IsValidTime(PlayWindowStartMinutes) && IsValidTime(PlayWindowEndMinutes);
    public bool HasValidDayAvailability => !HasDayAvailability || (AvailableDaysMask & AllDaysMask) != 0;

    public static bool IsValidTime(int minutes) => minutes >= 0 && minutes <= MaxTimeMinutes;
    public static byte NormalizeDaysMask(byte mask) => (byte)(mask & AllDaysMask);

    public static byte ToggleAvailableDay(byte mask, int dayIndex)
    {
        if (dayIndex is < 0 or >= 7)
            throw new ArgumentOutOfRangeException(nameof(dayIndex));

        byte normalizedMask = NormalizeDaysMask(mask);
        byte updatedMask = (byte)(normalizedMask ^ (1 << dayIndex));
        return updatedMask == 0 ? normalizedMask : updatedMask;
    }
}
