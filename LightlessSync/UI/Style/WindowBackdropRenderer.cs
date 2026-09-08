using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System.Numerics;

namespace LightlessSync.UI.Style;

internal static class WindowBackdropRenderer
{
    private const float BlurStrength = 2.5f;
    private const float NoiseOpacity = 0.12f;

    public static void Draw(ImGuiWindowFlags flags, float? backgroundAlpha)
    {
        if (flags.HasFlag(ImGuiWindowFlags.NoBackground)
            || backgroundAlpha is <= 0f
            || ImGui.GetWindowViewport().ID != ImGui.GetMainViewport().ID)
        {
            return;
        }

        var position = ImGui.GetWindowPos();
        Draw(position, position + ImGui.GetWindowSize(), ImGui.GetStyle().WindowRounding);
    }

    public static void Draw(Vector2 min, Vector2 max, float rounding)
    {
        if (max.X <= min.X
            || max.Y <= min.Y
            || ImGui.GetWindowViewport().ID != ImGui.GetMainViewport().ID)
        {
            return;
        }

        ImGuiHelpers.PrependBlurBehind(
            ImGui.GetWindowDrawList(),
            min,
            max,
            BlurStrength,
            rounding,
            noiseOpacity: NoiseOpacity * ImGui.GetStyle().Alpha);
    }
}
