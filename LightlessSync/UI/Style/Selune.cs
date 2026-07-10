using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using LightlessSync.UI;

// imagine putting this goober name here

namespace LightlessSync.UI.Style;

public enum SeluneGradientMode
{
    Vertical,
    Horizontal,
    Both,
}

public enum SeluneHighlightMode
{
    Horizontal,
    Vertical,
    Both,
    Point,
}

public sealed class SeluneGradientSettings
{
    public Vector4 GradientColor { get; init; } = UIColors.Get("LightlessPurple");
    public Vector4? HighlightColor { get; init; }
    public float GradientPeakOpacity { get; init; } = 0.07f;
    public float GradientPeakPosition { get; init; } = 0.035f;
    public float HighlightPeakAlpha { get; init; } = 0.13f;
    public float HighlightEdgeAlpha { get; init; } = 0f;
    public float HighlightMidpoint { get; init; } = 0.45f;
    public float MinimumHighlightHalfHeight { get; init; } = 25f;
    public float MinimumHighlightHalfWidth { get; init; } = 25f;
    public float HighlightFadeInSpeed { get; init; } = 14f;
    public float HighlightFadeOutSpeed { get; init; } = 8f;
    public float HighlightBorderThickness { get; init; } = 10f;
    public float HighlightBorderRounding { get; init; } = 8f;
    public SeluneGradientMode BackgroundMode { get; init; } = SeluneGradientMode.Vertical;
    public SeluneHighlightMode HighlightMode { get; init; } = SeluneHighlightMode.Horizontal;

    private static SeluneGradientSettings? _cachedDefault;

    public static SeluneGradientSettings Default
        => _cachedDefault ??= new()
        {
            GradientColor = UIColors.Get("LightlessPurple"),
            HighlightColor = UIColors.Get("LightlessPurple"),
        };

    internal static void InvalidateCachedDefault()
        => _cachedDefault = null;
}

public static class Selune
{
    [ThreadStatic] private static SeluneCanvas? _activeCanvas;

    public static SeluneCanvas Begin(SeluneBrush brush, ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, SeluneGradientSettings? settings = null)
    {
        var canvas = new SeluneCanvas(brush, drawList, windowPos, windowSize, settings ?? SeluneGradientSettings.Default, _activeCanvas);
        _activeCanvas = canvas;
        return canvas;
    }

    internal static void Release(SeluneCanvas canvas)
    {
        if (_activeCanvas == canvas)
            _activeCanvas = canvas.Previous;
    }

    public static void RegisterHighlight(
        Vector2 rectMin,
        Vector2 rectMax,
        SeluneHighlightMode? modeOverride = null,
        bool borderOnly = false,
        float? borderThicknessOverride = null,
        bool exactSize = false,
        bool clipToElement = false,
        Vector2? clipPadding = null,
        float? roundingOverride = null,
        bool spanFullWidth = false,
        Vector4? highlightColorOverride = null,
        float? highlightAlphaOverride = null)
        => _activeCanvas?.RegisterHighlight(
            rectMin,
            rectMax,
            modeOverride,
            borderOnly,
            borderThicknessOverride,
            exactSize,
            clipToElement,
            clipPadding,
            roundingOverride,
            spanFullWidth,
            highlightColorOverride,
            highlightAlphaOverride);
}

public sealed class SeluneBrush
{
    private readonly List<SeluneHighlightState> _highlights = [];
    private readonly List<SeluneHighlightRenderState> _renderStates = [];

    internal void BeginFrame()
    {
        foreach (var highlight in _highlights)
        {
            highlight.BeginFrame();
        }
    }

    internal void RegisterHighlight(Vector2 center, Vector2 halfSize, SeluneHighlightMode mode, bool borderOnly, float borderThickness, bool useClipRect, Vector2 clipMin, Vector2 clipMax, float rounding, Vector4? highlightColorOverride, float? highlightAlphaOverride, Vector2 windowPos)
    {
        if (halfSize.X <= 0f || halfSize.Y <= 0f)
            return;

        var localCenter = center - windowPos;
        var localClipMin = clipMin - windowPos;
        var localClipMax = clipMax - windowPos;
        var thickness = borderOnly ? Math.Max(borderThickness, 0f) : 0f;
        var matchingHighlight = FindMatchingHighlight(localCenter, halfSize, mode, borderOnly, thickness, useClipRect, localClipMin, localClipMax, rounding, highlightColorOverride, highlightAlphaOverride);

        if (matchingHighlight != null)
        {
            matchingHighlight.Refresh(localCenter, halfSize, mode, borderOnly, thickness, useClipRect, localClipMin, localClipMax, rounding, highlightColorOverride, highlightAlphaOverride);
            return;
        }

        var highlight = new SeluneHighlightState();
        highlight.Refresh(localCenter, halfSize, mode, borderOnly, thickness, useClipRect, localClipMin, localClipMax, rounding, highlightColorOverride, highlightAlphaOverride);
        _highlights.Add(highlight);
    }

    internal void UpdateFade(float deltaTime, SeluneGradientSettings settings)
    {
        for (int i = _highlights.Count - 1; i >= 0; --i)
        {
            var highlight = _highlights[i];
            highlight.UpdateFade(deltaTime, settings);
            if (!highlight.ShouldKeep)
            {
                _highlights.RemoveAt(i);
            }
        }
    }

    internal bool HasRenderableHighlights()
    {
        foreach (var highlight in _highlights)
        {
            if (highlight.HasHighlight)
            {
                return true;
            }
        }

        return false;
    }

    internal IReadOnlyList<SeluneHighlightRenderState> GetRenderStates(Vector2 windowPos)
    {
        _renderStates.Clear();

        AppendRenderStates(windowPos, borderOnly: false);
        AppendRenderStates(windowPos, borderOnly: true);

        return _renderStates;
    }

    private void AppendRenderStates(Vector2 windowPos, bool borderOnly)
    {
        foreach (var highlight in _highlights)
        {
            if (highlight.BorderOnly != borderOnly || !highlight.HasHighlight)
            {
                continue;
            }

            _renderStates.Add(highlight.ToRenderState(windowPos));
        }
    }

    private SeluneHighlightState? FindMatchingHighlight(
        Vector2 localCenter,
        Vector2 halfSize,
        SeluneHighlightMode mode,
        bool borderOnly,
        float borderThickness,
        bool useClipRect,
        Vector2 localClipMin,
        Vector2 localClipMax,
        float rounding,
        Vector4? highlightColorOverride,
        float? highlightAlphaOverride)
    {
        foreach (var highlight in _highlights)
        {
            if (highlight.Matches(localCenter, halfSize, mode, borderOnly, borderThickness, useClipRect, localClipMin, localClipMax, rounding, highlightColorOverride, highlightAlphaOverride))
            {
                return highlight;
            }
        }

        return null;
    }
}

internal sealed class SeluneHighlightState
{
    private const float PositionTolerance = 0.75f;
    private const float SizeTolerance = 0.75f;
    private const float ScalarTolerance = 0.05f;
    private const float AlphaTolerance = 0.01f;

    public Vector2 LocalCenter { get; private set; }
    public Vector2 HalfSize { get; private set; }
    public SeluneHighlightMode Mode { get; private set; }
    public bool BorderOnly { get; private set; }
    public float BorderThickness { get; private set; }
    public bool UseClipRect { get; private set; }
    public Vector2 LocalClipMin { get; private set; }
    public Vector2 LocalClipMax { get; private set; }
    public float Rounding { get; private set; }
    public float Intensity { get; private set; }
    public Vector4? ColorOverride { get; private set; }
    public float? AlphaOverride { get; private set; }
    public bool UsedThisFrame { get; private set; }
    public bool HasHighlight => HalfSize.X > 0f && HalfSize.Y > 0f && Intensity > 0.001f;
    public bool ShouldKeep => UsedThisFrame || Intensity > 0.001f;

    public void BeginFrame()
    {
        UsedThisFrame = false;
    }

    public void Refresh(
        Vector2 localCenter,
        Vector2 halfSize,
        SeluneHighlightMode mode,
        bool borderOnly,
        float borderThickness,
        bool useClipRect,
        Vector2 localClipMin,
        Vector2 localClipMax,
        float rounding,
        Vector4? colorOverride,
        float? alphaOverride)
    {
        UsedThisFrame = true;
        LocalCenter = localCenter;
        HalfSize = halfSize;
        Mode = mode;
        BorderOnly = borderOnly;
        BorderThickness = borderThickness;
        UseClipRect = useClipRect;
        LocalClipMin = localClipMin;
        LocalClipMax = localClipMax;
        Rounding = rounding;
        ColorOverride = colorOverride;
        AlphaOverride = alphaOverride;
    }

    public void UpdateFade(float deltaTime, SeluneGradientSettings settings)
    {
        if (deltaTime <= 0f)
        {
            return;
        }

        if (UsedThisFrame)
        {
            Intensity = MathF.Min(1f, Intensity + deltaTime * settings.HighlightFadeInSpeed);
        }
        else
        {
            Intensity = MathF.Max(0f, Intensity - deltaTime * settings.HighlightFadeOutSpeed);
        }
    }

    public bool Matches(
        Vector2 localCenter,
        Vector2 halfSize,
        SeluneHighlightMode mode,
        bool borderOnly,
        float borderThickness,
        bool useClipRect,
        Vector2 localClipMin,
        Vector2 localClipMax,
        float rounding,
        Vector4? colorOverride,
        float? alphaOverride)
    {
        return Mode == mode
            && BorderOnly == borderOnly
            && UseClipRect == useClipRect
            && NearlyEqual(LocalCenter, localCenter, PositionTolerance)
            && NearlyEqual(HalfSize, halfSize, SizeTolerance)
            && NearlyEqual(BorderThickness, borderThickness, ScalarTolerance)
            && NearlyEqual(LocalClipMin, localClipMin, PositionTolerance)
            && NearlyEqual(LocalClipMax, localClipMax, PositionTolerance)
            && NearlyEqual(Rounding, rounding, ScalarTolerance)
            && NullableNearlyEqual(ColorOverride, colorOverride)
            && NullableNearlyEqual(AlphaOverride, alphaOverride, AlphaTolerance);
    }

    public SeluneHighlightRenderState ToRenderState(Vector2 windowPos)
        => new(
            windowPos + LocalCenter,
            HalfSize,
            Mode,
            BorderOnly,
            BorderThickness,
            UseClipRect,
            windowPos + LocalClipMin,
            windowPos + LocalClipMax,
            Rounding,
            Intensity,
            ColorOverride,
            AlphaOverride);

    private static bool NearlyEqual(Vector2 left, Vector2 right, float tolerance)
        => NearlyEqual(left.X, right.X, tolerance) && NearlyEqual(left.Y, right.Y, tolerance);

    private static bool NearlyEqual(float left, float right, float tolerance)
        => MathF.Abs(left - right) <= tolerance;

    private static bool NullableNearlyEqual(float? left, float? right, float tolerance)
        => left.HasValue == right.HasValue
           && (!left.HasValue || NearlyEqual(left.Value, right!.Value, tolerance));

    private static bool NullableNearlyEqual(Vector4? left, Vector4? right)
        => left.HasValue == right.HasValue
           && (!left.HasValue || NearlyEqual(left.Value, right!.Value, ScalarTolerance));

    private static bool NearlyEqual(Vector4 left, Vector4 right, float tolerance)
        => NearlyEqual(left.X, right.X, tolerance)
            && NearlyEqual(left.Y, right.Y, tolerance)
            && NearlyEqual(left.Z, right.Z, tolerance)
            && NearlyEqual(left.W, right.W, tolerance);
}

internal readonly struct SeluneHighlightRenderState
{
    public SeluneHighlightRenderState(
        Vector2 center,
        Vector2 halfSize,
        SeluneHighlightMode mode,
        bool borderOnly,
        float borderThickness,
        bool useClipRect,
        Vector2 clipMin,
        Vector2 clipMax,
        float rounding,
        float intensity,
        Vector4? colorOverride,
        float? alphaOverride)
    {
        Center = center;
        HalfSize = halfSize;
        Mode = mode;
        BorderOnly = borderOnly;
        BorderThickness = borderThickness;
        UseClipRect = useClipRect;
        ClipMin = clipMin;
        ClipMax = clipMax;
        Rounding = rounding;
        Intensity = intensity;
        ColorOverride = colorOverride;
        AlphaOverride = alphaOverride;
    }

    public Vector2 Center { get; }
    public Vector2 HalfSize { get; }
    public SeluneHighlightMode Mode { get; }
    public bool BorderOnly { get; }
    public float BorderThickness { get; }
    public bool UseClipRect { get; }
    public Vector2 ClipMin { get; }
    public Vector2 ClipMax { get; }
    public float Rounding { get; }
    public float Intensity { get; }
    public Vector4? ColorOverride { get; }
    public float? AlphaOverride { get; }

    public bool HasHighlight => HalfSize.X > 0f && HalfSize.Y > 0f && Intensity > 0.001f;
}

public sealed class SeluneCanvas : IDisposable
{
    private readonly SeluneBrush _brush;
    private readonly ImDrawListPtr _drawList;
    private readonly Vector2 _windowPos;
    private readonly Vector2 _windowSize;
    private readonly SeluneGradientSettings _settings;
    private bool _fadeUpdatedThisFrame;

    internal SeluneCanvas? Previous { get; }

    internal SeluneCanvas(SeluneBrush brush, ImDrawListPtr drawList, Vector2 windowPos, Vector2 windowSize, SeluneGradientSettings settings, SeluneCanvas? previous)
    {
        _brush = brush;
        _drawList = drawList;
        _windowPos = windowPos;
        _windowSize = windowSize;
        _settings = settings;
        Previous = previous;
        _fadeUpdatedThisFrame = false;

        _brush.BeginFrame();
    }

    public void DrawGradient(float gradientTopY, float gradientBottomY, float deltaTime)
    {
        DrawInternal(gradientTopY, gradientBottomY, deltaTime, true, true);
    }

    public void DrawBackground(float gradientTopY, float gradientBottomY, float deltaTime)
    {
        DrawInternal(gradientTopY, gradientBottomY, deltaTime, true, false);
    }

    public void DrawHighlightOnly(float gradientTopY, float gradientBottomY, float deltaTime)
    {
        DrawInternal(gradientTopY, gradientBottomY, deltaTime, false, true);
    }

    public void DrawHighlightOnly(float deltaTime)
        => DrawHighlightOnly(_windowPos.Y, _windowPos.Y + _windowSize.Y, deltaTime);

    public void Animate(float deltaTime)
    {
        UpdateFadeOnce(deltaTime);
    }

    private void UpdateFadeOnce(float deltaTime)
    {
        if (_fadeUpdatedThisFrame)
            return;

        _brush.UpdateFade(deltaTime, _settings);
        _fadeUpdatedThisFrame = true;
    }

    private void DrawInternal(float gradientTopY, float gradientBottomY, float deltaTime, bool drawBackground, bool drawHighlight)
    {
        UpdateFadeOnce(deltaTime);

        var hasHighlights = drawHighlight && _brush.HasRenderableHighlights();
        if (!drawBackground && !hasHighlights)
        {
            return;
        }

        SeluneRenderer.DrawGradient(
            _drawList,
            _windowPos,
            _windowSize,
            gradientTopY,
            gradientBottomY,
            hasHighlights ? _brush.GetRenderStates(_windowPos) : Array.Empty<SeluneHighlightRenderState>(),
            _settings,
            drawBackground,
            hasHighlights);
    }

    internal void RegisterHighlight(
        Vector2 rectMin,
        Vector2 rectMax,
        SeluneHighlightMode? modeOverride,
        bool borderOnly,
        float? borderThicknessOverride,
        bool exactSize,
        bool clipToElement,
        Vector2? clipPadding,
        float? roundingOverride,
        bool spanFullWidth,
        Vector4? highlightColorOverride,
        float? highlightAlphaOverride)
    {
        if (spanFullWidth)
        {
            rectMin.X = _windowPos.X;
            rectMax.X = _windowPos.X + _windowSize.X;
        }

        var size = rectMax - rectMin;
        if (size.X <= 0f || size.Y <= 0f)
            return;

        var center = rectMin + size * 0.5f;
        var halfWidth = exactSize ? size.X * 0.5f : Math.Max(size.X * 0.5f, _settings.MinimumHighlightHalfWidth * ImGuiHelpers.GlobalScale);
        var halfHeight = exactSize ? size.Y * 0.5f : Math.Max(size.Y * 0.5f, _settings.MinimumHighlightHalfHeight * ImGuiHelpers.GlobalScale);
        var mode = modeOverride ?? _settings.HighlightMode;
        var thickness = borderOnly ? (borderThicknessOverride ?? _settings.HighlightBorderThickness) * ImGuiHelpers.GlobalScale : 0f;
        var useClip = clipToElement;
        var padding = clipPadding ?? (borderOnly && thickness > 0f
            ? new Vector2(thickness)
            : Vector2.Zero);
        var clipMin = rectMin - padding;
        var clipMax = rectMax + padding;
        var rounding = (roundingOverride ?? _settings.HighlightBorderRounding) * ImGuiHelpers.GlobalScale;

        _brush.RegisterHighlight(center, new Vector2(halfWidth, halfHeight), mode, borderOnly, thickness, useClip, clipMin, clipMax, rounding, highlightColorOverride, highlightAlphaOverride, _windowPos);
        _fadeUpdatedThisFrame = false;
    }

    public void Dispose()
        => Selune.Release(this);
}
                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                            // i wonder which sync will copy this shitty code now
internal static class SeluneRenderer
{
    public static void DrawGradient(
        ImDrawListPtr drawList,
        Vector2 windowPos,
        Vector2 windowSize,
        float gradientTopY,
        float gradientBottomY,
        IReadOnlyList<SeluneHighlightRenderState> highlightStates,
        SeluneGradientSettings settings,
        bool drawBackground = true,
        bool drawHighlight = true)
    {
        var gradientLeft = windowPos.X;
        var gradientRight = windowPos.X + windowSize.X;
        var windowBottomY = windowPos.Y + windowSize.Y;
        var clampedTopY = MathF.Max(gradientTopY, windowPos.Y);
        var clampedBottomY = MathF.Min(gradientBottomY, windowBottomY);

        if (clampedBottomY <= clampedTopY)
            return;

        var color = settings.GradientColor;
        var topColorVec = new Vector4(color.X, color.Y, color.Z, 0f);
        var bottomColorVec = new Vector4(color.X, color.Y, color.Z, 0f);
        var midColorVec = new Vector4(color.X, color.Y, color.Z, settings.GradientPeakOpacity);

        if (drawBackground)
        {
            DrawBackground(
                drawList,
                gradientLeft,
                gradientRight,
                clampedTopY,
                clampedBottomY,
                topColorVec,
                midColorVec,
                bottomColorVec,
                settings,
                settings.BackgroundMode);
        }

        if (!drawHighlight)
            return;

        foreach (var highlightState in highlightStates)
        {
            DrawHighlight(
                drawList,
                gradientLeft,
                gradientRight,
                clampedTopY,
                clampedBottomY,
                highlightState,
                settings);
        }
    }

    private static void DrawBackground(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector4 topColorVec,
        Vector4 midColorVec,
        Vector4 bottomColorVec,
        SeluneGradientSettings settings,
        SeluneGradientMode mode)
    {
        var peakPosition = Math.Clamp(settings.GradientPeakPosition, 0.01f, 0.99f);
        switch (mode)
        {
            case SeluneGradientMode.Vertical:
                DrawVerticalBackground(drawList, gradientLeft, gradientRight, clampedTopY, clampedBottomY, topColorVec, midColorVec, bottomColorVec, peakPosition);
                break;
            case SeluneGradientMode.Horizontal:
                DrawHorizontalBackground(drawList, gradientLeft, gradientRight, clampedTopY, clampedBottomY, topColorVec, midColorVec, bottomColorVec, peakPosition);
                break;
            case SeluneGradientMode.Both:
                DrawVerticalBackground(drawList, gradientLeft, gradientRight, clampedTopY, clampedBottomY, topColorVec, midColorVec, bottomColorVec, peakPosition);
                DrawHorizontalBackground(drawList, gradientLeft, gradientRight, clampedTopY, clampedBottomY, topColorVec, midColorVec, bottomColorVec, peakPosition);
                break;
        }
    }

    private static void DrawVerticalBackground(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector4 topColorVec,
        Vector4 midColorVec,
        Vector4 bottomColorVec,
        float peakPosition)
    {
        var topColor = ImGui.ColorConvertFloat4ToU32(topColorVec);
        var midColor = ImGui.ColorConvertFloat4ToU32(midColorVec);
        var bottomColor = ImGui.ColorConvertFloat4ToU32(bottomColorVec);

        var midY = clampedTopY + (clampedBottomY - clampedTopY) * peakPosition;
        drawList.AddRectFilledMultiColor(
            new Vector2(gradientLeft, clampedTopY),
            new Vector2(gradientRight, midY),
            topColor,
            topColor,
            midColor,
            midColor);

        drawList.AddRectFilledMultiColor(
            new Vector2(gradientLeft, midY),
            new Vector2(gradientRight, clampedBottomY),
            midColor,
            midColor,
            bottomColor,
            bottomColor);
    }

    private static void DrawHorizontalBackground(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector4 leftColorVec,
        Vector4 midColorVec,
        Vector4 rightColorVec,
        float peakPosition)
    {
        var leftColor = ImGui.ColorConvertFloat4ToU32(leftColorVec);
        var midColor = ImGui.ColorConvertFloat4ToU32(midColorVec);
        var rightColor = ImGui.ColorConvertFloat4ToU32(rightColorVec);

        var midX = gradientLeft + (gradientRight - gradientLeft) * peakPosition;
        drawList.AddRectFilledMultiColor(
            new Vector2(gradientLeft, clampedTopY),
            new Vector2(midX, clampedBottomY),
            leftColor,
            midColor,
            midColor,
            leftColor);

        drawList.AddRectFilledMultiColor(
            new Vector2(midX, clampedTopY),
            new Vector2(gradientRight, clampedBottomY),
            midColor,
            rightColor,
            rightColor,
            midColor);
    }

    private static void DrawHighlight(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        SeluneHighlightRenderState highlightState,
        SeluneGradientSettings settings)
    {
        if (!highlightState.HasHighlight)
            return;

        var highlightColor = highlightState.ColorOverride ?? settings.HighlightColor ?? settings.GradientColor;
        var clampedIntensity = Math.Clamp(highlightState.Intensity, 0f, 1f);
        var alphaScale = Math.Max(highlightState.AlphaOverride ?? 1f, 0f);
        var peakAlpha = Math.Clamp(settings.HighlightPeakAlpha * clampedIntensity * alphaScale, 0f, 1f);
        var edgeAlpha = Math.Clamp(settings.HighlightEdgeAlpha * clampedIntensity * alphaScale, 0f, 1f);

        if (peakAlpha <= 0f && edgeAlpha <= 0f)
            return;

        var highlightEdgeVec = new Vector4(highlightColor.X, highlightColor.Y, highlightColor.Z, edgeAlpha);
        var highlightPeakVec = new Vector4(highlightColor.X, highlightColor.Y, highlightColor.Z, peakAlpha);
        var center = highlightState.Center;
        var halfSize = highlightState.HalfSize;

        if (highlightState.UseClipRect)
            drawList.PushClipRect(highlightState.ClipMin, highlightState.ClipMax, true);

        switch (highlightState.Mode)
        {
            case SeluneHighlightMode.Horizontal:
                DrawHorizontalHighlight(
                    drawList,
                    gradientLeft,
                    gradientRight,
                    clampedTopY,
                    clampedBottomY,
                    center,
                    halfSize,
                    highlightEdgeVec,
                    highlightPeakVec,
                    settings.HighlightMidpoint,
                    highlightState.BorderOnly,
                    highlightState.BorderThickness,
                    highlightState.Rounding);
                break;

            case SeluneHighlightMode.Vertical:
                DrawVerticalHighlight(
                    drawList,
                    gradientLeft,
                    gradientRight,
                    clampedTopY,
                    clampedBottomY,
                    center,
                    halfSize,
                    highlightEdgeVec,
                    highlightPeakVec,
                    settings.HighlightMidpoint,
                    highlightState.BorderOnly,
                    highlightState.BorderThickness,
                    highlightState.Rounding);
                break;

            case SeluneHighlightMode.Both:
                DrawCombinedHighlight(
                    drawList,
                    gradientLeft,
                    gradientRight,
                    clampedTopY,
                    clampedBottomY,
                    center,
                    halfSize,
                    highlightEdgeVec,
                    highlightPeakVec,
                    highlightState.BorderOnly,
                    highlightState.BorderThickness,
                    highlightState.Rounding);
                break;

            case SeluneHighlightMode.Point:
                DrawPointHighlight(
                    drawList,
                    center,
                    halfSize,
                    highlightEdgeVec,
                    highlightPeakVec,
                    highlightState.BorderOnly,
                    highlightState.BorderThickness);
                break;
        }

        if (highlightState.UseClipRect)
            drawList.PopClipRect();
    }

    private static void DrawHorizontalHighlight(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector2 center,
        Vector2 halfSize,
        Vector4 edgeColor,
        Vector4 peakColor,
        float midpoint,
        bool borderOnly,
        float borderThickness,
        float rounding)
    {
        var highlightTop = MathF.Max(clampedTopY, center.Y - halfSize.Y);
        var highlightBottom = MathF.Min(clampedBottomY, center.Y + halfSize.Y);
        if (highlightBottom <= highlightTop)
            return;

        var highlightLeft = MathF.Max(gradientLeft, center.X - halfSize.X);
        var highlightRight = MathF.Min(gradientRight, center.X + halfSize.X);

        if (highlightRight <= highlightLeft || highlightBottom <= highlightTop)
            return;

        if (!borderOnly || borderThickness <= 0f)
        {
            DrawHorizontalHighlightRect(
                drawList,
                highlightLeft,
                highlightRight,
                highlightTop,
                highlightBottom,
                edgeColor,
                peakColor,
                midpoint,
                1f);
            return;
        }

        var innerTop = MathF.Min(highlightBottom, MathF.Max(highlightTop, center.Y - MathF.Max(halfSize.Y - borderThickness, 0f)));
        var innerBottom = MathF.Max(highlightTop, MathF.Min(highlightBottom, center.Y + MathF.Max(halfSize.Y - borderThickness, 0f)));
        var edgeU32 = ImGui.ColorConvertFloat4ToU32(edgeColor);
        var peakU32 = ImGui.ColorConvertFloat4ToU32(peakColor);

        if (innerTop > highlightTop)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(highlightLeft, highlightTop),
                new Vector2(highlightRight, innerTop),
                edgeU32,
                edgeU32,
                peakU32,
                peakU32);
        }

        if (innerBottom < highlightBottom)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(highlightLeft, innerBottom),
                new Vector2(highlightRight, highlightBottom),
                peakU32,
                peakU32,
                edgeU32,
                edgeU32);
        }
    }

    private static void DrawVerticalHighlight(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector2 center,
        Vector2 halfSize,
        Vector4 edgeColor,
        Vector4 peakColor,
        float midpoint,
        bool borderOnly,
        float borderThickness,
        float rounding)
    {
        var highlightTop = MathF.Max(clampedTopY, center.Y - halfSize.Y);
        var highlightBottom = MathF.Min(clampedBottomY, center.Y + halfSize.Y);
        var highlightLeft = MathF.Max(gradientLeft, center.X - halfSize.X);
        var highlightRight = MathF.Min(gradientRight, center.X + halfSize.X);

        if (highlightRight <= highlightLeft || highlightBottom <= highlightTop)
            return;

        if (!borderOnly || borderThickness <= 0f)
        {
            DrawVerticalHighlightRect(
                drawList,
                highlightLeft,
                highlightRight,
                highlightTop,
                highlightBottom,
                edgeColor,
                peakColor,
                midpoint,
                1f);
            return;
        }

        var innerLeft = MathF.Min(highlightRight, MathF.Max(highlightLeft, center.X - MathF.Max(halfSize.X - borderThickness, 0f)));
        var innerRight = MathF.Max(highlightLeft, MathF.Min(highlightRight, center.X + MathF.Max(halfSize.X - borderThickness, 0f)));
        var edgeU32 = ImGui.ColorConvertFloat4ToU32(edgeColor);
        var peakU32 = ImGui.ColorConvertFloat4ToU32(peakColor);

        if (innerLeft > highlightLeft)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(highlightLeft, highlightTop),
                new Vector2(innerLeft, highlightBottom),
                edgeU32,
                peakU32,
                peakU32,
                edgeU32);
        }

        if (innerRight < highlightRight)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(innerRight, highlightTop),
                new Vector2(highlightRight, highlightBottom),
                peakU32,
                edgeU32,
                edgeU32,
                peakU32);
        }
    }

    private static void DrawCombinedHighlight(
        ImDrawListPtr drawList,
        float gradientLeft,
        float gradientRight,
        float clampedTopY,
        float clampedBottomY,
        Vector2 center,
        Vector2 halfSize,
        Vector4 edgeColor,
        Vector4 peakColor,
        bool borderOnly,
        float borderThickness,
        float rounding)
    {
        var highlightLeft = MathF.Max(gradientLeft, center.X - halfSize.X);
        var highlightRight = MathF.Min(gradientRight, center.X + halfSize.X);
        var highlightTop = MathF.Max(clampedTopY, center.Y - halfSize.Y);
        var highlightBottom = MathF.Min(clampedBottomY, center.Y + halfSize.Y);

        if (highlightRight <= highlightLeft || highlightBottom <= highlightTop)
            return;

        if (borderOnly && borderThickness > 0f)
        {
            DrawRoundedBorderGlow(drawList, center, halfSize, borderThickness, edgeColor, peakColor, rounding);
            return;
        }

        if (!borderOnly || borderThickness <= 0f)
        {
            const float combinedScale = 0.85f;
            DrawHorizontalHighlightRect(
                drawList,
                highlightLeft,
                highlightRight,
                highlightTop,
                highlightBottom,
                edgeColor,
                peakColor,
                0.5f,
                combinedScale);

            DrawVerticalHighlightRect(
                drawList,
                highlightLeft,
                highlightRight,
                highlightTop,
                highlightBottom,
                edgeColor,
                peakColor,
                0.5f,
                combinedScale);
            return;
        }

        var outerLeft = MathF.Max(gradientLeft, highlightLeft - borderThickness);
        var outerRight = MathF.Min(gradientRight, highlightRight + borderThickness);
        var outerTop = MathF.Max(clampedTopY, highlightTop - borderThickness);
        var outerBottom = MathF.Min(clampedBottomY, highlightBottom + borderThickness);

        var edge = ImGui.ColorConvertFloat4ToU32(edgeColor);
        var peak = ImGui.ColorConvertFloat4ToU32(peakColor);

        if (outerTop < highlightTop)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(outerLeft, outerTop),
                new Vector2(outerRight, highlightTop),
                edge,
                edge,
                peak,
                peak);
        }

        if (outerBottom > highlightBottom)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(outerLeft, highlightBottom),
                new Vector2(outerRight, outerBottom),
                peak,
                peak,
                edge,
                edge);
        }

        if (outerLeft < highlightLeft)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(outerLeft, highlightTop),
                new Vector2(highlightLeft, highlightBottom),
                edge,
                peak,
                peak,
                edge);
        }

        if (outerRight > highlightRight)
        {
            drawList.AddRectFilledMultiColor(
                new Vector2(highlightRight, highlightTop),
                new Vector2(outerRight, highlightBottom),
                peak,
                edge,
                edge,
                peak);
        }
    }

    private static void DrawPointHighlight(
        ImDrawListPtr drawList,
        Vector2 center,
        Vector2 halfSize,
        Vector4 edgeColor,
        Vector4 peakColor,
        bool borderOnly,
        float borderThickness)
    {
        if (halfSize.X <= 0f || halfSize.Y <= 0f)
            return;

        if (borderOnly && borderThickness > 0f)
        {
            DrawPointBorderGlow(drawList, center, halfSize, borderThickness, edgeColor, peakColor);
            return;
        }

        const int layers = 7;
        for (int layer = 0; layer < layers; layer++)
        {
            float t = layers <= 1 ? 1f : layer / (layers - 1f);
            float scale = 1f - 0.75f * t;
            var scaledHalfSize = new Vector2(MathF.Max(1f, halfSize.X * scale), MathF.Max(1f, halfSize.Y * scale));
            var color = Vector4.Lerp(edgeColor, peakColor, t);
            DrawEllipseFilled(drawList, center, scaledHalfSize, ImGui.ColorConvertFloat4ToU32(color));
        }
    }

    private static void DrawPointBorderGlow(
        ImDrawListPtr drawList,
        Vector2 center,
        Vector2 halfSize,
        float thickness,
        Vector4 edgeColor,
        Vector4 peakColor)
    {
        int layers = Math.Max(6, (int)MathF.Ceiling(thickness));
        for (int i = 0; i < layers; i++)
        {
            float t = layers <= 1 ? 1f : i / (layers - 1f);
            float offset = thickness * t;
            var expandedHalfSize = new Vector2(MathF.Max(1f, halfSize.X + offset), MathF.Max(1f, halfSize.Y + offset));
            var color = Vector4.Lerp(peakColor, edgeColor, t);
            color.W = Math.Clamp((peakColor.W * 0.8f) + (edgeColor.W - peakColor.W) * t, 0f, 1f);
            DrawEllipseStroke(drawList, center, expandedHalfSize, ImGui.ColorConvertFloat4ToU32(color), 2f);
        }
    }

    private static void DrawEllipseFilled(ImDrawListPtr drawList, Vector2 center, Vector2 halfSize, uint color, int segments = 48)
    {
        if (halfSize.X <= 0f || halfSize.Y <= 0f)
            return;

        BuildEllipsePath(drawList, center, halfSize, segments);
        drawList.PathFillConvex(color);
    }

    private static void DrawEllipseStroke(ImDrawListPtr drawList, Vector2 center, Vector2 halfSize, uint color, float thickness, int segments = 48)
    {
        if (halfSize.X <= 0f || halfSize.Y <= 0f)
            return;

        BuildEllipsePath(drawList, center, halfSize, segments);
        drawList.PathStroke(color, ImDrawFlags.None, MathF.Max(1f, thickness));
    }

    private static void BuildEllipsePath(ImDrawListPtr drawList, Vector2 center, Vector2 halfSize, int segments)
    {
        const float twoPi = MathF.PI * 2f;
        segments = Math.Clamp(segments, 12, 96);
        drawList.PathClear();
        for (int i = 0; i < segments; i++)
        {
            float angle = twoPi * (i / (float)segments);
            var point = new Vector2(
                center.X + MathF.Cos(angle) * halfSize.X,
                center.Y + MathF.Sin(angle) * halfSize.Y);
            drawList.PathLineTo(point);
        }
    }

    private static void DrawRoundedBorderGlow(
        ImDrawListPtr drawList,
        Vector2 center,
        Vector2 halfSize,
        float thickness,
        Vector4 edgeColor,
        Vector4 peakColor,
        float rounding)
    {
        var outlineThickness = MathF.Max(1f, MathF.Min(1.35f * ImGuiHelpers.GlobalScale, thickness));
        var outlineInset = outlineThickness * 0.5f;
        var outlineMin = new Vector2(center.X - halfSize.X + outlineInset, center.Y - halfSize.Y + outlineInset);
        var outlineMax = new Vector2(center.X + halfSize.X - outlineInset, center.Y + halfSize.Y - outlineInset);
        var outlineColor = peakColor with { W = Math.Clamp(MathF.Max(peakColor.W, peakColor.W * 1.25f), 0f, 1f) };

        if (outlineMax.X > outlineMin.X && outlineMax.Y > outlineMin.Y)
        {
            drawList.AddRect(
                outlineMin,
                outlineMax,
                ImGui.ColorConvertFloat4ToU32(outlineColor),
                MathF.Max(0f, rounding - outlineInset),
                ImDrawFlags.RoundCornersAll,
                outlineThickness);
        }

        var glowSpread = MathF.Max(0f, thickness - outlineThickness) * 0.45f;
        int layers = Math.Max(2, (int)MathF.Ceiling(glowSpread));
        for (int i = 0; i < layers; i++)
        {
            float t = (i + 1f) / (layers + 1f);
            float offset = glowSpread * t;
            var min = new Vector2(center.X - halfSize.X - offset, center.Y - halfSize.Y - offset);
            var max = new Vector2(center.X + halfSize.X + offset, center.Y + halfSize.Y + offset);
            var color = Vector4.Lerp(peakColor, edgeColor, t);
            color.W = Math.Clamp(peakColor.W * (0.55f * (1f - t)), 0f, 1f);
            var layerThickness = MathF.Max(1f, outlineThickness * (1f - 0.35f * t));
            drawList.AddRect(
                min,
                max,
                ImGui.ColorConvertFloat4ToU32(color),
                MathF.Max(0f, rounding + offset),
                ImDrawFlags.RoundCornersAll,
                layerThickness);
        }
    }

    private static void DrawHorizontalHighlightRect(
        ImDrawListPtr drawList,
        float left,
        float right,
        float top,
        float bottom,
        Vector4 edgeColor,
        Vector4 peakColor,
        float midpoint,
        float alphaScale)
    {
        if (right <= left || bottom <= top)
            return;

        edgeColor.W *= alphaScale;
        peakColor.W *= alphaScale;

        var edge = ImGui.ColorConvertFloat4ToU32(edgeColor);
        var peak = ImGui.ColorConvertFloat4ToU32(peakColor);
        var highlightMid = top + (bottom - top) * midpoint;

        drawList.AddRectFilledMultiColor(
            new Vector2(left, top),
            new Vector2(right, highlightMid),
            edge,
            edge,
            peak,
            peak);

        drawList.AddRectFilledMultiColor(
            new Vector2(left, highlightMid),
            new Vector2(right, bottom),
            peak,
            peak,
            edge,
            edge);
    }

    private static void DrawVerticalHighlightRect(
        ImDrawListPtr drawList,
        float left,
        float right,
        float top,
        float bottom,
        Vector4 edgeColor,
        Vector4 peakColor,
        float midpoint,
        float alphaScale)
    {
        if (right <= left || bottom <= top)
            return;

        edgeColor.W *= alphaScale;
        peakColor.W *= alphaScale;

        var edge = ImGui.ColorConvertFloat4ToU32(edgeColor);
        var peak = ImGui.ColorConvertFloat4ToU32(peakColor);
        var highlightMid = left + (right - left) * midpoint;

        drawList.AddRectFilledMultiColor(
            new Vector2(left, top),
            new Vector2(highlightMid, bottom),
            edge,
            peak,
            peak,
            edge);

        drawList.AddRectFilledMultiColor(
            new Vector2(highlightMid, top),
            new Vector2(right, bottom),
            peak,
            edge,
            edge,
            peak);
    }
}
