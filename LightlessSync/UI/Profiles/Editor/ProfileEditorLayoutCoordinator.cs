using System;
using System.Numerics;
using System.Threading;
using Dalamud.Bindings.ImGui;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

internal static class ProfileEditorLayoutCoordinator
{
    private static readonly Lock Gate = new();
    private static string? _activeKey;
    private static Vector2? _anchor;
    private static bool _dragging;
    private static int _dragFrame = -1;
    private static UserProfilePreview? _userPreview;
    private static GroupProfilePreview? _groupPreview;

    private const float ProfileWidth = 840f;
    private const float ProfileHeight = 525f;
    private const float EditorWidth = 450f;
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
            _userPreview = null;
            _groupPreview = null;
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
            _userPreview = null;
            _groupPreview = null;
        }
    }

    public static bool IsActive(string key)
    {
        using var _ = Gate.EnterScope();
        return string.Equals(_activeKey, key, StringComparison.Ordinal);
    }

    public static void SetUserPreview(
        string uid,
        ImageAsset? portraitImage,
        ImageAsset? portraitFrameImage,
        ProfileColorsInfo? colors,
        ProfileHousingAddress? housingAddress,
        ProfileWorldInfo? worldInfo,
        ProfileTimeInfo? timeInfo,
        ProfileLayoutMode layout,
        ProfileOpenMode openMode)
    {
        using var _ = Gate.EnterScope();
        if (string.Equals(_activeKey, uid, StringComparison.Ordinal))
        {
            _userPreview = new UserProfilePreview(
                portraitImage,
                portraitFrameImage,
                colors,
                housingAddress,
                worldInfo,
                timeInfo,
                layout,
                openMode);
        }
    }

    public static LightlessUserProfileData ApplyUserPreview(string uid, LightlessUserProfileData profile)
    {
        using var _ = Gate.EnterScope();
        if (!string.Equals(_activeKey, uid, StringComparison.Ordinal) || _userPreview is not { } preview)
            return profile;

        return profile with
        {
            PortraitImage = preview.PortraitImage ?? profile.PortraitImage,
            PortraitFrameImage = preview.PortraitFrameImage ?? profile.PortraitFrameImage,
            Colors = preview.Colors,
            HousingAddress = preview.HousingAddress,
            WorldInfo = preview.WorldInfo,
            TimeInfo = preview.TimeInfo,
            Layout = preview.Layout,
            OpenMode = preview.OpenMode
        };
    }

    public static void SetGroupPreview(
        string gid,
        ProfileColorsInfo? colors,
        ProfileHousingAddress? housingAddress,
        ProfileWorldInfo? worldInfo,
        ProfileTimeInfo? timeInfo)
    {
        using var _ = Gate.EnterScope();
        if (string.Equals(_activeKey, gid, StringComparison.Ordinal))
            _groupPreview = new GroupProfilePreview(colors, housingAddress, worldInfo, timeInfo);
    }

    public static LightlessGroupProfileData ApplyGroupPreview(string gid, LightlessGroupProfileData profile)
    {
        using var _ = Gate.EnterScope();
        if (!string.Equals(_activeKey, gid, StringComparison.Ordinal) || _groupPreview is not { } preview)
            return profile;

        return profile with
        {
            Colors = preview.Colors,
            HousingAddress = preview.HousingAddress,
            WorldInfo = preview.WorldInfo,
            TimeInfo = preview.TimeInfo
        };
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
        if (!ImGui.IsMouseClicked(ImGuiMouseButton.Left)
            || !ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows))
        {
            return;
        }

        Vector2 mousePosition = ImGui.GetIO().MousePos;
        Vector2 windowPosition = ImGui.GetWindowPos();
        Vector2 windowEnd = windowPosition + ImGui.GetWindowSize();
        Vector2 titleBarEnd = windowPosition + new Vector2(ImGui.GetWindowWidth(), ImGui.GetFrameHeight());
        bool insideWindow = mousePosition.X >= windowPosition.X && mousePosition.X <= windowEnd.X
                            && mousePosition.Y >= windowPosition.Y && mousePosition.Y <= windowEnd.Y;
        bool insideTitleBar = mousePosition.Y <= titleBarEnd.Y;
        bool emptyContent = ImGui.IsWindowHovered(ImGuiHoveredFlags.RootAndChildWindows)
                            && !ImGui.IsAnyItemHovered();
        if (!insideWindow || (!insideTitleBar && !emptyContent))
        {
            return;
        }

        BeginWindowDrag(ImGui.GetFrameCount());
    }

    private readonly record struct UserProfilePreview(
        ImageAsset? PortraitImage,
        ImageAsset? PortraitFrameImage,
        ProfileColorsInfo? Colors,
        ProfileHousingAddress? HousingAddress,
        ProfileWorldInfo? WorldInfo,
        ProfileTimeInfo? TimeInfo,
        ProfileLayoutMode Layout,
        ProfileOpenMode OpenMode);

    private readonly record struct GroupProfilePreview(
        ProfileColorsInfo? Colors,
        ProfileHousingAddress? HousingAddress,
        ProfileWorldInfo? WorldInfo,
        ProfileTimeInfo? TimeInfo);
}

internal enum LinkedProfileWindow
{
    Profile,
    Editor
}
