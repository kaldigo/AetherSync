using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class PerformanceSettingsTab
{
    private readonly SettingsContext _ctx;

    // Navigation state
    private string? _performanceScrollTarget = null;
    private string? _performanceOpenTreeTarget = null;

    // Whitelist state
    private string _uidToAddForIgnore = string.Empty;
    private int _selectedEntry = -1;

    // Tree labels
    private const string PerformanceWarningsLabel = "Warnings";
    private const string PerformanceAutoPauseLabel = "Auto Pause";
    private const string PerformanceTextureOptimizationLabel = "Texture Optimization";
    private const string PerformanceModelOptimizationLabel = "Model Optimization";

    public PerformanceSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    public void FocusSection(PerformanceSettingsSection section)
    {
        var label = section switch
        {
            PerformanceSettingsSection.TextureOptimization => PerformanceTextureOptimizationLabel,
            PerformanceSettingsSection.ModelOptimization => PerformanceModelOptimizationLabel,
            _ => PerformanceTextureOptimizationLabel,
        };
        _performanceOpenTreeTarget = label;
        _performanceScrollTarget = label;
    }

    public void Draw(ref string lastTab)
    {
        lastTab = "Performance";

        _ctx.UiShared.UnderlinedBigText("Performance Settings", UIColors.Get("LightlessBlue"));
        ImGui.Dummy(new Vector2(10));
        UiSharedService.TextWrapped(
            "The configuration options here are to give you more informed warnings and automation when it comes to other performance-intensive synced players.");

        bool showPerformanceIndicator = _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceIndicator;

        if (BeginPerformanceTree(PerformanceWarningsLabel, UIColors.Get("LightlessPurple")))
        {
            if (ImGui.Checkbox("Show performance indicator", ref showPerformanceIndicator))
            {
                _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceIndicator = showPerformanceIndicator;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "Will show a performance indicator when players exceed defined thresholds in Lightless UI." +
                Environment.NewLine + "Will use warning thresholds.");

            using (ImRaii.Disabled(!showPerformanceIndicator))
            {
                using var indent = ImRaii.PushIndent();
                bool showCompactStats = _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceUsageNextToName;
                if (ImGui.Checkbox("Show performance stats next to alias", ref showCompactStats))
                {
                    _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceUsageNextToName = showCompactStats;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                _ctx.UiShared.DrawHelpText(
                    "Adds a text with approx. VRAM usage and triangle count to the right of pairs alias." +
                    Environment.NewLine + "Requires performance indicator to be enabled.");
            }

            bool warnOnExceedingThresholds = _ctx.PlayerPerformanceConfigService.Current.WarnOnExceedingThresholds;
            if (ImGui.Checkbox("Warn on loading in players exceeding performance thresholds",
                    ref warnOnExceedingThresholds))
            {
                _ctx.PlayerPerformanceConfigService.Current.WarnOnExceedingThresholds = warnOnExceedingThresholds;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "Lightless will print a warning in chat once per session of meeting those people. Will not warn on players with preferred permissions.");
            using (ImRaii.Disabled(!warnOnExceedingThresholds && !showPerformanceIndicator))
            {
                using var indent = ImRaii.PushIndent();
                var warnOnPref = _ctx.PlayerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds;
                if (ImGui.Checkbox("Warn/Indicate also on players with preferred permissions", ref warnOnPref))
                {
                    _ctx.PlayerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds = warnOnPref;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                _ctx.UiShared.DrawHelpText(
                    "Lightless will also print warnings and show performance indicator for players where you enabled preferred permissions. If warning in general is disabled, this will not produce any warnings.");
            }

            using (ImRaii.Disabled(!showPerformanceIndicator && !warnOnExceedingThresholds))
            {
                var vram = _ctx.PlayerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB;
                var tris = _ctx.PlayerPerformanceConfigService.Current.TrisWarningThresholdThousands;
                ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
                if (ImGui.InputInt("Warning VRAM threshold", ref vram))
                {
                    _ctx.PlayerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB = vram;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                ImGui.SameLine();
                ImGui.Text("(MiB)");
                _ctx.UiShared.DrawHelpText(
                    "Limit in MiB of approximate VRAM usage to trigger warning or performance indicator on UI." +
                    UiSharedService.TooltipSeparator
                    + "Default: 375 MiB");
                ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
                if (ImGui.InputInt("Warning Triangle threshold", ref tris))
                {
                    _ctx.PlayerPerformanceConfigService.Current.TrisWarningThresholdThousands = tris;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                ImGui.SameLine();
                ImGui.Text("(thousand triangles)");
                _ctx.UiShared.DrawHelpText(
                    "Limit in approximate used triangles from mods to trigger warning or performance indicator on UI." +
                    UiSharedService.TooltipSeparator
                    + "Default: 165 thousand");
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();

        DrawAutoPauseSection();

        ImGui.Separator();

        _ctx.OptimizationSettingsPanel.DrawSettingsTrees(
            PerformanceTextureOptimizationLabel,
            UIColors.Get("LightlessYellow"),
            PerformanceModelOptimizationLabel,
            UIColors.Get("LightlessOrange"),
            BeginPerformanceTree);

        ImGui.Separator();
        ImGui.Dummy(new Vector2(10));

        DrawWhitelistSection();
    }

    private void DrawAutoPauseSection()
    {
        bool autoPause = _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds;
        bool autoPauseEveryone = _ctx.PlayerPerformanceConfigService.Current
            .AutoPausePlayersWithPreferredPermissionsExceedingThresholds;
        bool autoPauseInDuty = _ctx.PlayerPerformanceConfigService.Current.PauseInInstanceDuty;
        bool autoPauseInCombat = _ctx.PlayerPerformanceConfigService.Current.PauseInCombat;
        bool autoPauseWhilePerforming = _ctx.PlayerPerformanceConfigService.Current.PauseWhilePerforming;

        if (BeginPerformanceTree(PerformanceAutoPauseLabel, UIColors.Get("LightlessPurple")))
        {
            if (ImGui.Checkbox("Auto pause sync while combat", ref autoPauseInCombat))
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseInCombat = autoPauseInCombat;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "AUTO-ENABLED: Your risk of crashing during a fight increases when this is disabled. For example: VFX mods Loading mid fight can cause a crash." +
                Environment.NewLine
                + UiSharedService.TooltipSeparator + "WARNING: DISABLE AT YOUR OWN RISK.");
            if (ImGui.Checkbox("Auto pause sync while in Perfomance as Bard", ref autoPauseWhilePerforming))
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseWhilePerforming = autoPauseWhilePerforming;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "AUTO-ENABLED: Your risk of crashing during a performance increases when this is disabled. For example: Some mods can crash you mid performance" +
                Environment.NewLine
                + UiSharedService.TooltipSeparator + "WARNING: DISABLE AT YOUR OWN RISK.");
            if (ImGui.Checkbox("Auto pause sync while in instances and duties", ref autoPauseInDuty))
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseInInstanceDuty = autoPauseInDuty;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "When enabled, it will automatically pause all players while you are in an instance, such as a dungeon or raid." +
                Environment.NewLine
                + UiSharedService.TooltipSeparator +
                "Warning: You may have to leave the dungeon to resync with people again");

            if (ImGui.Checkbox("Automatically pause players exceeding thresholds", ref autoPause))
            {
                _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds = autoPause;
                _ctx.PlayerPerformanceConfigService.Save();
            }

            _ctx.UiShared.DrawHelpText(
                "When enabled, it will automatically pause all players without preferred permissions that exceed the thresholds defined below." +
                Environment.NewLine
                + "Will print a warning in chat when a player got paused automatically."
                + UiSharedService.TooltipSeparator +
                "Warning: this will not automatically unpause those people again, you will have to do this manually.");
            using (ImRaii.Disabled(!autoPause))
            {
                using var indent = ImRaii.PushIndent();
                if (ImGui.Checkbox("Automatically pause also players with preferred permissions",
                        ref autoPauseEveryone))
                {
                    _ctx.PlayerPerformanceConfigService.Current
                        .AutoPausePlayersWithPreferredPermissionsExceedingThresholds = autoPauseEveryone;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                _ctx.UiShared.DrawHelpText(
                    "When enabled, will automatically pause all players regardless of preferred permissions that exceed thresholds defined below." +
                    UiSharedService.TooltipSeparator +
                    "Warning: this will not automatically unpause those people again, you will have to do this manually.");
                var vramAuto = _ctx.PlayerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB;
                var trisAuto = _ctx.PlayerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands;
                ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
                if (ImGui.InputInt("Auto Pause VRAM threshold", ref vramAuto))
                {
                    _ctx.PlayerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB = vramAuto;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                ImGui.SameLine();
                ImGui.Text("(MiB)");
                _ctx.UiShared.DrawHelpText(
                    "When a loading in player and their VRAM usage exceeds this amount, automatically pauses the synced player." +
                    UiSharedService.TooltipSeparator
                    + "Default: 550 MiB");
                ImGui.SetNextItemWidth(100 * ImGuiHelpers.GlobalScale);
                if (ImGui.InputInt("Auto Pause Triangle threshold", ref trisAuto))
                {
                    _ctx.PlayerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands = trisAuto;
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                ImGui.SameLine();
                ImGui.Text("(thousand triangles)");
                _ctx.UiShared.DrawHelpText(
                    "When a loading in player and their triangle count exceeds this amount, automatically pauses the synced player." +
                    UiSharedService.TooltipSeparator
                    + "Default: 250 thousand");
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawWhitelistSection()
    {
        _ctx.UiShared.UnderlinedBigText("Whitelisted UIDs", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        UiSharedService.TextWrapped(
            "The entries in the list below will be ignored for all warnings and auto pause operations.");
        ImGui.Dummy(new Vector2(10));
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##ignoreuid", ref _uidToAddForIgnore, 20);
        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrEmpty(_uidToAddForIgnore)))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to whitelist"))
            {
                if (!_ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.Contains(_uidToAddForIgnore,
                        StringComparer.Ordinal))
                {
                    _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.Add(_uidToAddForIgnore);
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                _uidToAddForIgnore = string.Empty;
            }
        }

        _ctx.UiShared.DrawHelpText("Hint: UIDs are case sensitive.");
        var playerList = _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore;
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        using (var lb = ImRaii.ListBox("UID whitelist"))
        {
            if (lb)
            {
                for (int i = 0; i < playerList.Count; i++)
                {
                    bool shouldBeSelected = _selectedEntry == i;
                    if (ImGui.Selectable(playerList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedEntry = i;
                    }
                }
            }
        }

        using (ImRaii.Disabled(_selectedEntry == -1))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.RemoveAt(_selectedEntry);
                _selectedEntry = -1;
                _ctx.PlayerPerformanceConfigService.Save();
            }
        }
    }

    private bool BeginPerformanceTree(string label, Vector4 color)
    {
        var shouldForceOpen = string.Equals(_performanceOpenTreeTarget, label, StringComparison.Ordinal);
        if (shouldForceOpen)
        {
            ImGui.SetNextItemOpen(true, ImGuiCond.Always);
        }

        var open = _ctx.UiShared.MediumTreeNode(label, color);
        if (shouldForceOpen)
        {
            _performanceOpenTreeTarget = null;
        }

        if (open && string.Equals(_performanceScrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _performanceScrollTarget = null;
        }

        return open;
    }
}
