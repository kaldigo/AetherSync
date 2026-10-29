using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.Components.Selection;

internal sealed class CenteredModal
{
    private bool _opened;
    private bool _show;

    public bool IsOpen => _show || _opened;

    public void Open()
    {
        _show = true;
        _opened = false;
    }

    public void Close()
    {
        _show = false;
    }

    public bool Draw(string popupName, Vector2 minSize, Vector2 maxSize, Action drawContent, ImGuiWindowFlags flags = ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal)
    {
        using var popup = Begin(popupName, minSize, maxSize, flags);
        if (!popup.Success)
            return false;

        drawContent();
        return true;
    }

    public Scope Begin(string popupName, Vector2 minSize, Vector2 maxSize, ImGuiWindowFlags flags = ImGuiWindowFlags.Popup | ImGuiWindowFlags.Modal)
    {
        if (!IsOpen)
        {
            return default;
        }

        if (!_opened)
        {
            ImGui.SetNextWindowSize(minSize);
            UiSharedService.CenterNextWindow(minSize.X, minSize.Y, ImGuiCond.Always);
            ImGui.OpenPopup(popupName);
            _opened = true;
        }

        ImGui.SetNextWindowSizeConstraints(minSize, maxSize);
        var popup = ImRaii.PopupModal(popupName, ref _show, flags);
        if (!popup)
        {
            _opened = ImGui.IsPopupOpen(popupName);
            if (!_opened)
                _show = false;
        }

        return new Scope(this, popup);
    }

    /// <summary>Ends the modal and consumes close requests made while drawing.</summary>
    public ref struct Scope
    {
        private readonly CenteredModal? _modal;
        private ImRaii.PopupDisposable _popup;

        internal Scope(CenteredModal modal, ImRaii.PopupDisposable popup)
        {
            _modal = modal;
            _popup = popup;
        }

        public readonly bool Success => _popup.Success;

        public void Dispose()
        {
            if (!_popup.Alive)
                return;

            try
            {
                if (_popup.Success && _modal is { } modal && !modal._show)
                {
                    ImGui.CloseCurrentPopup();
                    modal._opened = false;
                }
            }
            finally
            {
                _popup.Dispose();
            }
        }
    }

    public static Vector2 ScaledSize(float width, float height)
        => new(width * ImGuiHelpers.GlobalScale, height * ImGuiHelpers.GlobalScale);

    public static Vector2 ScaledViewportHeightSize(float width, float maxHeight)
    {
        var workHeight = ImGui.GetMainViewport().WorkSize.Y / ImGuiHelpers.GlobalScale;
        return ScaledSize(width, MathF.Min(workHeight, maxHeight));
    }
}
