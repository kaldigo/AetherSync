using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Style;
using System.Numerics;
using static LightlessSync.UI.Style.PopupSurfaceStyle;

namespace LightlessSync.UI.Components;

[Flags]
internal enum PopupActionModifiers { None = 0, Ctrl = 1, Shift = 2 }

internal readonly record struct PopupAction(FontAwesomeIcon Icon, string Label);

internal static class PopupRenderer
{
    /// <summary> returns the chosen action index, or minus one when no action was chosen </summary>
    public static int ActionMenu(string id, FontAwesomeIcon icon, string title, string scope, ReadOnlySpan<PopupAction> actions)
    {
        using var style = new PopupStyle();
        using var popup = ImRaii.Popup(id);
        if (!popup)
            return -1;

        DrawHeader(icon, title, followedBySection: true);
        Section(scope);
        int selected = -1;
        for (int index = 0; index < actions.Length; ++index)
        {
            using var actionId = ImRaii.PushId(index);
            if (ActionRow(actions[index].Icon, actions[index].Label))
                selected = index;
        }
        if (selected >= 0)
            ImGui.CloseCurrentPopup();
        return selected;
    }

    public static bool ActionRow(FontAwesomeIcon icon, string label, bool danger = false,
        PopupActionModifiers modifiers = PopupActionModifiers.None, bool selected = false)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float naturalWidth = ImGui.CalcTextSize(label).X + ImGui.GetTextLineHeight() + 8f * scale;
        if (modifiers != PopupActionModifiers.None)
        {
            float keyWidth = (ImGui.CalcTextSize("Ctrl").X + ImGui.CalcTextSize("Shift").X) * 0.8f + 19f * scale;
            naturalWidth += keyWidth + 12f * scale;
        }
        float height = ImGui.GetTextLineHeight();
        float width = MathF.Max(naturalWidth, ImGui.GetContentRegionAvail().X);
        using var tone = ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("DimRed"), danger);
        Vector2 min = ImGui.GetCursorScreenPos();

        ImGui.Dummy(new Vector2(naturalWidth, 0f));
        ImGui.SetCursorScreenPos(min);
        bool clicked;
        using (ImRaii.PushColor(ImGuiCol.HeaderHovered, Vector4.Zero).Push(ImGuiCol.HeaderActive, Vector4.Zero))
            clicked = ImGui.Selectable("##" + label, false, ImGuiSelectableFlags.DontClosePopups, new Vector2(0f, height));
        Vector2 rowMin = ImGui.GetItemRectMin();
        Vector2 rowMax = ImGui.GetItemRectMax();
        if (IsRowHighlighted(ImGui.IsItemHovered(), ImGui.IsItemFocused(), ImGui.GetIO().NavVisible, selected))
            DrawRowHighlight(ImGui.GetWindowDrawList(), rowMin, rowMax, selected);
        DrawMenuRowContent(ImGui.GetWindowDrawList(), min, icon, label, height, ImGui.GetColorU32(ImGuiCol.Text));
        bool ctrl = UiSharedService.CtrlPressed();
        bool shift = UiSharedService.ShiftPressed();
        if (modifiers != PopupActionModifiers.None)
        {
            float right = min.X + width;
            if ((modifiers & PopupActionModifiers.Shift) != 0)
                right = DrawModifierKey("Shift", right, rowMin.Y, rowMax.Y - rowMin.Y, shift) - 3f * scale;
            if ((modifiers & PopupActionModifiers.Ctrl) != 0)
                DrawModifierKey("Ctrl", right, rowMin.Y, rowMax.Y - rowMin.Y, ctrl);
        }
        return clicked && ModifiersHeld(modifiers, ctrl, shift);
    }

    internal static bool IsRowHighlighted(bool hovered, bool focused, bool navigationVisible, bool selected = false)
        => selected || hovered || (focused && navigationVisible);

    internal static bool ModifiersHeld(PopupActionModifiers modifiers, bool ctrl, bool shift)
        => ((modifiers & PopupActionModifiers.Ctrl) == 0 || ctrl)
            && ((modifiers & PopupActionModifiers.Shift) == 0 || shift);

    private static unsafe float DrawModifierKey(string label, float right, float top, float rowHeight, bool held)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float fontSize = ImGui.GetFontSize() * 0.8f;
        Vector2 textSize = ImGui.CalcTextSize(label) * 0.8f;
        Vector2 size = textSize + new Vector2(8f, 4f) * scale;
        Vector2 min = new(right - size.X, top + (rowHeight - size.Y) / 2f);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, min + size, ImGui.GetColorU32(held ? Header : new Vector4(0.14f, 0.13f, 0.15f, 1f)), 3f * scale);
        draw.AddRect(min, min + size, ImGui.GetColorU32(held ? Accent : new Vector4(0.29f, 0.27f, 0.32f, 1f)), 3f * scale);
        ImFontPtr font = UiBuilder.DefaultFont;
        float ratio = fontSize / font.FontSize;
        Vector2 inkMin = new(float.MaxValue);
        Vector2 inkMax = new(float.MinValue);
        float advance = 0f;
        foreach (char character in label)
        {
            ImFontGlyph* glyph = font.FindGlyph(character);
            inkMin = Vector2.Min(inkMin, new Vector2(advance + glyph->X0, glyph->Y0));
            inkMax = Vector2.Max(inkMax, new Vector2(advance + glyph->X1, glyph->Y1));
            advance += glyph->AdvanceX;
        }
        Vector2 textPosition = min + (size - (inkMax - inkMin) * ratio) / 2f - inkMin * ratio;
        draw.AddText(font, fontSize, textPosition,
            ImGui.GetColorU32(held ? Accent : Muted), label);
        return min.X;
    }

    private static void DrawRowHighlight(ImDrawListPtr draw, Vector2 min, Vector2 max, bool selected = false)
    {
        draw.AddRectFilled(min, max, ImGui.GetColorU32(selected ? Rule : Header), 3f * ImGuiHelpers.GlobalScale);
    }

    public static bool BeginSubmenu(FontAwesomeIcon icon, string label)
    {
        Vector2 start = ImGui.GetCursorScreenPos();
        float height = ImGui.GetTextLineHeight();
        float naturalWidth = ImGui.CalcTextSize(label).X + height * 2f + 16f * ImGuiHelpers.GlobalScale;
        float width = MathF.Max(naturalWidth, ImGui.GetContentRegionAvail().X);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        uint color = ImGui.GetColorU32(ImGuiCol.Text);
        Vector2 halfSpacing = ImGui.GetStyle().ItemSpacing / 2f;
        Vector2 rowMin = start - halfSpacing;
        Vector2 rowMax = start + new Vector2(width, height) + halfSpacing;
        bool hovered = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(rowMin, rowMax);
        ImGui.Dummy(new Vector2(naturalWidth, 0f));
        ImGui.SetCursorScreenPos(start);
        bool open;

        using (ImRaii.PushColor(ImGuiCol.Text, Vector4.Zero)
            .Push(ImGuiCol.Header, Vector4.Zero).Push(ImGuiCol.HeaderHovered, Vector4.Zero).Push(ImGuiCol.HeaderActive, Vector4.Zero))
            open = ImGui.BeginMenu("##" + label);
        if (open || hovered)
            DrawRowHighlight(draw, rowMin, rowMax);
        DrawMenuRowContent(draw, start, icon, label, height, color);
        DrawMenuIcon(draw, FontAwesomeIcon.CaretRight, start + new Vector2(width - height, 0f), height, color);
        return open;
    }

    private static void DrawMenuRowContent(ImDrawListPtr draw, Vector2 start, FontAwesomeIcon icon, string label, float height, uint color)
    {
        DrawMenuIcon(draw, icon, start, height, color);
        draw.AddText(UiBuilder.DefaultFont, height, start + new Vector2(height + 8f * ImGuiHelpers.GlobalScale, 0f), color, label);
    }

    private static unsafe void DrawMenuIcon(ImDrawListPtr draw, FontAwesomeIcon icon, Vector2 start, float height, uint color)
    {
        if (icon == FontAwesomeIcon.None)
            return;
        ImFontPtr font = UiBuilder.IconFont;
        string text = icon.ToIconString();
        ImFontGlyph* glyph = font.FindGlyph(text[0]);
        if (glyph == null)
            return;
        Vector2 inkSize = new(glyph->X1 - glyph->X0, glyph->Y1 - glyph->Y0);
        float factor = height * 0.85f / MathF.Max(inkSize.X, inkSize.Y);
        Vector2 offset = (new Vector2(height) - inkSize * factor) / 2f - new Vector2(glyph->X0, glyph->Y0) * factor;
        draw.AddText(font, font.FontSize * factor, start + offset, color, text);
    }

    public static bool Draw(string id, FontAwesomeIcon icon, string title, Action body)
    {
        using var style = new PopupStyle(PopupLayout.Form);
        using var popup = ImRaii.Popup(id);
        if (!popup)
            return false;

        DrawHeader(icon, title);
        body();
        return true;
    }

    public static void DrawHeader(FontAwesomeIcon icon, string title, bool followedBySection = false)
    {
        float scale = ImGuiHelpers.GlobalScale;
        Vector2 start = ImGui.GetCursorScreenPos();
        float naturalWidth = ImGui.CalcTextSize(title).X + ImGui.GetFontSize() + 7f * scale;
        float width = MathF.Max(ImGui.GetContentRegionAvail().X, naturalWidth);
        Vector2 inset = ImGui.GetStyle().WindowPadding - new Vector2(scale);
        float height = ImGui.GetTextLineHeight() + ImGui.GetStyle().WindowPadding.Y * 1.5f;
        Vector2 min = start - inset;
        Vector2 max = new(start.X + width + inset.X, min.Y + height);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        DrawHeaderBackground(draw, min, max);
        float iconWidth = ImGui.GetTextLineHeight();
        DrawMenuIcon(draw, icon, new Vector2(start.X, min.Y + (height - iconWidth) / 2f), iconWidth, ImGui.GetColorU32(Accent));
        draw.AddText(new Vector2(start.X + iconWidth + 7f * scale, min.Y + (height - ImGui.GetTextLineHeight()) / 2f),
            ImGui.GetColorU32(ImGuiCol.Text), title);
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing,
            new Vector2(ImGui.GetStyle().ItemSpacing.X, 0f), followedBySection);
        ImGui.Dummy(new Vector2(naturalWidth, height - inset.Y));
    }

    public static void Section(string label)
    {
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing,
            new Vector2(8f, 4f) * ImGuiHelpers.GlobalScale);
        using (ImRaii.PushColor(ImGuiCol.Text, Accent))
            ImGui.TextUnformatted(label);
        ImGui.SameLine();
        Vector2 start = ImGui.GetCursorScreenPos();
        start.Y += ImGui.GetTextLineHeight() / 2f;
        ImGui.GetWindowDrawList().AddLine(start, start + new Vector2(ImGui.GetContentRegionAvail().X, 0f),
            ImGui.GetColorU32(Rule), ImGuiHelpers.GlobalScale);
        ImGui.NewLine();
    }

    public static bool ActionButton(FontAwesomeIcon icon, string label, float width, bool primary = false,
        PopupActionModifiers modifiers = PopupActionModifiers.None)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Button, Header, primary)
            .Push(ImGuiCol.Border, new Vector4(105f / 255f, 85f / 255f, 125f / 255f, 1f), primary);
        bool clicked = ImGui.Button("##" + label, new Vector2(width, ImGui.GetFrameHeight()));
        Vector2 min = ImGui.GetItemRectMin();
        Vector2 size = ImGui.GetItemRectSize();
        Vector2 textSize = ImGui.CalcTextSize(label);
        float gap = 6f * ImGuiHelpers.GlobalScale;
        bool ctrl = UiSharedService.CtrlPressed();
        bool shift = UiSharedService.ShiftPressed();
        float contentWidth = size.X;
        if ((modifiers & PopupActionModifiers.Shift) != 0)
            contentWidth = DrawModifierKey("Shift", min.X + contentWidth - gap, min.Y, size.Y, shift) - min.X;
        if ((modifiers & PopupActionModifiers.Ctrl) != 0)
            contentWidth = DrawModifierKey("Ctrl", min.X + contentWidth - gap, min.Y, size.Y, ctrl) - min.X;
        float textX;
        uint textColor = ImGui.GetColorU32(ImGuiCol.Text);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            string glyph = icon.ToIconString();
            Vector2 iconSize = ImGui.CalcTextSize(glyph);
            float left = min.X + (contentWidth - iconSize.X - gap - textSize.X) / 2f;
            draw.AddText(new Vector2(left, min.Y + (size.Y - iconSize.Y) / 2f), textColor, glyph);
            textX = left + iconSize.X + gap;
        }
        draw.AddText(new Vector2(textX, min.Y + (size.Y - textSize.Y) / 2f), textColor, label);
        return clicked && ModifiersHeld(modifiers, ctrl, shift);
    }

    public static bool ToolbarButton(FontAwesomeIcon icon, string label, Vector2 size)
    {
        bool clicked = ImGui.Button("##" + label, size);
        Vector2 min = ImGui.GetItemRectMin();
        Vector2 max = ImGui.GetItemRectMax();
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        float scale = ImGuiHelpers.GlobalScale;
        uint color = ImGui.GetColorU32(ImGuiCol.Text);
        Vector2 textSize = ImGui.CalcTextSize(label);
        float gap = 4f * scale;
        float textY;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            string glyph = icon.ToIconString();
            Vector2 iconSize = ImGui.CalcTextSize(glyph);
            float top = min.Y + (size.Y - iconSize.Y - gap - textSize.Y) / 2f;
            draw.AddText(new Vector2((min.X + max.X - iconSize.X) / 2f, top), color, glyph);
            textY = top + iconSize.Y + gap;
        }
        draw.AddText(new Vector2((min.X + max.X - textSize.X) / 2f, textY), color, label);
        return clicked;
    }

    public static void Footer(string label, float actionWidth)
    {
        ImGui.Separator();
        float right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
        ImGui.AlignTextToFramePadding();
        using (ImRaii.PushColor(ImGuiCol.Text, Muted))
            ImGui.TextUnformatted(label);
        ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), right - actionWidth));
    }
}
