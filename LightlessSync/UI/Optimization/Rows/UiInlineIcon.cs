using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using System.Numerics;

namespace LightlessSync.UI.Optimization.Rows;

internal readonly record struct UiInlineIconMetrics(FontAwesomeIcon Icon, string Text, Vector2 Size);

internal static class UiInlineIcon
{
    public static UiInlineIconMetrics Resolve(UiSharedService uiSharedService, FontAwesomeIcon icon)
        => new(icon, uiSharedService.GetIconText(icon), uiSharedService.GetIconSize(icon));

    public static void Draw(IFontHandle font, ImDrawListPtr drawList, Vector2 position, uint color, string text)
    {
        using var iconFont = font.Push();
        drawList.AddText(position, color, text);
    }

    public static void DrawPair(
        IFontHandle font,
        ImDrawListPtr drawList,
        Vector2 firstPosition,
        string firstText,
        Vector2 secondPosition,
        string secondText,
        uint color)
    {
        using var iconFont = font.Push();
        drawList.AddText(firstPosition, color, firstText);
        drawList.AddText(secondPosition, color, secondText);
    }
}
