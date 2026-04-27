using LightlessSync.API.Data.Enum;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> resolves debounce windows for outbound changes </summary>
internal static class PairChangeDebounceRules
{
    public static TimeSpan ResolveLocalOutboundRefreshDelay(PairChangeType pendingTypes)
    {
        if (pendingTypes.HasFlag(PairChangeType.ModdedPaths))
        {
            return TimeSpan.FromMilliseconds(1000);
        }

        if (pendingTypes.HasFlag(PairChangeType.Glamourer)
            || pendingTypes.HasFlag(PairChangeType.Heels)
            || pendingTypes.HasFlag(PairChangeType.CustomizePlus))
        {
            return TimeSpan.FromMilliseconds(750);
        }

        if (pendingTypes.HasFlag(PairChangeType.Honorific))
        {
            return TimeSpan.FromMilliseconds(500);
        }

        if (pendingTypes.HasFlag(PairChangeType.Moodles)
            || pendingTypes.HasFlag(PairChangeType.Manipulation))
        {
            return TimeSpan.FromMilliseconds(250);
        }

        if (pendingTypes.HasFlag(PairChangeType.PetNames))
        {
            return TimeSpan.FromMilliseconds(150);
        }

        return TimeSpan.FromMilliseconds(1500);
    }
}
