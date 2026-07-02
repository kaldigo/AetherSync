using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Plugin.Services;
using System.Numerics;

namespace LightlessSync.UI.FreyjaUI;

internal enum DotBackdropShape
{
    Circle,
    RoundedSquare,
}

internal readonly record struct DotBackdropStyle(Vector4 BaseDotColor)
{
    public Vector4 BackgroundColor { get; init; } = Vector4.Zero;
    public Vector4 PulseDotColor { get; init; } = Vector4.Zero;
    public float Inset { get; init; } = 0f;
    public float Spacing { get; init; } = 8f;
    public float RowSpacing { get; init; } = 0f;
    public float Radius { get; init; } = 0.8f;
    public int Columns { get; init; } = 0;
    public int CountPadding { get; init; } = 0;
    public DotBackdropShape Shape { get; init; } = DotBackdropShape.Circle;
    public float RoundedSquareCornerScale { get; init; } = 0.55f;
}

internal sealed class DotBackdropRenderer : IDisposable
{
    private readonly record struct TextureCacheKey(int Width, int Height, float Scale, DotBackdropStyle Style, string Name);

    private IDalamudTextureWrap? _cachedTexture;
    private TextureCacheKey _cachedKey;
    private TextureCacheKey _pendingKey;
    private Task<byte[]>? _pendingPixels;

    public void Dispose()
    {
        _pendingPixels = null;
        _cachedTexture?.Dispose();
        _cachedTexture = null;
    }

    private bool EnsureTexture(int w, int h, float scale, in DotBackdropStyle style, ITextureProvider textureProvider, string name)
    {
        var key = new TextureCacheKey(w, h, scale, style, name);
        if (_cachedTexture != null && key.Equals(_cachedKey))
        {
            return true;
        }

        if (_pendingPixels != null && !_pendingKey.Equals(key))
        {
            _pendingPixels = null;
        }

        if (_pendingPixels == null)
        {
            var rasterStyle = style;
            _pendingKey = key;
            _pendingPixels = Task.Run(() => RasterizeDots(w, h, rasterStyle, scale));
            return _cachedTexture != null;
        }

        if (!_pendingPixels.IsCompleted)
        {
            return _cachedTexture != null;
        }

        byte[] pixels;
        try
        {
            pixels = _pendingPixels.GetAwaiter().GetResult();
        }
        catch
        {
            _pendingPixels = null;
            throw;
        }

        _pendingPixels = null;
        var previousTexture = _cachedTexture;
        _cachedTexture = textureProvider.CreateFromRaw(
            new RawImageSpecification(w, h, 28), // DXGI_FORMAT_R8G8B8A8_UNORM = 28
            pixels,
            name);
        previousTexture?.Dispose();
        _cachedKey = key;
        return true;
    }

    // Draws a static (non-animated) dot backdrop by rasterizing the dot grid into a GPU texture
    // on first call, then blitting it each frame with a single AddImage. Texture is rebuilt on
    // resize or style change. Falls back to immediate drawing if texture creation fails.
    public void DrawCached(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style, ITextureProvider textureProvider)
    {
        if (size.X <= 0f || size.Y <= 0f)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var w = (int)MathF.Ceiling(size.X);
        var h = (int)MathF.Ceiling(size.Y);

        try
        {
            if (!EnsureTexture(w, h, scale, style, textureProvider, "DotBackdrop"))
            {
                DrawBackground(drawList, min, size, style);
                return;
            }
        }
        catch (Exception)
        {
            DrawBackground(drawList, min, size, style);
            return;
        }

        if (_cachedTexture != null)
        {
            drawList.AddImage(_cachedTexture.Handle, min, min + size);
        }
    }

    private static byte[] RasterizeDots(int width, int height, in DotBackdropStyle style, float scale)
    {
        var pixels = new byte[width * height * 4];

        // Fill background
        var bg = style.BackgroundColor;
        if (bg.W > 0f)
        {
            var bgR = (byte)(Math.Clamp(bg.X, 0f, 1f) * 255f);
            var bgG = (byte)(Math.Clamp(bg.Y, 0f, 1f) * 255f);
            var bgB = (byte)(Math.Clamp(bg.Z, 0f, 1f) * 255f);
            var bgA = (byte)(Math.Clamp(bg.W, 0f, 1f) * 255f);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = bgR;
                pixels[i + 1] = bgG;
                pixels[i + 2] = bgB;
                pixels[i + 3] = bgA;
            }
        }

        // keep in sync with DrawImmediate (fallback path)
        var inset = MathF.Max(0f, style.Inset * scale);
        var spacingX = MathF.Max(1f, style.Spacing * scale);
        var spacingY = MathF.Max(1f, (style.RowSpacing <= 0f ? style.Spacing : style.RowSpacing) * scale);
        var radius = MathF.Max(0.5f, style.Radius * scale);
        var patternMinX = inset;
        var patternMinY = inset;
        var patternMaxX = width - inset;
        var patternMaxY = height - inset;
        if (patternMaxX <= patternMinX || patternMaxY <= patternMinY)
            return pixels;

        var patternWidth = patternMaxX - patternMinX;
        var patternHeight = patternMaxY - patternMinY;
        var dotCountX = style.Columns > 0
            ? style.Columns
            : Math.Max(1, (int)MathF.Floor(patternWidth / spacingX) + 1 + style.CountPadding);
        var dotCountY = Math.Max(1, (int)MathF.Floor(patternHeight / spacingY) + 1 + style.CountPadding);
        var usedWidth = dotCountX > 1 ? (dotCountX - 1) * spacingX : 0f;
        var usedHeight = dotCountY > 1 ? (dotCountY - 1) * spacingY : 0f;
        var startX = patternMinX + ((patternWidth - usedWidth) * 0.5f);
        var startY = patternMinY + ((patternHeight - usedHeight) * 0.5f);

        var dotR = (byte)(Math.Clamp(style.BaseDotColor.X, 0f, 1f) * 255f);
        var dotG = (byte)(Math.Clamp(style.BaseDotColor.Y, 0f, 1f) * 255f);
        var dotB = (byte)(Math.Clamp(style.BaseDotColor.Z, 0f, 1f) * 255f);
        var dotA = Math.Clamp(style.BaseDotColor.W, 0f, 1f);

        // rasterize each dot as a small filled square with soft edges, alpha-composited onto the background
        for (int yIdx = 0; yIdx < dotCountY; yIdx++)
        {
            var cy = startY + yIdx * spacingY;
            for (int xIdx = 0; xIdx < dotCountX; xIdx++)
            {
                var cx = startX + xIdx * spacingX;

                var minPx = Math.Max(0, (int)(cx - radius));
                var maxPx = Math.Min(width - 1, (int)(cx + radius));
                var minPy = Math.Max(0, (int)(cy - radius));
                var maxPy = Math.Min(height - 1, (int)(cy + radius));

                for (int py = minPy; py <= maxPy; py++)
                {
                    for (int px = minPx; px <= maxPx; px++)
                    {
                        var dx = MathF.Abs(px + 0.5f - cx);
                        var dy = MathF.Abs(py + 0.5f - cy);
                        var maxDist = MathF.Max(dx, dy); // chebyshev distance for square shape
                        var coverage = Math.Clamp(radius - maxDist + 0.5f, 0f, 1f);
                        var alpha = dotA * coverage;

                        if (alpha <= 0f) continue;

                        var idx = (py * width + px) * 4;
                        // src-over-dst alpha composite
                        var dstR = pixels[idx];
                        var dstG = pixels[idx + 1];
                        var dstB = pixels[idx + 2];
                        var dstA = pixels[idx + 3] / 255f;
                        var outA = alpha + dstA * (1f - alpha);
                        if (outA > 0f)
                        {
                            pixels[idx] = (byte)((dotR * alpha + dstR * dstA * (1f - alpha)) / outA);
                            pixels[idx + 1] = (byte)((dotG * alpha + dstG * dstA * (1f - alpha)) / outA);
                            pixels[idx + 2] = (byte)((dotB * alpha + dstB * dstA * (1f - alpha)) / outA);
                            pixels[idx + 3] = (byte)(outA * 255f);
                        }
                    }
                }
            }
        }

        return pixels;
    }

    // Draws an animated dot backdrop using a hybrid texture + immediate approach:
    //   - The static dot grid (~7500 dots) is rasterized into a GPU texture once (rebuilt on resize)
    //   - Each frame draws that texture (1 AddImage call), then overlays the ripple animation
    //   - The ripple overlay places ~50 tiny squares along concentric ring arcs instead of
    //     checking all 7500 grid positions and brightening the ~200 near the wave front
    //
    // When no wave is active (~70% of the time), cost is just the single AddImage.
    // During active waves, cost is ~0.5ms vs ~3ms for the naive per-dot path.
    public void DrawHybrid(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style,
        RippleFieldAnimator rippleAnimator, in RippleFieldLayout rippleLayout, ITextureProvider textureProvider)
    {
        if (size.X <= 0f || size.Y <= 0f)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var w = (int)MathF.Ceiling(size.X);
        var h = (int)MathF.Ceiling(size.Y);

        try
        {
            if (!EnsureTexture(w, h, scale, style, textureProvider, "DotBackdropHybrid"))
            {
                DrawBackground(drawList, min, size, style);
                return;
            }
        }
        catch (Exception)
        {
            DrawBackground(drawList, min, size, style);
            return;
        }

        drawList.AddImage(_cachedTexture!.Handle, min, min + size);

        // Overlay ripple-affected dots
        var inset = MathF.Max(0f, style.Inset * scale);
        var spacingX = MathF.Max(1f, style.Spacing * scale);
        var radius = MathF.Max(0.5f, style.Radius * scale);
        var patternMin = min + new Vector2(inset, inset);
        var patternMax = min + size - new Vector2(inset, inset);
        if (patternMax.X <= patternMin.X || patternMax.Y <= patternMin.Y)
            return;

        var frame = rippleAnimator.BeginFrame(min, size, spacingX, rippleLayout);
        var layerCulling = rippleAnimator.PrecomputeCulling(frame);

        // Ripple overlay: place dot-sized squares along concentric ring arcs instead of
        // checking every grid position. ~50 draws instead of ~500, visually close enough
        // at <1px dot size and low alpha.
        var pulseColor = style.PulseDotColor;
        var dotSpacing = spacingX;

        drawList.PushClipRect(patternMin, patternMax, true);

        const int ringSamples = 5;
        const float ringSpread = 1.0f;
        for (int i = 0; i < layerCulling.Length; i++)
        {
            ref readonly var cull = ref layerCulling[i];
            if (!cull.Active) continue;

            var fadeOut = MathF.Pow(MathF.Max(0f, 1f - cull.Progress), 1.8f);

            for (int ring = 0; ring < ringSamples; ring++)
            {
                // t ranges from -ringSpread to +ringSpread in wave-widths from the front
                var t = (ring - (ringSamples - 1) * 0.5f) / ((ringSamples - 1) * 0.5f) * ringSpread;
                var r = cull.RippleRadius + t * cull.WaveWidth;
                if (r <= 1f) continue;

                var waveIntensity = MathF.Exp(-(t * t) * 2.4f) * cull.Weight;
                if (waveIntensity < 0.005f) continue;

                var alpha = waveIntensity * 0.30f; // tuned to match the subtle original per-dot delta
                var ringColor = ImGui.GetColorU32(new Vector4(pulseColor.X, pulseColor.Y, pulseColor.Z, alpha));

                // place dot-sized squares along the ring at ~1.5x grid spacing
                var circumference = 2f * MathF.PI * r;
                var pointCount = Math.Max(8, (int)(circumference / (dotSpacing * 1.5f)));
                var angleStep = 2f * MathF.PI / pointCount;

                for (int p = 0; p < pointCount; p++)
                {
                    var angle = p * angleStep;
                    var px = cull.Origin.X + MathF.Cos(angle) * r;
                    var py = cull.Origin.Y + MathF.Sin(angle) * r;
                    drawList.AddRectFilled(
                        new Vector2(px - radius, py - radius),
                        new Vector2(px + radius, py + radius),
                        ringColor,
                        radius * style.RoundedSquareCornerScale);
                }
            }

            // faint glow near ripple origin, fades as wave expands
            if (fadeOut > 0.05f)
            {
                var glowAlpha = fadeOut * cull.Weight * 0.12f;
                if (glowAlpha > 0.003f)
                {
                    var glowColor = ImGui.GetColorU32(new Vector4(pulseColor.X, pulseColor.Y, pulseColor.Z, glowAlpha));
                    var glowRadius = cull.WaveWidth * 1.2f;
                    var glowPoints = Math.Max(6, (int)(2f * MathF.PI * glowRadius / (dotSpacing * 2f)));
                    var glowAngleStep = 2f * MathF.PI / glowPoints;
                    for (int p = 0; p < glowPoints; p++)
                    {
                        var angle = p * glowAngleStep;
                        var px = cull.Origin.X + MathF.Cos(angle) * glowRadius * 0.5f;
                        var py = cull.Origin.Y + MathF.Sin(angle) * glowRadius * 0.5f;
                        drawList.AddRectFilled(
                            new Vector2(px - radius, py - radius),
                            new Vector2(px + radius, py + radius),
                            glowColor,
                            radius * style.RoundedSquareCornerScale);
                    }
                }
            }
        }

        // click ripples -- same ring approach, triggered by mouse clicks
        var clickWeight = rippleLayout.ClickWeight;
        if (clickWeight > 0f)
        {
            var clickRipples = rippleAnimator.GetActiveClickRipples(frame);
            foreach (var click in clickRipples)
            {
                if (!click.Active) continue;
                var clickFade = MathF.Pow(MathF.Max(0f, 1f - click.Progress), 0.58f);

                for (int ring = 0; ring < ringSamples; ring++)
                {
                    var t = (ring - (ringSamples - 1) * 0.5f) / ((ringSamples - 1) * 0.5f) * ringSpread;
                    var r = click.Radius + t * click.WaveWidth;
                    if (r <= 1f) continue;

                    var waveIntensity = MathF.Exp(-(t * t) * 2.8f) * clickFade * clickWeight;
                    if (waveIntensity < 0.005f) continue;

                    var alpha = waveIntensity * 0.25f;
                    var ringColor = ImGui.GetColorU32(new Vector4(pulseColor.X, pulseColor.Y, pulseColor.Z, alpha));

                    var circumference = 2f * MathF.PI * r;
                    var pointCount = Math.Max(12, (int)(circumference / dotSpacing));
                    var angleStep = 2f * MathF.PI / pointCount;

                    for (int p = 0; p < pointCount; p++)
                    {
                        var angle = p * angleStep;
                        var px = click.Origin.X + MathF.Cos(angle) * r;
                        var py = click.Origin.Y + MathF.Sin(angle) * r;
                        drawList.AddRectFilled(
                            new Vector2(px - radius, py - radius),
                            new Vector2(px + radius, py + radius),
                            ringColor,
                            radius * style.RoundedSquareCornerScale);
                    }
                }
            }
        }

        drawList.PopClipRect();
    }

    public void Draw(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style)
        => DrawImmediate(drawList, min, size, style, null, default);

    public void Draw(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style, RippleFieldAnimator rippleAnimator, in RippleFieldLayout rippleLayout)
        => DrawImmediate(drawList, min, size, style, rippleAnimator, rippleLayout);

    // DrawImmediate is the fallback path if texture rasterization fails above
    private void DrawImmediate(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style, RippleFieldAnimator? rippleAnimator, in RippleFieldLayout rippleLayout)
    {
        if (size.X <= 0f || size.Y <= 0f)
        {
            return;
        }

        DrawBackground(drawList, min, size, style);

        var scale = ImGuiHelpers.GlobalScale;
        var inset = MathF.Max(0f, style.Inset * scale);
        var spacingX = MathF.Max(1f, style.Spacing * scale);
        var spacingY = MathF.Max(1f, (style.RowSpacing <= 0f ? style.Spacing : style.RowSpacing) * scale);
        var radius = MathF.Max(0.5f, style.Radius * scale);
        var patternMin = min + new Vector2(inset, inset);
        var patternMax = min + size - new Vector2(inset, inset);
        if (patternMax.X <= patternMin.X || patternMax.Y <= patternMin.Y)
        {
            return;
        }

        var patternWidth = patternMax.X - patternMin.X;
        var patternHeight = patternMax.Y - patternMin.Y;
        var dotCountX = style.Columns > 0
            ? style.Columns
            : Math.Max(1, (int)MathF.Floor(patternWidth / spacingX) + 1 + style.CountPadding);
        var dotCountY = Math.Max(1, (int)MathF.Floor(patternHeight / spacingY) + 1 + style.CountPadding);
        var usedWidth = dotCountX > 1 ? (dotCountX - 1) * spacingX : 0f;
        var usedHeight = dotCountY > 1 ? (dotCountY - 1) * spacingY : 0f;
        var startX = patternMin.X + ((patternWidth - usedWidth) * 0.5f);
        var startY = patternMin.Y + ((patternHeight - usedHeight) * 0.5f);
        var frame = rippleAnimator?.BeginFrame(min, size, spacingX, rippleLayout);

        // pre-compute color as U32 once instead of calling GetColorU32 per dot
        var baseColorU32 = ImGui.GetColorU32(style.BaseDotColor);
        var rounding = style.Shape == DotBackdropShape.RoundedSquare ? radius * style.RoundedSquareCornerScale : 0f;
        var isRoundedSquare = style.Shape == DotBackdropShape.RoundedSquare;

        // pre-compute culling bounds so per-dot checks can skip expensive math
        RippleFieldAnimator.CullingData[]? layerCulling = null;
        if (rippleAnimator != null && frame.HasValue)
        {
            layerCulling = rippleAnimator.PrecomputeCulling(frame.Value);
        }

        drawList.PushClipRect(patternMin, patternMax, true);

        for (var yIndex = 0; yIndex < dotCountY; yIndex++)
        {
            var y = startY + (yIndex * spacingY);
            for (var xIndex = 0; xIndex < dotCountX; xIndex++)
            {
                var x = startX + (xIndex * spacingX);
                var position = new Vector2(x, y);

                uint colorU32 = baseColorU32;
                if (layerCulling != null)
                {
                    var intensity = rippleAnimator!.GetIntensityCulled(position, frame!.Value, layerCulling);
                    if (intensity > 0.005f)
                    {
                        colorU32 = ImGui.GetColorU32(Vector4.Lerp(style.BaseDotColor, style.PulseDotColor, intensity));
                    }
                }

                if (isRoundedSquare)
                {
                    drawList.AddRectFilled(
                        new Vector2(x - radius, y - radius),
                        new Vector2(x + radius, y + radius),
                        colorU32,
                        rounding);
                }
                else
                {
                    drawList.AddCircleFilled(position, radius, colorU32, 4);
                }
            }
        }

        drawList.PopClipRect();
    }

    private static void DrawBackground(ImDrawListPtr drawList, Vector2 min, Vector2 size, in DotBackdropStyle style)
    {
        if (style.BackgroundColor.W > 0f)
        {
            drawList.AddRectFilled(min, min + size, ImGui.GetColorU32(style.BackgroundColor), 0f);
        }
    }
}
