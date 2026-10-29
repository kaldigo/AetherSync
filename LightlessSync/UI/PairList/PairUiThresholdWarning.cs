using Dalamud.Interface;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.UI.Tooltips;
using System.Globalization;

namespace LightlessSync.UI.PairList;

public sealed record PairUiThresholdWarning(string TooltipId)
{
    internal TooltipContent Content { get; init; } = new();

    internal static PairUiThresholdWarning? Create(
        string uid,
        string aliasOrUid,
        bool hasPreferredPermissions,
        long vramBytes,
        long triangleCount,
        string? heightDetails,
        PlayerPerformanceConfig config)
    {
        var canShowPerformance = CanShowPerformanceWarning(config, hasPreferredPermissions)
            && !IsIgnoredPlayer(config.UIDsToIgnore, uid, aliasOrUid);
        var canShowHeight = CanShowHeightWarning(config, hasPreferredPermissions)
            && !IsIgnoredPlayer(config.HeightAutoPauseIgnoredUIDs, uid, aliasOrUid);

        if (!canShowPerformance && !canShowHeight)
        {
            return null;
        }

        TooltipContent builder = new("Performance warning", FontAwesomeIcon.ExclamationTriangle);
        builder.Text("This user exceeds your configured threshold.", TooltipTone.Muted);
        AppendVramWarning(builder, vramBytes, config, canShowPerformance);
        AppendTriangleWarning(builder, triangleCount, config, canShowPerformance);
        AppendHeightWarning(builder, heightDetails, canShowHeight);

        if (builder.Blocks.Count == 1)
        {
            return null;
        }

        return new PairUiThresholdWarning($"compact-pair-warning-{uid}") { Content = builder };
    }

    private static void AppendVramWarning(
        TooltipContent builder,
        long vramBytes,
        PlayerPerformanceConfig config,
        bool canShow)
    {
        var limit = GetVramWarningThresholdBytes(config);
        if (!canShow || limit <= 0 || vramBytes <= limit)
        {
            return;
        }

        builder.Row("Approx. VRAM usage", UiSharedService.ByteToString(vramBytes), tone: TooltipTone.Warning,
            valueSuffix: $" / {config.VRAMSizeWarningThresholdMiB} MiB threshold");
    }

    private static void AppendTriangleWarning(
        TooltipContent builder,
        long triangleCount,
        PlayerPerformanceConfig config,
        bool canShow)
    {
        var limit = GetTriangleWarningThreshold(config);
        if (!canShow || limit <= 0 || triangleCount <= limit)
        {
            return;
        }

        builder.Row("Active triangles", triangleCount.ToString("N0", CultureInfo.InvariantCulture), tone: TooltipTone.Warning,
            valueSuffix: $" / {limit.ToString("N0", CultureInfo.InvariantCulture)} threshold");
    }

    private static void AppendHeightWarning(
        TooltipContent builder,
        string? details,
        bool canShow)
    {
        if (!canShow || string.IsNullOrEmpty(details))
        {
            return;
        }

        builder.Row("Height", details, tone: TooltipTone.Warning);
    }

    private static bool CanShowPerformanceWarning(PlayerPerformanceConfig config, bool hasPreferredPermissions)
        => config.WarnOnExceedingThresholds
           && ShouldCheckPreferredPermissions(config.WarnOnPreferredPermissionsExceedingThresholds, hasPreferredPermissions);

    private static bool CanShowHeightWarning(PlayerPerformanceConfig config, bool hasPreferredPermissions)
        => (config.WarnOnExceedingHeightThresholds
               && ShouldCheckPreferredPermissions(config.WarnOnPreferredPermissionsExceedingHeightThresholds, hasPreferredPermissions))
           || (config.AutoPausePlayersExceedingHeightThresholds
               && ShouldCheckPreferredPermissions(config.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds, hasPreferredPermissions));

    private static bool ShouldCheckPreferredPermissions(bool checkPreferredPermissions, bool hasPreferredPermissions)
        => (checkPreferredPermissions && hasPreferredPermissions) || !hasPreferredPermissions;

    private static long GetVramWarningThresholdBytes(PlayerPerformanceConfig config)
        => config.VRAMSizeWarningThresholdMiB > 0 ? (long)config.VRAMSizeWarningThresholdMiB * 1024L * 1024L : 0;

    private static long GetTriangleWarningThreshold(PlayerPerformanceConfig config)
        => config.TrisWarningThresholdThousands > 0 ? config.TrisWarningThresholdThousands * 1000L : 0;

    private static bool IsIgnoredPlayer(IReadOnlyList<string> ignoredUids, string uid, string aliasOrUid)
    {
        foreach (var ignored in ignoredUids)
        {
            if (string.Equals(ignored, uid, StringComparison.Ordinal)
                || string.Equals(ignored, aliasOrUid, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
