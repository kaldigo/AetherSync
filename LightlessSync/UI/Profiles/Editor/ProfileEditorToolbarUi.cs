using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.FreyjaUI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed class ProfileEditorToolbarUi : WindowMediatorSubscriberBase
{
    private const float PreviewWidth = 220f;
    private const float WidgetGap = 6f;
    private const float PanelPaddingX = 6f;
    private const float PanelPaddingY = 5f;
    private const float PanelRounding = 6f;
    private const ImGuiWindowFlags PanelFlags = ImGuiWindowFlags.AlwaysUseWindowPadding
        | ImGuiWindowFlags.NoScrollbar
        | ImGuiWindowFlags.NoScrollWithMouse;
    private readonly UiSharedService _uiSharedService;
    private ProfileEditorToolbarStateMessage? _state;

    public ProfileEditorToolbarUi(
        ILogger<ProfileEditorToolbarUi> logger,
        LightlessMediator mediator,
        UiSharedService uiSharedService,
        PerformanceCollectorService performanceCollectorService)
        : base(
            logger,
            mediator,
            "###LightlessSyncProfileEditorToolbar",
            performanceCollectorService,
            subscribeToUiToggle: false)
    {
        _uiSharedService = uiSharedService;

        Flags = ImGuiWindowFlags.NoDecoration
            | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse
            | ImGuiWindowFlags.NoBackground
            | ImGuiWindowFlags.NoSavedSettings;
        IsOpen = false;

        Mediator.Subscribe<ProfileEditorToolbarStateMessage>(this, message =>
        {
            _state = message;
            IsOpen = true;
        });
        Mediator.Subscribe<ProfileEditorToolbarClosedMessage>(this, _ => CloseToolbar());
    }

    public override void PreDraw()
    {
        base.PreDraw();

        ProfileEditorToolbarStateMessage state = _state!;
        float scale = ImGuiHelpers.GlobalScale;
        Vector2 size = new(
            state.EditorSize.X,
            MathF.Max(30f * scale, ImGui.GetFrameHeight()) + (PanelPaddingY * 2f * scale));
        Vector2 position = ProfileEditorToolbarPlacement.Calculate(
            state.EditorPosition,
            size,
            WidgetGap * scale);
        ImGui.SetNextWindowPos(position, ImGuiCond.Always);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 0f);
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar(2);
        base.PostDraw();
    }

    protected override void DrawInternal()
    {
        ProfileEditorToolbarStateMessage state = _state!;
        float scale = ImGuiHelpers.GlobalScale;
        float gap = WidgetGap * scale;
        Vector2 available = ImGui.GetContentRegionAvail();
        float previewWidth = state.User is null
            ? 0f
            : MathF.Min(PreviewWidth * scale, available.X * 0.42f);
        float changesWidth = available.X - previewWidth - (state.User is null ? 0f : gap);

        using var rounding = ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, PanelRounding * scale);
        using var borderSize = ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f * scale);
        using var padding = ImRaii.PushStyle(
            ImGuiStyleVar.WindowPadding,
            new Vector2(PanelPaddingX, PanelPaddingY) * scale);
        using var background = ImRaii.PushColor(
            ImGuiCol.ChildBg,
            ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg]);

        DrawChangeControls(state, new Vector2(changesWidth, available.Y));

        if (state.User is { } user)
        {
            ImGui.SameLine(0f, gap);
            DrawQuickProfilePreview(user, new Vector2(previewWidth, available.Y));
        }
    }

    public override bool DrawConditions()
        => _state is not null && base.DrawConditions();

    private void DrawChangeControls(ProfileEditorToolbarStateMessage state, Vector2 size)
    {
        using var panel = ImRaii.Child("ProfileChanges", size, true, PanelFlags);
        if (!panel)
            return;

        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float buttonWidth = MathF.Max(1f, (ImGui.GetContentRegionAvail().X - spacing) * 0.5f);
        using var buttons = SettingsActionButtonScope.Push();

        using (ImRaii.Disabled(
                   !state.HasChanges
                   || state.IsSaving
                   || state.SaveUnavailableReason is not null))
        {
            using (SettingsActionButtonScope.PushAccent(UIColors.Get("LightlessGreen")))
            {
                string label = state.IsSaving ? "Saving..." : "Save changes";
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, label, buttonWidth, center: true))
                    Mediator.Publish(new ProfileEditorSaveRequestedMessage());
            }
        }
        if (state.SaveUnavailableReason is not null)
            UiSharedService.AttachToolTip(state.SaveUnavailableReason);

        ImGui.SameLine(0f, spacing);
        using (ImRaii.Disabled(!state.HasChanges || state.IsSaving))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Undo, "Revert", buttonWidth, center: true))
                Mediator.Publish(new ProfileEditorRevertRequestedMessage());
        }
    }

    private void DrawQuickProfilePreview(UserData user, Vector2 size)
    {
        using var panel = ImRaii.Child("QuickProfilePreview", size, true, PanelFlags);
        if (!panel)
            return;

        using var buttons = SettingsActionButtonScope.Push();
        if (_uiSharedService.IconTextButton(
                FontAwesomeIcon.Eye,
                "Preview Quick Profile",
                ImGui.GetContentRegionAvail().X,
                center: true))
        {
            Mediator.Publish(new ProfileEditorQuickPreviewRequestedMessage(user));
        }
    }

    private void CloseToolbar()
    {
        _state = null;
        IsOpen = false;
    }
}

internal static class ProfileEditorToolbarPlacement
{
    public static Vector2 Calculate(Vector2 editorPosition, Vector2 toolbarSize, float gap)
        => new(editorPosition.X, editorPosition.Y - toolbarSize.Y - gap);
}
