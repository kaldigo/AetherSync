using System.Globalization;

namespace LightlessSync.Utils;

internal static class AutoPauseSnoozeDisplay
{
    public const int MinimumMinutes = 1;
    public const int MaximumMinutes = 1440;

    public static string FormatDuration(int minutes)
    {
        minutes = Math.Clamp(minutes, MinimumMinutes, MaximumMinutes);
        if (minutes < 60)
        {
            return $"{minutes.ToString(CultureInfo.InvariantCulture)}m";
        }

        var hours = minutes / 60;
        var remainder = minutes % 60;
        return remainder == 0
            ? $"{hours.ToString(CultureInfo.InvariantCulture)}h"
            : $"{hours.ToString(CultureInfo.InvariantCulture)}h {remainder.ToString(CultureInfo.InvariantCulture)}m";
    }

    public static string FormatRemaining(TimeSpan remaining)
        => remaining.TotalSeconds <= 0
            ? "Expired"
            : $"{(int)remaining.TotalHours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}";
}
