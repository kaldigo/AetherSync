using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Extensions;
using LightlessSync.Services;
using LightlessSync.Services.Images;
using LightlessSync.Services.LightFinder;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using System.Numerics;

namespace LightlessSync.UI.Optimization.Rows;

public sealed class LightFinderSyncshellCardRenderer
{
    private const float CardHeight = 104f;
    private const float CardSpacing = 5f;
    private const float CardRounding = 5f;

    private readonly UiSharedService _uiSharedService;
    private readonly ImageAssetService _imageAssets;
    private readonly SyncshellCardCache _cache;
    private readonly List<SeStringUtils.SeStringSegment> _tagSegments = [];
    private SyncshellCardTheme _paletteTheme;
    private int _paletteThemeFrame = -1;

    public LightFinderSyncshellCardRenderer(
        UiSharedService uiSharedService,
        LightlessProfileManager profileManager,
        ImageAssetService imageAssets)
    {
        _uiSharedService = uiSharedService;
        _imageAssets = imageAssets;
        _cache = new SyncshellCardCache(uiSharedService, profileManager);
    }

    internal static float GetHeight()
        => CardHeight * ImGuiHelpers.GlobalScale;

    internal static float GetStride()
        => (CardHeight + CardSpacing) * ImGuiHelpers.GlobalScale;

    internal bool Draw(
        LightFinderNearbySyncshell entry,
        UiFlatRowFrame frame,
        ImGuiHoveredFlags hoverFlags,
        bool joinUnavailable,
        string joinTooltip,
        ref bool suppressRowClick)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float padding = 7f * scale;
        float rounding = CardRounding * scale;
        Vector2 min = ImGui.GetCursorScreenPos();
        Vector2 max = new(frame.Max.X, min.Y + GetHeight());
        Vector2 bodyMin = new(min.X, min.Y + (34f * scale));
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        SyncshellCardData card = _cache.Get(entry.Shell.Group);
        IDalamudTextureWrap? profileTexture = _imageAssets.GetTexture(card.Source.ProfileImage);
        IDalamudTextureWrap? bannerTexture = _imageAssets.GetTexture(card.Source.BannerImage);
        SyncshellCardPalette palette = card.GetPalette(GetPaletteTheme());
        Vector4 background = card.Background with { W = 0.90f };
        uint textColor = ImGui.GetColorU32(palette.Text);
        uint mutedTextColor = ImGui.GetColorU32(palette.MutedText);
        bool hovered = frame.Hovered && ImGui.IsMouseHoveringRect(min, max);

        DrawSurface(draw, bannerTexture ?? profileTexture, min, max, bodyMin, background, palette, entry.IsOwnBroadcast, hovered, scale, rounding);

        float portraitSize = 42f * scale;
        Vector2 portraitMin = min + new Vector2(11f * scale, 14f * scale);
        Vector2 portraitMax = portraitMin + new Vector2(portraitSize);
        DrawPortrait(draw, profileTexture, portraitMin, portraitMax, background, palette, scale);

        Vector2 buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.SignInAlt);
        Vector2 titlePosition = new(portraitMax.X + (8f * scale), bodyMin.Y + (6f * scale));
        Vector2 buttonPosition = new(max.X - padding - buttonSize.X, titlePosition.Y - (2f * scale));
        bool clicked = DrawJoinButton(buttonPosition, hoverFlags, joinUnavailable, joinTooltip, ref suppressRowClick);

        string name = UiText.ClipToWidth(
            entry.Shell.Group.AliasOrGID,
            MathF.Max(1f, buttonPosition.X - (7f * scale) - titlePosition.X));
        draw.AddText(titlePosition, textColor, name);

        float contentLeft = min.X + padding;
        float contentRight = max.X - padding;
        Vector2 metadataPosition = new(contentLeft, titlePosition.Y + (22f * scale));
        float permissionY = max.Y - padding - ImGui.GetTextLineHeight();
        float permissionLeft = DrawPermissionIcons(draw, entry, palette, contentRight, permissionY, scale);
        if (card.IsLoading)
        {
            UiText.DrawClipped(draw, "Loading profile...", metadataPosition, contentRight, mutedTextColor);
        }
        else
        {
            DrawMetadata(draw, card.Metadata, metadataPosition, contentRight, mutedTextColor, scale);
            DrawTagSummary(
                card,
                new Vector2(contentLeft, permissionY),
                permissionLeft - (6f * scale),
                palette,
                mutedTextColor,
                scale,
                hovered,
                ref suppressRowClick);
        }

        suppressRowClick |= frame.Hovered && !hovered;
        return clicked;
    }

    private SyncshellCardTheme GetPaletteTheme()
    {
        int frame = ImGui.GetFrameCount();
        if (_paletteThemeFrame != frame)
        {
            _paletteThemeFrame = frame;
            _paletteTheme = SyncshellCardTheme.Current();
        }

        return _paletteTheme;
    }

    private static void DrawSurface(
        ImDrawListPtr draw,
        IDalamudTextureWrap? cover,
        Vector2 min,
        Vector2 max,
        Vector2 bodyMin,
        Vector4 background,
        SyncshellCardPalette palette,
        bool ownBroadcast,
        bool hovered,
        float scale,
        float rounding)
    {
        uint backgroundColor = ImGui.GetColorU32(background);
        draw.AddRectFilled(min, max, backgroundColor, rounding);
        DrawCoverImage(draw, cover, min, max, rounding);
        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.02f, 0.015f, 0.03f, 0.10f)), rounding);
        draw.AddRectFilled(bodyMin, max, backgroundColor, rounding, ImDrawFlags.RoundCornersBottom);
        if (hovered)
            draw.AddRectFilled(min, max, ImGui.GetColorU32(palette.Accent with { W = 0.08f }), rounding);

        draw.AddRect(min, max, ImGui.GetColorU32(palette.Outline with { W = 0.55f }), rounding, ImDrawFlags.None, 2f * scale);
        draw.AddRect(min, max, ImGui.GetColorU32(palette.Accent with { W = ownBroadcast ? 0.90f : 0.68f }), rounding);
    }

    private bool DrawJoinButton(
        Vector2 position,
        ImGuiHoveredFlags hoverFlags,
        bool unavailable,
        string tooltip,
        ref bool suppressRowClick)
    {
        bool clicked;
        using (ImRaii.Disabled(unavailable))
        {
            clicked = UiRowActionButton.DrawHighlightedIconAt(
                _uiSharedService,
                FontAwesomeIcon.SignInAlt,
                position,
                hoverFlags,
                out bool ownsInput);
            suppressRowClick |= clicked || ownsInput;
        }

        UiSharedService.AttachToolTip(tooltip);
        return clicked;
    }

    private float DrawPermissionIcons(
        ImDrawListPtr draw,
        LightFinderNearbySyncshell entry,
        SyncshellCardPalette palette,
        float right,
        float y,
        float scale)
    {
        var permissions = entry.Shell.GroupUserPreferredPermissions;
        uint accentColor = ImGui.GetColorU32(palette.Accent with { W = 0.92f });
        uint disabledColor = ImGui.GetColorU32(palette.Disabled);
        var vfxIcon = UiInlineIcon.Resolve(_uiSharedService, FontAwesomeIcon.Magic);
        var soundIcon = UiInlineIcon.Resolve(_uiSharedService, FontAwesomeIcon.VolumeUp);
        var animationIcon = UiInlineIcon.Resolve(_uiSharedService, FontAwesomeIcon.Running);
        var lockIcon = entry.Shell.Group.HasPassword
            ? UiInlineIcon.Resolve(_uiSharedService, FontAwesomeIcon.Lock)
            : default;

        using var iconFont = _uiSharedService.IconFont.Push();
        right = DrawPermissionIcon(draw, vfxIcon, !permissions.IsDisableVFX(), accentColor, disabledColor, right, y, scale);
        right = DrawPermissionIcon(draw, soundIcon, !permissions.IsDisableSounds(), accentColor, disabledColor, right, y, scale);
        right = DrawPermissionIcon(draw, animationIcon, !permissions.IsDisableAnimations(), accentColor, disabledColor, right, y, scale);
        if (entry.Shell.Group.HasPassword)
        {
            uint warningColor = ImGui.GetColorU32(palette.Warning with { W = 0.92f });
            right = DrawPermissionIcon(draw, lockIcon, true, warningColor, disabledColor, right, y, scale);
        }

        return right;
    }

    private float DrawPermissionIcon(
        ImDrawListPtr draw,
        UiInlineIconMetrics icon,
        bool enabled,
        uint enabledColor,
        uint disabledColor,
        float right,
        float y,
        float scale)
    {
        right -= icon.Size.X;
        draw.AddText(new Vector2(right, y), enabled ? enabledColor : disabledColor, icon.Text);

        return right - (6f * scale);
    }

    private static void DrawPortrait(
        ImDrawListPtr draw,
        IDalamudTextureWrap? texture,
        Vector2 min,
        Vector2 max,
        Vector4 background,
        SyncshellCardPalette palette,
        float scale)
    {
        float radius = (max.X - min.X) * 0.5f;
        Vector2 center = (min + max) * 0.5f;
        if (texture is null)
            draw.AddCircleFilled(center, radius, ImGui.GetColorU32(background));
        else
            draw.AddImageRounded(texture.Handle, min, max, Vector2.Zero, Vector2.One, uint.MaxValue, radius);

        draw.AddCircle(center, radius, ImGui.GetColorU32(palette.Outline with { W = 0.72f }), 32, 3f * scale);
        draw.AddCircle(center, radius, ImGui.GetColorU32(palette.Accent), 32, 1.5f * scale);
    }

    private void DrawMetadata(
        ImDrawListPtr draw,
        SyncshellCardMetadata metadata,
        Vector2 position,
        float right,
        uint color,
        float scale)
    {
        float x = position.X;
        if (metadata.Housing is { } housing)
        {
            if (_uiSharedService.DrawGameIconAt(housing.IconId, draw, new Vector2(x, position.Y), scale, out Vector2 iconSize))
                x += iconSize.X + (3f * scale);

            float housingRight = metadata.World.Length > 0 ? position.X + ((right - position.X) * 0.46f) : right;
            x = UiText.DrawClipped(draw, housing.Text, new Vector2(x, position.Y), housingRight, color);
        }

        if (metadata.World.Length > 0)
        {
            if (metadata.Housing is not null)
                x = UiText.DrawClipped(draw, " | ", new Vector2(x, position.Y), right, color);

            x = UiText.DrawMacro(
                draw,
                ProfileLocationText.WorldIconPayload,
                new Vector2(x, position.Y),
                color,
                3f * scale);
            UiText.DrawClipped(draw, metadata.World, new Vector2(x, position.Y), right, color);
        }
    }

    private void DrawTagSummary(
        SyncshellCardData card,
        Vector2 position,
        float right,
        SyncshellCardPalette palette,
        uint textColor,
        float scale,
        bool cardHovered,
        ref bool suppressRowClick)
    {
        if (card.TagSummary.Length == 0 || right <= position.X)
            return;

        string rendered = UiText.ClipToWidth(card.TagSummary, MathF.Max(1f, right - position.X));
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddText(position, textColor, rendered);
        Vector2 size = ImGui.CalcTextSize(rendered);
        if (!cardHovered || !ImGui.IsMouseHoveringRect(position, position + size))
            return;

        suppressRowClick = true;
        UiSharedService.DrawLightlessTooltip(
            () => DrawTagTooltip(card.Tags, palette.Accent, scale),
            palette.Accent,
            unscaledFixedWidth: 300f);
    }

    private void DrawTagTooltip(IReadOnlyList<ProfileTagDefinition> tags, Vector4 accent, float scale)
    {
        ImGuiStylePtr style = ImGui.GetStyle();
        Vector4 textColor = style.Colors[(int)ImGuiCol.Text];
        Vector4 background = new(0.14f, 0.12f, 0.18f, 0.96f);
        Vector2 start = ImGui.GetCursorScreenPos();
        var context = new ProfileTagRenderContext(
            scale,
            ImGui.GetWindowDrawList(),
            style,
            background,
            accent,
            textColor,
            _tagSegments,
            _uiSharedService.GetIconOrNull,
            null);
        ImGui.Dummy(ProfileTagRenderer.RenderWrapped(tags, start, ImGui.GetContentRegionAvail().X, context));
    }

    private static void DrawCoverImage(ImDrawListPtr draw, IDalamudTextureWrap? texture, Vector2 min, Vector2 max, float rounding)
    {
        if (texture is null)
            return;

        float areaAspect = (max.X - min.X) / (max.Y - min.Y);
        float textureAspect = (float)texture.Width / texture.Height;
        Vector2 uvMin = Vector2.Zero;
        Vector2 uvMax = Vector2.One;
        if (textureAspect > areaAspect)
        {
            float visibleWidth = areaAspect / textureAspect;
            uvMin.X = (1f - visibleWidth) * 0.5f;
            uvMax.X = 1f - uvMin.X;
        }
        else
        {
            float visibleHeight = textureAspect / areaAspect;
            uvMin.Y = (1f - visibleHeight) * 0.5f;
            uvMax.Y = 1f - uvMin.Y;
        }

        draw.AddImageRounded(texture.Handle, min, max, uvMin, uvMax, uint.MaxValue, rounding);
    }

}
