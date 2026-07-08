using LightlessSync.LightlessConfiguration.Configurations;
using System.Text;

namespace LightlessSync.UI.PairList;

public sealed record PairUiThresholdWarning(string TooltipId, string Text)
{
    private const string Header = "WARNING: This user exceeds one or more of your defined thresholds:";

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

        var builder = new StringBuilder(192);
        AppendVramWarning(builder, vramBytes, config, canShowPerformance);
        AppendTriangleWarning(builder, triangleCount, config, canShowPerformance);
        AppendHeightWarning(builder, heightDetails, canShowHeight);

        if (builder.Length == 0)
        {
            return null;
        }

        return new PairUiThresholdWarning(
            $"compact-pair-warning-{uid}",
            Header + UiSharedService.TooltipSeparator + builder.ToString());
    }

    private static void AppendVramWarning(
        StringBuilder builder,
        long vramBytes,
        PlayerPerformanceConfig config,
        bool canShow)
    {
        var limit = GetVramWarningThresholdBytes(config);
        if (!canShow || limit <= 0 || vramBytes <= limit)
        {
            return;
        }

        AppendLine(builder, "Approx. VRAM Usage: Used: "
            + UiSharedService.ByteToString(vramBytes)
            + ", Threshold: "
            + config.VRAMSizeWarningThresholdMiB
            + " MiB");
    }

    private static void AppendTriangleWarning(
        StringBuilder builder,
        long triangleCount,
        PlayerPerformanceConfig config,
        bool canShow)
    {
        var limit = GetTriangleWarningThreshold(config);
        if (!canShow || limit <= 0 || triangleCount <= limit)
        {
            return;
        }

        AppendLine(builder, "Approx. Triangle count: Used: "
            + triangleCount
            + ", Threshold: "
            + limit);
    }

    private static void AppendHeightWarning(
        StringBuilder builder,
        string? details,
        bool canShow)
    {
        if (!canShow || string.IsNullOrEmpty(details))
        {
            return;
        }

        AppendLine(builder, $"Height: {details}");
    }

    private static void AppendLine(StringBuilder builder, string line)
    {
        if (builder.Length > 0)
        {
            builder.AppendLine();
        }

        builder.Append(line);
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
