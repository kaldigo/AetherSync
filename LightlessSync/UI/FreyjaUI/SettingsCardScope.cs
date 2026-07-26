using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct PendingCard(
    string Title,
    Vector4 AccentColor,
    Vector2 Min,
    float Width,
    float ExpectedHelpY);

internal static class SettingsCardScope
{
    [ThreadStatic]
    private static int _depth;

    [ThreadStatic]
    private static bool _hasPendingCard;

    [ThreadStatic]
    private static PendingCard _pendingCard;

    [ThreadStatic]
    private static ImDrawListPtr _drawList;

    public static bool IsEnabled => _depth > 0;

    public static IDisposable Push()
    {
        if (_depth == 0)
        {
            _hasPendingCard = false;
            _pendingCard = default;
            _drawList = ImGui.GetWindowDrawList();
            _drawList.ChannelsSplit(2);
            _drawList.ChannelsSetCurrent(1);
        }

        _depth++;
        return new Scope();
    }

    public static void RegisterPendingCard(
        string title,
        Vector4 accentColor,
        Vector2 min,
        float width,
        float expectedHelpY)
    {
        if (!IsEnabled)
        {
            return;
        }

        FlushPendingCardWithoutHelp();
        _pendingCard = new PendingCard(title, accentColor, min, width, expectedHelpY);
        _hasPendingCard = true;
    }

    public static bool TryConsumePendingCard(float cursorY, out PendingCard pendingCard)
    {
        if (_hasPendingCard && MathF.Abs(_pendingCard.ExpectedHelpY - cursorY) <= (2f * ImGuiHelpers.GlobalScale))
        {
            pendingCard = _pendingCard;
            _pendingCard = default;
            _hasPendingCard = false;
            return true;
        }

        pendingCard = default;
        return false;
    }

    public static void FlushPendingCardForNextSibling()
    {
        if (!IsEnabled)
        {
            return;
        }

        FlushPendingCardWithoutHelp();
    }

    public static void DrawBackgroundCard(
        string title,
        Vector4 accentColor,
        Vector2 min,
        Vector2 max,
        SettingsCardStyle? styleOverride = null)
    {
        if (!IsEnabled)
        {
            return;
        }

        _drawList.ChannelsSetCurrent(0);
        SettingsCard.Draw(_drawList, title, accentColor, min, max, styleOverride);
        _drawList.ChannelsSetCurrent(1);
    }

    private static void FlushPendingCardWithoutHelp()
    {
        if (!_hasPendingCard)
        {
            return;
        }

        var style = new SettingsCardStyle();
        var bottomPadding = style.BottomPadding * ImGuiHelpers.GlobalScale;
        var cardMax = new Vector2(
            _pendingCard.Min.X + _pendingCard.Width,
            _pendingCard.ExpectedHelpY + bottomPadding);

        DrawBackgroundCard(
            _pendingCard.Title,
            _pendingCard.AccentColor,
            _pendingCard.Min,
            cardMax,
            style);

        ImGui.Dummy(new Vector2(0f, bottomPadding + ImGui.GetStyle().ItemSpacing.Y));

        _pendingCard = default;
        _hasPendingCard = false;
    }

    private static void Pop()
    {
        _depth = Math.Max(0, _depth - 1);
        if (_depth == 0)
        {
            FlushPendingCardWithoutHelp();
            _hasPendingCard = false;
            _pendingCard = default;
            _drawList.ChannelsMerge();
        }
    }

    // This struct is used to ensure that the depth is decremented when the scope is disposed.
    private readonly struct Scope : IDisposable
    {
        public void Dispose() => Pop();
    }
}
