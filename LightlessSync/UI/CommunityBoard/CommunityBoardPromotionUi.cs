using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

public sealed class CommunityBoardPromotionUi
{
    private const float TooltipWidth = 390f;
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

    private static Advertisement CreateAdvertisement(PostingDto posting)
        => new(posting, PostingAdvertCard.Describe(posting));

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
        Vector2 size = new(UiSharedService.GetWindowContentRegionWidth(), PostingAdvertCard.Height * scale);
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
        => PostingAdvertCard.Draw(
            draw,
            _uiSharedService,
            advertisement.Content,
            min,
            size,
            _imageAssets.GetTexture(_manager.GetBanner(advertisement.Posting)),
            _imageAssets.GetTexture(_manager.GetImage(advertisement.Posting)));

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

    private readonly record struct Advertisement(PostingDto Posting, PostingAdvertContent Content);
}
