using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Settings.Tabs;

public sealed class NotificationsSettingsTab
{
    private readonly SettingsContext _ctx;
    private string? _notificationsScrollTarget;
    private string? _notificationsOpenTreeTarget;

    private static readonly string[] _sectionOrder =
    [
        "Notification System",
        "Notification Locations",
        "Basic Settings",
        "Appearance & Animation",
        "Duration Settings",
        "Sound Settings",
        "Online Status Notifications",
        "Pair Request Notifications",
        "Performance Notifications",
        "System Notifications",
    ];

    private static readonly InfoCalloutStyle _settingsCardInfoCalloutStyle = new()
    {
        TopSpacing = 0f,
        BottomSpacing = 0f,
        PaddingX = 14f,
        PaddingY = 12f,
    };

    public NotificationsSettingsTab(SettingsContext ctx) => _ctx = ctx;

    internal static string GetSearchSectionKeywords(string sectionKey)
        => sectionKey switch
        {
            "Notification System" => "notification toast chat lightless system enable disable",
            "Notification Locations" => "notification location toast chat ui route events",
            "Basic Settings" => "notification basic progress queue downloads transfers",
            "Appearance & Animation" => "notification appearance animation size layout position visual effects",
            "Duration Settings" => "notification duration timeout time seconds",
            "Sound Settings" => "notification sound sounds audio volume",
            "Online Status Notifications" => "online offline pair status notification",
            "Pair Request Notifications" => "pair request notification invite add",
            "Performance Notifications" => "performance notification warning threshold vram triangles",
            "System Notifications" => "system notification error update service transfer",
            _ => string.Empty,
        };

    internal static SettingsSearchTarget[] GetSearchTargets(string sectionKey)
        => sectionKey switch
        {
            "Notification System" =>
            [
                SettingsSearchTarget.ForSection("Notification System", "Use Lightless Notifications", "enable modern notification system toast"),
            ],
            "Notification Locations" =>
            [
                SettingsSearchTarget.ForSection("Notification Locations", "Info Notifications", "info notification location toast lightless"),
                SettingsSearchTarget.ForSection("Notification Locations", "Warning Notifications", "warning notification location toast lightless"),
                SettingsSearchTarget.ForSection("Notification Locations", "Error Notifications", "error notification location toast lightless"),
                SettingsSearchTarget.ForSection("Notification Locations", "Pair Request Notifications", "pair request notification location"),
                SettingsSearchTarget.ForSection("Notification Locations", "Download Progress Notifications", "download progress notification location"),
                SettingsSearchTarget.ForSection("Notification Locations", "Performance Notifications", "performance warning notification location"),
                SettingsSearchTarget.ForSection("Notification Locations", "Clear All Notifications", "dismiss clear all active notifications"),
            ],
            "Basic Settings" =>
            [
                SettingsSearchTarget.ForSection("Basic Settings", "Max Simultaneous Notifications", "maximum simultaneous notification count stack"),
                SettingsSearchTarget.ForSection("Basic Settings", "Show Timestamps", "notification timestamp time created"),
                SettingsSearchTarget.ForSection("Basic Settings", "Dismiss on Click", "click notification dismiss close"),
            ],
            "Appearance & Animation" =>
            [
                SettingsSearchTarget.ForSection("Appearance & Animation", "Notification Opacity", "opacity transparency alpha notification"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Notification Width", "width size layout notification"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Notification Spacing", "spacing gap stacked notifications"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Notification Position", "corner position screen location"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Vertical Offset", "offset vertical position notification"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Horizontal Offset", "offset horizontal position notification"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Animation Speed", "animation speed slide in out"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Slide Speed", "slide speed notification movement"),
                SettingsSearchTarget.ForSection("Appearance & Animation", "Duration Bar Width", "duration bar width visual effect"),
            ],
            "Duration Settings" =>
            [
                SettingsSearchTarget.ForSection("Duration Settings", "Info Duration (seconds)", "info notification duration timeout seconds"),
                SettingsSearchTarget.ForSection("Duration Settings", "Warning Duration (seconds)", "warning notification duration timeout seconds"),
                SettingsSearchTarget.ForSection("Duration Settings", "Error Duration (seconds)", "error notification duration timeout seconds"),
                SettingsSearchTarget.ForSection("Duration Settings", "Pair Request Duration (seconds)", "pair request notification duration timeout seconds"),
                SettingsSearchTarget.ForSection("Duration Settings", "Download Duration (seconds)", "download notification duration timeout seconds"),
                SettingsSearchTarget.ForSection("Duration Settings", "Performance Duration (seconds)", "performance notification duration timeout seconds"),
            ],
            "Sound Settings" =>
            [
                SettingsSearchTarget.ForSection("Sound Settings", "Notification Sounds", "sounds audio notification table"),
                SettingsSearchTarget.ForSection("Sound Settings", "Info sound", "info notification sound audio"),
                SettingsSearchTarget.ForSection("Sound Settings", "Warning sound", "warning notification sound audio"),
                SettingsSearchTarget.ForSection("Sound Settings", "Error sound", "error notification sound audio"),
                SettingsSearchTarget.ForSection("Sound Settings", "Pair Request sound", "pair request notification sound audio"),
                SettingsSearchTarget.ForSection("Sound Settings", "Performance sound", "performance notification sound audio"),
                SettingsSearchTarget.ForSection("Sound Settings", "Test notification sound", "play preview test sound"),
                SettingsSearchTarget.ForSection("Sound Settings", "Disable notification sound", "mute disable sound volume"),
                SettingsSearchTarget.ForSection("Sound Settings", "Reset notification sound", "reset default sound"),
            ],
            "Online Status Notifications" =>
            [
                SettingsSearchTarget.ForSection("Online Status Notifications", "Enable online notifications", "online offline pair status notification"),
                SettingsSearchTarget.ForSection("Online Status Notifications", "Notify only for individual pairs", "individual pair online notification only"),
                SettingsSearchTarget.ForSection("Online Status Notifications", "Notify only for named pairs", "named noted pairs online notification only"),
            ],
            "Pair Request Notifications" =>
            [
                SettingsSearchTarget.ForSection("Pair Request Notifications", "Show action buttons on pair requests", "accept decline action buttons pair request notification"),
            ],
            "Performance Notifications" =>
            [
                SettingsSearchTarget.ForSection("Performance Notifications", "Show action buttons on performance warnings", "pause unpause action buttons performance warning notification"),
            ],
            "System Notifications" =>
            [
                SettingsSearchTarget.ForSection("System Notifications", "Disable optional plugin warnings", "disable optional plugin warning notification"),
            ],
            _ => [],
        };

    public void FocusSection(string label)
    {
        _notificationsOpenTreeTarget = label;
        _notificationsScrollTarget = label;
    }

    public void Draw(ref string lastTab, string? unifiedSection = null)
    {
        lastTab = "Notifications";

        var section = ResolveSection(unifiedSection);
        var accent = GetSectionColor(section);
        _ctx.DrawSearchHighlightHeader(section, section, accent);
        ImGui.Dummy(new Vector2(0f, 8f * ImGuiHelpers.GlobalScale));

        bool useLightlessNotifications = _ctx.ConfigService.Current.UseLightlessNotifications;

        if (useLightlessNotifications)
        {
            switch (section)
            {
                case "Notification System":
                    DrawNotificationSystemSection();
                    break;
                case "Notification Locations":
                    DrawNotificationLocations();
                    break;
                case "Basic Settings":
                    DrawBasicSettings();
                    break;
                case "Appearance & Animation":
                    DrawAppearanceAndAnimation();
                    break;
                case "Duration Settings":
                    DrawDurationSettings();
                    break;
                case "Sound Settings":
                    DrawSoundSettings();
                    break;
                case "Online Status Notifications":
                    DrawOnlineStatusNotifications();
                    break;
                case "Pair Request Notifications":
                    DrawPairRequestNotifications();
                    break;
                case "Performance Notifications":
                    DrawPerformanceNotifications();
                    break;
                case "System Notifications":
                    DrawSystemNotifications();
                    break;
            }
        }
        else
        {
            switch (section)
            {
                case "Notification System":
                    DrawNotificationSystemSection();
                    break;
                case "Notification Locations":
                    DrawNotificationLocations();
                    break;
            }
        }
    }

    private static string ResolveSection(string? unifiedSection)
        => _sectionOrder.Contains(unifiedSection ?? string.Empty, StringComparer.Ordinal)
            ? unifiedSection!
            : _sectionOrder[0];

    private static Vector4 GetSectionColor(string section)
        => section switch
        {
            _ => UIColors.Get("LightlessPurple"),
        };

    private void DrawNotificationSystemSection()
    {
        const string title = "Use Lightless Notifications";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        bool useLightlessNotifications = _ctx.ConfigService.Current.UseLightlessNotifications;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##use-lightless-notifications",
            "Use Lightless Notifications",
            ref useLightlessNotifications,
            value =>
            {
                _ctx.ConfigService.Current.UseLightlessNotifications = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Enable the modern Lightless notification system.",
            "Disabling this will revert to the legacy notifications that appear near the chat box and toasts of Dalamud.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawNotificationLocations()
    {
        bool useLightlessNotifications = _ctx.ConfigService.Current.UseLightlessNotifications;

        if (useLightlessNotifications)
        {
            DrawLightlessNotificationLocationsCard();
            DrawClearNotificationsCard();
        }
        else
        {
            DrawClassicNotificationLocationsCard();
        }
    }

    private void DrawLightlessNotificationLocationsCard()
    {
        const string title = "Notification routing";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var lightlessLocations = GetLightlessNotificationLocations();
        var downloadLocations = GetDownloadNotificationLocations();

        SetCardContentStart(layout.ContentStartX);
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Choose where each notification type is displayed.",
            "Use the play button in each row to send a test notification.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawClearNotificationsCard()
    {
        const string title = "Clear All Notifications";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        if (_ctx.UiShared.IconTextButton(FontAwesomeIcon.Trash, "Clear All Notifications"))
        {
            _ctx.Mediator.Publish(new ClearAllNotificationsMessage());
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Dismiss all active notifications immediately.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawClassicNotificationLocationsCard()
    {
        const string title = "Classic notification routing";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var classicLocations = GetClassicNotificationLocations();

        SetCardContentStart(layout.ContentStartX);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Info Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###info", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.InfoNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.InfoNotification);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Warning Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###warning", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.WarningNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.WarningNotification);

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Error Notifications:");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(200 * ImGuiHelpers.GlobalScale);
        _ctx.UiShared.DrawCombo("###error", classicLocations, GetNotificationLocationLabel, (location) =>
        {
            _ctx.ConfigService.Current.ErrorNotification = location;
            _ctx.ConfigService.Save();
        }, _ctx.ConfigService.Current.ErrorNotification);

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Classic FFXIV notification routing. Enable Lightless Notifications for the modern system.");

        EndSettingsCard(title, accent, layout);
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
            if (ImGui.Button($"{FontAwesomeIcon.Play.ToIconString()}{id}_test", new Vector2(availableWidth, 0)))
            {
                onTest();
            }
        }
        UiSharedService.AttachToolTip(testTooltip);
    }

    private void DrawBasicSettings()
    {
        DrawMaxNotificationsCard();
        DrawCombatNotifcationsCard();
        DrawNotificationBehaviorCard();
    }

    private void DrawMaxNotificationsCard()
    {
        const string title = "Max Simultaneous Notifications";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        int maxNotifications = _ctx.ConfigService.Current.MaxSimultaneousNotifications;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderInt("##max-simultaneous-notifications", ref maxNotifications, 1, 10))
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Maximum number of notifications that can be shown at once.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawCombatNotifcationsCard()
    {
        const string title = "In combat notifications behavior";
        var accent  = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);
        
        bool showInCombat = _ctx.ConfigService.Current.ShowNotificationInCombat;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##show-in-combat",
            "Show notifications in combat",
            ref showInCombat,
            value =>
            {
                _ctx.ConfigService.Current.ShowNotificationInCombat = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Toggles the notifications system to be turned on/off during combat.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawNotificationBehaviorCard()
    {
        const string title = "Notification behavior";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        bool showTimestamp = _ctx.ConfigService.Current.ShowNotificationTimestamp;
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##show-timestamps",
            "Show Timestamps",
            ref showTimestamp,
            value =>
            {
                _ctx.ConfigService.Current.ShowNotificationTimestamp = value;
                _ctx.ConfigService.Save();
            });

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        bool dismissOnClick = _ctx.ConfigService.Current.DismissNotificationOnClick;
        DrawNestedToggleRow(
            layout.ContentStartX,
            "##dismiss-on-click",
            "Dismiss on Click",
            ref dismissOnClick,
            value =>
            {
                _ctx.ConfigService.Current.DismissNotificationOnClick = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Timestamps display when each notification was created.",
            "Dismiss on click lets you click anywhere on a notification to dismiss it. Notifications with action buttons (like pair requests) are excluded.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAppearanceAndAnimation()
    {
        DrawOpacityCard();
        DrawSizeAndLayoutCard();
        DrawPositionCard();
        DrawAnimationSettingsCard();
        DrawVisualEffectsCard();
    }

    private void DrawOpacityCard()
    {
        const string title = "Notification Opacity";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        float opacity = _ctx.ConfigService.Current.NotificationOpacity;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##notification-opacity", ref opacity, 0.1f, 1.0f, "%.2f"))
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Transparency level of notification windows. 0.10 = nearly invisible, 1.00 = fully opaque.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawSizeAndLayoutCard()
    {
        const string title = "Size & Layout";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        float notifWidth = _ctx.ConfigService.Current.NotificationWidth;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##notification-width", ref notifWidth, 250f, 600f, "%.0f px"))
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
            ImGui.SetTooltip("Right click to reset to default (350 px).");

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        float notifSpacing = _ctx.ConfigService.Current.NotificationSpacing;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##notification-spacing", ref notifSpacing, 0f, 30f, "%.0f px"))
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
            ImGui.SetTooltip("Right click to reset to default (8 px).");

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Width controls the horizontal size of notification windows in pixels.",
            "Spacing controls the gap between stacked notifications in pixels.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawPositionCard()
    {
        const string title = "Position";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        var currentCorner = _ctx.ConfigService.Current.NotificationCorner;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        using (var combo = UiSharedService.BeginCombo("##notification-position", GetNotificationCornerLabel(currentCorner)))
        {
            if (combo)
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
            }
        }

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        int offsetY = _ctx.ConfigService.Current.NotificationOffsetY;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderInt("##vertical-offset", ref offsetY, -2500, 2500, "%.0f px"))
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

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        int offsetX = _ctx.ConfigService.Current.NotificationOffsetX;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderInt("##horizontal-offset", ref offsetX, -2500, 2500, "%.0f px"))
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Choose which corner of the screen notifications appear in.",
            "Vertical offset moves notifications up/down in pixels",
            "Horizontal offset moves notifications left/right in pixels");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawAnimationSettingsCard()
    {
        const string title = "Animation Settings";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        float animSpeed = _ctx.ConfigService.Current.NotificationAnimationSpeed;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##animation-speed", ref animSpeed, 1f, 20f, "%.1f ms"))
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

        AddSettingsCardSectionSpacing(layout.ContentStartX);
        float slideSpeed = _ctx.ConfigService.Current.NotificationSlideSpeed;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##slide-speed", ref slideSpeed, 1f, 20f, "%.1f ms"))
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Animation speed controls how fast notifications slide in/out. Higher = faster.",
            "Slide speed controls how fast notifications reposition when others disappear.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawVisualEffectsCard()
    {
        const string title = "Visual Effects";
        var accent = UIColors.Get("LightlessBlue");
        var layout = BeginSettingsCard(title);

        float durationBarWidth = _ctx.ConfigService.Current.NotificationDurationBarWidth;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderFloat("##duration-bar-width", ref durationBarWidth, 1f, 10f, "%.1f"))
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

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Width of the vertical duration indicator bar on the edge of each notification in pixels.",
            "Default: 3.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawDurationSettings()
    {
        DrawDurationCard("Info Duration", "##info-duration",
            _ctx.ConfigService.Current.InfoNotificationDurationSeconds, 3, 60, 10,
            value => { _ctx.ConfigService.Current.InfoNotificationDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long info notifications stay visible before auto-dismissing.");

        DrawDurationCard("Warning Duration", "##warning-duration",
            _ctx.ConfigService.Current.WarningNotificationDurationSeconds, 3, 60, 15,
            value => { _ctx.ConfigService.Current.WarningNotificationDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long warning notifications stay visible before auto-dismissing.");

        DrawDurationCard("Error Duration", "##error-duration",
            _ctx.ConfigService.Current.ErrorNotificationDurationSeconds, 3, 120, 20,
            value => { _ctx.ConfigService.Current.ErrorNotificationDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long error notifications stay visible before auto-dismissing.");

        DrawDurationCard("Pair Request Duration", "##pair-request-duration",
            _ctx.ConfigService.Current.PairRequestDurationSeconds, 30, 1800, 180,
            value => { _ctx.ConfigService.Current.PairRequestDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long pair request notifications stay visible. These have action buttons so a longer duration is recommended.");

        DrawDurationCard("Download Duration", "##download-duration",
            _ctx.ConfigService.Current.DownloadNotificationDurationSeconds, 15, 120, 30,
            value => { _ctx.ConfigService.Current.DownloadNotificationDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long download progress notifications stay visible.");

        DrawDurationCard("Performance Duration", "##performance-duration",
            _ctx.ConfigService.Current.PerformanceNotificationDurationSeconds, 5, 120, 20,
            value => { _ctx.ConfigService.Current.PerformanceNotificationDurationSeconds = value; _ctx.ConfigService.Save(); },
            "How long performance warning notifications stay visible.");
    }

    private void DrawDurationCard(string title, string id, int currentValue, int min, int max, int defaultValue,
        Action<int> onChanged, string description)
    {
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        int value = currentValue;

        SetCardContentStart(layout.ContentStartX);
        ImGui.SetNextItemWidth(MathF.Min(layout.ContentWidth, 260f * ImGuiHelpers.GlobalScale));
        if (UiSharedService.SliderInt($"{id}_slider", ref value, min, max, $"{value} seconds"))
        {
            onChanged(Math.Clamp(value, min, max));
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            onChanged(defaultValue);
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"Right click to reset to default ({defaultValue} seconds).");

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            description);

        EndSettingsCard(title, accent, layout);
    }

    private void DrawSoundSettings()
    {
        const string title = "Notification Sounds";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        SetCardContentStart(layout.ContentStartX);
        DrawSoundTable();

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Configure which sounds play for each notification type.",
            "Use the play button to preview sounds, the speaker to toggle mute, and the undo button to reset to defaults.");

        EndSettingsCard(title, accent, layout);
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
                    if (UiSharedService.Combo($"##sound_{typeIndex}", ref currentIndex,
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

    private void DrawOnlineStatusNotifications()
    {
        const string title = "Online status notifications";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var onlineNotifs = _ctx.ConfigService.Current.ShowOnlineNotifications;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##enable-online-notifications",
            "Enable online notifications",
            ref onlineNotifs,
            value =>
            {
                _ctx.ConfigService.Current.ShowOnlineNotifications = value;
                _ctx.ConfigService.Save();
            });

        using (ImRaii.Disabled(!onlineNotifs))
        {
            var onlineNotifsPairsOnly = _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForIndividualPairs;
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##online-individual-pairs-only",
                "Notify only for individual pairs",
                ref onlineNotifsPairsOnly,
                value =>
                {
                    _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForIndividualPairs = value;
                    _ctx.ConfigService.Save();
                });

            var onlineNotifsNamedOnly = _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForNamedPairs;
            AddSettingsCardSectionSpacing(layout.ContentStartX);
            DrawNestedToggleRow(
                layout.ContentStartX,
                "##online-named-pairs-only",
                "Notify only for named pairs",
                ref onlineNotifsNamedOnly,
                value =>
                {
                    _ctx.ConfigService.Current.ShowOnlineNotificationsOnlyForNamedPairs = value;
                    _ctx.ConfigService.Save();
                });
        }

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Show notifications when pairs come online. These use the Info notification location settings.",
            "The filter options only apply when online notifications are enabled.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawPairRequestNotifications()
    {
        const string title = "Pair request actions";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var showPairRequestActions = _ctx.ConfigService.Current.ShowPairRequestNotificationActions;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##show-pair-request-actions",
            "Show action buttons on pair requests",
            ref showPairRequestActions,
            value =>
            {
                _ctx.ConfigService.Current.ShowPairRequestNotificationActions = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "When you receive a pair request, show Accept/Decline buttons directly in the notification.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawPerformanceNotifications()
    {
        const string title = "Performance warning actions";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var showPerformanceActions = _ctx.ConfigService.Current.ShowPerformanceNotificationActions;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##show-performance-actions",
            "Show action buttons on performance warnings",
            ref showPerformanceActions,
            value =>
            {
                _ctx.ConfigService.Current.ShowPerformanceNotificationActions = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "When a player exceeds performance thresholds or is auto-paused, show Pause/Unpause buttons in the notification.");

        EndSettingsCard(title, accent, layout);
    }

    private void DrawSystemNotifications()
    {
        const string title = "System notification settings";
        var accent = UIColors.Get("LightlessPurple");
        var layout = BeginSettingsCard(title);

        var disableOptionalPluginWarnings = _ctx.ConfigService.Current.DisableOptionalPluginWarnings;

        DrawNestedToggleRow(
            layout.ContentStartX,
            "##disable-optional-plugin-warnings",
            "Disable optional plugin warnings",
            ref disableOptionalPluginWarnings,
            value =>
            {
                _ctx.ConfigService.Current.DisableOptionalPluginWarnings = value;
                _ctx.ConfigService.Save();
            });

        DrawSettingsCardInfoCallout(
            layout.ContentStartX,
            layout.ContentWidth,
            "Disable warning notifications for missing optional plugins.");

        EndSettingsCard(title, accent, layout);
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
        ImGui.Dummy(new Vector2(0f, 10f * layout.Scale));
    }

    private static void AddSettingsCardSectionSpacing(float contentStartX)
    {
        ImGui.Dummy(new Vector2(0f, ImGui.GetStyle().ItemSpacing.Y));
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void SetCardContentStart(float contentStartX)
    {
        ImGui.SetCursorPosX(contentStartX);
    }

    private static void DrawSettingsCardInfoCallout(float contentStartX, float contentWidth, params string[] sections)
    {
        AddSettingsCardSectionSpacing(contentStartX);
        InfoCallout.Draw("INFO", sections, UIColors.Get("LightlessPurpleActive"), contentWidth, _settingsCardInfoCalloutStyle);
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
