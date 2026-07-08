using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Utils;

namespace LightlessSync.UI.Settings.Tabs;

public sealed partial class PerformanceSettingsTab
{
    private string _heightUidToAddForIgnore = string.Empty;
    private int _selectedHeightEntry = -1;

    private const string HeightPauseSearchKeywords = "height pause auto pause scale glamourer threshold percent fixed centimeters meters inches feet preferred permissions notification whitelist uid vanity ignore";

    private static SettingsSearchTarget[] GetHeightPauseSearchTargets()
        =>
        [
            SettingsSearchTarget.Create("Height threshold warnings", "height warning preferred permissions threshold"),
            SettingsSearchTarget.Create("Height threshold based auto pause", "height pause preferred permissions notification"),
            SettingsSearchTarget.Create("Auto pause height threshold", "height percent vanilla max scale"),
            SettingsSearchTarget.Create("Auto pause fixed height threshold", "height centimeters meters inches feet fixed"),
            SettingsSearchTarget.Create("Height whitelist entries", "height whitelist ignore"),
        ];

    private void DrawHeightPauseSection()
    {
        DrawHeightThresholdsCard();
        DrawHeightWhitelistCard();
    }

    private void DrawHeightThresholdsCard()
    {
        const string title = "Height threshold based auto pause";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        var config = _ctx.PlayerPerformanceConfigService.Current;
        var warnOnHeightThresholds = config.WarnOnExceedingHeightThresholds;
        var warnOnPreferredPermissions = config.WarnOnPreferredPermissionsExceedingHeightThresholds;
        var autoPauseHeightThresholds = config.AutoPausePlayersExceedingHeightThresholds;
        var autoPausePreferredPermissions = config.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds;
        var notifyOnHeightAutoPause = config.NotifyOnHeightAutoPause;
        var useFixedHeightThreshold = config.HeightAutoPauseUseFixedHeightThreshold;
        var heightAutoPauseThresholdPercent = config.HeightAutoPauseThresholdPercentV2;
        var heightAutoPauseFixedHeightCentimeters = config.HeightAutoPauseFixedHeightCentimetersV2;
        var fixedHeightUnit = config.HeightAutoPauseFixedHeightUnit;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##warn-on-height-thresholds",
            "Height threshold warnings",
            ref warnOnHeightThresholds,
            value =>
            {
                config.WarnOnExceedingHeightThresholds = value;
                _ctx.PlayerPerformanceConfigService.Save();
            });

        using (ImRaii.Disabled(!warnOnHeightThresholds))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##warn-on-height-preferred-permissions",
                "Warn also on players with preferred permissions",
                ref warnOnPreferredPermissions,
                value =>
                {
                    config.WarnOnPreferredPermissionsExceedingHeightThresholds = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##auto-pause-height-thresholds",
            "Height threshold based auto pause",
            ref autoPauseHeightThresholds,
            value =>
            {
                config.AutoPausePlayersExceedingHeightThresholds = value;
                _ctx.PlayerPerformanceConfigService.Save();
            });

        using (ImRaii.Disabled(!autoPauseHeightThresholds))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##auto-pause-height-preferred-permissions",
                "Automatically pause players with preferred permissions",
                ref autoPausePreferredPermissions,
                value =>
                {
                    config.AutoPausePlayersWithPreferredPermissionsExceedingHeightThresholds = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##notify-on-height-auto-pause",
                "Height auto pause notifications",
                ref notifyOnHeightAutoPause,
                value =>
                {
                    config.NotifyOnHeightAutoPause = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        var heightChecksEnabled = warnOnHeightThresholds || autoPauseHeightThresholds;
        using (ImRaii.Disabled(!heightChecksEnabled))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##height-auto-pause-fixed-height-threshold",
                "Use fixed height threshold",
                ref useFixedHeightThreshold,
                value =>
                {
                    config.HeightAutoPauseUseFixedHeightThreshold = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            using (ImRaii.Disabled(useFixedHeightThreshold))
            {
                DrawIntInputRow(
                    layout.ContentStartX,
                    layout.ContentWidth,
                    "##auto-pause-height-threshold",
                    "Auto pause height threshold",
                    "(% of vanilla max)",
                    ref heightAutoPauseThresholdPercent,
                    value =>
                    {
                        config.HeightAutoPauseThresholdPercentV2 = Math.Max(100, value);
                        _ctx.PlayerPerformanceConfigService.Save();
                    });
            }

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            using (ImRaii.Disabled(!useFixedHeightThreshold))
            {
                DrawFixedHeightUnitRow(
                    layout.ContentStartX,
                    layout.ContentWidth,
                    ref fixedHeightUnit,
                    value =>
                    {
                        config.HeightAutoPauseFixedHeightUnit = value;
                        _ctx.PlayerPerformanceConfigService.Save();
                    });

                AddSettingsCardSectionSpacing(layout.ContentStartX);
                DrawFixedHeightThresholdInputRow(
                    layout.ContentStartX,
                    layout.ContentWidth,
                    fixedHeightUnit,
                    ref heightAutoPauseFixedHeightCentimeters,
                    value =>
                    {
                        config.HeightAutoPauseFixedHeightCentimetersV2 = Math.Max(1, value);
                        _ctx.PlayerPerformanceConfigService.Save();
                    });
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Height threshold: when a loading pair exceeds this percent of their race, clan and gender vanilla max height, Lightless warns or pauses the synced pair. Default: 300%.",
            "Fixed height threshold: when enabled, the height threshold uses a fixed physical height instead of percent. Default: 350 cm.",
            "Pairs with preferred permissions are excluded from warnings and auto pause unless the matching option above is enabled.",
            "Auto pause duration and unpause grace period are configured in Auto Pause Timing.");

        EndSettingsCard(title, accent, layout);
    }

    private static void DrawFixedHeightUnitRow(
        float contentStartX,
        float contentWidth,
        ref HeightThresholdUnit unit,
        Action<HeightThresholdUnit> onChanged)
    {
        var selectedIndex = Array.IndexOf(HeightThresholdUnits.Units, unit);
        if (selectedIndex < 0)
        {
            selectedIndex = 0;
            unit = HeightThresholdUnits.Units[selectedIndex];
            onChanged(unit);
        }

        ImGui.SetCursorPosX(contentStartX);
        ImGui.SetNextItemWidth(GetSettingsCardInputWidth(contentWidth));
        if (UiSharedService.Combo(
                "##auto-pause-fixed-height-unit",
                ref selectedIndex,
                HeightThresholdUnits.UnitLabels,
                HeightThresholdUnits.Units.Length))
        {
            unit = HeightThresholdUnits.Units[selectedIndex];
            onChanged(unit);
        }

        DrawSettingsCardRowLabel("Fixed height unit");
    }

    private static void DrawFixedHeightThresholdInputRow(
        float contentStartX,
        float contentWidth,
        HeightThresholdUnit unit,
        ref int centimeters,
        Action<int> onChanged)
    {
        var value = HeightThresholdUnits.ToDisplayValue(centimeters, unit);

        ImGui.SetCursorPosX(contentStartX);
        ImGui.SetNextItemWidth(GetSettingsCardInputWidth(contentWidth));
        if (ImGui.InputFloat("##auto-pause-fixed-height-threshold", ref value, 0f, 0f, HeightThresholdUnits.GetInputFormat(unit)))
        {
            centimeters = HeightThresholdUnits.ToCentimeters(value, unit);
            onChanged(centimeters);
        }

        DrawSettingsCardRowLabel("Auto pause fixed height threshold", $"({HeightThresholdUnits.GetSuffix(unit)})");
    }

    private void DrawHeightWhitelistCard()
    {
        const string title = "Height whitelist entries";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Entries in this list are ignored only for height threshold warnings and height automatic pause checks.",
            "The normal performance whitelist does not suppress height checks.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawWhitelistEditor(
            layout.ContentStartX,
            layout.ContentWidth,
            "##ignoreheightuid",
            "Height UID whitelist",
            _ctx.PlayerPerformanceConfigService.Current.HeightAutoPauseIgnoredUIDs,
            ref _heightUidToAddForIgnore,
            ref _selectedHeightEntry);

        EndSettingsCard(title, accent, layout);
    }
}
