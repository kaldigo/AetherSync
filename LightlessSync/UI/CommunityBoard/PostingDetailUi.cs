using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.CommunityBoard;
using LightlessSync.API.Dto.Group;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services;
using LightlessSync.Services.CommunityBoard;
using LightlessSync.Services.Images;
using LightlessSync.Services.Profiles;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.UI.Components;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;
using System.Text.RegularExpressions;

namespace LightlessSync.UI.CommunityBoard;

public class PostingDetailUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private readonly LightlessConfigService _configService;
    private readonly CommunityBoardManager _manager;
    private readonly ImageAssetService _imageAssets;
    private readonly PairUiService _pairUiService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly IpcCallerLifestream _lifestreamIpc;
    private readonly AnimatedHeader _animatedHeader = new();

    private readonly bool _isPreview;

    private PostingDto _posting;
    private ImageAsset? _imageOverride;
    private ImageAsset? _bannerOverride;
    private string _passwordInput = string.Empty;
    private string _joinError = string.Empty;
    private string _pendingJoinPassword = string.Empty;
    private GroupJoinInfoDto? _pendingJoinInfo;
    private bool _isJoining;
    private bool _isDeleting;
    private int _joinRequest;
    private bool _confirmDeleteOpen;
    private bool _passwordPromptOpen;
    private bool _shouldOpenJoinPrompt;
    private bool _subscribeToIntonerLayout;

    private string? _pendingLinkUrl;
    private bool _linkPromptOpen;
    private bool _shouldOpenLinkPrompt;

    private bool _saveTemplateConfirmOpen;
    private bool _shouldOpenSaveTemplateConfirm;

    private bool _teleportWarnOpen;
    private bool _shouldOpenTeleportWarn;

    private static readonly Regex UrlRegex = new(@"https?://[^\s<>""]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly char[] LinkTrailingTrim = ['.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"', '>'];

    public PostingDetailUi(
        ILogger<PostingDetailUi> logger,
        LightlessMediator mediator,
        UiSharedService uiSharedService,
        LightlessConfigService configService,
        ApiController apiController,
        CommunityBoardManager manager,
        ImageAssetService imageAssets,
        PairUiService pairUiService,
        DalamudUtilService dalamudUtilService,
        IpcCallerLifestream lifestreamIpc,
        PostingDto posting,
        bool isPreview,
        ImageAsset? imageOverride,
        ImageAsset? bannerOverride,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, BuildWindowName(posting, isPreview), performanceCollectorService)
    {
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _configService = configService;
        _manager = manager;
        _imageAssets = imageAssets;
        _pairUiService = pairUiService;
        _dalamudUtilService = dalamudUtilService;
        _lifestreamIpc = lifestreamIpc;
        _posting = posting;
        _isPreview = isPreview;
        _imageOverride = imageOverride;
        _bannerOverride = bannerOverride;

        _animatedHeader.Height = 90f;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 110f;
        _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;

        Flags = ImGuiWindowFlags.NoCollapse;
        WindowBuilder.For(this)
            .SetSizeConstraints(new Vector2(720f, 620f), new Vector2(1100f, 1200f))
            .Apply();

        IsOpen = true;

        SubscribeUi<DisconnectedMessage>(_ => IsOpen = false);
        SubscribeUi<CommunityBoardUpdatedMessage>(_ =>
        {
            if (_isPreview)
                return;

            var updated = _manager.FindByGuid(_posting.Guid);
            if (updated != null)
                _posting = updated;
        });
        SubscribeUi<ClosePostingDetailMessage>(msg =>
        {
            if (msg.PostingGuid == _posting.Guid && msg.Preview == _isPreview)
                IsOpen = false;
        });
    }

    public Guid PostingGuid => _posting.Guid;

    public bool IsPreview => _isPreview;

    public void UpdatePreview(PostingDto posting, ImageAsset? imageOverride, ImageAsset? bannerOverride)
    {
        if (!_isPreview)
            return;

        _posting = posting;
        _imageOverride = imageOverride;
        _bannerOverride = bannerOverride;
    }

    private static string BuildWindowName(PostingDto posting, bool isPreview)
        => isPreview
            ? $"Posting preview##LightlessSyncPostingPreview{posting.Guid:N}"
            : $"Posting: {TrimTitle(posting.Title)}##LightlessSyncPostingDetail{posting.Guid:N}";

    public override void OnClose()
    {
        CancelPendingJoin();
        _animatedHeader.ClearParticles();
        Mediator.Publish(new RemoveWindowMessage(this));
        base.OnClose();
    }

    private static string TrimTitle(string title)
        => string.IsNullOrEmpty(title) ? "Untitled" : (title.Length <= 40 ? title : title[..40] + "…");

    protected override void DrawInternal()
    {
        IDalamudTextureWrap? texture = _imageAssets.GetTexture(_imageOverride ?? _manager.GetImage(_posting));
        IDalamudTextureWrap? bannerTexture = _imageAssets.GetTexture(_bannerOverride ?? _manager.GetBanner(_posting));

        var contentWidth = ImGui.GetContentRegionAvail().X;
        if (bannerTexture != null)
        {
            DrawBanner(contentWidth, bannerTexture);
        }
        else
        {
            _animatedHeader.Draw(contentWidth, (_, _) => { });
        }

        ImGuiHelpers.ScaledDummy(28f);
        using (_uiSharedService.UidFont.Push())
        {
            var size = ImGui.CalcTextSize(_posting.Title);
            ImGui.SetCursorPosX((contentWidth - size.X) * 0.5f);
            ImGui.TextUnformatted(string.IsNullOrEmpty(_posting.Title) ? "Untitled" : _posting.Title);
        }

        ImGuiHelpers.ScaledDummy(14f);
        DrawByline();
        ImGuiHelpers.ScaledDummy(8f);
        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(14f);

        var scale = ImGuiHelpers.GlobalScale;
        var actionBarReserved = 88f * scale;
        var available = ImGui.GetContentRegionAvail();
        var bodyHeight = MathF.Max(120f * scale, available.Y - actionBarReserved);

        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(40f, 18f) * scale))
        using (var body = ImRaii.Child("##posting_body", new Vector2(-1f, bodyHeight), false,
                   ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (body)
            {
                DrawHeroRow(texture);
                ImGuiHelpers.ScaledDummy(20f);

                if (_posting.Tags is { Length: > 0 })
                {
                    DrawSectionLabel("TAGS");
                    DrawTags();
                    ImGuiHelpers.ScaledDummy(20f);
                }

                DrawSectionLabel("DETAILS");
                DrawDetails();
            }
        }

        DrawActionBar();

        if (_shouldOpenLinkPrompt)
        {
            _shouldOpenLinkPrompt = false;
            _linkPromptOpen = true;
            ImGui.OpenPopup("##posting_link_confirm");
        }

        if (_shouldOpenSaveTemplateConfirm)
        {
            _shouldOpenSaveTemplateConfirm = false;
            _saveTemplateConfirmOpen = true;
            ImGui.OpenPopup("##posting_detail_save_template_confirm");
        }

        if (_shouldOpenTeleportWarn)
        {
            _shouldOpenTeleportWarn = false;
            _teleportWarnOpen = true;
            ImGui.OpenPopup("##posting_teleport_warn");
        }

        if (_shouldOpenJoinPrompt)
        {
            _shouldOpenJoinPrompt = false;
            _passwordPromptOpen = true;
            ImGui.OpenPopup("##posting_join_pw");
        }

        DrawDeleteConfirmPopup();
        DrawPasswordPrompt();
        DrawLinkConfirmPopup();
        DrawSaveTemplateConfirmPopup();
        DrawTeleportWarnPopup();
    }

    private void DrawSectionLabel(string label)
    {
        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessPurpleActive") with { W = 0.85f }))
            ImGui.TextUnformatted(label);

        var draw = ImGui.GetWindowDrawList();
        var lineStart = ImGui.GetCursorScreenPos() + new Vector2(0f, 2f * scale);
        var lineEnd = lineStart + new Vector2(36f * scale, 0f);
        draw.AddLine(lineStart, lineEnd, ImGui.GetColorU32(UIColors.Get("LightlessPurpleActive") with { W = 0.5f }), 1.5f * scale);
        ImGuiHelpers.ScaledDummy(10f);
    }

    private bool IsOwn => string.Equals(_posting.UserUID, _apiController.UID, StringComparison.Ordinal);

    private static void DrawBanner(float contentWidth, IDalamudTextureWrap bannerTexture)
    {
        var aspect = bannerTexture.Size.Y / bannerTexture.Size.X;
        var height = MathF.Min(contentWidth * aspect, 220f * ImGuiHelpers.GlobalScale);
        ImGui.Image(bannerTexture.Handle, new Vector2(contentWidth, height));
    }

    private void DrawByline()
    {
        var primary = $"{_posting.ServerId}   •   {CommunityBoardPresentation.FormatTimeRange(_posting)}";

        var locMin = Vector2.Zero;
        var locMax = Vector2.Zero;
        PostingLocationDto? teleportTarget = null;

        using (_uiSharedService.MediumFont.Push())
        {
            DrawCenteredLine(primary, new Vector4(0.84f, 0.84f, 0.90f, 0.96f));

            if (_posting.Location is { } loc)
            {
                var locText = CommunityBoardPresentation.FormatLocation(loc);
                if (!string.IsNullOrEmpty(locText))
                {
                    if (locText.Length > 80)
                        locText = locText[..80].TrimEnd() + "…";
                    ImGuiHelpers.ScaledDummy(3f);
                    DrawCenteredLine(locText, UIColors.Get("LightlessPurpleActive") with { W = 0.95f });

                    if (CanTeleport(loc))
                    {
                        locMin = ImGui.GetItemRectMin();
                        locMax = ImGui.GetItemRectMax();
                        teleportTarget = loc;
                    }
                }
            }
        }

        if (teleportTarget is { } target)
            HandleLocationTeleport(target, locMin, locMax);

        ImGuiHelpers.ScaledDummy(ImGuiHelpers.GlobalScale);
    }

    private static void DrawCenteredLine(string text, Vector4 color)
    {
        var size = ImGui.CalcTextSize(text);
        var x = MathF.Max(0f, (ImGui.GetContentRegionAvail().X - size.X) * 0.5f);
        ImGui.SetCursorPosX(x);
        using (ImRaii.PushColor(ImGuiCol.Text, color))
            ImGui.TextUnformatted(text);
    }

    private void HandleLocationTeleport(PostingLocationDto loc, Vector2 min, Vector2 max)
    {
        if (!ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByPopup))
            return;
        if (!ImGui.IsMouseHoveringRect(min, max))
            return;

        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var underline = UIColors.Get("LightlessPurpleActive") with { W = 0.95f };
        ImGui.GetWindowDrawList().AddLine(new Vector2(min.X, max.Y - 1f), new Vector2(max.X, max.Y - 1f),
            ImGui.GetColorU32(underline), 1f);
        UiSharedService.DrawLightlessTooltipText("Click to teleport here");

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            OnLocationClicked(loc);
    }

    private void DrawHeroRow(IDalamudTextureWrap? texture)
    {
        var scale = ImGuiHelpers.GlobalScale;
        var imgSize = 180f * scale;
        var descHeight = 280f * scale;
        var gap = 20f * scale;

        if (texture != null)
        {
            ImGui.Image(texture.Handle, new Vector2(imgSize, imgSize));
        }
        else
        {
            using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.08f, 0.08f, 0.10f, 1f)))
            using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(0.20f, 0.20f, 0.25f, 0.45f)))
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f))
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
            using (ImRaii.Child("##posting_no_image", new Vector2(imgSize, imgSize), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
            {
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.45f))
                {
                    var msg = "No image";
                    var size = ImGui.CalcTextSize(msg);
                    ImGui.SetCursorPos((new Vector2(imgSize, imgSize) - size) * 0.5f);
                    ImGui.TextUnformatted(msg);
                }
            }
        }

        ImGui.SameLine(0f, gap);

        var hasDescription = !string.IsNullOrEmpty(_posting.Description);

        using (ImRaii.PushColor(ImGuiCol.ChildBg, new Vector4(0.07f, 0.07f, 0.09f, 0.65f)))
        using (ImRaii.PushColor(ImGuiCol.Border, new Vector4(0.22f, 0.22f, 0.28f, 0.40f)))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 6f))
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 1f))
        using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(16f, 12f) * scale))
        using (var col = ImRaii.Child("##posting_summary",
                   new Vector2(ImGui.GetContentRegionAvail().X, descHeight), true,
                   ImGuiWindowFlags.AlwaysVerticalScrollbar))
        {
            if (!col) return;

            using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(0f, 6f) * scale))
            using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, hasDescription ? 1f : 0.55f))
            {
                if (hasDescription)
                {
                    var wrapAt = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
                    DrawDescriptionWithLinks(_posting.Description, wrapAt);
                }
                else
                {
                    ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
                    ImGui.TextUnformatted("(No description provided.)");
                    ImGui.PopTextWrapPos();
                }
            }
        }
    }

    private void DrawTags()
    {
        if (_posting.Tags is not { Length: > 0 }) return;

        var defs = ProfileTagService.ResolveTags(_posting.Tags);
        if (defs.Count == 0) return;

        var scale = ImGuiHelpers.GlobalScale;
        var lineWidth = ImGui.GetContentRegionAvail().X;
        var cursorX = 0f;
        var padX = 8f * scale;
        var padY = 3f * scale;
        var gap = 6f * scale;

        foreach (var def in defs)
        {
            var label = !string.IsNullOrEmpty(def.Text) ? def.Text! : "#";
            var size = ImGui.CalcTextSize(label);
            var pillW = size.X + (padX * 2f);
            if (cursorX > 0f && cursorX + pillW > lineWidth)
            {
                ImGui.NewLine();
                cursorX = 0f;
            }
            DrawTagPill(label, def, padX, padY, size);
            ImGui.SameLine(0f, gap);
            cursorX += pillW + gap;
        }
        ImGui.NewLine();
    }

    private static void DrawTagPill(string label, ProfileTagDefinition def, float padX, float padY, Vector2 textSize)
    {
        var bg = def.BackgroundColor ?? new Vector4(0.18f, 0.18f, 0.21f, 0.95f);
        var border = def.BorderColor ?? new Vector4(0.40f, 0.40f, 0.50f, 0.65f);
        var text = def.TextColor ?? new Vector4(1f, 1f, 1f, 1f);

        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        var size = new Vector2(textSize.X + (padX * 2f), textSize.Y + (padY * 2f));
        var max = origin + size;
        draw.AddRectFilled(origin, max, ImGui.GetColorU32(bg), 6f);
        draw.AddRect(origin, max, ImGui.GetColorU32(border), 6f);
        draw.AddText(new Vector2(origin.X + padX, origin.Y + padY), ImGui.GetColorU32(text), label);
        ImGui.Dummy(size);
    }

    private void DrawDetails()
    {
        var scale = ImGuiHelpers.GlobalScale;
        using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(8f, 10f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f) * scale))
        {
            using var table = ImRaii.Table("##posting_details", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX);
            if (!table) return;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawLabelValue("World", _posting.ServerId.ToString());
            ImGui.TableNextColumn();
            DrawLabelValue("Visibility", _posting.IsNSFW ? "NSFW" : "SFW");

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawLabelValue("Starts", _posting.StartTime.ToLocalTime().ToString("ddd MMM d, h:mm tt"));
            ImGui.TableNextColumn();
            DrawLabelValue("Ends", _posting.EndTime.ToLocalTime().ToString("ddd MMM d, h:mm tt"));

            if (HasGroup)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                DrawSyncshellValue();
                ImGui.TableNextColumn();
                DrawLabelValue("Status", _posting.Open ? "Open" : "Closed");
            }

            if (_posting.Location is { } loc)
            {
                var locText = CommunityBoardPresentation.FormatLocation(loc);
                if (!string.IsNullOrEmpty(locText))
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    DrawLabelValue("Location", locText);
                }
            }
        }
    }

    private static void DrawLabelValue(string label, string value)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.58f, 0.58f, 0.66f, 0.78f)))
            ImGui.TextUnformatted(label.ToUpperInvariant());
        ImGuiHelpers.ScaledDummy(2f);
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.92f, 0.92f, 0.95f, 1f)))
            ImGui.TextUnformatted(value);
    }

    private bool CanTeleport(PostingLocationDto loc)
    {
        if (_isPreview || !_lifestreamIpc.APIAvailable) return false;
        return loc.Type switch
        {
            0 => BuildHousingAddress(loc) != null,
            1 => loc.AetheryteId != 0,
            2 => !string.IsNullOrWhiteSpace(loc.CustomString),
            _ => false,
        };
    }

    private void OnLocationClicked(PostingLocationDto loc)
    {
        if (loc.Type == 2)
        {
            _shouldOpenTeleportWarn = true;
            return;
        }
        ExecuteTeleport(loc);
    }

    private void ExecuteTeleport(PostingLocationDto loc)
    {
        try
        {
            switch (loc.Type)
            {
                case 0:
                    var address = BuildHousingAddress(loc);
                    if (address != null)
                        _lifestreamIpc.GoToHousingAddress(address.Value);
                    break;
                case 1:
                    if (loc.AetheryteId != 0)
                        _lifestreamIpc.AetheryteTeleportById(loc.AetheryteId);
                    break;
                case 2:
                    if (!string.IsNullOrWhiteSpace(loc.CustomString))
                        _lifestreamIpc.ExecuteLifestreamCommand(loc.CustomString!.Trim());
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Posting teleport failed for {guid}", _posting.Guid);
        }
    }

    private AddressBookEntryTuple? BuildHousingAddress(PostingLocationDto loc)
    {
        var city = ProfileHousingAddress.GetResidentialAetheryteKind(loc.TerritoryId);
        if (city == ResidentialAetheryteKind.None) return null;

        var world = (int)_posting.ServerId;
        if (world == 0) return null;

        var ward = (int)(loc.WardId == 0 ? 1u : loc.WardId);
        var subdivision = loc.IsSubDivision || loc.Division == 2;

        if (loc.HouseId == 100)
        {
            return (
                Name: string.Empty,
                World: world,
                City: (int)city,
                Ward: ward,
                PropertyType: 1,
                Plot: 0,
                Apartment: (int)loc.RoomId,
                ApartmentSubdivision: subdivision,
                AliasEnabled: false,
                Alias: string.Empty);
        }

        if (loc.PlotId == 0) return null;

        return (
            Name: string.Empty,
            World: world,
            City: (int)city,
            Ward: ward,
            PropertyType: 0,
            Plot: (int)loc.PlotId,
            Apartment: 0,
            ApartmentSubdivision: subdivision,
            AliasEnabled: false,
            Alias: string.Empty);
    }

    private void DrawTeleportWarnPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_teleport_warn", ref _teleportWarnOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Teleport to a custom location?");
        ImGuiHelpers.ScaledDummy(4f);

        var wrapAt = ImGui.GetCursorPosX() + (420f * ImGuiHelpers.GlobalScale);
        ImGui.PushTextWrapPos(wrapAt);
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
            ImGui.TextUnformatted("This is a custom destination written by the poster. It may not be a valid Lifestream command and whether it works is up to them.");
        ImGui.PopTextWrapPos();

        var custom = _posting.Location?.CustomString;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            ImGuiHelpers.ScaledDummy(6f);
            ImGui.PushTextWrapPos(wrapAt);
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessBlue")))
                ImGui.TextUnformatted(custom);
            ImGui.PopTextWrapPos();
        }

        ImGuiHelpers.ScaledDummy(8f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.LocationArrow, "Teleport"))
        {
            ImGui.CloseCurrentPopup();
            _teleportWarnOpen = false;
            if (_posting.Location is { } loc)
                ExecuteTeleport(loc);
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _teleportWarnOpen = false;
        }
    }

    private void DrawSyncshellValue()
    {
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.58f, 0.58f, 0.66f, 0.78f)))
            ImGui.TextUnformatted("SYNCSHELL");
        ImGuiHelpers.ScaledDummy(2f);

        var gid = string.IsNullOrEmpty(_posting.GroupGID) ? "(pending)" : _posting.GroupGID!;
        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.92f, 0.92f, 0.95f, 1f)))
            ImGui.TextUnformatted(gid);

        if (_posting.HasTempGroup)
        {
            ImGui.SameLine();
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow") with { W = 0.9f }))
                ImGui.TextUnformatted("(Temporary)");
        }
    }

    private void DrawDescriptionWithLinks(string text, float wrapAt)
    {
        var lines = text.Replace("\r", string.Empty).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            DrawLineWithLinks(lines[i], wrapAt);
            if (i < lines.Length - 1)
                ImGui.Spacing();
        }
    }

    private void DrawLineWithLinks(string line, float wrapAt)
    {
        if (string.IsNullOrEmpty(line))
        {
            ImGui.Spacing();
            return;
        }

        var matches = UrlRegex.Matches(line);
        if (matches.Count == 0)
        {
            ImGui.PushTextWrapPos(wrapAt);
            ImGui.TextUnformatted(line);
            ImGui.PopTextWrapPos();
            return;
        }

        ImGui.PushTextWrapPos(wrapAt);
        var cursor = 0;
        foreach (Match match in matches)
        {
            if (match.Index > cursor)
            {
                ImGui.TextUnformatted(line[cursor..match.Index]);
                ImGui.SameLine(0f, 0f);
            }

            var raw = match.Value;
            var trimmed = raw.TrimEnd(LinkTrailingTrim);
            DrawLink(trimmed);
            if (trimmed.Length < raw.Length)
            {
                ImGui.SameLine(0f, 0f);
                ImGui.TextUnformatted(raw[trimmed.Length..]);
            }

            cursor = match.Index + match.Length;
            if (cursor < line.Length)
                ImGui.SameLine(0f, 0f);
        }

        if (cursor < line.Length)
            ImGui.TextUnformatted(line[cursor..]);

        ImGui.PopTextWrapPos();
    }

    private void DrawLink(string url)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessBlue")))
        {
            ImGui.TextUnformatted(url);
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();

        if (!ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows | ImGuiHoveredFlags.AllowWhenBlockedByPopup))
            return;
        if (!ImGui.IsMouseHoveringRect(min, max))
            return;

        ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        var draw = ImGui.GetWindowDrawList();
        draw.AddLine(new Vector2(min.X, max.Y - 1f), new Vector2(max.X, max.Y - 1f),
            ImGui.GetColorU32(UIColors.Get("LightlessBlue")), 1f);
        UiSharedService.DrawLightlessTooltipText($"Open external link\n{url}");

        if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _pendingLinkUrl = url;
            _shouldOpenLinkPrompt = true;
        }
    }

    private void DrawLinkConfirmPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_link_confirm", ref _linkPromptOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Open this external link?");
        ImGuiHelpers.ScaledDummy(4f);

        using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(1f, 0.30f, 0.30f, 1f)))
            ImGui.TextUnformatted("OPEN AT YOUR OWN RISK!");

        ImGuiHelpers.ScaledDummy(6f);

        var maxWidth = 420f * ImGuiHelpers.GlobalScale;
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + maxWidth);
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessBlue")))
            ImGui.TextUnformatted(_pendingLinkUrl ?? string.Empty);
        ImGui.PopTextWrapPos();

        ImGuiHelpers.ScaledDummy(8f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ExternalLinkAlt, "Open link"))
        {
            if (!string.IsNullOrEmpty(_pendingLinkUrl))
            {
                try { Util.OpenLink(_pendingLinkUrl); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to open link {url}", _pendingLinkUrl); }
            }
            _linkPromptOpen = false;
            _pendingLinkUrl = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            _linkPromptOpen = false;
            _pendingLinkUrl = null;
            ImGui.CloseCurrentPopup();
        }
    }

    private bool HasGroup => _posting.HasTempGroup || !string.IsNullOrEmpty(_posting.GroupGID);

    private void DrawActionBar()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var inset = 32f * scale;
        ImGui.Indent(inset);
        try
        {
            ImGuiHelpers.ScaledDummy(8f);
            ImGui.Separator();
            ImGuiHelpers.ScaledDummy(12f);

            if (_isPreview)
            {
                DrawPreviewNotice();
            }
            else if (IsOwn)
            {
                DrawOwnerActions();
            }
            else if (HasGroup || _apiController.IsModeratorOrAdmin)
            {
                DrawGuestActions();
            }
        }
        finally
        {
            ImGui.Unindent(inset);
        }
    }

    private static void DrawPreviewNotice()
    {
        const string notice = "Preview of your posting as others will open it. Actions are hidden while previewing.";
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.55f))
        {
            var size = ImGui.CalcTextSize(notice);
            ImGui.SetCursorPosX(MathF.Max(0f, ImGui.GetCursorPosX() + ((ImGui.GetContentRegionAvail().X - size.X) * 0.5f)));
            ImGui.TextUnformatted(notice);
        }
    }

    private void DrawOwnerActions()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var rightMargin = 32f * scale;
        var deleteText = _isDeleting ? "Deleting…" : "Delete";
        var editText = "Edit";
        var templateText = "Save template";
        var profileText = "Open syncshell profile";
        var showProfile = !string.IsNullOrEmpty(_posting.GroupGID);

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(16f, 8f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(10f, 4f) * scale))
        {
            var deleteSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.TrashAlt, deleteText);
            var editSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Edit, editText);
            var templateSize = _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.FileExport, templateText);
            var profileSize = showProfile
                ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.IdBadge, profileText)
                : 0f;
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var total = deleteSize + editSize + templateSize + (spacing * 2f)
                + (showProfile ? profileSize + spacing : 0);

            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - total - rightMargin);

            if (showProfile)
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.IdBadge, profileText))
                {
                    Mediator.Publish(new GroupProfileOpenStandaloneMessage(new GroupData(_posting.GroupGID!)));
                }
                ImGui.SameLine();
            }

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileExport, templateText))
                _shouldOpenSaveTemplateConfirm = true;
            ImGui.SameLine();

            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, editText))
            {
                Mediator.Publish(new OpenEditPostingMessage(_posting));
            }
            ImGui.SameLine();

            using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.45f, 0.18f, 0.18f, 0.85f)))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.58f, 0.22f, 0.22f, 0.95f)))
            using (ImRaii.Disabled(_isDeleting))
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.TrashAlt, deleteText))
                {
                    _confirmDeleteOpen = true;
                    ImGui.OpenPopup("##posting_delete_confirm");
                }
            }
        }
    }

    private void PickSaveTemplate()
    {
        var posting = _posting;
        var defaultName = PostingTemplate.SanitizeFileName(posting.Title);
        _uiSharedService.FileDialogManager.SaveFileDialog(
            "Save posting template", "JSON{.json}", defaultName, ".json", (success, file) =>
        {
            if (!success || string.IsNullOrEmpty(file)) return;
            var template = PostingTemplate.FromPosting(posting);
            _ = Task.Run(async () =>
            {
                try
                {
                    byte[]? imgBytes = await _manager.GetImageBytesAsync(posting).ConfigureAwait(false);
                    byte[]? bannerBytes = await _manager.GetBannerBytesAsync(posting).ConfigureAwait(false);

                    await PostingTemplate.SaveAsync(file, template, imgBytes, bannerBytes).ConfigureAwait(false);
                    Mediator.Publish(new NotificationMessage(
                        "Template saved",
                        $"Saved posting template to {Path.GetFileName(file)}.",
                        NotificationType.Info,
                        TimeSpan.FromSeconds(4)));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to save posting template");
                    Mediator.Publish(new NotificationMessage(
                        "Template save failed",
                        ex.Message,
                        NotificationType.Warning,
                        TimeSpan.FromSeconds(5)));
                }
            });
        });
    }

    private void DrawSaveTemplateConfirmPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_detail_save_template_confirm", ref _saveTemplateConfirmOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Save posting template");
        ImGuiHelpers.ScaledDummy(6f);

        var wrapAt = ImGui.GetCursorPosX() + (440f * ImGuiHelpers.GlobalScale);
        ImGui.PushTextWrapPos(wrapAt);
        using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
            ImGui.TextUnformatted("The image and banner files will be saved next to the JSON.");
        ImGui.TextUnformatted("When re-importing, those files must remain in the same folder as the JSON... otherwise they will be ignored.");
        ImGui.PopTextWrapPos();

        ImGuiHelpers.ScaledDummy(8f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileExport, "Continue"))
        {
            ImGui.CloseCurrentPopup();
            _saveTemplateConfirmOpen = false;
            PickSaveTemplate();
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _saveTemplateConfirmOpen = false;
        }
    }

    private bool IsAlreadyInSyncshell()
    {
        if (string.IsNullOrEmpty(_posting.GroupGID)) return false;
        return _pairUiService.GetSnapshot().Groups
            .Any(g => string.Equals(g.Group.GID, _posting.GroupGID, StringComparison.Ordinal));
    }

    private void DrawGuestActions()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var alreadyMember = IsAlreadyInSyncshell();
        var canShowJoin = !string.IsNullOrEmpty(_posting.GroupGID) || _posting.HasTempGroup;
        var showProfile = !_posting.HasTempGroup && !string.IsNullOrEmpty(_posting.GroupGID);
        var showAdminDelete = _apiController.IsModeratorOrAdmin;

        var joinText = _isJoining ? "Joining…" : alreadyMember ? "Joined" : "Join syncshell";
        var profileText = "Open syncshell profile";
        var adminDeleteText = _isDeleting ? "Deleting…" : "Admin Delete";

        var posterUid = _posting.UserUID ?? string.Empty;
        var showPosterUid = showAdminDelete && !string.IsNullOrEmpty(posterUid);

        using (ImRaii.PushStyle(ImGuiStyleVar.FramePadding, new Vector2(16f, 8f) * scale))
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(10f, 4f) * scale))
        {
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var profileSize = showProfile ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.IdBadge, profileText) : 0f;
            var joinSize = canShowJoin ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.SignInAlt, joinText) : 0f;
            var posterUidSize = showPosterUid ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.Copy, posterUid) : 0f;
            var adminDeleteSize = showAdminDelete ? _uiSharedService.GetIconTextButtonSize(FontAwesomeIcon.TrashAlt, adminDeleteText) : 0f;

            var total = 0f;
            if (showProfile) total += profileSize;
            if (canShowJoin) total += (total > 0 ? spacing : 0) + joinSize;
            if (showPosterUid) total += (total > 0 ? spacing : 0) + posterUidSize;
            if (showAdminDelete) total += (total > 0 ? spacing : 0) + adminDeleteSize;

            ImGui.SetCursorPosX(ImGui.GetWindowContentRegionMax().X - total - (32f * scale));

            if (showProfile)
            {
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.IdBadge, profileText))
                {
                    Mediator.Publish(new GroupProfileOpenStandaloneMessage(new GroupData(_posting.GroupGID!)));
                }
            }

            if (canShowJoin)
            {
                var pendingTemp = _posting.HasTempGroup && string.IsNullOrEmpty(_posting.GroupGID);
                if (showProfile) ImGui.SameLine();
                using (ImRaii.Disabled(_isJoining || alreadyMember || pendingTemp))
                {
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.SignInAlt, joinText))
                    {
                        _joinError = string.Empty;
                        _passwordInput = string.Empty;
                        ClearPendingJoin();
                        if (_posting.GroupHasPassword)
                        {
                            _passwordPromptOpen = true;
                            ImGui.OpenPopup("##posting_join_pw");
                        }
                        else
                        {
                            _ = ExecuteJoinAsync(string.Empty);
                        }
                    }
                }
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                {
                    if (pendingTemp)
                        UiSharedService.DrawLightlessTooltipText("Syncshell will be available 12 hours prior to the event.");
                    else if (alreadyMember)
                        UiSharedService.DrawLightlessTooltipText("You are already in this Syncshell");
                }
            }

            if (showPosterUid)
            {
                if (showProfile || canShowJoin) ImGui.SameLine();
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Copy, posterUid))
                    ImGui.SetClipboardText(posterUid);
                if (ImGui.IsItemHovered())
                    UiSharedService.DrawLightlessTooltipText($"Poster UID: {posterUid}\nClick to copy.");
            }

            if (showAdminDelete)
            {
                if (showProfile || canShowJoin || showPosterUid) ImGui.SameLine();
                using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.45f, 0.18f, 0.18f, 0.85f)))
                using (ImRaii.PushColor(ImGuiCol.ButtonHovered, new Vector4(0.58f, 0.22f, 0.22f, 0.95f)))
                using (ImRaii.Disabled(_isDeleting))
                {
                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.TrashAlt, adminDeleteText))
                    {
                        _confirmDeleteOpen = true;
                        ImGui.OpenPopup("##posting_delete_confirm");
                    }
                }
            }
        }
    }

    private void DrawDeleteConfirmPopup()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_delete_confirm", ref _confirmDeleteOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        ImGui.TextUnformatted("Are you sure you want to delete this posting?");
        ImGui.TextDisabled("This cannot be undone.");
        ImGuiHelpers.ScaledDummy(6f);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.TrashAlt, "Delete"))
        {
            ImGui.CloseCurrentPopup();
            _confirmDeleteOpen = false;
            _ = ExecuteDeleteAsync();
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _confirmDeleteOpen = false;
        }
    }

    private void DrawPasswordPrompt()
    {
        var center = ImGui.GetMainViewport().GetCenter();
        ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        using var popup = ImRaii.PopupModal("##posting_join_pw", ref _passwordPromptOpen,
            ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar);
        if (!popup) return;

        if (_pendingJoinInfo?.IntonerLayoutSummary is { } layout)
        {
            SyncshellJoinConfirmation.DrawIntonerLayoutSummary(
                _uiSharedService,
                layout,
                ref _subscribeToIntonerLayout,
                _dalamudUtilService.TerritoryData.Value);
        }
        else
        {
            ImGui.TextUnformatted(_posting.HasTempGroup
                ? "This posting uses a temporary syncshell."
                : "Enter the syncshell password to continue.");
            ImGui.SetNextItemWidth(280f * ImGuiHelpers.GlobalScale);
            ImGui.InputTextWithHint(
                "##posting_pw",
                "Leave empty if none",
                ref _passwordInput,
                64,
                ImGuiInputTextFlags.Password);
        }

        if (!string.IsNullOrEmpty(_joinError))
        {
            using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessYellow")))
                ImGui.TextWrapped(_joinError);
        }

        ImGuiHelpers.ScaledDummy(4f);

        using (ImRaii.Disabled(_isJoining))
        {
            var action = _pendingJoinInfo is null ? "Continue" : "Join";
            if (_uiSharedService.IconTextButton(
                    FontAwesomeIcon.SignInAlt,
                    _isJoining ? "Joining…" : action))
            {
                _ = ExecuteJoinAsync(_pendingJoinInfo is null ? _passwordInput : _pendingJoinPassword);
            }
        }
        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Times, "Cancel"))
        {
            ImGui.CloseCurrentPopup();
            _passwordPromptOpen = false;
            CancelPendingJoin();
        }
    }

    private async Task ExecuteDeleteAsync()
    {
        if (_isDeleting) return;

        if (!IsOwn && !_apiController.IsModeratorOrAdmin)
        {
            Mediator.Publish(new NotificationMessage(
                "Insufficient Permissions",
                "You don't have permission to delete this posting.",
                NotificationType.Warning,
                TimeSpan.FromSeconds(5)));
            return;
        }

        _isDeleting = true;
        var session = _apiController.ConnectionSession;
        Guid postingGuid = _posting.Guid;
        bool deleted = false;
        try
        {
            if (session is null) throw new InvalidOperationException("Not connected");
            await _apiController.CommunityBoardDeletePosting(session, postingGuid).ConfigureAwait(false);
            deleted = true;
            if (!ReferenceEquals(session, _apiController.ConnectionSession)) return;
            var world = _manager.LastWorld;
            if (world != null)
                await _manager.RefreshAsync(world.Value, force: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed deleting posting {guid}", postingGuid);
        }
        finally
        {
            QueueUiAction(() =>
            {
                _isDeleting = false;
                if (deleted && ReferenceEquals(session, _apiController.ConnectionSession))
                    IsOpen = false;
            });
        }
    }

    private async Task ExecuteJoinAsync(string password)
    {
        if (_isJoining) return;
        _isJoining = true;
        _joinError = string.Empty;
        int request = Interlocked.Increment(ref _joinRequest);
        var session = _apiController.ConnectionSession;
        string? groupId = _posting.GroupGID;
        Guid postingGuid = _posting.Guid;
        var info = _pendingJoinInfo;
        bool subscribeToLayout = _subscribeToIntonerLayout;
        GroupJoinInfoDto? confirmation = null;
        string? error = null;
        bool joined = false;

        try
        {
            if (string.IsNullOrEmpty(groupId))
            {
                error = "This posting does not have a syncshell attached.";
                return;
            }

            if (session is null) throw new InvalidOperationException("Not connected");
            var defaults = session.Connection.DefaultPreferredPermissions;
            var perms = GroupUserPreferredPermissions.NoneSet;
            perms.SetDisableSounds(defaults.DisableGroupSounds);
            perms.SetDisableAnimations(defaults.DisableGroupAnimations);
            perms.SetDisableVFX(defaults.DisableGroupVFX);

            if (info is null)
            {
                info = await _apiController.GroupJoin(session,
                    new GroupPasswordDto(new GroupData(groupId), password)).ConfigureAwait(false);

                if (info is not { Success: true })
                {
                    error = "Could not join. Check the password and try again.";
                    return;
                }

                if (info.IntonerLayoutSummary is not null)
                {
                    confirmation = info;
                    return;
                }
            }

            if (request != Volatile.Read(ref _joinRequest)) return;
            joined = await _apiController.GroupJoinFinalize(session,
                new GroupJoinDto(info.Group, password, perms)
                {
                    SubscribeToIntonerLayout = subscribeToLayout,
                }).ConfigureAwait(false);
            if (!joined)
            {
                error = "The syncshell changed before the join completed. Please try again.";
                return;
            }

            var label = string.IsNullOrEmpty(info.Group.AliasOrGID) ? "the syncshell" : info.Group.AliasOrGID;
            Mediator.Publish(new NotificationMessage(
                "Joined syncshell",
                $"You're now in {label}.",
                NotificationType.Info,
                TimeSpan.FromSeconds(5)));
        }
        catch (OperationCanceledException) when (session?.Lifetime.IsCancellationRequested == true)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed joining group from posting {guid}", postingGuid);
            error = "Something went wrong. Please try again.";
        }
        finally
        {
            QueueUiAction(() =>
            {
                if (request != _joinRequest) return;
                _isJoining = false;
                if (!ReferenceEquals(session, _apiController.ConnectionSession))
                {
                    ClearPendingJoin();
                    return;
                }
                _joinError = error ?? string.Empty;
                if (confirmation is not null)
                {
                    _pendingJoinInfo = confirmation;
                    _pendingJoinPassword = password;
                    _subscribeToIntonerLayout = false;
                    _shouldOpenJoinPrompt = true;
                }
                else if (joined)
                {
                    _passwordPromptOpen = false;
                    ClearPendingJoin();
                }
                else if (error is not null)
                    ClearPendingJoin();
            });
        }
    }

    private void CancelPendingJoin()
    {
        Interlocked.Increment(ref _joinRequest);
        _isJoining = false;
        ClearPendingJoin();
    }

    private void ClearPendingJoin()
    {
        _pendingJoinInfo = null;
        _pendingJoinPassword = string.Empty;
        _subscribeToIntonerLayout = false;
    }
}
