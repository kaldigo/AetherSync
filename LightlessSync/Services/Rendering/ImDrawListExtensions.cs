using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.Services.Rendering;

internal static class ImDrawListExtensions
{
    public static void AddOutlinedText(
        this ImDrawListPtr drawList,
        Vector2 position,
        string text,
        uint color,
        float fontSize,
        uint outlineColor,
        ImFontPtr font)
    {
        if (string.IsNullOrEmpty(text) || font.IsNull)
        {
            return;
        }

        var size = MathF.Max(1f, fontSize);
        var outlineThickness = MathF.Max(1f, size / 24f);
        drawList.AddText(font, size, position + new Vector2(outlineThickness, 0f), outlineColor, text);
        drawList.AddText(font, size, position + new Vector2(-outlineThickness, 0f), outlineColor, text);
        drawList.AddText(font, size, position + new Vector2(0f, outlineThickness), outlineColor, text);
        drawList.AddText(font, size, position + new Vector2(0f, -outlineThickness), outlineColor, text);
        drawList.AddText(font, size, position, color, text);
    }
}
