using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Optimization;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public sealed class CommunityBoardPromotionUi
{
    private const float TooltipWidth = 390f;
    private const float AdvertHeight = 136f;
    private const int IndicatorsPerPage = 7;
    private const double AdvertHoldSeconds = 4.25;
    private const double AdvertSlideSeconds = 0.38;
    private const double TooltipResetSeconds = 0.25;

    private readonly CommunityBoardManager _manager;
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly ImageAssetService _imageAssets;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessMediator _mediator;

    private Advertisement[] _advertisements = [];
    private int _managerVersion = -1;
    private bool _allowNsfw;
    private World? _scopeWorld;
    private int _currentIndex;
    private int _unseenCount;
    private double _advertStartedAt;
    private double _lastTooltipDrawAt = double.NegativeInfinity;
    private DateTime _attentionStartedUtc = DateTime.MinValue;

    public CommunityBoardPromotionUi(
        CommunityBoardManager manager,
        LightlessConfigService configService,
        DalamudUtilService dalamudUtilService,
        ImageAssetService imageAssets,
        UiSharedService uiSharedService,
        LightlessMediator mediator)
    {
        _manager = manager;
        _configService = configService;
        _dalamudUtilService = dalamudUtilService;
        _imageAssets = imageAssets;
        _uiSharedService = uiSharedService;
        _mediator = mediator;
    }

    public int UnseenCount => _unseenCount;

    public void Update()
    {
        RequestRefresh();
        bool allowNsfw = _configService.Current.ProfilesAllowNsfw;
        World? scopeWorld = _manager.LastWorld;
        if (_managerVersion == _manager.Version && _allowNsfw == allowNsfw && _scopeWorld == scopeWorld)
            return;

        Guid? previous = _advertisements.Length == 0 ? null : _advertisements[_currentIndex].Posting.Guid;
        PostingDto[] selected = CommunityBoardPromotionModel.Select(
            _manager.Postings,
            _manager.VisibleWorlds,
            _manager.OwnPosting?.Guid,
            DateTimeOffset.UtcNow,
            allowNsfw,
            Random.Shared);

        _advertisements = selected.Select(CreateAdvertisement).ToArray();
        _currentIndex = previous is { } guid
            ? Math.Max(0, Array.FindIndex(_advertisements, advertisement => advertisement.Posting.Guid == guid))
            : 0;

        int unseen = CommunityBoardPromotionModel.CountUnseen(selected, _configService.Current.CommunityBoardLastSeenUtc);
        if (unseen > _unseenCount)
            _attentionStartedUtc = DateTime.UtcNow;

        _unseenCount = unseen;
        _managerVersion = _manager.Version;
        _allowNsfw = allowNsfw;
        _scopeWorld = scopeWorld;
        _advertStartedAt = ImGui.GetTime();
    }

    public void Open()
        => _mediator.Publish(new OpenCommunityBoardMessage());

    public void MarkSeen()
    {
        Update();
        DateTime marker = CommunityBoardPromotionModel.GetSeenMarker(_manager.Postings, DateTime.UtcNow);
        if (marker <= _configService.Current.CommunityBoardLastSeenUtc)
            return;

        _configService.Current.CommunityBoardLastSeenUtc = marker;
        _configService.Save();
        _unseenCount = 0;
    }

    public float GetAttentionIntensity()
    {
        if (_unseenCount == 0)
            return 0f;

        double age = Math.Max(0d, (DateTime.UtcNow - _attentionStartedUtc).TotalSeconds);
        float initial = (float)Math.Exp(-age / 12d);
        float pulse = 0.5f + (0.5f * MathF.Sin((float)ImGui.GetTime() * 2.4f));
        return 0.22f + ((0.18f + (0.30f * initial)) * pulse);
    }

    public void DrawTooltip(string stableId, bool hovered)
    {
        if (!_configService.Current.ShowCommunityBoardPreview)
        {
            DrawButtonTooltip(stableId, hovered);
            return;
        }

        float wheel = ImGui.GetIO().MouseWheel;
        if (hovered && _advertisements.Length > 1 && MathF.Abs(wheel) > 0.01f)
            SelectRelative(wheel > 0f ? -1 : 1);

        if (!_uiSharedService.LightlessTooltipReady(stableId, hovered, 0.12f))
            return;

        UpdateTooltipTime();
        UiSharedService.DrawLightlessTooltip(
            DrawTooltipBody,
            UIColors.Get("LightlessPurple"),
            windowPaddingOverride: new Vector2(11f, 10f),
            itemSpacingOverride: new Vector2(7f, 8f),
            unscaledFixedWidth: TooltipWidth);
    }

    private void DrawButtonTooltip(string stableId, bool hovered)
    {
        if (!_uiSharedService.LightlessTooltipReady(stableId, hovered, 0.12f))
            return;

        UiSharedService.DrawLightlessTooltip(() => ImGui.TextUnformatted("Community Board"));
    }

    private void RequestRefresh()
    {
        if (_dalamudUtilService.TryGetCurrentWorld(out World world))
            _manager.RequestRefresh(world);
    }

    private Advertisement CreateAdvertisement(PostingDto posting)
    {
        string location = posting.Location is null
            ? string.Empty
            : CommunityBoardPresentation.FormatLocation(posting.Location);
        return new Advertisement(
            posting,
            CommunityBoardPresentation.FormatTimeRange(posting),
            posting.ServerId.ToString(),
            location,
            CommunityBoardPresentation.GetLocationIcon(posting.Location),
            CommunityBoardPresentation.BuildTagSummary(posting.Tags));
    }

    private void SelectRelative(int offset)
    {
        _currentIndex = (_currentIndex + offset + _advertisements.Length) % _advertisements.Length;
        _advertStartedAt = ImGui.GetTime();
    }

    private void UpdateTooltipTime()
    {
        double now = ImGui.GetTime();
        if (now - _lastTooltipDrawAt > TooltipResetSeconds)
            _advertStartedAt = now;

        _lastTooltipDrawAt = now;
        if (_advertisements.Length < 2)
            return;

        double cycle = AdvertHoldSeconds + AdvertSlideSeconds;
        while (now - _advertStartedAt >= cycle)
        {
            _advertStartedAt += cycle;
            _currentIndex = (_currentIndex + 1) % _advertisements.Length;
        }
    }

    private void DrawTooltipBody()
    {
        DrawTooltipHeader();
        if (_advertisements.Length == 0)
        {
            using (ImRaii.PushColor(ImGuiCol.Text, ImGuiColors.DalamudGrey))
                ImGui.TextUnformatted("No active Community Board postings nearby.");
            return;
        }

        float scale = ImGuiHelpers.GlobalScale;
        Vector2 size = new(UiSharedService.GetWindowContentRegionWidth(), AdvertHeight * scale);
        Vector2 min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);

        double elapsed = ImGui.GetTime() - _advertStartedAt;
        float progress = elapsed <= AdvertHoldSeconds
            ? 0f
            : Math.Clamp((float)((elapsed - AdvertHoldSeconds) / AdvertSlideSeconds), 0f, 1f);
        progress = progress * progress * (3f - (2f * progress));

        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(min, min + size, true);
        DrawAdvertisement(draw, _advertisements[_currentIndex], min - new Vector2(size.X * progress, 0f), size);
        if (_advertisements.Length > 1 && progress > 0f)
        {
            int next = (_currentIndex + 1) % _advertisements.Length;
            DrawAdvertisement(draw, _advertisements[next], min + new Vector2(size.X * (1f - progress), 0f), size);
        }
        draw.PopClipRect();

        DrawTooltipFooter(elapsed);
    }

    private void DrawTooltipHeader()
    {
        _uiSharedService.IconText(FontAwesomeIcon.Bullhorn, UIColors.Get("LightlessPurpleActive"));
        ImGui.SameLine();
        ImGui.TextUnformatted("Community Board");
    }

    private void DrawAdvertisement(ImDrawListPtr draw, Advertisement advertisement, Vector2 min, Vector2 size)
    {
        float scale = ImGuiHelpers.GlobalScale;
        Vector2 max = min + size;
        float rounding = 7f * scale;
        Vector4 accent = UIColors.Get("LightlessPurple");
        Vector4 activeAccent = UIColors.Get("LightlessPurpleActive");

        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.10f, 0.98f)), rounding);
        IDalamudTextureWrap? banner = _imageAssets.GetTexture(_manager.GetBanner(advertisement.Posting));
        if (banner is not null)
            draw.AddImageRounded(banner.Handle, min, max, Vector2.Zero, Vector2.One, 0xD8FFFFFFu, rounding);

        draw.AddRectFilled(min, max, ImGui.GetColorU32(new Vector4(0.025f, 0.025f, 0.04f, 0.68f)), rounding);
        draw.AddRect(min, max, ImGui.GetColorU32(accent.WithAlpha(0.38f)), rounding, ImDrawFlags.None, scale);

        float inset = 11f * scale;
        float portraitSize = 54f * scale;
        float titleY = min.Y + (10f * scale);
        UiText.DrawClipped(
            draw,
            advertisement.Posting.Title,
            new Vector2(min.X + inset, titleY),
            max.X - inset,
            ImGui.GetColorU32(Vector4.One));

        Vector2 portraitMin = min + new Vector2(inset, 47f * scale);
        Vector2 portraitMax = portraitMin + new Vector2(portraitSize);
        IDalamudTextureWrap? portrait = _imageAssets.GetTexture(_manager.GetImage(advertisement.Posting));
        if (portrait is not null)
            draw.AddImageRounded(portrait.Handle, portraitMin, portraitMax, Vector2.Zero, Vector2.One, uint.MaxValue, portraitSize * 0.5f);
        draw.AddCircle(portraitMin + new Vector2(portraitSize * 0.5f), portraitSize * 0.5f, ImGui.GetColorU32(activeAccent.WithAlpha(0.82f)), 32, 1.5f * scale);

        float textX = portraitMax.X + inset;
        float textWidth = MathF.Max(1f, max.X - inset - textX);
        float lineHeight = ImGui.GetTextLineHeight();
        Vector2 text = new(textX, min.Y + (40f * scale));
        DrawMacroMetadataLine(draw, ProfileLocationText.TimeIconPayload, ref text, advertisement.Time, textWidth, activeAccent, lineHeight + (3f * scale));
        DrawMacroMetadataLine(draw, ProfileLocationText.WorldIconPayload, ref text, advertisement.World, textWidth, new Vector4(0.72f, 0.76f, 0.84f, 1f), lineHeight + (3f * scale));
        if (!string.IsNullOrWhiteSpace(advertisement.Location))
            DrawLocationLine(draw, advertisement.LocationIcon, ref text, advertisement.Location, textWidth, lineHeight + (4f * scale));
        if (!string.IsNullOrWhiteSpace(advertisement.Tags))
            DrawTagChip(draw, text, advertisement.Tags, textWidth, accent);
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

    private void DrawLocationLine(
        ImDrawListPtr draw,
        uint? iconId,
        ref Vector2 position,
        string text,
        float width,
        float advance)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float iconWidth = iconId is { } icon
            && _uiSharedService.DrawGameIconAt(icon, draw, position, scale, out Vector2 iconSize)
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

    private void DrawTooltipFooter(double elapsed)
    {
        float scale = ImGuiHelpers.GlobalScale;
        float width = UiSharedService.GetWindowContentRegionWidth();
        float height = MathF.Max(13f * scale, ImGui.GetTextLineHeight());
        Vector2 min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));

        string page = $"{_currentIndex + 1} of {_advertisements.Length} posts";
        Vector2 pageSize = ImGui.CalcTextSize(page);
        float centerY = min.Y + (height * 0.5f);
        ImDrawListPtr draw = ImGui.GetWindowDrawList();
        draw.AddText(
            new Vector2(min.X + width - pageSize.X, centerY - (pageSize.Y * 0.5f)),
            ImGui.GetColorU32(ImGuiColors.DalamudGrey),
            page);

        if (_advertisements.Length < 2)
            return;

        const string hint = "Scroll to browse";
        Vector2 hintSize = ImGui.CalcTextSize(hint);
        draw.AddText(
            new Vector2(min.X, centerY - (hintSize.Y * 0.5f)),
            ImGui.GetColorU32(ImGuiColors.DalamudGrey),
            hint);

        float cycle = (float)(AdvertHoldSeconds + AdvertSlideSeconds);
        float progress = Math.Clamp((float)elapsed / cycle, 0f, 1f);
        int first = (_currentIndex / IndicatorsPerPage) * IndicatorsPerPage;
        int visible = Math.Min(IndicatorsPerPage, _advertisements.Length - first);
        float dot = 5f * scale;
        float activeWidth = 24f * scale;
        float gap = 6f * scale;
        float indicatorsWidth = ((visible - 1) * (dot + gap)) + activeWidth;
        float x = min.X + ((width - indicatorsWidth) * 0.5f);
        float y = centerY - (dot * 0.5f);
        Vector4 accent = UIColors.Get("LightlessPurpleActive");

        for (int index = first; index < first + visible; index++)
        {
            if (index == _currentIndex)
            {
                Vector2 activeMin = new(x, y);
                Vector2 activeMax = activeMin + new Vector2(activeWidth, dot);
                draw.AddRectFilled(activeMin, activeMax, ImGui.GetColorU32(accent.WithAlpha(0.28f)), dot * 0.5f);
                draw.AddRectFilled(activeMin, new Vector2(activeMin.X + (activeWidth * progress), activeMax.Y), ImGui.GetColorU32(accent), dot * 0.5f);
                x += activeWidth + gap;
            }
            else
            {
                draw.AddCircleFilled(new Vector2(x + (dot * 0.5f), y + (dot * 0.5f)), dot * 0.5f, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.20f)), 12);
                x += dot + gap;
            }
        }
    }

    private readonly record struct Advertisement(
        PostingDto Posting,
        string Time,
        string World,
        string Location,
        uint? LocationIcon,
        string Tags);
}
