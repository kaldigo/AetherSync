using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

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
        ImGuiHelpers.PrependBlurBehind(
            ImGui.GetWindowDrawList(),
            position,
            position + ImGui.GetWindowSize(),
            BlurStrength,
            ImGui.GetStyle().WindowRounding,
            noiseOpacity: NoiseOpacity * ImGui.GetStyle().Alpha);
    }
}
