using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.UI.Optimization;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

internal readonly record struct PostingAdvertContent(
    string Title,
    string Time,
    string World,
    string Location,
    uint? LocationIcon,
    string Tags);

internal static class PostingAdvertCard
{
    public const float Height = 136f;

    public static PostingAdvertContent Describe(PostingDto posting)
    {
        string location = posting.Location is null
            ? string.Empty
            : CommunityBoardPresentation.FormatLocation(posting.Location);
        return new PostingAdvertContent(
            posting.Title,
            CommunityBoardPresentation.FormatTimeRange(posting),
            posting.ServerId.ToString(),
            location,
            CommunityBoardPresentation.GetLocationIcon(posting.Location),
            CommunityBoardPresentation.BuildTagSummary(posting.Tags));
    }

    public static void Draw(
        ImDrawListPtr draw,
        UiSharedService uiSharedService,
        in PostingAdvertContent content,
        Vector2 min,
        Vector2 size,
        IDalamudTextureWrap? banner,
        IDalamudTextureWrap? portrait)
    {
        float scale = ImGuiHelpers.GlobalScale;
        Vector2 max = min + size;
        float rounding = 7f * scale;
        Vector4 accent = UIColors.Get("LightlessPurple");
        Vector4 activeAccent = UIColors.Get("LightlessPurpleActive");

        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.10f, 0.98f)), rounding);
        if (banner is not null)
            draw.AddImageRounded(banner.Handle, min, max, Vector2.Zero, Vector2.One, 0xD8FFFFFFu, rounding);

        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.025f, 0.025f, 0.04f, 0.68f)), rounding);
        draw.AddRect(min, max, ImGui.GetColorU32(accent.WithAlpha(0.38f)), rounding, ImDrawFlags.None, scale);

        float inset = 11f * scale;
        float portraitSize = 54f * scale;
        float titleY = min.Y + (10f * scale);
        UiText.DrawClipped(
            draw,
            content.Title,
            new Vector2(min.X + inset, titleY),
            max.X - inset,
            ImGui.GetColorU32(Vector4.One));

        Vector2 portraitMin = min + new Vector2(inset, 47f * scale);
        Vector2 portraitMax = portraitMin + new Vector2(portraitSize);
        if (portrait is not null)
            draw.AddImageRounded(portrait.Handle, portraitMin, portraitMax, Vector2.Zero, Vector2.One, uint.MaxValue, portraitSize * 0.5f);
        draw.AddCircle(portraitMin + new Vector2(portraitSize * 0.5f), portraitSize * 0.5f, ImGui.GetColorU32(activeAccent.WithAlpha(0.82f)), 32, 1.5f * scale);

        float textX = portraitMax.X + inset;
        float textWidth = MathF.Max(1f, max.X - inset - textX);
        float lineHeight = ImGui.GetTextLineHeight();
        Vector2 text = new(textX, min.Y + (40f * scale));
        DrawMacroMetadataLine(draw, ProfileLocationText.TimeIconPayload, ref text, content.Time, textWidth, activeAccent, lineHeight + (3f * scale));
        DrawMacroMetadataLine(draw, ProfileLocationText.WorldIconPayload, ref text, content.World, textWidth, new Vector4(0.72f, 0.76f, 0.84f, 1f), lineHeight + (3f * scale));
        if (!string.IsNullOrWhiteSpace(content.Location))
            DrawLocationLine(draw, uiSharedService, content.LocationIcon, ref text, content.Location, textWidth, lineHeight + (4f * scale));
        if (!string.IsNullOrWhiteSpace(content.Tags))
            DrawTagChip(draw, text, content.Tags, textWidth, accent);
    }

    private static void DrawMacroMetadataLine(
        ImDrawListPtr draw,
        string icon,
        ref Vector2 position,
        string text,
        float width,
        Vector4 color,
        float advance)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float textX = UiText.DrawMacro(
            draw,
            icon,
            position,
            ImGui.GetColorU32(color),
            4f * scale);
        UiText.DrawClipped(
            draw,
            text,
            new Vector2(textX, position.Y),
            position.X + width,
            ImGui.GetColorU32(new Vector4(0.84f, 0.86f, 0.91f, 0.94f)));
        position.Y += advance;
    }

    private static void DrawLocationLine(
        ImDrawListPtr draw,
        UiSharedService uiSharedService,
        uint? iconId,
        ref Vector2 position,
        string text,
        float width,
        float advance)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float iconWidth = iconId is { } icon
            && uiSharedService.DrawGameIconAt(icon, draw, position, scale, out Vector2 iconSize)
                ? iconSize.X + (4f * scale)
                : 0f;
        UiText.DrawClipped(
            draw,
            text,
            position + new Vector2(iconWidth, 0f),
            position.X + width,
            ImGui.GetColorU32(new Vector4(0.84f, 0.86f, 0.91f, 0.94f)));
        position.Y += advance;
    }

    private static void DrawTagChip(ImDrawListPtr draw, Vector2 position, string text, float width, Vector4 accent)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float height = ImGui.GetTextLineHeight() + (4f * scale);
        string clipped = UiText.ClipToWidth(text, MathF.Max(1f, width - (14f * scale)));
        float chipWidth = MathF.Min(width, ImGui.CalcTextSize(clipped).X + (14f * scale));
        Vector2 max = position + new Vector2(chipWidth, height);
        draw.AddRectFilled(position, max, ImGui.GetColorU32(accent.WithAlpha(0.16f)), height * 0.5f);
        draw.AddRect(position, max, ImGui.GetColorU32(accent.WithAlpha(0.34f)), height * 0.5f, ImDrawFlags.None, scale);
        draw.AddText(position + new Vector2(7f * scale, 2f * scale), ImGui.GetColorU32(new Vector4(0.82f, 0.80f, 0.92f, 0.94f)), clipped);
    }
}
