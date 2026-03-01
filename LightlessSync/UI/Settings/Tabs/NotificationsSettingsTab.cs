using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class NotificationsSettingsTab
{
    private readonly SettingsContext _ctx;

    public NotificationsSettingsTab(SettingsContext ctx) => _ctx = ctx;

    public void Draw(ref string lastTab)
    {
        lastTab = "Notifications";
        _ctx.UiShared.UnderlinedBigText("Notification System", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        bool useLightlessNotifications = _ctx.ConfigService.Current.UseLightlessNotifications;
        if (ImGui.Checkbox("Use Lightless Notifications", ref useLightlessNotifications))
        {
            _ctx.ConfigService.Current.UseLightlessNotifications = useLightlessNotifications;
            _ctx.ConfigService.Save();
        }

        _ctx.UiShared.DrawHelpText(
            "Enable modern notifications with interactive buttons, animations, and progress tracking. Disable for classic Dalamud toast/chat notifications.");

        ImGuiHelpers.ScaledDummy(5);
        ImGui.Separator();

        if (_ctx.UiShared.MediumTreeNode("Notification Locations", UIColors.Get("LightlessPurple")))
        {
            UiSharedService.ColorTextWrapped("Choose where each notification type appears.", ImGuiColors.DalamudGrey);
            ImGuiHelpers.ScaledDummy(5);

            if (useLightlessNotifications)
            {
                DrawLightlessNotificationLocations();
            }
            else
            {
                DrawClassicNotificationLocations();
            }

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();
        if (useLightlessNotifications)
        {
            DrawBasicSettings();
            DrawAppearanceAndAnimation(useLightlessNotifications);
        }

        if (useLightlessNotifications)
        {
            ImGui.Separator();
            DrawDurationSettings();
        }

        if (useLightlessNotifications)
        {
            ImGui.Separator();
            DrawSoundSettings();
        }

        if (useLightlessNotifications)
        {
            ImGui.Separator();
            DrawSpecificNotificationTypes();
        }
    }

    private void DrawLightlessNotificationLocations()
    {
        var lightlessLocations = GetLightlessNotificationLocations();
        var downloadLocations = GetDownloadNotificationLocations();

        if (ImGui.BeginTable("##NotificationLocationTable", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Notification Type", ImGuiTableColumnFlags.WidthFixed, 200f * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Test", ImGuiTableColumnFlags.WidthFixed, 40f * ImGuiHelpers.GlobalScale);
            ImGui.TableHeadersRow();

            DrawNotificationLocationRow("Info Notifications", "###enhanced_info",
                lightlessLocations, _ctx.ConfigService.Current.LightlessInfoNotification,
                location => { _ctx.ConfigService.Current.LightlessInfoNotification = location; _ctx.ConfigService.Save(); },
                () => _ctx.Mediator.Publish(new NotificationMessage("Test Info",
                    "This is a test info notification to let you know Chocola is cute :3", NotificationType.Info)),
                "Test info notification");

            DrawNotificationLocationRow("Warning Notifications", "###enhanced_warning",
                lightlessLocations, _ctx.ConfigService.Current.LightlessWarningNotification,
                location => { _ctx.ConfigService.Current.LightlessWarningNotification = location; _ctx.ConfigService.Save(); },
                () => _ctx.Mediator.Publish(new NotificationMessage("Test Warning", "This is a test warning notification!",
                    NotificationType.Warning)),
                "Test warning notification");

            DrawNotificationLocationRow("Error Notifications", "###enhanced_error",
                lightlessLocations, _ctx.ConfigService.Current.LightlessErrorNotification,
                location => { _ctx.ConfigService.Current.LightlessErrorNotification = location; _ctx.ConfigService.Save(); },
                () => _ctx.Mediator.Publish(new NotificationMessage("Test Error", "This is a test error notification!",
                    NotificationType.Error)),
                "Test error notification");

            DrawNotificationLocationRow("Pair Request Notifications", "###enhanced_pairrequest",
                lightlessLocations, _ctx.ConfigService.Current.LightlessPairRequestNotification,
                location => { _ctx.ConfigService.Current.LightlessPairRequestNotification = location; _ctx.ConfigService.Save(); },
                () => _ctx.Mediator.Publish(new PairRequestReceivedMessage("test-uid-123", "Test User wants to pair with you.")),
                "Test pair request notification");

            DrawNotificationLocationRow("Download Progress Notifications", "###enhanced_download",
                downloadLocations, _ctx.ConfigService.Current.LightlessDownloadNotification,
                location => { _ctx.ConfigService.Current.LightlessDownloadNotification = location; _ctx.ConfigService.Save(); },
                () => _ctx.Mediator.Publish(new PairDownloadStatusMessage(
                    [
                        ("Player One", 0.35f, "downloading"),
                        ("Player Two", 0.75f, "downloading"),
                        ("Player Three", 1.0f, "downloading")
                    ],
                    2
                )),
                "Test download progress notification");

            DrawNotificationLocationRow("Performance Notifications", "###enhanced_performance",
                lightlessLocations, _ctx.ConfigService.Current.LightlessPerformanceNotification,
                location => { _ctx.ConfigService.Current.LightlessPerformanceNotification = location; _ctx.ConfigService.Save(); },
                () =>
                {
                    var testUserData = new UserData("TEST123", "TestUser", false, false, false, null, null);
                    _ctx.Mediator.Publish(new PerformanceNotificationMessage(
                        "Test Player (TestUser) exceeds performance threshold(s)",
                        "Player Test Player (TestUser) exceeds your configured VRAM warning threshold\n500 MB/300 MB",
                        testUserData,
                        false,
                        "Test Player"
                    ));
                },
                "Test performance notification");

            ImGui.EndTable();
        }

        ImGuiHelpers.ScaledDummy(5);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear All Notifications"))
        {
            _ctx.Mediator.Publish(new ClearAllNotificationsMessage());
        }
        _ctx.UiShared.DrawHelpText("Dismiss all active notifications immediately.");
    }

    private void DrawNotificationLocationRow(string label, string id, NotificationLocation[] locations,
        NotificationLocation current, Action<NotificationLocation> onChanged, Action onTest, string testTooltip)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        
        ImGui.TableSetColumnIndex(1);
        ImGui.SetNextItemWidth(-1);
        _ctx.UiShared.DrawCombo(id, locations, GetNotificationLocationLabel, onChanged, current);
        
        ImGui.TableSetColumnIndex(2);
        var availableWidth = ImGui.GetContentRegionAvail().X;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            if (ImGui.Button($"{FontAwesomeIcon.Play.ToIconString()}##{id}_test", new Vector2(availableWidth, 0)))
            {
                onTest();
            }
        }
        UiSharedService.AttachToolTip(testTooltip);
    }

    private void DrawClassicNotificationLocations()
    {
        var classicLocations = GetClassicNotificationLocations();
        ImGui.Indent();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Info Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###info", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.InfoNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.InfoNotification);

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Warning Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###warning", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.WarningNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.WarningNotification);

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Error Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###error", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.ErrorNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.ErrorNotification);

        ImGui.Unindent();
    }

    private void DrawBasicSettings()
    {
        if (_ctx.UiShared.MediumTreeNode("Basic Settings", UIColors.Get("LightlessPurple")))
        {
            int maxNotifications = _ctx.ConfigService.Current.MaxSimultaneousNotifications;
            if (ImGui.SliderInt("Max Simultaneous Notifications", ref maxNotifications, 1, 10))
            {
                _ctx.ConfigService.Current.MaxSimultaneousNotifications = Math.Clamp(maxNotifications, 1, 10);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.MaxSimultaneousNotifications = 5;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (5).");
            _ctx.UiShared.DrawHelpText("Maximum number of notifications that can be shown at once.");

            bool showTimestamp = _ctx.ConfigService.Current.ShowNotificationTimestamp;
            if (ImGui.Checkbox("Show Timestamps", ref showTimestamp))
            {
                _ctx.ConfigService.Current.ShowNotificationTimestamp = showTimestamp;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("Display the time when each notification was created.");

            bool dismissOnClick = _ctx.ConfigService.Current.DismissNotificationOnClick;
            if (ImGui.Checkbox("Dismiss on Click", ref dismissOnClick))
            {
                _ctx.ConfigService.Current.DismissNotificationOnClick = dismissOnClick;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("Click anywhere on a notification to dismiss it. Notifications with action buttons (like pair requests) are excluded.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawAppearanceAndAnimation(bool useLightlessNotifications)
    {
        if (!useLightlessNotifications) return;

        ImGui.Separator();
        if (_ctx.UiShared.MediumTreeNode("Appearance & Animation", UIColors.Get("LightlessPurple")))
        {
            float opacity = _ctx.ConfigService.Current.NotificationOpacity;
            if (ImGui.SliderFloat("Notification Opacity", ref opacity, 0.1f, 1.0f, "%.2f"))
            {
                _ctx.ConfigService.Current.NotificationOpacity = Math.Clamp(opacity, 0.1f, 1.0f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationOpacity = 0.95f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (0.95).");
            _ctx.UiShared.DrawHelpText("Transparency level of notification windows.");

            ImGui.Spacing();
            ImGui.TextUnformatted("Size & Layout");

            float notifWidth = _ctx.ConfigService.Current.NotificationWidth;
            if (ImGui.SliderFloat("Notification Width", ref notifWidth, 250f, 600f, "%.0f"))
            {
                _ctx.ConfigService.Current.NotificationWidth = Math.Clamp(notifWidth, 250f, 600f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationWidth = 350f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (350).");
            _ctx.UiShared.DrawHelpText("Width of notification windows.");

            float notifSpacing = _ctx.ConfigService.Current.NotificationSpacing;
            if (ImGui.SliderFloat("Notification Spacing", ref notifSpacing, 0f, 30f, "%.0f"))
            {
                _ctx.ConfigService.Current.NotificationSpacing = Math.Clamp(notifSpacing, 0f, 30f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationSpacing = 8f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (8).");
            _ctx.UiShared.DrawHelpText("Gap between stacked notifications.");

            ImGui.Spacing();
            ImGui.TextUnformatted("Position");

            var currentCorner = _ctx.ConfigService.Current.NotificationCorner;
            if (ImGui.BeginCombo("Notification Position", GetNotificationCornerLabel(currentCorner)))
            {
                foreach (NotificationCorner corner in Enum.GetValues(typeof(NotificationCorner)))
                {
                    bool isSelected = currentCorner == corner;
                    if (ImGui.Selectable(GetNotificationCornerLabel(corner), isSelected))
                    {
                        _ctx.ConfigService.Current.NotificationCorner = corner;
                        _ctx.ConfigService.Save();
                    }
                    if (isSelected)
                        ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
            _ctx.UiShared.DrawHelpText("Choose which corner of the screen notifications appear in.");

            int offsetY = _ctx.ConfigService.Current.NotificationOffsetY;
            if (ImGui.SliderInt("Vertical Offset", ref offsetY, -2500, 2500))
            {
                _ctx.ConfigService.Current.NotificationOffsetY = Math.Clamp(offsetY, -2500, 2500);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationOffsetY = 50;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (50).");
            _ctx.UiShared.DrawHelpText("Distance from the top edge of the screen.");

            int offsetX = _ctx.ConfigService.Current.NotificationOffsetX;
            if (ImGui.SliderInt("Horizontal Offset", ref offsetX, -2500, 2500))
            {
                _ctx.ConfigService.Current.NotificationOffsetX = Math.Clamp(offsetX, -2500, 2500);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationOffsetX = 0;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (0).");
            _ctx.UiShared.DrawHelpText("Move notifications left from the right edge.");

            ImGui.Spacing();
            ImGui.TextUnformatted("Animation Settings");

            float animSpeed = _ctx.ConfigService.Current.NotificationAnimationSpeed;
            if (ImGui.SliderFloat("Animation Speed", ref animSpeed, 1f, 20f, "%.1f"))
            {
                _ctx.ConfigService.Current.NotificationAnimationSpeed = Math.Clamp(animSpeed, 1f, 20f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationAnimationSpeed = 10f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (10).");
            _ctx.UiShared.DrawHelpText("How fast notifications slide in/out. Higher = faster.");

            float slideSpeed = _ctx.ConfigService.Current.NotificationSlideSpeed;
            if (ImGui.SliderFloat("Slide Speed", ref slideSpeed, 1f, 20f, "%.1f"))
            {
                _ctx.ConfigService.Current.NotificationSlideSpeed = Math.Clamp(slideSpeed, 1f, 20f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationSlideSpeed = 10f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (10).");
            _ctx.UiShared.DrawHelpText("How fast notifications slide into position when others disappear. Higher = faster.");

            ImGui.Spacing();
            ImGui.TextUnformatted("Visual Effects");

            float durationBarWidth = _ctx.ConfigService.Current.NotificationDurationBarWidth;
            if (ImGui.SliderFloat("Duration Bar Width", ref durationBarWidth, 1f, 10f, "%.1f"))
            {
                _ctx.ConfigService.Current.NotificationDurationBarWidth = Math.Clamp(durationBarWidth, 1f, 10f);
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                _ctx.ConfigService.Current.NotificationDurationBarWidth = 3f;
                _ctx.ConfigService.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Right click to reset to default (3).");
            _ctx.UiShared.DrawHelpText("Width of the vertical duration indicator bar on the edge.");
            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawDurationSettings()
    {
        if (_ctx.UiShared.MediumTreeNode("Duration Settings", UIColors.Get("LightlessPurple")))
        {
            UiSharedService.ColorTextWrapped("Configure how long each notification type stays visible.", ImGuiColors.DalamudGrey);
            ImGuiHelpers.ScaledDummy(5);

            DrawInfoDurationSlider();
            DrawWarningDurationSlider();
            DrawErrorDurationSlider();
            DrawPairRequestDurationSlider();
            DrawDownloadDurationSlider();
            DrawPerformanceDurationSlider();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawInfoDurationSlider()
    {
        int value = _ctx.ConfigService.Current.InfoNotificationDurationSeconds;
        if (ImGui.SliderInt("Info Duration (seconds)", ref value, 3, 60))
        {
            _ctx.ConfigService.Current.InfoNotificationDurationSeconds = Math.Clamp(value, 3, 60);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.InfoNotificationDurationSeconds = 10;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (10).");
    }

    private void DrawWarningDurationSlider()
    {
        int value = _ctx.ConfigService.Current.WarningNotificationDurationSeconds;
        if (ImGui.SliderInt("Warning Duration (seconds)", ref value, 3, 60))
        {
            _ctx.ConfigService.Current.WarningNotificationDurationSeconds = Math.Clamp(value, 3, 60);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.WarningNotificationDurationSeconds = 15;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (15).");
    }

    private void DrawErrorDurationSlider()
    {
        int value = _ctx.ConfigService.Current.ErrorNotificationDurationSeconds;
        if (ImGui.SliderInt("Error Duration (seconds)", ref value, 3, 120))
        {
            _ctx.ConfigService.Current.ErrorNotificationDurationSeconds = Math.Clamp(value, 3, 120);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.ErrorNotificationDurationSeconds = 20;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (20).");
    }

    private void DrawPairRequestDurationSlider()
    {
        int value = _ctx.ConfigService.Current.PairRequestDurationSeconds;
        if (ImGui.SliderInt("Pair Request Duration (seconds)", ref value, 30, 1800))
        {
            _ctx.ConfigService.Current.PairRequestDurationSeconds = Math.Clamp(value, 30, 1800);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.PairRequestDurationSeconds = 180;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (180).");
    }

    private void DrawDownloadDurationSlider()
    {
        int value = _ctx.ConfigService.Current.DownloadNotificationDurationSeconds;
        if (ImGui.SliderInt("Download Duration (seconds)", ref value, 15, 120))
        {
            _ctx.ConfigService.Current.DownloadNotificationDurationSeconds = Math.Clamp(value, 15, 120);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.DownloadNotificationDurationSeconds = 30;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (30).");
    }

    private void DrawPerformanceDurationSlider()
    {
        int value = _ctx.ConfigService.Current.PerformanceNotificationDurationSeconds;
        if (ImGui.SliderInt("Performance Duration (seconds)", ref value, 5, 120))
        {
            _ctx.ConfigService.Current.PerformanceNotificationDurationSeconds = Math.Clamp(value, 5, 120);
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            _ctx.ConfigService.Current.PerformanceNotificationDurationSeconds = 20;
            _ctx.ConfigService.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default (20).");
    }

    private void DrawSoundSettings()
    {
        if (_ctx.UiShared.MediumTreeNode("Sound Settings", UIColors.Get("LightlessPurple")))
        {
            ImGui.TextUnformatted("Notification Sounds");
            ImGuiHelpers.ScaledDummy(5);

            DrawSoundTable();

            _ctx.UiShared.DrawHelpText(
                "Configure which sounds play for each notification type. Use the play button to preview sounds.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }
    }

    private void DrawSoundTable()
    {
        var soundEffects = new[]
        {
            (1u, "Se1 - Soft chime"), (2u, "Se2 - Higher chime"), (3u, "Se3 - Bell tone"), (4u, "Se4 - Harp tone"),
            (5u, "Se5 - Mechanical click"), (6u, "Se6 - Drum/percussion"), (7u, "Se7 - Metallic chime"),
            (8u, "Se8 - Wooden tone"), (9u, "Se9 - Wind/flute tone"), (11u, "Se10 - Magical sparkle"),
            (12u, "Se11 - Metallic ring"), (13u, "Se12 - Deep thud"), (14u, "Se13 - Tell received ping"),
            (15u, "Se14 - Success fanfare"), (16u, "Se15 - System warning")
        };

        if (ImGui.BeginTable("##SoundTable", 3,
                ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 120 * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Sound", ImGuiTableColumnFlags.WidthStretch, 280 * ImGuiHelpers.GlobalScale);
            ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 120 * ImGuiHelpers.GlobalScale);
            ImGui.TableHeadersRow();

            var soundTypes = new[]
            {
                ("Info", 0, _ctx.ConfigService.Current.CustomInfoSoundId, _ctx.ConfigService.Current.DisableInfoSound, 2u),
                ("Warning", 1, _ctx.ConfigService.Current.CustomWarningSoundId, _ctx.ConfigService.Current.DisableWarningSound, 16u),
                ("Error", 2, _ctx.ConfigService.Current.CustomErrorSoundId, _ctx.ConfigService.Current.DisableErrorSound, 16u),
                ("Pair Request", 3, _ctx.ConfigService.Current.PairRequestSoundId, _ctx.ConfigService.Current.DisablePairRequestSound, 5u),
                ("Performance", 4, _ctx.ConfigService.Current.PerformanceSoundId, _ctx.ConfigService.Current.DisablePerformanceSound, 16u)
            };

            foreach (var (typeName, typeIndex, currentSoundId, isDisabled, defaultSoundId) in soundTypes)
            {
                ImGui.TableNextRow();

                ImGui.TableSetColumnIndex(0);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(typeName);

                ImGui.TableSetColumnIndex(1);
                using (ImRaii.Disabled(isDisabled))
                {
                    var currentIndex = Array.FindIndex(soundEffects, s => s.Item1 == currentSoundId);
                    if (currentIndex == -1) currentIndex = 1;

                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.Combo($"##sound_{typeIndex}", ref currentIndex,
                            soundEffects.Select(s => s.Item2).ToArray(), soundEffects.Length))
                    {
                        var newSoundId = soundEffects[currentIndex].Item1;
                        switch (typeIndex)
                        {
                            case 0: _ctx.ConfigService.Current.CustomInfoSoundId = newSoundId; break;
                            case 1: _ctx.ConfigService.Current.CustomWarningSoundId = newSoundId; break;
                            case 2: _ctx.ConfigService.Current.CustomErrorSoundId = newSoundId; break;
                            case 3: _ctx.ConfigService.Current.PairRequestSoundId = newSoundId; break;
                            case 4: _ctx.ConfigService.Current.PerformanceSoundId = newSoundId; break;
                        }
                        _ctx.ConfigService.Save();
                    }
                }

                ImGui.TableSetColumnIndex(2);
                var availableWidth = ImGui.GetContentRegionAvail().X;
                var buttonWidth = (availableWidth - ImGui.GetStyle().ItemSpacing.X * 2) / 3;

                using var playId = ImRaii.PushId($"Play_{typeIndex}");
                using (ImRaii.Disabled(isDisabled))
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        if (ImGui.Button(FontAwesomeIcon.Play.ToIconString(), new Vector2(buttonWidth, 0)))
                        {
                            try
                            {
                                FFXIVClientStructs.FFXIV.Client.UI.UIGlobals.PlayChatSoundEffect(currentSoundId);
                            }
                            catch (Exception ex)
                            {
                                _ctx.Logger.LogWarning(ex, "Failed to play test sound");
                            }
                        }
                    }
                }
                UiSharedService.AttachToolTip("Test this sound");

                ImGui.SameLine();
                using var disableId = ImRaii.PushId($"Disable_{typeIndex}");
                using (ImRaii.PushFont(UiBuilder.IconFont))
                {
                    var icon = isDisabled ? FontAwesomeIcon.VolumeOff : FontAwesomeIcon.VolumeUp;
                    var color = isDisabled ? UIColors.Get("DimRed") : UIColors.Get("LightlessGreen");

                    ImGui.PushStyleColor(ImGuiCol.Button, color);
                    ImGui.PushStyleColor(ImGuiCol.ButtonHovered, color * new Vector4(1.2f, 1.2f, 1.2f, 1f));
                    ImGui.PushStyleColor(ImGuiCol.ButtonActive, color * new Vector4(0.8f, 0.8f, 0.8f, 1f));

                    if (ImGui.Button(icon.ToIconString(), new Vector2(buttonWidth, 0)))
                    {
                        bool newDisabled = !isDisabled;
                        switch (typeIndex)
                        {
                            case 0: _ctx.ConfigService.Current.DisableInfoSound = newDisabled; break;
                            case 1: _ctx.ConfigService.Current.DisableWarningSound = newDisabled; break;
                            case 2: _ctx.ConfigService.Current.DisableErrorSound = newDisabled; break;
                            case 3: _ctx.ConfigService.Current.DisablePairRequestSound = newDisabled; break;
                            case 4: _ctx.ConfigService.Current.DisablePerformanceSound = newDisabled; break;
                        }
                        _ctx.ConfigService.Save();
                    }

                    ImGui.PopStyleColor(3);
                }
                UiSharedService.AttachToolTip(isDisabled ? "Sound is disabled - click to enable" : "Sound is enabled - click to disable");

                ImGui.SameLine();
                using var resetId = ImRaii.PushId($"Reset_{typeIndex}");
                bool isDefault = currentSoundId == defaultSoundId;

                using (ImRaii.Disabled(isDefault))
                {
                    using (ImRaii.PushFont(UiBuilder.IconFont))
                    {
                        if (ImGui.Button(FontAwesomeIcon.Undo.ToIconString(), new Vector2(buttonWidth, 0)))
                        {
                            switch (typeIndex)
                            {
                                case 0: _ctx.ConfigService.Current.CustomInfoSoundId = defaultSoundId; break;
                                case 1: _ctx.ConfigService.Current.CustomWarningSoundId = defaultSoundId; break;
                                case 2: _ctx.ConfigService.Current.CustomErrorSoundId = defaultSoundId; break;
                                case 3: _ctx.ConfigService.Current.PairRequestSoundId = defaultSoundId; break;
                                case 4: _ctx.ConfigService.Current.PerformanceSoundId = defaultSoundId; break;
                            }
                            _ctx.ConfigService.Save();
                        }
                    }
                }
                UiSharedService.AttachToolTip(isDefault ? "Sound is already at default value" : "Reset to default sound");
            }

            ImGui.EndTable();
        }
    }

    private void DrawSpecificNotificationTypes()
    {
        _ctx.UiShared.UnderlinedBigText("Specific Notification Types", UIColors.Get("LightlessBlue"));
        ImGuiHelpers.ScaledDummy(5);

        UiSharedService.ColorTextWrapped("Configure specific types of notifications and their behavior.",
            ImGuiColors.DalamudGrey);
        ImGuiHelpers.ScaledDummy(3);

        if (_ctx.UiShared.MediumTreeNode("Online Status Notifications", UIColors.Get("LightlessGreen")))
        {
            var onlineNotifs = _ctx.ConfigService.Current.ShowOnlineNotifications;
            var onlineNotifsPairsOnly = _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForIndividualPairs;
            var onlineNotifsNamedOnly = _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForNamedPairs;

            if (ImGui.Checkbox("Enable online notifications", ref onlineNotifs))
            {
                _ctx.ConfigService.Current.ShowOnlineNotifications = onlineNotifs;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText(
                "Show notifications when pairs come online. These will use the Info notification location settings above.");

            using var disabled = ImRaii.Disabled(!onlineNotifs);
            ImGui.Indent();
            if (ImGui.Checkbox("Notify only for individual pairs", ref onlineNotifsPairsOnly))
            {
                _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForIndividualPairs = onlineNotifsPairsOnly;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("Only show online notifications for individual pairs (not syncshell members).");

            if (ImGui.Checkbox("Notify only for named pairs", ref onlineNotifsNamedOnly))
            {
                _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForNamedPairs = onlineNotifsNamedOnly;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText(
                "Only show online notifications for pairs where you have set an individual note.");
            ImGui.Unindent();

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessGreen"), 1.5f);
            ImGui.TreePop();
        }

        if (_ctx.UiShared.MediumTreeNode("Pair Request Notifications", UIColors.Get("PairBlue")))
        {
            var showPairRequestActions = _ctx.ConfigService.Current.ShowPairRequestNotificationActions;
            if (ImGui.Checkbox("Show action buttons on pair requests", ref showPairRequestActions))
            {
                _ctx.ConfigService.Current.ShowPairRequestNotificationActions = showPairRequestActions;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText(
                "When you receive a pair request, show Accept/Decline buttons in the notification.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 1.5f);
            ImGui.TreePop();
        }

        if (_ctx.UiShared.MediumTreeNode("Performance Notifications", UIColors.Get("LightlessOrange")))
        {
            var showPerformanceActions = _ctx.ConfigService.Current.ShowPerformanceNotificationActions;
            if (ImGui.Checkbox("Show action buttons on performance warnings", ref showPerformanceActions))
            {
                _ctx.ConfigService.Current.ShowPerformanceNotificationActions = showPerformanceActions;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText(
                "When a player exceeds performance thresholds or is auto-paused, show Pause/Unpause buttons in the notification.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessOrange"), 1.5f);
            ImGui.TreePop();
        }

        if (_ctx.UiShared.MediumTreeNode("System Notifications", UIColors.Get("LightlessYellow")))
        {
            var disableOptionalPluginWarnings = _ctx.ConfigService.Current.DisableOptionalPluginWarnings;
            if (ImGui.Checkbox("Disable optional plugin warnings", ref disableOptionalPluginWarnings))
            {
                _ctx.ConfigService.Current.DisableOptionalPluginWarnings = disableOptionalPluginWarnings;
                _ctx.ConfigService.Save();
            }
            _ctx.UiShared.DrawHelpText("Disable warning notifications for missing optional plugins.");

            UiSharedService.ColoredSeparator(UIColors.Get("LightlessYellow"), 1.5f);
            ImGui.TreePop();
        }

        ImGui.Separator();
    }

    private static NotificationLocation[] GetLightlessNotificationLocations()
    {
        return
        [
            NotificationLocation.LightlessUi, NotificationLocation.Chat, NotificationLocation.ChatAndLightlessUi, NotificationLocation.Nowhere
        ];
    }

    private static NotificationLocation[] GetDownloadNotificationLocations()
    {
        return
        [
            NotificationLocation.LightlessUi, NotificationLocation.TextOverlay, NotificationLocation.Nowhere
        ];
    }

    private static NotificationLocation[] GetClassicNotificationLocations()
    {
        return
        [
            NotificationLocation.Toast, NotificationLocation.Chat, NotificationLocation.Both,
            NotificationLocation.Nowhere
        ];
    }

    private static string GetNotificationLocationLabel(NotificationLocation location)
    {
        return location switch
        {
            NotificationLocation.Nowhere => "Nowhere",
            NotificationLocation.Chat => "Chat",
            NotificationLocation.Toast => "Toast",
            NotificationLocation.Both => "Toast + Chat",
            NotificationLocation.LightlessUi => "Lightless Notifications",
            NotificationLocation.ChatAndLightlessUi => "Chat + Lightless Notifications",
            NotificationLocation.TextOverlay => "Text Overlay",
            _ => location.ToString()
        };
    }

    private static string GetNotificationCornerLabel(NotificationCorner corner)
    {
        return corner switch
        {
            NotificationCorner.Right => "Right",
            NotificationCorner.Left => "Left",
            _ => corner.ToString()
        };
    }
}
