using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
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

    [ThreadStatic]
    private static IFontHandle? _titleFont;

    public static bool IsEnabled => _depth > 0;

    public static IDisposable Push(IFontHandle titleFont)
    {
        if (_depth == 0)
        {
            _hasPendingCard = false;
            _pendingCard = default;
            _drawList = ImGui.GetWindowDrawList();
            _titleFont = titleFont;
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

    public static bool TryDrawPendingCardDescription(IReadOnlyList<string> sections, float cursorY)
    {
        if (!_hasPendingCard || MathF.Abs(_pendingCard.ExpectedHelpY - cursorY) > (2f * ImGuiHelpers.GlobalScale))
        {
            return false;
        }

        var pendingCard = TakePendingCard();
        var style = new SettingsCardStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var contentStartX = pendingCard.Min.X + (style.ContentInsetX * scale);
        var contentWidth = MathF.Max(1f, pendingCard.Width - ((style.ContentInsetX * scale) * 2f));
        var contentMaxY = pendingCard.ExpectedHelpY - (style.HeaderGap * scale);
        var hasText = false;

        ImGui.SetCursorScreenPos(new Vector2(contentStartX, pendingCard.ExpectedHelpY));
        using (ImRaii.PushColor(ImGuiCol.Text, style.DescriptionColor))
        {
            foreach (var section in sections)
            {
                if (string.IsNullOrWhiteSpace(section))
                {
                    continue;
                }

                if (hasText)
                {
                    ImGui.SetCursorScreenPos(new Vector2(
                        contentStartX,
                        ImGui.GetCursorScreenPos().Y + (style.SectionGap * scale)));
                }

                ImGui.SetCursorScreenPos(new Vector2(contentStartX, ImGui.GetCursorScreenPos().Y));
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + contentWidth);
                ImGui.TextUnformatted(section);
                ImGui.PopTextWrapPos();
                contentMaxY = ImGui.GetItemRectMax().Y;
                hasText = true;
            }
        }

        FinishPendingCard(pendingCard, contentMaxY, style);
        return true;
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
        using var font = _titleFont!.Push();
        SettingsCard.Draw(_drawList, title, accentColor, min, max, styleOverride);
        _drawList.ChannelsSetCurrent(1);
    }

    public static bool DrawHeaderToggle(
        string id,
        ref bool value,
        Vector4 accentColor,
        Vector2 cardMin,
        float cardWidth,
        SettingsCardStyle? styleOverride = null)
    {
        var style = styleOverride ?? new SettingsCardStyle();
        var scale = ImGuiHelpers.GlobalScale;
        var size = ToggleSwitchControl.CalcSize();
        var returnPosition = ImGui.GetCursorPos();
        var controlPosition = new Vector2(
            cardMin.X + cardWidth - (style.ContentInsetX * scale) - size.X,
            cardMin.Y + (style.TopPadding * scale));

        ImGui.SetCursorScreenPos(controlPosition);
        var changed = ToggleSwitchControl.Draw(id, ref value, accentColor);
        ImGui.SetCursorPos(returnPosition);
        return changed;
    }

    private static void FlushPendingCardWithoutHelp()
    {
        if (!_hasPendingCard)
        {
            return;
        }

        var style = new SettingsCardStyle();
        var pendingCard = TakePendingCard();
        var contentMaxY = pendingCard.ExpectedHelpY - (style.HeaderGap * ImGuiHelpers.GlobalScale);
        FinishPendingCard(pendingCard, contentMaxY, style);
    }

    private static PendingCard TakePendingCard()
    {
        var pendingCard = _pendingCard;
        _pendingCard = default;
        _hasPendingCard = false;
        return pendingCard;
    }

    private static void FinishPendingCard(PendingCard pendingCard, float contentMaxY, SettingsCardStyle style)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var cardMax = new Vector2(
            pendingCard.Min.X + pendingCard.Width,
            contentMaxY + (style.BottomPadding * scale));
        DrawBackgroundCard(pendingCard.Title, pendingCard.AccentColor, pendingCard.Min, cardMax, style);
        ImGui.SetCursorScreenPos(new Vector2(pendingCard.Min.X, cardMax.Y + (style.CardGap * scale)));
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
            _titleFont = null;
        }
    }

    // This struct is used to ensure that the depth is decremented when the scope is disposed.
    private readonly struct Scope : IDisposable
    {
        public void Dispose() => Pop();
    }
}
