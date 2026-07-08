using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace LightlessSync.UI.Components.Selection;

internal sealed class CenteredModal
{
    private bool _opened;
    private bool _show;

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
        if (!_show)
        {
            _opened = false;
            return false;
        }

        if (!_opened)
        {
            ImGui.SetNextWindowSize(minSize);
            UiSharedService.CenterNextWindow(minSize.X, minSize.Y, ImGuiCond.Always);
            ImGui.OpenPopup(popupName);
            _opened = true;
        }

        ImGui.SetNextWindowSizeConstraints(minSize, maxSize);
        if (!ImGui.BeginPopupModal(popupName, ref _show, flags))
        {
            _opened = false;
            _show = false;
            return false;
        }

        drawContent();
        ImGui.EndPopup();
        if (!_show)
        {
            _opened = false;
        }

        return true;
    }

    public static Vector2 ScaledSize(float width, float height)
        => new(width * ImGuiHelpers.GlobalScale, height * ImGuiHelpers.GlobalScale);

    public static Vector2 ScaledViewportHeightSize(float width, float maxHeight)
    {
        var workHeight = ImGui.GetMainViewport().WorkSize.Y / ImGuiHelpers.GlobalScale;
        return ScaledSize(width, MathF.Min(workHeight, maxHeight));
    }
}
