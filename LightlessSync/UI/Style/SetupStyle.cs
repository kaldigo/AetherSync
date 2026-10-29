using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace LightlessSync.UI.Style
{
    internal sealed class SetupStyle : IDisposable
    {
        internal static readonly Vector4 Positive = new(148 / 255f, 199 / 255f, 158 / 255f, 1);
        internal static readonly Vector4 Negative = new(230 / 255f, 115 / 255f, 115 / 255f, 1);
        internal static readonly Vector4 Warning = new(229 / 255f, 197 / 255f, 116 / 255f, 1);
        internal static readonly Vector4 Surface = new(17 / 255f, 17 / 255f, 17 / 255f, 1);
        private readonly IDisposable _font;
        private readonly IDisposable _styles;
        private readonly IDisposable _colors;

        internal SetupStyle(UiSharedService shared)
        {
            float scale = ImGuiHelpers.GlobalScale;
            _font = shared.SetupFont.Push();
            _styles = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(6) * scale)
                .Push(ImGuiStyleVar.FramePadding, new Vector2(4, 3) * scale)
                .Push(ImGuiStyleVar.ItemSpacing, new Vector2(4, 8) * scale)
                .Push(ImGuiStyleVar.ItemInnerSpacing, new Vector2(4) * scale)
                .Push(ImGuiStyleVar.CellPadding, new Vector2(0, 0))
                .Push(ImGuiStyleVar.WindowRounding, 0)
                .Push(ImGuiStyleVar.ChildRounding, 0)
                .Push(ImGuiStyleVar.PopupRounding, 0)
                .Push(ImGuiStyleVar.FrameRounding, 0)
                .Push(ImGuiStyleVar.FrameBorderSize, scale)
                .Push(ImGuiStyleVar.ScrollbarSize, 10 * scale)
                .Push(ImGuiStyleVar.GrabRounding, 0);
            _colors = ImRaii.PushColor(ImGuiCol.WindowBg, Surface)
                .Push(ImGuiCol.ChildBg, Surface)
                .Push(ImGuiCol.PopupBg, Surface)
                .Push(ImGuiCol.Text, PopupSurfaceStyle.TextColor)
                .Push(ImGuiCol.TextDisabled, PopupSurfaceStyle.Muted)
                .Push(ImGuiCol.Border, new Vector4(68 / 255f, 66 / 255f, 71 / 255f, 1))
                .Push(ImGuiCol.Separator, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.TitleBg, new Vector4(32 / 255f, 32 / 255f, 35 / 255f, 1))
                .Push(ImGuiCol.TitleBgActive, new Vector4(32 / 255f, 32 / 255f, 35 / 255f, 1))
                .Push(ImGuiCol.FrameBg, PopupSurfaceStyle.Control)
                .Push(ImGuiCol.FrameBgHovered, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.FrameBgActive, PopupSurfaceStyle.Header)
                .Push(ImGuiCol.Button, PopupSurfaceStyle.Control)
                .Push(ImGuiCol.ButtonHovered, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.ButtonActive, new Vector4(81 / 255f, 65 / 255f, 98 / 255f, 1))
                .Push(ImGuiCol.Header, PopupSurfaceStyle.Header)
                .Push(ImGuiCol.HeaderHovered, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.HeaderActive, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.SliderGrab, new Vector4(128 / 255f, 109 / 255f, 150 / 255f, 1))
                .Push(ImGuiCol.SliderGrabActive, PopupSurfaceStyle.Accent)
                .Push(ImGuiCol.PlotHistogram, PopupSurfaceStyle.Rule)
                .Push(ImGuiCol.ScrollbarBg, Surface)
                .Push(ImGuiCol.ScrollbarGrab, PopupSurfaceStyle.Rule);
        }

        public void Dispose()
        {
            _colors.Dispose();
            _styles.Dispose();
            _font.Dispose();
        }
    }
}
