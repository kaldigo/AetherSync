using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;
using static LightlessSync.UI.Style.PopupSurfaceStyle;

namespace LightlessSync.UI.Style;

internal enum PopupLayout { Menu, Form }

internal sealed class PopupStyle : IDisposable
{
    private readonly IDisposable _font;
    private readonly PopupSurfaceStyle _surface;
    private readonly IDisposable _style;
    private readonly IDisposable _colors;

    public PopupStyle(PopupLayout layout = PopupLayout.Menu)
    {
        float scale = ImGuiHelpers.GlobalScale;
        bool form = layout == PopupLayout.Form;
        Vector2 padding = layout switch
        {
            PopupLayout.Form => new(8f, 8f),
            _ => new(10f, 10f),
        };
        Vector2 spacing = layout switch
        {
            PopupLayout.Form => new(6f, 6f),
            _ => new(8f, 9f),
        };
        _font = ImRaii.PushFont(UiBuilder.DefaultFont);
        _surface = new PopupSurfaceStyle();
        _style = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, padding * scale)
            .Push(ImGuiStyleVar.ItemSpacing, spacing * scale)
            .Push(ImGuiStyleVar.FramePadding, (form ? new Vector2(8f, 5f) : new Vector2(4f, 3f)) * scale)
            .Push(ImGuiStyleVar.FrameBorderSize, form ? scale : 0f)
            .Push(ImGuiStyleVar.FrameRounding, (form ? 3f : 2f) * scale);
        _colors = ImRaii.PushColor(ImGuiCol.Text, TextColor)
            .Push(ImGuiCol.Button, form ? Control : Vector4.Zero)
            .Push(ImGuiCol.ButtonHovered, Header).Push(ImGuiCol.ButtonActive, Rule)
            .Push(ImGuiCol.Header, Header).Push(ImGuiCol.HeaderHovered, Header).Push(ImGuiCol.HeaderActive, Rule)
            .Push(ImGuiCol.FrameBg, Control).Push(ImGuiCol.FrameBgHovered, Header).Push(ImGuiCol.FrameBgActive, Header)
            .Push(ImGuiCol.Separator, Rule);
    }

    public void Dispose()
    {
        _colors.Dispose();
        _style.Dispose();
        _surface.Dispose();
        _font.Dispose();
    }
}
