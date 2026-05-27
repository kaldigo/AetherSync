using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.Objects.UI.TitleBar;

internal sealed class TitleBarWindowMetrics
{
    private Vector2 _position;
    private Vector2 _size;
    private bool _hasValue;

    public void UpdateFromCurrentWindow()
        => Set(ImGui.GetWindowPos(), ImGui.GetWindowSize());

    public bool TryUpdateFromWindowName(string windowName)
    {
        if (string.IsNullOrWhiteSpace(windowName))
        {
            return false;
        }

        ImGuiWindowPtr window = ImGuiP.FindWindowByName(windowName);
        if (window.IsNull)
        {
            return false;
        }

        Set(window.Pos, window.Size);
        return true;
    }

    public bool TryGet(out Vector2 position, out Vector2 size)
    {
        position = _position;
        size = _size;
        return _hasValue;
    }

    private void Set(Vector2 position, Vector2 size)
    {
        _position = position;
        _size = size;
        _hasValue = true;
    }
}
