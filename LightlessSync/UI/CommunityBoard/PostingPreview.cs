using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using System.Numerics;

namespace LightlessSync.UI.CommunityBoard;

internal sealed class PostingPreview
{
    private const float TooltipWidth = 390f;
    private const string TitlePlaceholder = "Your posting title";
    private const string DescriptionPlaceholder = "Your description shows up here.";

    private readonly CommunityBoardManager _manager;
    private readonly ImageAssetService _imageAssets;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessMediator _mediator;
    private readonly TransientImage _image;
    private readonly TransientImage _banner;
    private readonly Guid _previewGuid = Guid.NewGuid();
    private readonly string _id;

    private bool _tooltipMode;
    private bool _collapsed;

    public PostingPreview(
        string scope,
        CommunityBoardManager manager,
        ImageAssetService imageAssets,
        UiSharedService uiSharedService,
        LightlessMediator mediator)
    {
        _manager = manager;
        _imageAssets = imageAssets;
        _uiSharedService = uiSharedService;
        _mediator = mediator;
        _id = scope;
        _image = new TransientImage(imageAssets, $"posting-preview:{scope}:image", ImageAssetLimits.Thumbnail);
        _banner = new TransientImage(imageAssets, $"posting-preview:{scope}:banner", ImageAssetLimits.Banner);
    }

    public void Release()
    {
        _mediator.Publish(new ClosePostingDetailMessage(_previewGuid, Preview: true));
        _image.Release();
        _banner.Release();
    }

    public void Draw(PostingFormState state, PostingDto? original)
    {
        PostingDto preview = BuildPreview(state);
        PostingDto assets = original ?? preview;
        ImageAsset imageAsset = _image.TryResolve(state.QueuedImage, out ImageAsset queuedImage)
            ? queuedImage
            : _manager.GetImage(assets);
        ImageAsset bannerAsset = _banner.TryResolve(state.QueuedBanner, out ImageAsset queuedBanner)
            ? queuedBanner
            : _manager.GetBanner(assets);

        DrawHeader(preview, imageAsset, bannerAsset);
        if (_collapsed)
        {
            ImGuiHelpers.ScaledDummy(4f);
            return;
        }

        IDalamudTextureWrap? image = _imageAssets.GetTexture(imageAsset);

        ImGuiHelpers.ScaledDummy(4f);
        if (_tooltipMode)
        {
            DrawTooltipPreview(preview, _imageAssets.GetTexture(bannerAsset), image);
            DrawCaption(state.IsNSFW
                ? "How others see it when hovering the Community Board icon. NSFW postings only rotate for players who allow them."
                : "How others see it when hovering the Community Board icon.");
        }
        else
        {
            DrawCardPreview(preview, image);
            DrawCaption("How your posting appears to everyone else on the board.");
        }

        ImGuiHelpers.ScaledDummy(6f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(6f);
    }

    private void DrawCardPreview(PostingDto preview, IDalamudTextureWrap? image)
    {
        float available = ImGui.GetContentRegionAvail().X;
        float width = MathF.Min(available, PostingCard.GuestColumnWidth());
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (available - width) * 0.5f));
        _ = PostingCard.Draw($"preview_{_id}", preview, image, isOwn: false, widthOverride: width);
    }

    private void DrawHeader(PostingDto preview, ImageAsset image, ImageAsset banner)
    {
        float scale = ImGuiHelpers.GlobalScale;
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(8f, 3f) * scale);

        if (_uiSharedService.IconTextButton(
                _collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown,
                "Preview"))
        {
            _collapsed = !_collapsed;
        }

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ExternalLinkAlt, "Full posting"))
            _mediator.Publish(new OpenPostingDetailMessage(preview, Preview: true, image, banner));
        _uiSharedService.AttachLightlessToolTip(
            "Opens the full posting window as another player would see it. Click again to refresh it with your latest edits.",
            $"##preview_full_{_id}");

        if (_collapsed)
            return;

        float gap = 4f * scale;
        float toggleWidth = ModeButtonWidth("Board card") + ModeButtonWidth("Hover popup") + gap;
        ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), ImGui.GetWindowContentRegionMax().X - toggleWidth));
        DrawModeButton("Board card", tooltipMode: false);
        ImGui.SameLine(0f, gap);
        DrawModeButton("Hover popup", tooltipMode: true);
    }

    private static float ModeButtonWidth(string label)
        => ImGui.CalcTextSize(label).X + (ImGui.GetStyle().FramePadding.X * 2f);

    private void DrawModeButton(string label, bool tooltipMode)
    {
        bool active = _tooltipMode == tooltipMode;
        Vector4 accent = UIColors.Get("LightlessPurple");
        using (ImRaii.PushColor(ImGuiCol.Button, active ? accent with { W = 0.72f } : new Vector4(0.16f, 0.16f, 0.19f, 0.85f)))
        using (ImRaii.PushColor(ImGuiCol.ButtonHovered, accent with { W = active ? 0.82f : 0.42f }))
        using (ImRaii.PushColor(ImGuiCol.Text, active ? Vector4.One : new Vector4(0.74f, 0.74f, 0.82f, 1f)))
        {
            if (ImGui.Button($"{label}##preview_mode_{_id}_{tooltipMode}"))
                _tooltipMode = tooltipMode;
        }
    }

    private void DrawTooltipPreview(PostingDto preview, IDalamudTextureWrap? banner, IDalamudTextureWrap? portrait)
    {
        float scale = ImGuiHelpers.GlobalScale;
        Vector2 windowPadding = new Vector2(11f, 10f) * scale;
        Vector2 itemSpacing = new Vector2(7f, 8f) * scale;
        float footerHeight = MathF.Max(13f * scale, ImGui.GetTextLineHeight());
        float height = (windowPadding.Y * 2f)
            + ImGui.GetFrameHeight()
            + itemSpacing.Y
            + (PostingAdvertCard.Height * scale)
            + itemSpacing.Y
            + footerHeight;

        float width = TooltipWidth * scale;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - width) * 0.5f));

        Vector4 accent = UIColors.Get("LightlessPurple");
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 10f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, windowPadding))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, itemSpacing))
        using (ImRaii.PushColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.PopupBg)))
        using (ImRaii.PushColor(ImGuiCol.Border, accent with { W = 0.55f }))
        using (var child = ImRaii.Child($"##preview_tooltip_{_id}", new Vector2(width, height), true,
                   ImGuiWindowFlags.AlwaysUseWindowPadding | ImGuiWindowFlags.NoScrollbar))
        {
            if (!child)
                return;

            ImDrawListPtr draw = ImGui.GetWindowDrawList();
            Vector2 windowPos = ImGui.GetWindowPos();
            draw.AddRectFilled(
                windowPos,
                new Vector2(windowPos.X + ImGui.GetWindowSize().X, windowPos.Y + (2f * scale)),
                ImGui.GetColorU32(accent));

            _uiSharedService.IconText(FontAwesomeIcon.Bullhorn, UIColors.Get("LightlessPurpleActive"));
            ImGui.SameLine();
            ImGui.TextUnformatted("Community Board");

            Vector2 advertSize = new(UiSharedService.GetWindowContentRegionWidth(), PostingAdvertCard.Height * scale);
            Vector2 advertMin = ImGui.GetCursorScreenPos();
            ImGui.Dummy(advertSize);
            PostingAdvertCard.Draw(
                draw,
                _uiSharedService,
                PostingAdvertCard.Describe(preview),
                advertMin,
                advertSize,
                banner,
                portrait);

            const string page = "1 of 1 posts";
            Vector2 pageSize = ImGui.CalcTextSize(page);
            Vector2 footerMin = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(advertSize.X, footerHeight));
            draw.AddText(
                new Vector2(footerMin.X + advertSize.X - pageSize.X, footerMin.Y + ((footerHeight - pageSize.Y) * 0.5f)),
                ImGui.GetColorU32(ImGuiColors.DalamudGrey),
                page);
        }
    }

    private static void DrawCaption(string text)
    {
        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.55f))
            ImGui.TextWrapped(text);
    }

    private PostingDto BuildPreview(PostingFormState state)
    {
        string title = state.Title.Trim();
        string description = state.Description.Trim();
        return new PostingDto
        {
            Guid = _previewGuid,
            Title = string.IsNullOrEmpty(title) ? TitlePlaceholder : title,
            Description = string.IsNullOrEmpty(description) ? DescriptionPlaceholder : description,
            StartTime = state.Start,
            EndTime = state.End,
            Tags = state.SelectedTagIds.ToArray(),
            ServerId = state.SelectedWorld,
            IsNSFW = state.IsNSFW,
            Open = state.Open,
            HasTempGroup = state.AttachGroup && state.AttachTempGroup,
            GroupGID = state.AttachGroup && !state.AttachTempGroup ? state.SelectedOwnedGroupGid : null,
            Location = state.BuildLocation(),
        };
    }

    private sealed class TransientImage(ImageAssetService imageAssets, string key, ImageAssetLimits limits)
    {
        private byte[]? _registered;
        private ImageAsset _asset;

        public bool TryResolve(byte[]? queued, out ImageAsset asset)
        {
            if (queued is not { Length: > 0 })
            {
                Release();
                asset = ImageAsset.Empty;
                return false;
            }

            if (!ReferenceEquals(queued, _registered))
            {
                _registered = queued;
                _asset = imageAssets.GetTransient(key, queued, limits);
            }

            asset = _asset;
            return true;
        }

        public void Release()
        {
            if (_registered is null)
                return;

            _registered = null;
            imageAssets.Remove(_asset);
            _asset = ImageAsset.Empty;
        }
    }
}
