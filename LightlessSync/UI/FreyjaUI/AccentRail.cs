using Dalamud.Bindings.ImGui;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal static class AccentRail
{
    private const int FadeBands = 6;

    public static void Draw(
        ImDrawListPtr drawList,
        float railX,
        float railWidth,
        float top,
        float bottom,
        Vector4 color,
        float fadeLength)
    {
        var height = bottom - top;
        if (railWidth <= 0f || height <= 0f)
        {
            return;
        }

        var right = railX + railWidth;
        var fade = Math.Clamp(fadeLength, 0f, height * 0.5f);
        if (fade <= 0f)
        {
            drawList.AddRectFilled(new Vector2(railX, top), new Vector2(right, bottom), ImGui.GetColorU32(color));
            return;
        }

        var solidTop = top + fade;
        var solidBottom = bottom - fade;
        if (solidBottom > solidTop)
        {
            drawList.AddRectFilled(
                new Vector2(railX, solidTop),
                new Vector2(right, solidBottom),
                ImGui.GetColorU32(color));
        }

        for (var band = 0; band < FadeBands; band++)
        {
            var near = (float)band / FadeBands;
            var far = (float)(band + 1) / FadeBands;
            var nearColor = ImGui.GetColorU32(color with { W = color.W * FadeAlpha(near) });
            var farColor = ImGui.GetColorU32(color with { W = color.W * FadeAlpha(far) });

            drawList.AddRectFilledMultiColor(
                new Vector2(railX, solidTop - (fade * far)),
                new Vector2(right, solidTop - (fade * near)),
                farColor,
                farColor,
                nearColor,
                nearColor);

            drawList.AddRectFilledMultiColor(
                new Vector2(railX, solidBottom + (fade * near)),
                new Vector2(right, solidBottom + (fade * far)),
                nearColor,
                nearColor,
                farColor,
                farColor);
        }
    }

    public static float ResolveFadeLength(float fadeLength, float fadeFraction, float railHeight, float scale)
        => MathF.Max(0f, MathF.Min(fadeLength * scale, railHeight * fadeFraction));

    private static float FadeAlpha(float t)
        => 1f - (t * t * (3f - (2f * t)));
}
