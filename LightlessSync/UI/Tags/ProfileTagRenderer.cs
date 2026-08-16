using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI.Tags;

internal static class ProfileTagRenderer
{
    public static Vector2 MeasureTag(
        ProfileTagDefinition tag,
        in ProfileTagRenderContext context)
        => RenderTagInternal(tag, Vector2.Zero, context, draw: false);

    public static Vector2 RenderTag(
        ProfileTagDefinition tag,
        Vector2 screenMin,
        in ProfileTagRenderContext context)
        => RenderTagInternal(tag, screenMin, context, draw: true);

    public static Vector2 RenderWrapped(
        IReadOnlyList<ProfileTagDefinition> tags,
        Vector2 screenMin,
        float availableWidth,
        in ProfileTagRenderContext context,
        int maxCount = int.MaxValue,
        bool alignRight = false)
    {
        availableWidth = MathF.Max(1f, availableWidth);
        if (alignRight)
            return RenderWrappedRight(tags, screenMin, availableWidth, context, maxCount);

        float x = screenMin.X;
        float y = screenMin.Y;
        float rowHeight = 0f;
        int rendered = 0;
        foreach (ProfileTagDefinition tag in tags)
        {
            if (rendered >= maxCount)
                break;
            if (!tag.HasContent)
                continue;

            Vector2 size = MeasureTag(tag, context);
            if (x > screenMin.X && x + size.X > screenMin.X + availableWidth)
            {
                x = screenMin.X;
                y += rowHeight + context.Style.ItemSpacing.Y;
                rowHeight = 0f;
            }

            RenderTag(tag, new Vector2(x, y), context);
            x += size.X + context.Style.ItemSpacing.X;
            rowHeight = MathF.Max(rowHeight, size.Y);
            rendered++;
        }

        return new Vector2(availableWidth, (y - screenMin.Y) + rowHeight);
    }

    private static Vector2 RenderWrappedRight(
        IReadOnlyList<ProfileTagDefinition> tags,
        Vector2 screenMin,
        float availableWidth,
        in ProfileTagRenderContext context,
        int maxCount)
    {
        float y = screenMin.Y;
        int index = 0;
        int rendered = 0;
        float finalRowHeight = 0f;
        while (index < tags.Count && rendered < maxCount)
        {
            int rowStart = index;
            float rowWidth = 0f;
            float rowHeight = 0f;
            int rowCount = 0;
            while (index < tags.Count && rendered + rowCount < maxCount)
            {
                ProfileTagDefinition tag = tags[index];
                if (!tag.HasContent)
                {
                    index++;
                    continue;
                }

                Vector2 size = MeasureTag(tag, context);
                float nextWidth = rowCount == 0
                    ? size.X
                    : rowWidth + context.Style.ItemSpacing.X + size.X;
                if (rowCount > 0 && nextWidth > availableWidth)
                    break;

                rowWidth = nextWidth;
                rowHeight = MathF.Max(rowHeight, size.Y);
                rowCount++;
                index++;
            }

            if (rowCount == 0)
                continue;

            float x = screenMin.X + MathF.Max(0f, availableWidth - rowWidth);
            int rowRendered = 0;
            for (int i = rowStart; i < index && rowRendered < rowCount; i++)
            {
                ProfileTagDefinition tag = tags[i];
                if (!tag.HasContent)
                    continue;

                Vector2 size = RenderTag(tag, new Vector2(x, y), context);
                x += size.X + context.Style.ItemSpacing.X;
                rowRendered++;
            }

            rendered += rowCount;
            finalRowHeight = rowHeight;
            if (index < tags.Count && rendered < maxCount)
                y += rowHeight + context.Style.ItemSpacing.Y;
        }

        return new Vector2(availableWidth, (y - screenMin.Y) + finalRowHeight);
    }

    private static Vector2 RenderTagInternal(
        ProfileTagDefinition tag,
        Vector2 screenMin,
        in ProfileTagRenderContext context,
        bool draw)
    {
        float scale = context.Scale;
        ImDrawListPtr drawList = context.DrawList;
        ImGuiStylePtr style = context.Style;
        Vector4 fallbackBackground = context.Background;
        Vector4 fallbackBorder = context.Border;
        List<SeStringUtils.SeStringSegment> segmentBuffer = context.SegmentBuffer;
        Func<uint, IDalamudTextureWrap?> iconResolver = context.IconResolver;
        ILogger? logger = context.Logger;
        segmentBuffer.Clear();

        var padding = new Vector2(10f * scale, 6f * scale);
        var rounding = style.FrameRounding > 0f ? style.FrameRounding : 6f * scale;

        var backgroundColor = tag.BackgroundColor ?? fallbackBackground;
        var borderColor = tag.BorderColor ?? fallbackBorder;
        var textColorU32 = tag.TextColor.HasValue ? ImGui.ColorConvertFloat4ToU32(tag.TextColor.Value) : context.TextU32;

        string? textContent = tag.Text;
        Vector2 textSize = string.IsNullOrWhiteSpace(textContent) ? Vector2.Zero : ImGui.CalcTextSize(textContent);

        var sePayload = tag.SeStringPayload;
        bool hasSeString = !string.IsNullOrWhiteSpace(sePayload);
        bool useTextureSegments = hasSeString && tag.UseTextureSegments;
        bool useSeRenderer = hasSeString && !useTextureSegments;
        Vector2 seSize = Vector2.Zero;
        List<SeStringUtils.SeStringSegment>? seSegments = null;

        if (hasSeString)
        {
            if (useSeRenderer)
            {
                try
                {
                    var drawParams = new SeStringDrawParams
                    {
                        TargetDrawList = default(ImDrawListPtr),
                        ScreenOffset = Vector2.Zero,
                        Font = ImGui.GetFont(),
                        FontSize = ImGui.GetFontSize(),
                        Color = textColorU32,
                        WrapWidth = float.MaxValue
                    };

                    var measure = ImGuiHelpers.CompileSeStringWrapped(sePayload!, drawParams);
                    seSize = measure.Size;
                    if (seSize.Y <= 0f)
                        seSize.Y = ImGui.GetTextLineHeight();

                    textContent = null;
                    textSize = Vector2.Zero;
                }
                catch (Exception ex)
                {
                    logger?.LogDebug(ex, "Failed to compile SeString payload '{Payload}' for profile tag", sePayload);
                    useSeRenderer = false;
                }
            }

            if (!useSeRenderer && useTextureSegments)
            {
                segmentBuffer.Clear();
                if (SeStringUtils.TryResolveSegments(sePayload!, scale, iconResolver, segmentBuffer, out seSize) && segmentBuffer.Count > 0)
                {
                    seSegments = segmentBuffer;
                    textContent = null;
                    textSize = Vector2.Zero;
                }
                else
                {
                    segmentBuffer.Clear();
                    var fallback = SeStringUtils.StripMarkup(sePayload!);
                    if (!string.IsNullOrWhiteSpace(fallback))
                    {
                        textContent = fallback;
                        textSize = ImGui.CalcTextSize(fallback);
                    }
                }
            }
            else if (!useSeRenderer && string.IsNullOrWhiteSpace(textContent))
            {
                var fallback = SeStringUtils.StripMarkup(sePayload!);
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    textContent = fallback;
                    textSize = ImGui.CalcTextSize(fallback);
                }
            }
        }

        bool drewSeString = useSeRenderer || seSegments is { Count: > 0 };
        var contentHeight = drewSeString ? seSize.Y : textSize.Y;
        if (contentHeight <= 0f)
            contentHeight = ImGui.GetTextLineHeight();

        var contentWidth = drewSeString ? seSize.X : textSize.X;
        if (contentWidth <= 0f)
            contentWidth = textSize.X;
        if (contentWidth <= 0f)
            contentWidth = 40f * scale;

        var tagSize = new Vector2(contentWidth + padding.X * 2f, contentHeight + padding.Y * 2f);

        if (!draw)
        {
            if (seSegments is not null)
                seSegments.Clear();
            return tagSize;
        }

        var rectMin = screenMin;
        var rectMax = rectMin + tagSize;
        drawList.AddRectFilled(rectMin, rectMax, ImGui.ColorConvertFloat4ToU32(backgroundColor), rounding);
        drawList.AddRect(rectMin, rectMax, ImGui.ColorConvertFloat4ToU32(borderColor), rounding);

        var contentStart = rectMin + padding;
        var verticalOffset = (tagSize.Y - padding.Y * 2f - contentHeight) * 0.5f;
        var basePos = new Vector2(contentStart.X, contentStart.Y + MathF.Max(verticalOffset, 0f));

        if (useSeRenderer && sePayload is { Length: > 0 })
        {
            var drawParams = new SeStringDrawParams
            {
                TargetDrawList = drawList,
                ScreenOffset = basePos,
                Font = ImGui.GetFont(),
                FontSize = ImGui.GetFontSize(),
                Color = textColorU32,
                WrapWidth = float.MaxValue
            };

            try
            {
                ImGuiHelpers.CompileSeStringWrapped(sePayload!, drawParams);
            }
            catch (Exception ex)
            {
                logger?.LogDebug(ex, "Failed to draw SeString payload '{Payload}' for profile tag", sePayload);
                var fallback = !string.IsNullOrWhiteSpace(textContent) ? textContent : SeStringUtils.StripMarkup(sePayload!);
                if (!string.IsNullOrWhiteSpace(fallback))
                    drawList.AddText(basePos, textColorU32, fallback);
            }
        }
        else if (seSegments is { Count: > 0 })
        {
            var segmentX = basePos.X;
            foreach (var segment in seSegments)
            {
                var segmentPos = new Vector2(segmentX, basePos.Y + (contentHeight - segment.Size.Y) * 0.5f);
                switch (segment.Type)
                {
                    case SeStringUtils.SeStringSegmentType.Icon:
                        if (segment.Texture != null)
                        {
                            drawList.AddImage(segment.Texture.Handle, segmentPos, segmentPos + segment.Size);
                        }
                        else if (!string.IsNullOrEmpty(segment.Text))
                        {
                            drawList.AddText(segmentPos, textColorU32, segment.Text);
                        }
                        break;
                    case SeStringUtils.SeStringSegmentType.Text:
                        var colorU32 = segment.Color.HasValue
                            ? ImGui.ColorConvertFloat4ToU32(segment.Color.Value)
                            : textColorU32;
                        drawList.AddText(segmentPos, colorU32, segment.Text ?? string.Empty);
                        break;
                }

                segmentX += segment.Size.X;
            }

            seSegments.Clear();
        }
        else if (!string.IsNullOrWhiteSpace(textContent))
        {
            drawList.AddText(basePos, textColorU32, textContent);
        }
        else
        {
            drawList.AddText(basePos, textColorU32, string.Empty);
        }

        return tagSize;
    }
}

internal readonly record struct ProfileTagRenderContext(
    float Scale,
    ImDrawListPtr DrawList,
    ImGuiStylePtr Style,
    Vector4 Background,
    Vector4 Border,
    Vector4 Text,
    List<SeStringUtils.SeStringSegment> SegmentBuffer,
    Func<uint, IDalamudTextureWrap?> IconResolver,
    ILogger? Logger)
{
    public uint TextU32 => ImGui.ColorConvertFloat4ToU32(Text);
}
