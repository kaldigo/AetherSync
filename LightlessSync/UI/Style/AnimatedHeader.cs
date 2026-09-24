using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.ManagedFontAtlas;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using System.Numerics;
using System.Threading.Tasks;

namespace LightlessSync.UI.Style;

/// <summary>
/// A reusable animated header component with a gradient background, some funny stars, and shooting star effects to match the lightless void theme a bit.
/// </summary>
public class AnimatedHeader : IDisposable
{
    private struct Particle
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public float Life;
        public float MaxLife;
        public float Size;
        public ParticleType Type;
        public Vector2[]? TrailBuffer;
        public int TrailHead;
        public int TrailCount;
        public float Twinkle;
        public float Depth;
        public Vector4 Color;
    }

    private readonly record struct StaticStar(Vector2 RelativePosition, float Brightness);
    private readonly record struct StaticBackgroundCacheKey(int Width, int Height, float Scale, bool DrawStars, Vector4 TopColor, Vector4 BottomColor, Vector4 StarColor);

    private enum ParticleType
    {
        TwinklingStar,
        ShootingStar
    }

    private readonly List<Particle> _particles = [];
    private readonly List<StaticStar> _staticStars = [];
    private float _particleSpawnTimer;
    private readonly Random _random = new();
    private Vector2 _lastStaticStarSize = Vector2.Zero;
    private IDalamudTextureWrap? _staticBackgroundTexture;
    private StaticBackgroundCacheKey _staticBackgroundKey;
    private StaticBackgroundCacheKey _pendingStaticBackgroundKey;
    private Task<byte[]>? _pendingStaticBackgroundPixels;

    private const float _particleSpawnInterval = 0.2f;
    private const int _maxParticles = 50;
    private const int _staticStarCount = 50;
    private const int _maxTrailLength = 50;
    private const float _edgeFadeDistance = 30f;
    private const float _extendedParticleHeight = 40f;

    public float Height { get; set; } = 150f;

    // Color keys for theming
    public string? TopColorKey { get; set; } = "HeaderGradientTop";
    public string? BottomColorKey { get; set; } = "HeaderGradientBottom";
    public string? StaticStarColorKey { get; set; } = "HeaderStaticStar";
    public string? ShootingStarColorKey { get; set; } = "HeaderShootingStar";

    // Fallbacks if the color keys are not found
    public Vector4 TopColor { get; set; } = new(0.08f, 0.05f, 0.15f, 1.0f);
    public Vector4 BottomColor { get; set; } = new(0.12f, 0.08f, 0.20f, 1.0f);
    public Vector4 StaticStarColor { get; set; } = new(1f, 1f, 1f, 1f);
    public Vector4 ShootingStarColor { get; set; } = new(0.4f, 0.8f, 1.0f, 1.0f);
    public bool EnableParticles { get; set; } = true;

    public bool EnableBottomGradient { get; set; } = true;

    public float GradientOpacity { get; set; } = 1f;

    public float GradientHeight { get; set; } = 60f;

    /// <summary>
    /// Draws the animated header with some customizable content
    /// </summary>
    /// <param name="width">Width of the header</param>
    /// <param name="drawContent">Action to draw custom content inside the header</param>
    public void Draw(float width, Action<Vector2, Vector2> drawContent)
        => DrawCore(width, null, drawContent);

    public void DrawCached(float width, ITextureProvider textureProvider, Action<Vector2, Vector2> drawContent)
        => DrawCore(width, textureProvider, drawContent);

    private void DrawCore(float width, ITextureProvider? textureProvider, Action<Vector2, Vector2> drawContent)
    {
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var windowPadding = ImGui.GetStyle().WindowPadding;

        var headerStart = windowPos + new Vector2(windowPadding.X, windowPadding.Y);
        var headerEnd = headerStart + new Vector2(width, Height);
        var visualStart = new Vector2(windowPos.X, headerStart.Y);
        var visualEnd = new Vector2(windowPos.X + windowSize.X, headerEnd.Y);
        var visualWidth = visualEnd.X - visualStart.X;
        var extendedParticleSize = new Vector2(visualWidth, Height + _extendedParticleHeight);
        var drawList = ImGui.GetWindowDrawList();
        var clipStart = new Vector2(
            windowPos.X,
            windowPos.Y + MathF.Max(0f, ImGui.GetWindowContentRegionMin().Y - windowPadding.Y));

        drawList.PushClipRect(clipStart, windowPos + windowSize, false);
        try
        {
            if (textureProvider is null || !DrawCachedStaticBackground(visualStart, visualEnd, textureProvider))
                DrawGradientBackground(visualStart, visualEnd);

            if (EnableParticles)
                DrawParticleEffects(visualStart, extendedParticleSize);

            if (EnableBottomGradient)
                DrawBottomGradient(visualStart, visualEnd, visualWidth);
        }
        finally
        {
            drawList.PopClipRect();
        }

        drawContent(headerStart, headerEnd);
    }

    private bool DrawCachedStaticBackground(Vector2 headerStart, Vector2 headerEnd, ITextureProvider textureProvider)
    {
        var size = headerEnd - headerStart;
        if (size.X <= 0f || size.Y <= 0f)
        {
            return false;
        }

        var top = ResolveGradientColor(TopColorKey, TopColor);
        var bottom = ResolveGradientColor(BottomColorKey, BottomColor);
        var starBase = ResolveColor(StaticStarColorKey, StaticStarColor);
        var key = new StaticBackgroundCacheKey(
            (int)MathF.Ceiling(size.X),
            (int)MathF.Ceiling(size.Y),
            ImGuiHelpers.GlobalScale,
            EnableParticles,
            top,
            bottom,
            starBase);

        try
        {
            EnsureStaticBackgroundTexture(key, textureProvider);
        }
        catch (Exception)
        {
            _staticBackgroundTexture?.Dispose();
            _staticBackgroundTexture = null;
            return false;
        }

        if (_staticBackgroundTexture is null)
        {
            return false;
        }

        ImGui.GetWindowDrawList().AddImage(_staticBackgroundTexture.Handle, headerStart, headerEnd);
        return true;
    }

    private void EnsureStaticBackgroundTexture(in StaticBackgroundCacheKey key, ITextureProvider textureProvider)
    {
        if (_staticBackgroundTexture != null && key.Equals(_staticBackgroundKey))
        {
            return;
        }

        if (_pendingStaticBackgroundPixels != null && !_pendingStaticBackgroundKey.Equals(key))
        {
            _pendingStaticBackgroundPixels = null;
        }

        if (_pendingStaticBackgroundPixels == null)
        {
            EnsureStaticStars(new Vector2(key.Width, key.Height));
            var pendingKey = key;
            var staticStars = _staticStars.ToArray();
            _pendingStaticBackgroundKey = pendingKey;
            _pendingStaticBackgroundPixels = Task.Run(() => RasterizeStaticBackground(pendingKey, staticStars));
            return;
        }

        if (!_pendingStaticBackgroundPixels.IsCompleted)
        {
            return;
        }

        byte[] pixels;
        try
        {
            pixels = _pendingStaticBackgroundPixels.GetAwaiter().GetResult();
        }
        catch
        {
            _pendingStaticBackgroundPixels = null;
            throw;
        }

        _pendingStaticBackgroundPixels = null;
        var previousTexture = _staticBackgroundTexture;
        _staticBackgroundTexture = textureProvider.CreateFromRaw(
            new RawImageSpecification(key.Width, key.Height, 28),
            pixels,
            "LightlessSync.AnimatedHeader.StaticBackground");
        previousTexture?.Dispose();
        _staticBackgroundKey = key;
    }

    private static byte[] RasterizeStaticBackground(in StaticBackgroundCacheKey key, IReadOnlyList<StaticStar> staticStars)
    {
        var pixels = new byte[key.Width * key.Height * 4];
        for (var y = 0; y < key.Height; y++)
        {
            var t = key.Height <= 1 ? 0f : y / (key.Height - 1f);
            var color = Vector4.Lerp(key.TopColor, key.BottomColor, t);
            for (var x = 0; x < key.Width; x++)
            {
                WritePixel(pixels, key.Width, x, y, color);
            }
        }

        if (!key.DrawStars)
        {
            return pixels;
        }

        foreach (var star in staticStars)
        {
            var starColor = key.StarColor with { W = key.StarColor.W * star.Brightness };
            BlendCircle(pixels, key.Width, key.Height, star.RelativePosition, 1.05f * key.Scale, starColor);
        }

        return pixels;
    }

    private static void WritePixel(byte[] pixels, int width, int x, int y, Vector4 color)
    {
        var offset = ((y * width) + x) * 4;
        pixels[offset] = ToByte(color.X);
        pixels[offset + 1] = ToByte(color.Y);
        pixels[offset + 2] = ToByte(color.Z);
        pixels[offset + 3] = ToByte(color.W);
    }

    private static void BlendPixel(byte[] pixels, int width, int height, int x, int y, Vector4 color)
    {
        if ((uint)x >= (uint)width || (uint)y >= (uint)height)
        {
            return;
        }

        var offset = ((y * width) + x) * 4;
        var sourceAlpha = Math.Clamp(color.W, 0f, 1f);
        var destAlpha = pixels[offset + 3] / 255f;
        var outputAlpha = sourceAlpha + (destAlpha * (1f - sourceAlpha));
        if (outputAlpha <= 0f)
        {
            return;
        }

        pixels[offset] = ToByte(((color.X * sourceAlpha) + ((pixels[offset] / 255f) * destAlpha * (1f - sourceAlpha))) / outputAlpha);
        pixels[offset + 1] = ToByte(((color.Y * sourceAlpha) + ((pixels[offset + 1] / 255f) * destAlpha * (1f - sourceAlpha))) / outputAlpha);
        pixels[offset + 2] = ToByte(((color.Z * sourceAlpha) + ((pixels[offset + 2] / 255f) * destAlpha * (1f - sourceAlpha))) / outputAlpha);
        pixels[offset + 3] = ToByte(outputAlpha);
    }

    private static void BlendCircle(byte[] pixels, int width, int height, Vector2 center, float radius, Vector4 color)
    {
        radius = MathF.Max(0.5f, radius);
        var minX = Math.Max(0, (int)MathF.Floor(center.X - radius - 1f));
        var maxX = Math.Min(width - 1, (int)MathF.Ceiling(center.X + radius + 1f));
        var minY = Math.Max(0, (int)MathF.Floor(center.Y - radius - 1f));
        var maxY = Math.Min(height - 1, (int)MathF.Ceiling(center.Y + radius + 1f));

        for (var y = minY; y <= maxY; y++)
        {
            for (var x = minX; x <= maxX; x++)
            {
                var distance = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), center);
                var coverage = Math.Clamp(radius - distance + 0.5f, 0f, 1f);
                if (coverage <= 0f)
                {
                    continue;
                }

                BlendPixel(pixels, width, height, x, y, color with { W = color.W * coverage });
            }
        }
    }

    private static byte ToByte(float value)
        => (byte)(Math.Clamp(value, 0f, 1f) * 255f);

    /// <summary>
    /// Draws a simple animated header with title and subtitle.
    /// </summary>
    public void DrawSimple(float width, string title, string subtitle, IFontHandle? titleFont = null, Vector4? titleColor = null, Vector4? subtitleColor = null)
    {
        Draw(width, (headerStart, headerEnd) =>
        {
            var textX = 20f;
            var textY = 30f;

            ImGui.SetCursorScreenPos(headerStart + new Vector2(textX, textY));

            if (titleFont != null)
            {
                using (titleFont.Push())
                {
                    ImGui.TextColored(titleColor ?? new Vector4(0.95f, 0.95f, 0.95f, 1.0f), title);
                }
            }
            else
            {
                ImGui.TextColored(titleColor ?? new Vector4(0.95f, 0.95f, 0.95f, 1.0f), title);
            }

            ImGui.SetCursorScreenPos(headerStart + new Vector2(textX, textY + 45f));
            ImGui.TextColored(subtitleColor ?? UIColors.Get("LightlessBlue"), subtitle);
        });
    }

    /// <summary>
    /// Draws a header with title, subtitle, and action buttons in the top-right corner.
    /// </summary>
    public void DrawWithButtons(float width, string title, string subtitle, List<HeaderButton> buttons, IFontHandle? titleFont = null)
    {
        Draw(width, (headerStart, headerEnd) =>
        {
            // Draw title and subtitle
            var textX = 20f;
            var textY = 30f;

            ImGui.SetCursorScreenPos(headerStart + new Vector2(textX, textY));

            if (titleFont != null)
            {
                using (titleFont.Push())
                {
                    ImGui.TextColored(new Vector4(0.95f, 0.95f, 0.95f, 1.0f), title);
                }
            }
            else
            {
                ImGui.TextColored(new Vector4(0.95f, 0.95f, 0.95f, 1.0f), title);
            }

            ImGui.SetCursorScreenPos(headerStart + new Vector2(textX, textY + 45f));
            ImGui.TextColored(UIColors.Get("LightlessBlue"), subtitle);

            // Draw buttons
            if (buttons.Count > 0)
            {
                DrawHeaderButtons(headerStart, width, buttons);
            }
        });
    }

    private void DrawGradientBackground(Vector2 headerStart, Vector2 headerEnd)
    {
        var drawList = ImGui.GetWindowDrawList();

        var top = ResolveGradientColor(TopColorKey, TopColor);
        var bottom = ResolveGradientColor(BottomColorKey, BottomColor);

        drawList.AddRectFilledMultiColor(
            headerStart,
            headerEnd,
            ImGui.GetColorU32(top),
            ImGui.GetColorU32(top),
            ImGui.GetColorU32(bottom),
            ImGui.GetColorU32(bottom)
        );

        if (!EnableParticles)
            return;

        var starBase = ResolveColor(StaticStarColorKey, StaticStarColor);
        var headerSize = headerEnd - headerStart;
        EnsureStaticStars(headerSize);

        foreach (var star in _staticStars)
        {
            var starPos = headerStart + star.RelativePosition;
            var starColor = starBase with { W = starBase.W * star.Brightness };
            drawList.AddCircleFilled(starPos, 1f, ImGui.GetColorU32(starColor));
        }
    }

    private void DrawBottomGradient(Vector2 headerStart, Vector2 headerEnd, float width)
    {
        var drawList = ImGui.GetWindowDrawList();
        var gradientHeight = GradientHeight;
        var bottom = ResolveGradientColor(BottomColorKey, BottomColor);
        if (gradientHeight <= 0f)
        {
            return;
        }

        // 8 gradient bands instead of per-pixel lines
        const int bands = 8;
        for (int i = 0; i < bands; i++)
        {
            var t0 = (float)i / bands;
            var t1 = (float)(i + 1) / bands;
            var s0 = t0 * t0;
            var s1 = t1 * t1;

            var color0 = new Vector4(
                bottom.X * (1f - s0),
                bottom.Y * (1f - s0),
                bottom.Z * (1f - s0),
                bottom.W * (1f - s0));
            var color1 = new Vector4(
                bottom.X * (1f - s1),
                bottom.Y * (1f - s1),
                bottom.Z * (1f - s1),
                bottom.W * (1f - s1));

            drawList.AddRectFilledMultiColor(
                new Vector2(headerStart.X, headerEnd.Y + t0 * gradientHeight),
                new Vector2(headerStart.X + width, headerEnd.Y + t1 * gradientHeight),
                ImGui.GetColorU32(color0),
                ImGui.GetColorU32(color0),
                ImGui.GetColorU32(color1),
                ImGui.GetColorU32(color1));
        }
    }

    private Vector4 ResolveGradientColor(string? key, Vector4 fallback)
    {
        var color = ResolveColor(key, fallback);
        return color with { W = color.W * Math.Clamp(GradientOpacity, 0f, 1f) };
    }

    private void EnsureStaticStars(Vector2 headerSize)
    {
        if (_staticStars.Count == _staticStarCount && Vector2.DistanceSquared(_lastStaticStarSize, headerSize) < 0.5f)
        {
            return;
        }

        _staticStars.Clear();
        _lastStaticStarSize = headerSize;

        var random = new Random(42);
        for (var i = 0; i < _staticStarCount; i++)
        {
            var position = new Vector2(
                (float)random.NextDouble() * headerSize.X,
                (float)random.NextDouble() * headerSize.Y);
            var brightness = 0.3f + (float)random.NextDouble() * 0.4f;
            _staticStars.Add(new StaticStar(position, brightness));
        }
    }

    private void DrawHeaderButtons(Vector2 headerStart, float headerWidth, List<HeaderButton> buttons)
    {
        var spacing = 8f * ImGuiHelpers.GlobalScale;
        var rightPadding = 15f * ImGuiHelpers.GlobalScale;
        var topPadding = 15f * ImGuiHelpers.GlobalScale;
        var buttonY = headerStart.Y + topPadding;

        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            // Calculate button size (assuming all buttons are the same size)
            var buttonSize = ImGui.CalcTextSize(FontAwesomeIcon.Globe.ToIconString());
            buttonSize += ImGui.GetStyle().FramePadding * 2;

            float currentX = headerStart.X + headerWidth - rightPadding - buttonSize.X;

            using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0)))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, UIColors.Get("LightlessPurple") with { W = 0.3f }))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, UIColors.Get("LightlessPurpleActive") with { W = 0.5f }))
            {
                for (int i = buttons.Count - 1; i >= 0; i--)
                {
                    var button = buttons[i];
                    ImGui.SetCursorScreenPos(new Vector2(currentX, buttonY));

                    if (ImGui.Button(button.Icon.ToIconString()))
                    {
                        button.OnClick?.Invoke();
                    }

                    if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(button.Tooltip))
                    {
                        ImGui.PushFont(UiBuilder.DefaultFont);
                        UiSharedService.DrawLightlessTooltipText(button.Tooltip);
                        ImGui.PopFont();
                    }

                    currentX -= buttonSize.X + spacing;
                }
            }
        }
    }

    private void DrawParticleEffects(Vector2 bannerStart, Vector2 bannerSize)
    {
        var deltaTime = ImGui.GetIO().DeltaTime;
        _particleSpawnTimer += deltaTime;

        if (_particleSpawnTimer > _particleSpawnInterval && _particles.Count < _maxParticles)
        {
            SpawnParticle(bannerSize);
            _particleSpawnTimer = 0f;
        }

        if (_random.NextDouble() < 0.003)
        {
            SpawnShootingStar(bannerSize);
        }

        var drawList = ImGui.GetWindowDrawList();
        var shootingBase = ResolveColor(ShootingStarColorKey, ShootingStarColor);

        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var particle = _particles[i];

            var screenPos = bannerStart + particle.Position;

            if (particle.Type == ParticleType.ShootingStar && particle.TrailBuffer != null)
            {
                particle.TrailBuffer[particle.TrailHead] = particle.Position;
                particle.TrailHead = (particle.TrailHead + 1) % _maxTrailLength;
                if (particle.TrailCount < _maxTrailLength)
                    particle.TrailCount++;
            }

            if (particle.Type == ParticleType.TwinklingStar)
            {
                particle.Twinkle += 0.005f * particle.Depth;
            }

            particle.Position += particle.Velocity * deltaTime;
            particle.Life -= deltaTime;

            var isOutOfBounds = particle.Position.X < -50 || particle.Position.X > bannerSize.X + 50 ||
                                particle.Position.Y < -50 || particle.Position.Y > bannerSize.Y + 50;

            if (particle.Life <= 0 || (particle.Type != ParticleType.TwinklingStar && isOutOfBounds))
            {
                _particles.RemoveAt(i);
                continue;
            }

            if (particle.Type == ParticleType.TwinklingStar)
            {
                if (particle.Position.X < 0 || particle.Position.X > bannerSize.X)
                    particle.Velocity = particle.Velocity with { X = -particle.Velocity.X };
                if (particle.Position.Y < 0 || particle.Position.Y > bannerSize.Y)
                    particle.Velocity = particle.Velocity with { Y = -particle.Velocity.Y };
            }

            var fadeIn = Math.Min(1f, (particle.MaxLife - particle.Life) / 20f);
            var fadeOut = Math.Min(1f, particle.Life / 20f);
            var lifeFade = Math.Min(fadeIn, fadeOut);

            var edgeFadeX = Math.Min(
                Math.Min(1f, (particle.Position.X + _edgeFadeDistance) / _edgeFadeDistance),
                Math.Min(1f, (bannerSize.X - particle.Position.X + _edgeFadeDistance) / _edgeFadeDistance)
            );
            var edgeFadeY = Math.Min(
                Math.Min(1f, (particle.Position.Y + _edgeFadeDistance) / _edgeFadeDistance),
                Math.Min(1f, (bannerSize.Y - particle.Position.Y + _edgeFadeDistance) / _edgeFadeDistance)
            );
            var edgeFade = Math.Min(edgeFadeX, edgeFadeY);

            var baseAlpha = lifeFade * edgeFade;
            var finalAlpha = particle.Type == ParticleType.TwinklingStar
                ? baseAlpha * (0.6f + 0.4f * MathF.Sin(particle.Twinkle))
                : baseAlpha;

            if (particle.Type == ParticleType.ShootingStar && particle.TrailBuffer != null && particle.TrailCount > 1)
            {
                var baseColor = shootingBase;

                // Circular buffer: 0 = newest (head-1), TrailCount-1 = oldest
                for (int t = 1; t < particle.TrailCount; t++)
                {
                    var trailProgress = (float)t / particle.TrailCount;
                    var trailAlpha = Math.Min(1f, (1f - trailProgress) * finalAlpha * 1.8f);
                    var trailWidth = (1f - trailProgress) * 3f + 1f;

                    var prevIdx = (particle.TrailHead - t + _maxTrailLength) % _maxTrailLength;
                    var currIdx = (particle.TrailHead - t - 1 + _maxTrailLength) % _maxTrailLength;

                    var glowAlpha = trailAlpha * 0.4f;

                    drawList.AddLine(
                        bannerStart + particle.TrailBuffer[prevIdx],
                        bannerStart + particle.TrailBuffer[currIdx],
                        ImGui.GetColorU32(baseColor with { W = glowAlpha }),
                        trailWidth + 4f);

                    drawList.AddLine(
                        bannerStart + particle.TrailBuffer[prevIdx],
                        bannerStart + particle.TrailBuffer[currIdx],
                        ImGui.GetColorU32(baseColor with { W = trailAlpha }),
                        trailWidth);
                }
            }
            else if (particle.Type == ParticleType.TwinklingStar)
            {
                DrawTwinklingStar(drawList, screenPos, particle.Size, particle.Color, finalAlpha, particle.Depth);
            }

            _particles[i] = particle;
        }
    }

    private static void DrawTwinklingStar(ImDrawListPtr drawList, Vector2 position, float size, Vector4 baseColor, float alpha, float depth)
    {
        var color = baseColor with { W = alpha };

        drawList.AddCircleFilled(position, size, ImGui.GetColorU32(color));

        var glowColor = color with { W = alpha * 0.3f };
        drawList.AddCircleFilled(position, size * (1.2f + depth * 0.3f), ImGui.GetColorU32(glowColor));
    }

    private static Vector4 HslToRgb(float h, float s, float l)
    {
        h = h / 360f;
        float c = (1 - MathF.Abs(2 * l - 1)) * s;
        float x = c * (1 - MathF.Abs((h * 6) % 2 - 1));
        float m = l - c / 2;

        float r, g, b;
        if (h < 1f / 6f)
        {
            r = c; g = x; b = 0;
        }
        else if (h < 2f / 6f)
        {
            r = x; g = c; b = 0;
        }
        else if (h < 3f / 6f)
        {
            r = 0; g = c; b = x;
        }
        else if (h < 4f / 6f)
        {
            r = 0; g = x; b = c;
        }
        else if (h < 5f / 6f)
        {
            r = x; g = 0; b = c;
        }
        else
        {
            r = c; g = 0; b = x;
        }

        return new Vector4(r + m, g + m, b + m, 1.0f);
    }

    // stars live 2-3 minutes. for ref: velocity=1.0f has them move 20 to 60 pixels over their lifetime
    private const float _twinklingVelocity = 2.5f;
    private void SpawnParticle(Vector2 bannerSize)
    {
        var position = new Vector2(
            (float)_random.NextDouble() * bannerSize.X,
            (float)_random.NextDouble() * bannerSize.Y
        );

        var depthLayers = new[] { 0.5f, 1.0f, 1.5f };
        var depth = depthLayers[_random.Next(depthLayers.Length)];

        var velocity = new Vector2(
            ((float)_random.NextDouble() - 0.5f) * _twinklingVelocity * depth,
            ((float)_random.NextDouble() - 0.5f) * _twinklingVelocity * depth
        );

        var isBlue = _random.NextDouble() < 0.5;
        var hue = isBlue ? 220f + (float)_random.NextDouble() * 30f : 270f + (float)_random.NextDouble() * 40f;
        var size = (0.5f + (float)_random.NextDouble() * 2f) * depth;
        var maxLife = 120f + (float)_random.NextDouble() * 60f;

        _particles.Add(new Particle
        {
            Position = position,
            Velocity = velocity,
            Life = maxLife,
            MaxLife = maxLife,
            Size = size,
            Type = ParticleType.TwinklingStar,
            TrailBuffer = null,
            TrailHead = 0,
            TrailCount = 0,
            Twinkle = (float)_random.NextDouble() * MathF.PI * 2,
            Depth = depth,
            Color = HslToRgb(hue, 1.0f, 0.85f)
        });
    }

    private void SpawnShootingStar(Vector2 bannerSize)
    {
        var maxLife = 80f + (float)_random.NextDouble() * 40f;
        var startX = bannerSize.X * (0.3f + (float)_random.NextDouble() * 0.6f);
        var startY = -10f;

        _particles.Add(new Particle
        {
            Position = new Vector2(startX, startY),
            Velocity = new Vector2(
                -50f - (float)_random.NextDouble() * 40f,
                30f + (float)_random.NextDouble() * 40f
            ),
            Life = maxLife,
            MaxLife = maxLife,
            Size = 2.5f,
            Type = ParticleType.ShootingStar,
            TrailBuffer = new Vector2[_maxTrailLength],
            TrailHead = 0,
            TrailCount = 0,
            Twinkle = 0,
            Depth = 1.0f,
            Color = HslToRgb(270f, 1.0f, 0.85f)
        });
    }
    private static Vector4 ResolveColor(string? key, Vector4 fallback)
    {
        if (string.IsNullOrWhiteSpace(key))
            return fallback;

        return UIColors.Get(key);
    }

    /// <summary>
    /// Clears all active particles. Useful when closing or hiding a window with an animated header.
    /// </summary>
    public void ClearParticles()
    {
        _particles.Clear();
        _particleSpawnTimer = 0f;
    }

    public void Dispose()
    {
        _pendingStaticBackgroundPixels = null;
        _staticBackgroundTexture?.Dispose();
        _staticBackgroundTexture = null;
    }
}

/// <summary>
/// Represents a button in the animated header.
/// </summary>
public record HeaderButton(FontAwesomeIcon Icon, string Tooltip, Action? OnClick = null);
