using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.UI.Style;
using System;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal readonly record struct SettingsInputStyle
{
    public SettingsInputStyle()
    {
    }

    public float FramePaddingX { get; init; } = 9f;
    public float FramePaddingY { get; init; } = 5f;
    public float Rounding { get; init; } = 6f;
    public float BorderAlpha { get; init; } = 0.42f;
    public float SelectedBgAlpha { get; init; } = 0.18f;
}

internal static class SettingsInput
{
    public static IDisposable PushStyle(Vector4? accentOverride = null, SettingsInputStyle? styleOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ResolveStyle(styleOverride);
        var accent = accentOverride ?? SettingsPageChromeScope.ResolveAccent(UIColors.Get("LightlessPurpleActive"));
        var accentStrong = UIColors.Get("LightlessPurpleActive");
        var frameBase = Vector4.Lerp(new Vector4(0.08f, 0.08f, 0.10f, 0.99f), UIColors.Get("HeaderGradientTop"), 0.30f);
        var frameHovered = Vector4.Lerp(frameBase, accent, 0.12f);
        frameHovered.W = frameBase.W;
        var frameActive = Vector4.Lerp(frameBase, accentStrong, 0.18f);
        frameActive.W = frameBase.W;
        var border = accent with { W = style.BorderAlpha };
        var selectedBg = accent with { W = style.SelectedBgAlpha };

        return new SettingsInputStyleScope(
            ImRaii.PushColor(ImGuiCol.FrameBg, frameBase),
            ImRaii.PushColor(ImGuiCol.FrameBgHovered, frameHovered),
            ImRaii.PushColor(ImGuiCol.FrameBgActive, frameActive),
            ImRaii.PushColor(ImGuiCol.Border, border),
            ImRaii.PushColor(ImGuiCol.TextSelectedBg, selectedBg),
            ImRaii.PushStyle(ImGuiStyleVar.FrameBorderSize, 1f * scale),
            ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(style.FramePaddingX * scale, style.FramePaddingY * scale)),
            ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, MathF.Max(ImGui.GetStyle().FrameRounding, style.Rounding * scale)));
    }

    private static SettingsInputStyle ResolveStyle(SettingsInputStyle? styleOverride)
        => styleOverride ?? new SettingsInputStyle();

    private readonly struct SettingsInputStyleScope : IDisposable
    {
        private readonly IDisposable _frameBg;
        private readonly IDisposable _frameBgHovered;
        private readonly IDisposable _frameBgActive;
        private readonly IDisposable _border;
        private readonly IDisposable _textSelectedBg;
        private readonly IDisposable _frameBorderSize;
        private readonly IDisposable _framePadding;
        private readonly IDisposable _frameRounding;

        public SettingsInputStyleScope(
            IDisposable frameBg,
            IDisposable frameBgHovered,
            IDisposable frameBgActive,
            IDisposable border,
            IDisposable textSelectedBg,
            IDisposable frameBorderSize,
            IDisposable framePadding,
            IDisposable frameRounding)
        {
            _frameBg = frameBg;
            _frameBgHovered = frameBgHovered;
            _frameBgActive = frameBgActive;
            _border = border;
            _textSelectedBg = textSelectedBg;
            _frameBorderSize = frameBorderSize;
            _framePadding = framePadding;
            _frameRounding = frameRounding;
        }

        public void Dispose()
        {
            _frameRounding.Dispose();
            _framePadding.Dispose();
            _frameBorderSize.Dispose();
            _textSelectedBg.Dispose();
            _border.Dispose();
            _frameBgActive.Dispose();
            _frameBgHovered.Dispose();
            _frameBg.Dispose();
        }
    }
}
