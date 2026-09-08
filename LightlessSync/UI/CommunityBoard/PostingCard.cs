using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.UI.Tags;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

internal static class PostingCard
{
    public const float ColumnGap = 10f;

    private const float CardHeight = 120f;
    private const float ImageSize = 96f;
    private const float MinColumnWidth = 280f;
    private const float BoardMinWidth = 900f;
    private const float BoardColumnPadding = 14f;
    private static readonly IReadOnlyDictionary<int, ProfileTagDefinition> _lib = ProfileTagService.GetTagLibrary();

    public static float ColumnWidth(float available)
    {
        var scale = ImGuiHelpers.GlobalScale;
        return MathF.Max(MinColumnWidth * scale, (available - (ColumnGap * scale)) / 2f);
    }

    public static float GuestColumnWidth()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var style = ImGui.GetStyle();
        var boardCards = BoardMinWidth
            - (style.WindowPadding.X * 2f)
            - (BoardColumnPadding * 2f * scale)
            - style.ScrollbarSize;
        return ColumnWidth(boardCards);
    }

    public static bool Draw(string id, PostingDto posting, IDalamudTextureWrap? image, bool isOwn, float? widthOverride = null)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var width = widthOverride ?? ImGui.GetContentRegionAvail().X;
        var height = CardHeight * scale;
        var pad = 10f * scale;
        var imageSize = ImageSize * scale;

        var origin = ImGui.GetCursorScreenPos();
        var max = origin + new Vector2(width, height);
        var draw = ImGui.GetWindowDrawList();

        var clicked = ImGui.InvisibleButton($"##postingcard_{id}", new Vector2(width, height));
        var hovered = ImGui.IsItemHovered();

        var accent = isOwn ? UIColors.Get("LightlessPurple") : UIColors.Get("LightlessGrey");
        var bg = hovered
            ? new Vector4(0.16f, 0.16f, 0.19f, 0.94f)
            : new Vector4(0.115f, 0.115f, 0.135f, 0.88f);
        var border = new Vector4(accent.X, accent.Y, accent.Z, isOwn ? 0.85f : 0.28f);

        draw.AddRectFilled(origin, max, ImGui.GetColorU32(bg), 6f);
        draw.AddRect(origin, max, ImGui.GetColorU32(border), 6f, ImDrawFlags.None, isOwn ? 2f : 1f);

        var imageOrigin = origin + new Vector2(pad, pad);
        var imageMax = imageOrigin + new Vector2(imageSize, imageSize);
        if (image != null)
        {
            draw.AddImageRounded(image.Handle, imageOrigin, imageMax, Vector2.Zero, Vector2.One, 0xFFFFFFFFu, 4f);
        }
        else
        {
            draw.AddRectFilled(imageOrigin, imageMax, ImGui.GetColorU32(new Vector4(0.07f, 0.07f, 0.09f, 1f)), 4f);
            draw.AddRect(imageOrigin, imageMax, ImGui.GetColorU32(border with { W = 0.4f }), 4f);
        }

        var textOrigin = new Vector2(imageMax.X + pad, origin.Y + pad);
        var textMaxX = max.X - pad;

        var badgeMinX = float.MaxValue;
        var badgeMaxY = origin.Y + pad;
        if (isOwn)
        {
            var badgeText = "YOUR POSTING";
            var badgeSize = ImGui.CalcTextSize(badgeText);
            var badgePad = new Vector2(6f, 3f) * scale;
            var badgeMin = new Vector2(max.X - badgeSize.X - (badgePad.X * 2f) - pad, origin.Y + pad);
            var badgeMax = badgeMin + badgeSize + (badgePad * 2f);
            draw.AddRectFilled(badgeMin, badgeMax, ImGui.GetColorU32(accent with { W = 0.85f }), 3f);
            draw.AddText(badgeMin + badgePad, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), badgeText);
            badgeMinX = badgeMin.X - (8f * scale);
            badgeMaxY = badgeMax.Y + (4f * scale);
        }

        var titleMaxX = MathF.Min(textMaxX, badgeMinX);
        var titleWidth = titleMaxX - textOrigin.X;
        var titleStr = posting.Title;
        if (ImGui.CalcTextSize(titleStr).X > titleWidth)
            titleStr = TruncateWithEllipsis(titleStr, titleWidth);

        draw.AddText(textOrigin, ImGui.GetColorU32(UIColors.Get("LightlessPurpleActive")), titleStr);
        var titleSize = ImGui.CalcTextSize(titleStr);

        // Push description below the badge if the badge extends past the title row.
        var descStartY = MathF.Max(textOrigin.Y + titleSize.Y + (4f * scale), badgeMaxY);
        var descStart = new Vector2(textOrigin.X, descStartY);
        var badgeRowHeight = (18f * scale) + (6f * scale);
        var descMaxHeight = (origin.Y + height - pad - badgeRowHeight) - descStartY;
        var descArea = new Vector2(textMaxX - textOrigin.X, descMaxHeight);

        DrawClippedDescription(draw, descStart, descArea, posting.Description);

        DrawBadges(draw, origin, max, posting, scale);

        return clicked;
    }

    private static void DrawClippedDescription(ImDrawListPtr draw, Vector2 start, Vector2 area, string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        var color = ImGui.GetColorU32(new Vector4(0.82f, 0.82f, 0.86f, 0.92f));
        var lineHeight = ImGui.GetTextLineHeight();
        var maxLines = Math.Max(1, (int)(area.Y / lineHeight));
        var wrapWidth = area.X;

        draw.PushClipRect(start, start + area, true);

        var cursor = start;
        var remaining = text.Replace("\r", string.Empty, StringComparison.Ordinal).AsSpan();
        for (var i = 0; i < maxLines && !remaining.IsEmpty; i++)
        {
            var newlineIdx = remaining.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (newlineIdx >= 0)
            {
                line = remaining[..newlineIdx];
                remaining = remaining[(newlineIdx + 1)..];
            }
            else
            {
                line = remaining;
                remaining = ReadOnlySpan<char>.Empty;
            }

            var lineStr = line.ToString();
            var lineSize = ImGui.CalcTextSize(lineStr);
            if (lineSize.X > wrapWidth || (i == maxLines - 1 && !remaining.IsEmpty))
            {
                lineStr = TruncateWithEllipsis(lineStr, wrapWidth);
            }

            draw.AddText(cursor, color, lineStr);
            cursor.Y += lineHeight;
        }

        draw.PopClipRect();
    }

    private static string TruncateWithEllipsis(string line, float maxWidth)
    {
        if (ImGui.CalcTextSize(line).X <= maxWidth) return line;

        const string ellipsis = "…";
        var lo = 0;
        var hi = line.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            var candidate = line[..mid] + ellipsis;
            if (ImGui.CalcTextSize(candidate).X <= maxWidth)
                lo = mid;
            else
                hi = mid - 1;
        }
        return line[..lo] + ellipsis;
    }

    private static void DrawBadges(ImDrawListPtr draw, Vector2 origin, Vector2 max, PostingDto posting, float scale)
    {
        var pad = 10f * scale;
        var gap = 6f * scale;
        var badgeY = max.Y - pad - (18f * scale);
        var imageSize = ImageSize * scale;

        var rightCursorX = max.X - pad;
        if (!posting.Open)
        {
            rightCursorX = DrawBadge(draw, rightCursorX, badgeY, "CLOSED", UIColors.Get("DimRed"), scale);
            rightCursorX -= gap;
        }
        if (posting.IsNSFW)
        {
            rightCursorX = DrawBadge(draw, rightCursorX, badgeY, "NSFW", UIColors.Get("LightlessYellow"), scale);
            rightCursorX -= gap;
        }
        var when = FormatWhen(posting);
        if (!string.IsNullOrEmpty(when))
        {
            rightCursorX = DrawBadge(draw, rightCursorX, badgeY, when, UIColors.Get("LightlessBlue"), scale);
            rightCursorX -= gap;
        }

        var tagCursorX = origin.X + (pad * 2f) + imageSize;
        var tagClipX = rightCursorX;
        var overflowOrTrimmed = posting.Tags.Length > 6;

        foreach (var index in posting.Tags.Take(6))
        {
            if (!_lib.TryGetValue(index, out var def)) continue;
            var text = def.Text;
            if (string.IsNullOrEmpty(text)) continue;
            var color = def.BorderColor ?? UIColors.Get("LightlessPurple");
            var badgeWidth = ImGui.CalcTextSize(text).X + (14f * scale);
            var rightEdge = tagCursorX + badgeWidth;
            if (rightEdge > tagClipX)
            {
                overflowOrTrimmed = true;
                break;
            }
            DrawBadge(draw, rightEdge, badgeY, text, color, scale);
            tagCursorX = rightEdge + gap;
        }

        if (overflowOrTrimmed)
        {
            const string ellipsis = "···";
            var width = ImGui.CalcTextSize(ellipsis).X + (14f * scale);
            var rightEdge = tagCursorX + width;
            if (rightEdge <= tagClipX)
                DrawBadge(draw, rightEdge, badgeY, ellipsis, UIColors.Get("LightlessPurple"), scale);
        }
    }

    private static float DrawBadge(ImDrawListPtr draw, float rightX, float y, string label, Vector4 accent, float scale)
    {
        var padX = 7f * scale;
        var size = ImGui.CalcTextSize(label);
        var width = size.X + (padX * 2f);
        var height = 18f * scale;
        var min = new Vector2(rightX - width, y);
        var max = new Vector2(rightX, y + height);

        draw.AddRectFilled(min, max, ImGui.GetColorU32(accent with { W = 0.18f }), 4f);
        draw.AddRect(min, max, ImGui.GetColorU32(accent with { W = 0.5f }), 4f);
        draw.AddText(new Vector2(min.X + padX, min.Y + ((height - size.Y) * 0.5f)),
            ImGui.GetColorU32(accent), label);
        return min.X;
    }

    private static string FormatWhen(PostingDto posting)
    {
        var now = DateTimeOffset.UtcNow;
        if (posting.StartTime > now)
        {
            var delta = posting.StartTime - now;
            return delta.TotalHours >= 1
                ? $"IN {(int)delta.TotalHours}H"
                : $"IN {(int)delta.TotalMinutes}M";
        }
        if (posting.EndTime > now)
        {
            return "LIVE";
        }
        return "ENDED";
    }

}
