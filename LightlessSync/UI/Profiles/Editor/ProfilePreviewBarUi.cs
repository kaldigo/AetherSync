using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed class ProfilePreviewBarUi : WindowMediatorSubscriberBase
{
    private const float WidgetWidth = 220f;
    private const float WidgetGap = 4f;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UiSharedService _uiSharedService;
    private UserData? _user;
    private Vector2 _editorPosition;
    private Vector2 _editorSize;
    private bool _hasEditorBounds;
    private bool _hasPortrait;

    public ProfilePreviewBarUi(
        ILogger<ProfilePreviewBarUi> logger,
        LightlessMediator mediator,
        DalamudUtilService dalamudUtilService,
        UiSharedService uiSharedService,
        PerformanceCollectorService performanceCollectorService)
        : base(
            logger,
            mediator,
            "###LightlessSyncProfilePreviewBar",
            performanceCollectorService,
            subscribeToUiToggle: false)
    {
        _dalamudUtilService = dalamudUtilService;
        _uiSharedService = uiSharedService;

        Flags = ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoSavedSettings;
        IsOpen = false;

        Mediator.Subscribe<ProfileEditorQuickPreviewStateMessage>(this, message =>
        {
            _user = message.User;
            _hasPortrait = message.HasPortrait;
            _editorPosition = message.EditorPosition;
            _editorSize = message.EditorSize;
            _hasEditorBounds = true;
            IsOpen = true;
        });
        Mediator.Subscribe<CloseSelfProfilePreviewMessage>(this, message => RunOnFramework(() =>
        {
            if (!string.Equals(_user?.UID, message.User.UID, StringComparison.Ordinal))
                return;

            _user = null;
            _hasEditorBounds = false;
            _hasPortrait = false;
            IsOpen = false;
        }));
        Mediator.Subscribe<OpenGroupProfileEditorMessage>(this, _ => RunOnFramework(() =>
        {
            _user = null;
            _hasEditorBounds = false;
            _hasPortrait = false;
            IsOpen = false;
        }));
    }

    public override void PreDraw()
    {
        base.PreDraw();

        float scale = ImGuiHelpers.GlobalScale;
        Vector2 size = new(
            WidgetWidth * scale,
            ImGui.GetFrameHeight() + (ImGui.GetStyle().WindowPadding.Y * 2f));
        Vector2 position = ProfilePreviewBarPlacement.Calculate(
            _editorPosition,
            _editorSize,
            size,
            WidgetGap * scale);
        ImGui.SetNextWindowPos(position, ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
    }

    protected override void DrawInternal()
    {
        using (ImRaii.Disabled(!_hasPortrait || _user is null))
        {
            if (_uiSharedService.IconTextButton(
                FontAwesomeIcon.Eye,
                "Preview Quick Profile",
                ImGui.GetContentRegionAvail().X,
                center: true)
                && _user is { } user)
            {
                Mediator.Publish(new ProfileEditorQuickPreviewRequestedMessage(user));
            }
        }

        if (!_hasPortrait)
            UiSharedService.AttachToolTip("Choose a profile portrait first.");
    }

    public override bool DrawConditions()
        => _hasEditorBounds && base.DrawConditions();

    private void RunOnFramework(Action action)
        => _ = _dalamudUtilService.RunOnFrameworkThread(action);
}

internal static class ProfilePreviewBarPlacement
{
    public static Vector2 Calculate(
        Vector2 editorPosition,
        Vector2 editorSize,
        Vector2 widgetSize,
        float gap)
        => new(
            editorPosition.X + editorSize.X - widgetSize.X,
            editorPosition.Y - widgetSize.Y - gap);
}
