using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.Style;

/// <summary> shared surface border for popups and tooltips </summary>
internal sealed class PopupSurfaceStyle : IDisposable
{
    internal const float Rounding = 3f;
    internal static readonly Vector4 Accent = new(184f / 255f, 160f / 255f, 220f / 255f, 1f);
    internal static readonly Vector4 Header = new(36f / 255f, 29f / 255f, 48f / 255f, 1f);
    internal static readonly Vector4 Rule = new(60f / 255f, 48f / 255f, 76f / 255f, 1f);
    internal static readonly Vector4 TextColor = new(0.93f, 0.93f, 0.93f, 1f);
    internal static readonly Vector4 Muted = new(0.72f, 0.71f, 0.74f, 1f);
    internal static readonly Vector4 Control = new(0.133f, 0.129f, 0.141f, 1f);
    private readonly IDisposable _style;
    private readonly IDisposable _colors;

    public PopupSurfaceStyle()
    {
        float scale = ImGuiHelpers.GlobalScale;
        _style = ImRaii.PushStyle(ImGuiStyleVar.WindowRounding, Rounding * scale)
            .Push(ImGuiStyleVar.PopupRounding, Rounding * scale)
            .Push(ImGuiStyleVar.WindowBorderSize, scale)
            .Push(ImGuiStyleVar.PopupBorderSize, scale);
        _colors = ImRaii.PushColor(ImGuiCol.PopupBg, new Vector4(17f / 255f, 17f / 255f, 17f / 255f, 1f))
            .Push(ImGuiCol.Border, new Vector4(68f / 255f, 66f / 255f, 71f / 255f, 1f))
            .Push(ImGuiCol.BorderShadow, Vector4.Zero);
    }

    public void Dispose()
    {
        _colors.Dispose();
        _style.Dispose();
    }

    internal static void DrawHeaderBackground(ImDrawListPtr draw, Vector2 min, Vector2 max)
    {
        float scale = ImGuiHelpers.GlobalScale;
        draw.PushClipRect(min, max, false);
        try
        {
            draw.AddRectFilled(min, max, ImGui.GetColorU32(Header), Rounding * scale, ImDrawFlags.RoundCornersTop);
            draw.AddLine(new Vector2(min.X, max.Y), max, ImGui.GetColorU32(Rule), scale);
        }
        finally
        {
            draw.PopClipRect();
        }
    }
}
