using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.UI;

internal static class ProfileEditorLayoutCoordinator
{
    private static readonly Lock Gate = new();
    private static string? _activeKey;
    private static Vector2? _anchor;
    private static bool _dragging;
    private static int _dragFrame = -1;

    private const float ProfileWidth = 840f;
    private const float ProfileHeight = 525f;
    private const float EditorWidth = 600f;
    private const float Spacing = 0f;
    private static readonly Vector2 DefaultOffset = new(50f, 70f);

    public static void Enable(string key)
    {
        using var _ = Gate.EnterScope();
        if (!string.Equals(_activeKey, key, StringComparison.Ordinal))
        {
            _anchor = null;
            _dragging = false;
            _dragFrame = -1;
        }
        _activeKey = key;
    }

    public static void Disable(string key)
    {
        using var _ = Gate.EnterScope();
        if (string.Equals(_activeKey, key, StringComparison.Ordinal))
        {
            _activeKey = null;
            _anchor = null;
            _dragging = false;
            _dragFrame = -1;
        }
    }

    public static bool IsActive(string key)
    {
        using var _ = Gate.EnterScope();
        return string.Equals(_activeKey, key, StringComparison.Ordinal);
    }

    public static Vector2 GetProfileSize(float scale) => new(ProfileWidth * scale, ProfileHeight * scale);
    public static Vector2 GetEditorSize(float scale) => new(EditorWidth * scale, ProfileHeight * scale);

    public static Vector2 GetEditorOffset(float scale) => new((ProfileWidth + Spacing) * scale, 0f);

    public static Vector2 EnsureAnchor(Vector2 viewportOrigin, float scale)
    {
        using var _ = Gate.EnterScope();
        if (_anchor is null)
            _anchor = viewportOrigin + DefaultOffset * scale;
        return _anchor.Value;
    }

    public static Vector2 PrepareWindowPosition(
        LinkedProfileWindow window,
        Vector2 viewportOrigin,
        float scale,
        int frame,
        bool mouseDown,
        Vector2 mouseDelta)
    {
        using var _ = Gate.EnterScope();
        _anchor ??= viewportOrigin + DefaultOffset * scale;

        if (!mouseDown)
        {
            _dragging = false;
        }
        else if (_dragging && _dragFrame != frame)
        {
            _anchor += mouseDelta;
            _dragFrame = frame;
        }

        return window == LinkedProfileWindow.Profile
            ? _anchor.Value
            : _anchor.Value + GetEditorOffset(scale);
    }

    public static void BeginWindowDrag(int frame)
    {
        using var _ = Gate.EnterScope();
        _dragging = true;
        _dragFrame = frame;
    }

    public static void CaptureWindowDrag()
    {
        Vector2 mousePosition = ImGui.GetIO().MousePos;
        Vector2 windowPosition = ImGui.GetWindowPos();
        if (!IsDragSurfaceClicked(
                ImGui.IsMouseClicked(ImGuiMouseButton.Left),
                ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows),
                ImGui.IsAnyItemHovered(),
                mousePosition,
                windowPosition,
                ImGui.GetWindowSize(),
                ImGui.GetFrameHeight()))
            return;

        BeginWindowDrag(ImGui.GetFrameCount());
    }

    internal static bool IsDragSurfaceClicked(
        bool mouseClicked,
        bool windowHovered,
        bool itemHovered,
        Vector2 mousePosition,
        Vector2 windowPosition,
        Vector2 windowSize,
        float titleBarHeight)
    {
        if (!mouseClicked || !windowHovered)
            return false;

        Vector2 windowEnd = windowPosition + windowSize;
        bool insideWindow = mousePosition.X >= windowPosition.X && mousePosition.X <= windowEnd.X
                            && mousePosition.Y >= windowPosition.Y && mousePosition.Y <= windowEnd.Y;
        bool insideTitleBar = mousePosition.Y <= windowPosition.Y + titleBarHeight;
        return insideWindow && (insideTitleBar || !itemHovered);
    }

}

internal enum LinkedProfileWindow
{
    Profile,
    Editor
}
