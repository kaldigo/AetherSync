using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.Services.Mediator;
using LightlessSync.API.Data;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class PerformanceSettingsTab
{
    private readonly SettingsContext _ctx;
    private string? _scrollTarget = null;

    private static readonly string[] _sectionOrder =
    [
        "Warnings",
        "Auto Pause",
        "Texture Optimization",
        "Model Optimization",
        "Whitelisted UIDs",
    ];

    private static readonly InfoCalloutStyle SettingsCardInfoCalloutStyle = new()
    {
        TopSpacing = 0f,
        BottomSpacing = 0f,
        PaddingX = 14f,
        PaddingY = 12f,
    };

    private string _uidToAddForIgnore = string.Empty;
    private int _selectedEntry = -1;

    public PerformanceSettingsTab(SettingsContext ctx)
    {
        _ctx = ctx;
    }

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Warnings" => "performance indicator warning threshold vram triangles tris permissions",
            "Auto Pause" => "pause auto pause performance limiter combat gpose",
            "Texture Optimization" => OptimizationSettingsPanel.GetSearchSectionKeywords(OptimizationPanelSection.Texture),
            "Model Optimization" => OptimizationSettingsPanel.GetSearchSectionKeywords(OptimizationPanelSection.Model),
            "Whitelisted UIDs" => "whitelist uid ignore trusted performance warnings",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Warnings" =>
            [
                SettingsSearchTarget.Create("Performance indicator", "indicator compact stats alias vram triangles threshold"),
                SettingsSearchTarget.Create("Threshold warnings", "warning preferred permissions thresholds"),
                SettingsSearchTarget.Create("Warning thresholds", "vram triangle threshold mib thousand triangles"),
            ],
            "Auto Pause" =>
            [
                SettingsSearchTarget.Create("Safety pauses", "combat bard performing instance duty auto pause sync"),
                SettingsSearchTarget.Create("Threshold based auto pause", "vram triangle threshold preferred permissions pause"),
            ],
            "Texture Optimization" => OptimizationSettingsPanel.GetSearchTargets(OptimizationPanelSection.Texture),
            "Model Optimization" => OptimizationSettingsPanel.GetSearchTargets(OptimizationPanelSection.Model),
            "Whitelisted UIDs" =>
            [
                SettingsSearchTarget.Create("Whitelist entries", "uid ignore performance warnings auto pause trusted"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _scrollTarget = label;
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "Performance";

        var section = ResolveSection(unifiedSection);
        var accent = GetSectionColor(section);
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        MarkAnchor(section);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        switch (section)
        {
            case "Warnings":
                DrawWarningsSection();
                break;
            case "Auto Pause":
                DrawAutoPauseSection();
                break;
            case "Texture Optimization":
                _ctx.OptimizationSettingsPanel.DrawSettingsSection(OptimizationPanelSection.Texture);
                break;
            case "Model Optimization":
                _ctx.OptimizationSettingsPanel.DrawSettingsSection(OptimizationPanelSection.Model);
                break;
            case "Whitelisted UIDs":
                DrawWhitelistSection();
                break;
        }
    }

    private void MarkAnchor(string label)
    {
        if (string.Equals(_scrollTarget, label, StringComparison.Ordinal))
        {
            ImGui.SetScrollHereY(0f);
            _scrollTarget = null;
        }
    }

    private static string ResolveSection(string? unifiedSection)
        => _sectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _sectionOrder[0];

    private static Vector4 GetSectionColor(string section)
        => section switch
        {
            "Texture Optimization" => UIColors.Get("LightlessYellow"),
            "Model Optimization" => UIColors.Get("LightlessOrange"),
            "Whitelisted UIDs" => UIColors.Get("LightlessBlue"),
            _ => UIColors.Get("LightlessPurple"),
        };

    private void DrawWarningsSection()
    {
        var showPerformanceIndicator = _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceIndicator;
        var showCompactStats = _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceUsageNextToName;
        var warnOnExceedingThresholds = _ctx.PlayerPerformanceConfigService.Current.WarnOnExceedingThresholds;
        var warnOnPreferredPermissions = _ctx.PlayerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds;
        var warningVramThreshold = _ctx.PlayerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB;
        var warningTriangleThreshold = _ctx.PlayerPerformanceConfigService.Current.TrisWarningThresholdThousands;

        DrawPerformanceIndicatorCard(ref showPerformanceIndicator, ref showCompactStats);
        DrawWarningBehaviorCard(ref warnOnExceedingThresholds, ref warnOnPreferredPermissions);
        DrawWarningThresholdsCard(ref warningVramThreshold, ref warningTriangleThreshold,
            showPerformanceIndicator || warnOnExceedingThresholds);
    }

    private void DrawPerformanceIndicatorCard(ref bool showPerformanceIndicator, ref bool showCompactStats)
    {
        const string title = "Performance indicator";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##show-performance-indicator", ref showPerformanceIndicator))
        {
            _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceIndicator = showPerformanceIndicator;
            _ctx.PlayerPerformanceConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Shows a performance indicator when players exceed the warning thresholds in Lightless UI.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!showPerformanceIndicator))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##show-performance-stats-next-to-alias",
                "Show performance stats next to alias",
                ref showCompactStats,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.ShowPerformanceUsageNextToName = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Adds approximate VRAM usage and triangle count next to the pair alias.",
            "Requires the performance indicator to stay enabled.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawWarningBehaviorCard(ref bool warnOnExceedingThresholds, ref bool warnOnPreferredPermissions)
    {
        const string title = "Threshold warnings";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##warn-on-exceeding-thresholds", ref warnOnExceedingThresholds))
        {
            _ctx.PlayerPerformanceConfigService.Current.WarnOnExceedingThresholds = warnOnExceedingThresholds;
            _ctx.PlayerPerformanceConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Prints a warning in chat once per session for players that exceed the configured thresholds.",
            "Players with preferred permissions are excluded unless the option below is enabled.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        using (ImRaii.Disabled(!warnOnExceedingThresholds))
        {
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##warn-on-preferred-permissions",
                "Warn also on players with preferred permissions",
                ref warnOnPreferredPermissions,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.WarnOnPreferredPermissionsExceedingThresholds = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Also shows warnings and indicators for players where you enabled preferred permissions.",
            "If warnings are disabled above, this option has no effect.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawWarningThresholdsCard(ref int warningVramThreshold, ref int warningTriangleThreshold, bool enabled)
    {
        const string title = "Warning thresholds";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        using (ImRaii.Disabled(!enabled))
        {
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##warning-vram-threshold",
                "Warning VRAM threshold",
                "(MiB)",
                ref warningVramThreshold,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.VRAMSizeWarningThresholdMiB = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##warning-triangle-threshold",
                "Warning triangle threshold",
                "(thousand triangles)",
                ref warningTriangleThreshold,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.TrisWarningThresholdThousands = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "VRAM threshold: limit in MiB of approximate VRAM usage needed to trigger the warning or indicator. Default: 375 MiB.",
            "Triangle threshold: limit in approximate used triangles from mods needed to trigger the warning or indicator. Default: 165 thousand.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAutoPauseSection()
    {
        var pauseInCombat = _ctx.PlayerPerformanceConfigService.Current.PauseInCombat;
        var pauseWhilePerforming = _ctx.PlayerPerformanceConfigService.Current.PauseWhilePerforming;
        var pauseInInstanceDuty = _ctx.PlayerPerformanceConfigService.Current.PauseInInstanceDuty;
        var autoPauseThresholds = _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds;
        var autoPausePreferredPermissions = _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersWithPreferredPermissionsExceedingThresholds;
        var autoPauseVramThreshold = _ctx.PlayerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB;
        var autoPauseTriangleThreshold = _ctx.PlayerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands;
        var autoPauseExpirationHours = _ctx.PlayerPerformanceConfigService.Current.AutoPauseExpirationHours;
        var autoPauseGracePeriodMinutes = _ctx.PlayerPerformanceConfigService.Current.AutoPauseGracePeriodMinutes;

        DrawAutoPauseSafetyCard(ref pauseInCombat, ref pauseWhilePerforming, ref pauseInInstanceDuty);
        DrawAutoPauseThresholdCard(
            ref autoPauseThresholds,
            ref autoPausePreferredPermissions,
            ref autoPauseVramThreshold,
            ref autoPauseTriangleThreshold,
            ref autoPauseExpirationHours,
            ref autoPauseGracePeriodMinutes);
        DrawAutoPauseManagementCard();
        DrawAutoPauseHistoryCard();
    }

    private void DrawAutoPauseSafetyCard(ref bool pauseInCombat, ref bool pauseWhilePerforming, ref bool pauseInInstanceDuty)
    {
        const string title = "Safety pauses";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##auto-pause-in-combat",
            "Auto pause sync while in combat",
            ref pauseInCombat,
            value =>
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseInCombat = value;
                _ctx.PlayerPerformanceConfigService.Save();
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##auto-pause-while-performing",
            "Auto pause sync while performing as Bard",
            ref pauseWhilePerforming,
            value =>
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseWhilePerforming = value;
                _ctx.PlayerPerformanceConfigService.Save();
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##auto-pause-in-instance-duty",
            "Auto pause sync while in instances and duties",
            ref pauseInInstanceDuty,
            value =>
            {
                _ctx.PlayerPerformanceConfigService.Current.PauseInInstanceDuty = value;
                _ctx.PlayerPerformanceConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Combat and performance auto pause are strongly recommended. Disabling them increases crash risk while mods load mid action.",
            "Instance and duty pause stops syncing while you are inside duties. You may need to leave the duty to resync again.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAutoPauseThresholdCard(
        ref bool autoPauseThresholds,
        ref bool autoPausePreferredPermissions,
        ref int autoPauseVramThreshold,
        ref int autoPauseTriangleThreshold,
        ref int autoPauseExpirationHours,
        ref int autoPauseGracePeriodMinutes)
    {
        const string title = "Threshold based auto pause";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        if (UiSharedService.ToggleSwitch("##auto-pause-thresholds", ref autoPauseThresholds))
        {
            _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersExceedingThresholds = autoPauseThresholds;
            _ctx.PlayerPerformanceConfigService.Save();
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Automatically pauses players without preferred permissions when they exceed the thresholds below.",
            "This does not automatically unpause them later unless you setup the timed auto pause.");

        using (ImRaii.Disabled(!autoPauseThresholds))
        {
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##auto-pause-preferred-permissions",
                "Automatically pause players with preferred permissions",
                ref autoPausePreferredPermissions,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.AutoPausePlayersWithPreferredPermissionsExceedingThresholds = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##auto-pause-vram-threshold",
                "Auto pause VRAM threshold",
                "(MiB)",
                ref autoPauseVramThreshold,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.VRAMSizeAutoPauseThresholdMiB = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##auto-pause-triangle-threshold",
                "Auto pause triangle threshold",
                "(thousand triangles)",
                ref autoPauseTriangleThreshold,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.TrisAutoPauseThresholdThousands = value;
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##auto-pause-expiration-hours",
                "Auto pause duration",
                "(hour(s), 0 = permanent)",
                ref autoPauseExpirationHours,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.AutoPauseExpirationHours = Math.Max(0, value);
                    _ctx.PlayerPerformanceConfigService.Save();
                });

            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawIntInputRow(
                layout.ContentStartX,
                layout.ContentWidth,
                "##auto-pause-grace-period",
                "Unpause grace period",
                "(minute(s), 0 = off)",
                ref autoPauseGracePeriodMinutes,
                value =>
                {
                    _ctx.PlayerPerformanceConfigService.Current.AutoPauseGracePeriodMinutes = Math.Max(0, value);
                    _ctx.PlayerPerformanceConfigService.Save();
                });
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "VRAM threshold: when a loading player exceeds this amount, Lightless pauses the synced player. Default: 550 MiB.",
            "Triangle threshold: when a loading player exceeds this amount, Lightless pauses the synced player. Default: 250 thousand.",
            "Auto pause duration: how many hour(s) a player should stay paused after being auto-paused. Set to 0 to keep them paused until you unpause them manually.",
            "Unpause grace period: after you unpause a player, they will not be auto-paused again for this many minute(s) even if they exceed the thresholds. Set to 0 to disable.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAutoPauseManagementCard()
    {
        const string title = "Active timed auto-pauses";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var autoPausedPlayers = _ctx.PlayerPerformanceConfigService.Current.AutoPausedPlayers;
        if (autoPausedPlayers.Count == 0)
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            ImGui.TextDisabled("No player(s) are currently auto-paused with a timer.");
        }
        else
        {
            var now = DateTime.UtcNow;
            var playersList = autoPausedPlayers.ToList();
            for (int i = 0; i < playersList.Count; i++)
            {
                var (uid, expiration) = playersList[i];
                var remaining = expiration - now;
                var remainingStr = remaining.TotalSeconds > 0 
                    ? $"{(int)remaining.TotalHours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}" 
                    : "Expired (waiting for check)";

                var historyEntry = _ctx.PlayerPerformanceConfigService.Current.AutoPauseHistory
                    .LastOrDefault(x => string.Equals(x.UID, uid, StringComparison.Ordinal));
                var displayName = historyEntry != null && !string.IsNullOrEmpty(historyEntry.PlayerName) 
                    ? $"{historyEntry.PlayerName} ({uid})" 
                    : uid;

                ImGui.AlignTextToFramePadding();
                ImGui.SetCursorPosX(layout.ContentStartX);
                ImGui.TextUnformatted(displayName);

                var remainingStrWidth = ImGui.CalcTextSize(remainingStr).X;
                var buttonWidth = 100f * layout.Scale;
                var spaceBetween = 10f * layout.Scale;
                
                var buttonStartX = layout.ContentStartX + layout.ContentWidth - buttonWidth;
                var timeStartX = buttonStartX - spaceBetween - remainingStrWidth;

                ImGui.SameLine();
                ImGui.SetCursorPosX(timeStartX);
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(remainingStr);
                
                ImGui.SameLine();
                ImGui.SetCursorPosX(buttonStartX);
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Unlock, "Unpause##" + uid, buttonWidth))
                {
                    _ctx.Mediator.Publish(new UnpauseMessage(new UserData(uid, Alias: null, IsAdmin: false, IsModerator: false, HasVanity: false, TextColorHex: null, TextGlowColorHex: null)));
                    autoPausedPlayers.Remove(uid);
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                if (historyEntry != null && !string.IsNullOrEmpty(historyEntry.Reason))
                {
                    ImGui.SetCursorPosX(layout.ContentStartX);
                    ImGui.TextDisabled(historyEntry.Reason);
                }
                
                AddSettingsCardSectionSpacing(layout.ContentStartX);

                if (i < playersList.Count - 1)
                {
                    ImGui.Separator();
                    AddSettingsCardSectionSpacing(layout.ContentStartX);
                }
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Shows players currently paused by the performance thresholds and their remaining time.",
            "Timed pauses are cleared automatically when the timer expires or if you manually unpause them.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAutoPauseHistoryCard()
    {
        const string title = "Recent triggered auto-pause";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var history = _ctx.PlayerPerformanceConfigService.Current.AutoPauseHistory;
        
        if (history.Count > 0)
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear History", 140f * layout.Scale))
            {
                history.Clear();
                _ctx.PlayerPerformanceConfigService.Save();
            }
            AddSettingsCardSectionSpacing(layout.ContentStartX);
        }

        if (history.Count == 0)
        {
            ImGui.SetCursorPosX(layout.ContentStartX);
            ImGui.TextDisabled("No recent auto-pause events recorded.");
        }
        else
        {
            for (var i = 0; i < history.Count; i++)
            {
                var entry = history[i];
                ImGui.AlignTextToFramePadding();
                ImGui.SetCursorPosX(layout.ContentStartX);
                ImGui.TextUnformatted($"{entry.PlayerName} ({entry.UID})");
                
                var timeStr = entry.Timestamp.ToLocalTime().ToString("g");
                var timeWidth = ImGui.CalcTextSize(timeStr).X;
                var buttonWidth = 100f * layout.Scale;
                var spaceBetween = 10f * layout.Scale;
                
                var buttonStartX = layout.ContentStartX + layout.ContentWidth - buttonWidth;
                var timeStartX = buttonStartX - spaceBetween - timeWidth;

                ImGui.SameLine();
                ImGui.SetCursorPosX(timeStartX);
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(timeStr);

                ImGui.SameLine();
                ImGui.SetCursorPosX(buttonStartX);
                if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Unlock, "Unpause##hist" + entry.UID + entry.Timestamp.Ticks, buttonWidth))
                {
                    _ctx.Mediator.Publish(new UnpauseMessage(new UserData(entry.UID, Alias: null, IsAdmin: false, IsModerator: false, HasVanity: false, TextColorHex: null, TextGlowColorHex: null)));

                    if (_ctx.PlayerPerformanceConfigService.Current.AutoPausedPlayers.Remove(entry.UID))
                    {
                        _ctx.PlayerPerformanceConfigService.Save();
                    }
                }
                
                if (!string.IsNullOrEmpty(entry.Reason))
                {
                    ImGui.SetCursorPosX(layout.ContentStartX);
                    ImGui.TextDisabled(entry.Reason);
                }
                AddSettingsCardSectionSpacing(layout.ContentStartX);

                if (i < history.Count - 1)
                {
                    ImGui.Separator();
                    AddSettingsCardSectionSpacing(layout.ContentStartX);
                }
            }
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Shows a log of the most recent auto-pause events triggered by performance thresholds.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawWhitelistSection()
    {
        const string title = "Whitelist entries";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Entries in this list are ignored for performance warnings and automatic pause checks.",
            "Hint: UIDs are case sensitive.");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.SetCursorPosX(layout.ContentStartX);
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        ImGui.InputText("##ignoreuid", ref _uidToAddForIgnore, 20);
        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrEmpty(_uidToAddForIgnore)))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Plus, "Add UID/Vanity ID to whitelist"))
            {
                if (!_ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.Contains(_uidToAddForIgnore, StringComparer.Ordinal))
                {
                    _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.Add(_uidToAddForIgnore);
                    _ctx.PlayerPerformanceConfigService.Save();
                }

                _uidToAddForIgnore = string.Empty;
            }
        }

        var playerList = _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore;
        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.SetCursorPosX(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(320f * ImGuiHelpers.GlobalScale, layout.ContentWidth));
        using (var listBox = ImRaii.ListBox("UID whitelist"))
        {
            if (listBox)
            {
                for (var i = 0; i < playerList.Count; i++)
                {
                    var shouldBeSelected = _selectedEntry == i;
                    if (ImGui.Selectable(playerList[i] + "##" + i, shouldBeSelected))
                    {
                        _selectedEntry = i;
                    }
                }
            }
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.SetCursorPosX(layout.ContentStartX);
        using (ImRaii.Disabled(_selectedEntry == -1))
        {
            if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Delete selected UID"))
            {
                _ctx.PlayerPerformanceConfigService.Current.UIDsToIgnore.RemoveAt(_selectedEntry);
                _selectedEntry = -1;
                _ctx.PlayerPerformanceConfigService.Save();
            }
        }

        EndSettingsCard(title, accent, layout);
    }

    private static void DrawNestedToggleRow(float contentStartX, string id, string label, ref bool value, Action<bool> onChanged)
    {
        var scale = ImGuiHelpers.GlobalScale;
        ImGui.SetCursorPosX(contentStartX);
        if (UiSharedService.ToggleSwitch(id, ref value))
        {
            onChanged(value);
        }

        ImGui.SameLine(0f, 10f * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
    }

    private static void DrawIntInputRow(
        float contentStartX,
        float contentWidth,
        string id,
        string label,
        string suffix,
        ref int value,
        Action<int> onChanged)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var inputWidth = MathF.Min(contentWidth * 0.36f, 150f * scale);

        ImGui.SetCursorPosX(contentStartX);
        ImGui.SetNextItemWidth(inputWidth);
        if (ImGui.InputInt(id, ref value))
        {
            onChanged(value);
        }

        ImGui.SameLine(0f, 10f * scale);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);

        ImGui.SameLine(0f, 6f * scale);
        ImGui.TextDisabled(suffix);
    }

    private readonly record struct SettingsCardLayout(
        SettingsCardStyle Style,
        Vector2 Min,
        float Width,
        float Scale,
        float ContentStartX,
        float ContentWidth);

    private static SettingsCardLayout BeginSettingsCard(string title)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = new SettingsCardStyle();
        var min = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var contentInsetX = style.ContentInsetX * scale;
        var contentWidth = MathF.Max(1f, width - (contentInsetX * 2f));
        var contentStartX = ImGui.GetCursorPosX() + contentInsetX;

        ImGui.Dummy(new Vector2(0f, SettingsCard.CalcHeaderReserve(title, style)));
        ImGui.SetCursorPosX(contentStartX);
        return new SettingsCardLayout(style, min, width, scale, contentStartX, contentWidth);
    }

    private void EndSettingsCard(string title, Vector4 accent, in SettingsCardLayout layout)
    {
        ImGui.Dummy(new Vector2(0f, layout.Style.BottomPadding * layout.Scale));
        var cardMax = new Vector2(layout.Min.X + layout.Width, ImGui.GetItemRectMax().Y);
        _ctx.RegisterSearchHighlight(title, accent, layout.Min, cardMax);
        SettingsCardScope.DrawBackgroundCard(title, accent, layout.Min, cardMax, layout.Style);
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw("INFO", sections, UIColors.Get("LightlessPurpleActive"), contentWidth, SettingsCardInfoCalloutStyle);
    }
}
