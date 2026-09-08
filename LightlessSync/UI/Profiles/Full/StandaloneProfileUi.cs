using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public class StandaloneProfileUi : WindowMediatorSubscriberBase
{
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly PairUiService _pairUiService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ApiController _apiController;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly UiSharedService _uiSharedService;
    private readonly ImageAssetService _imageAssets;
    private UserData? _userData;
    private readonly GroupData? _groupData;
    private readonly bool _isGroupProfile;
    private readonly bool _isLightfinderContext;
    private readonly string? _lightfinderCid;
    private IDalamudTextureWrap? _supporterTextureWrap;
    private IDalamudTextureWrap? _textureWrap;
    private IDalamudTextureWrap? _bannerTextureWrap;
    private IDalamudTextureWrap? _portraitTextureWrap;
    private IDalamudTextureWrap? _portraitFrameTextureWrap;
    private readonly Vector4 _tagBackgroundColor = new(0.18f, 0.18f, 0.18f, 0.95f);
    private readonly Vector4 _tagBorderColor = new(0.35f, 0.35f, 0.35f, 0.4f);
    private readonly List<SeStringUtils.SeStringSegment> _seResolvedSegments = new();
    private Vector4 _profileTextColor;
    private Vector4 _profileTextDisabledColor;
    private bool _profileTextColorsInitialized;
    private Vector4 _profileBaseTextColor;
    private bool _profileBaseTextColorInitialized;
    private Vector4 _profileTagTextColor;
    private bool _profileTagTextColorInitialized;
    private Vector4 _presenceTextColor;
    private Vector4 _presenceEmphasisTextColor;
    private bool _presenceTextColorsInitialized;
    private const float MaxHeightMultiplier = 2.5f;
    private const float DescriptionMaxVisibleLines = 12f;
    private const float TimeDayBadgeSize = 18f;
    private static readonly string[] TimeDayShortLabels = { "M", "T", "W", "T", "F", "S", "S" };
    private static readonly string[] TimeDayFullLabels = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };
    private const string UserDescriptionPlaceholder = "-- User has no description set --";
    private const string GroupDescriptionPlaceholder = "-- Syncshell has no description set --";
    private const string LightfinderDisplayName = "Lightfinder User";
    private readonly string _lightfinderDisplayName = LightfinderDisplayName;
    private float _lastComputedWindowHeight = -1f;

    public StandaloneProfileUi(
        ILogger<StandaloneProfileUi> logger,
        LightlessMediator mediator,
        UiSharedService uiBuilder,
        ServerConfigurationManager serverManager,
        DalamudUtilService dalamudUtilService,
        LightlessProfileManager lightlessProfileManager,
        PairUiService pairUiService,
        Pair? pair,
        UserData? userData,
        GroupData? groupData,
        bool isLightfinderContext,
        string? lightfinderCid,
        PerformanceCollectorService performanceCollector,
        ApiController apiController,
        ImageAssetService imageAssets)
        : base(logger, mediator, BuildWindowTitle(
            pair,
            userData,
            groupData,
            isLightfinderContext,
            lightfinderCid,
            isLightfinderContext ? ResolveLightfinderDisplayName(dalamudUtilService, lightfinderCid) : null),
            performanceCollector)
    {
        _uiSharedService = uiBuilder;
        _imageAssets = imageAssets;
        _serverManager = serverManager;
        _lightlessProfileManager = lightlessProfileManager;
        _dalamudUtilService = dalamudUtilService;
        Pair = pair;
        _pairUiService = pairUiService;
        _userData = userData;
        _groupData = groupData;
        _isGroupProfile = groupData is not null;
        _isLightfinderContext = isLightfinderContext;
        _lightfinderCid = lightfinderCid;
        if (_isLightfinderContext)
            _lightfinderDisplayName = ResolveLightfinderDisplayName(dalamudUtilService, lightfinderCid);

        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize;

        var baseSize = new Vector2(840f, 525f);
        Size = baseSize;
        SizeCondition = ImGuiCond.Always;
        WindowBuilder.For(this)
            .SetSizeConstraints(
                baseSize,
                new Vector2(baseSize.X, baseSize.Y * MaxHeightMultiplier))
            .Apply();

        IsOpen = true;
        _apiController = apiController;

        Mediator.Subscribe<UserDecorationUpdatedMessage>(this, message =>
            _ = _dalamudUtilService.RunOnFrameworkThread(() => UpdateProfileUserData(message.UserData)));
    }

    public Pair? Pair { get; }
    public bool IsGroupProfile => _isGroupProfile;
    public GroupData? ProfileGroupData => _groupData;
    public bool IsLightfinderContext => _isLightfinderContext;
    public string? LightfinderCid => _lightfinderCid;
    public UserData ProfileUserData => _userData ?? throw new InvalidOperationException("ProfileUserData is only available for user profiles.");

    internal void UpdateProfileUserData(UserData data)
    {
        if (!_isGroupProfile
            && !_isLightfinderContext
            && _userData is not null
            && string.Equals(_userData.UID, data.UID, StringComparison.Ordinal))
        {
            _userData = data;
            WindowName = BuildWindowTitle(
                Pair,
                data,
                groupData: null,
                isLightfinderContext: false,
                lightfinderCid: null,
                lightfinderDisplayName: null);
        }
    }

    public override void PreDraw()
    {
        base.PreDraw();

        float scale = ImGuiHelpers.GlobalScale;
        Vector2 viewportOrigin = ImGui.GetMainViewport().WorkPos;
        _ = CalculateProfileWindowLayout(scale, out Vector2 desiredSize);
        Size = desiredSize / scale;
        ImGui.SetNextWindowSize(desiredSize, ImGuiCond.Always);

        if (IsLinkedProfile())
        {
            Vector2 position = ProfileEditorLayoutCoordinator.PrepareWindowPosition(
                LinkedProfileWindow.Profile,
                viewportOrigin,
                scale,
                ImGui.GetFrameCount(),
                ImGui.IsMouseDown(ImGuiMouseButton.Left),
                ImGui.GetIO().MouseDelta);
            ImGui.SetNextWindowPos(position, ImGuiCond.Always);
            return;
        }

        ImGui.SetNextWindowPos(viewportOrigin + new Vector2(50f, 70f) * scale, ImGuiCond.FirstUseEver);
    }

    private static Vector4 ResolveThemeColor(string colorName, Vector4 fallback)
    {
        try
        {
            return UIColors.Get(colorName);
        }
        catch (ArgumentException)
        {
            // fallback when the color key is not registered
        }

        return fallback;
    }

    private static string BuildWindowTitle(
        Pair? pair,
        UserData? userData,
        GroupData? groupData,
        bool isLightfinderContext,
        string? lightfinderCid,
        string? lightfinderDisplayName)
    {
        if (groupData is not null)
        {
            var alias = groupData.AliasOrGID;
            return $"Syncshell Profile of {alias}###LightlessSyncStandaloneGroupProfileUI-{groupData.GID}";
        }

        if (userData is null)
            return "Lightless Profile###LightlessSyncStandaloneProfileUI";

        var name = isLightfinderContext ? lightfinderDisplayName ?? LightfinderDisplayName : userData.AliasOrUID;
        var suffix = isLightfinderContext ? " (Lightfinder)" : string.Empty;
        string contextId = isLightfinderContext
            ? $"Lightfinder-{lightfinderCid ?? userData.UID}"
            : pair is not null
                ? $"Pair-{pair.UniqueIdent}"
                : $"User-{userData.UID}";
        return $"Lightless Profile of {name}{suffix}###LightlessSyncStandaloneProfileUI-{contextId}";
    }

    private static string ResolveLightfinderDisplayName(DalamudUtilService dalamudUtilService, string? hashedCid)
    {
        if (string.IsNullOrEmpty(hashedCid))
            return LightfinderDisplayName;

        try
        {
            var (name, address) = dalamudUtilService.FindPlayerByNameHash(hashedCid);
            if (string.IsNullOrEmpty(name))
                return LightfinderDisplayName;

            var world = dalamudUtilService.GetWorldNameFromPlayerAddress(address);
            return string.IsNullOrEmpty(world) ? name : $"{name} ({world})";
        }
        catch
        {
            return LightfinderDisplayName;
        }
    }

    protected override void DrawInternal()
    {
        try
        {
            if (_isGroupProfile)
            {
                DrawGroupProfileWindow();
            }
            else if (_userData is not null)
            {
                DrawUserProfileWindow();
            }

            if (IsLinkedProfile())
                ProfileEditorLayoutCoordinator.CaptureWindowDrag();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during standalone profile draw");
            IsOpen = false;
        }
    }

    private void DrawUserProfileWindow()
    {
        if (_userData is null)
            return;

        var userData = _userData;
        float scale = ImGuiHelpers.GlobalScale;
        bool linked = IsLinkedProfile();
        ProfileWindowLayout layout = CalculateProfileWindowLayout(scale, out _);

        LightlessUserProfileData profile = _isLightfinderContext && _lightfinderCid is not null
            ? _lightlessProfileManager.GetLightfinderProfile(_lightfinderCid)
            : _lightlessProfileManager.GetLightlessUserProfile(userData);
        if (linked)
        {
            profile = ProfileEditorPreviewStore.Apply(userData.UID, profile);
            userData = ProfileEditorPreviewStore.ApplyUserData(userData.UID, userData);
        }
        IReadOnlyList<ProfileTagDefinition> profileTags = ProfileTagService.ResolveTags(profile.Tags);
        Vector4? customBackgroundColor = UIColors.HexToRgbaOrNull(profile.Colors?.BackgroundColorHex);
        Vector4? customAccentColor = UIColors.HexToRgbaOrNull(profile.Colors?.AccentColorHex);

        UpdateTextures(
            profile.AvatarImage,
            profile.BannerImage,
            _lightlessProfileManager.GetVanityIcon(userData),
            profile.PortraitImage,
            profile.PortraitFrameImage);
        bool portraitLayout = profile.Presentation.Layout == ProfileLayoutMode.Portrait && !profile.PortraitImage.IsEmpty;

        string? noteText = null;
        var isSelfProfile = !_isLightfinderContext
                            && !string.IsNullOrEmpty(_apiController.UID)
                            && string.Equals(_userData.UID, _apiController.UID, StringComparison.Ordinal);

        string statusLabel = _isLightfinderContext
            ? "Exploring"
            : isSelfProfile ? "Online" : "Offline";

        string? visiblePlayerName = null;
        bool directPair = false;
        bool youPaused = false;
        bool theyPaused = false;
        List<string> syncshellLines = [];

        if (!_isLightfinderContext)
            noteText = _serverManager.GetNoteForUid(_userData!.UID);

        if (!_isLightfinderContext && Pair != null)
        {
            var snapshot = _pairUiService.GetSnapshot();
            noteText = _serverManager.GetNoteForUid(Pair.UserData.UID);

            statusLabel = Pair.IsVisible ? "Visible" : (Pair.IsOnline ? "Online" : "Offline");
            visiblePlayerName = Pair.IsVisible ? Pair.PlayerName : null;

            directPair = Pair.IsDirectlyPaired;

            var pairInfo = Pair.UserPair;
            if (pairInfo != null)
            {
                if (directPair)
                {
                    youPaused = pairInfo.OwnPermissions.IsPaused();
                    theyPaused = pairInfo.OtherPermissions.IsPaused();
                }

                if (pairInfo.Groups.Count != 0)
                {
                    foreach (var gid in pairInfo.Groups)
                    {
                        var groupLabel = snapshot.GroupsByGid.TryGetValue(gid, out var groupInfo)
                            ? groupInfo.GroupAliasOrGID
                            : gid;

                        var groupNote = _serverManager.GetNoteForGid(gid);
                        syncshellLines.Add(string.IsNullOrEmpty(groupNote) ? groupLabel : $"{groupNote} ({groupLabel})");
                    }
                }
            }

            if (isSelfProfile)
                statusLabel = "Online";
        }

        var presenceTokens = new List<PresenceToken>
        {
            new(statusLabel, string.Equals(statusLabel, "Offline", StringComparison.OrdinalIgnoreCase))
        };

        if (!string.IsNullOrEmpty(visiblePlayerName))
            presenceTokens.Add(new PresenceToken(visiblePlayerName, false));

        if (directPair)
        {
            presenceTokens.Add(new PresenceToken("Direct Pair", true));
            if (youPaused)
                presenceTokens.Add(new PresenceToken("You paused syncing", true));
            if (theyPaused)
                presenceTokens.Add(new PresenceToken("They paused syncing", true));
        }

        if (profile.IsNSFW)
            presenceTokens.Add(new PresenceToken("NSFW", Emphasis: true));

        if (syncshellLines.Count > 0)
            presenceTokens.Add(new PresenceToken($"Sharing Syncshells ({syncshellLines.Count})", Emphasis: false, syncshellLines, "Shared Syncshells"));

        string defaultSubtitle = !_isLightfinderContext && Pair != null && !string.IsNullOrEmpty(Pair.UserData.Alias)
            ? Pair.UserData.Alias!
            : _isLightfinderContext ? "Lightfinder Session" : noteText ?? string.Empty;

        bool hasVanityAlias = !_isLightfinderContext && userData.HasVanity && !string.IsNullOrWhiteSpace(userData.Alias);
        Vector4? vanityTextColor = null;
        Vector4? vanityGlowColor = null;

        if (hasVanityAlias)
        {
            if (!string.IsNullOrWhiteSpace(userData.TextColorHex))
                vanityTextColor = UIColors.HexToRgba(userData.TextColorHex);

            if (!string.IsNullOrWhiteSpace(userData.TextGlowColorHex))
                vanityGlowColor = UIColors.HexToRgba(userData.TextGlowColorHex);
        }

        bool useVanityColors = vanityTextColor.HasValue || vanityGlowColor.HasValue;
        string primaryHeaderText = _isLightfinderContext
            ? _lightfinderDisplayName
            : hasVanityAlias ? userData.Alias! : userData.UID;

        List<ProfileHeaderLine> secondaryHeaderLines = [];
        if (!_isLightfinderContext && hasVanityAlias)
        {
            secondaryHeaderLines.Add(new ProfileHeaderLine(userData.UID, useVanityColors, false));

            if (!string.IsNullOrEmpty(defaultSubtitle)
                && !string.Equals(defaultSubtitle, userData.UID, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(defaultSubtitle, userData.Alias, StringComparison.OrdinalIgnoreCase))
            {
                secondaryHeaderLines.Add(new ProfileHeaderLine(defaultSubtitle, false, true));
            }
        }
        else if (!string.IsNullOrEmpty(defaultSubtitle)
                 && !string.Equals(defaultSubtitle, userData.UID, StringComparison.OrdinalIgnoreCase))
        {
            secondaryHeaderLines.Add(new ProfileHeaderLine(defaultSubtitle, false, true));
        }

        AddLocationHeaderLines(
            secondaryHeaderLines,
            profile.WorldInfo,
            _isLightfinderContext ? null : profile.HousingAddress,
            profile.TimeInfo,
            isGroup: false);

        var bannerTexture = _bannerTextureWrap ?? _textureWrap ?? _supporterTextureWrap;

        var context = new ProfileRenderContext(
            BackgroundColor: customBackgroundColor,
            AccentColor: customAccentColor,
            ProfileTexture: portraitLayout ? _portraitTextureWrap : _textureWrap,
            PortraitFrameTexture: portraitLayout ? _portraitFrameTextureWrap : null,
            SupporterTexture: _supporterTextureWrap,
            BannerTexture: bannerTexture,
            Tags: profileTags,
            PrimaryHeaderText: primaryHeaderText,
            SecondaryHeaderLines: secondaryHeaderLines,
            UseVanityColors: useVanityColors,
            VanityTextColor: vanityTextColor,
            VanityGlowColor: vanityGlowColor,
            Description: ResolveProfileDescription(profile.Description, profile.State),
            DescriptionPlaceholder: UserDescriptionPlaceholder,
            DescriptionChildId: "##StandaloneProfileDescription",
            PresenceTokens: presenceTokens,
            PresenceEmptyText: "-- No presence information --",
            NoteText: noteText,
            DescriptionStartSpacingFactor: 1.35f,
            DescriptionSeparatorSpacingFactor: 0.5f,
            DescriptionExtraOffsetFactor: 0f,
            DrawPortraitFrameOutline: false,
            DrawSupporterIcon: _supporterTextureWrap != null,
            PortraitLayout: portraitLayout,
            ProfileSide: profile.Presentation.ProfileSide);

        RenderProfileWindow(context, layout);
    }

    private ProfileWindowLayout CalculateProfileWindowLayout(float scale, out Vector2 desiredSize)
    {
        Vector2 baseSize = ProfileEditorLayoutCoordinator.GetProfileSize(scale);
        float baseWidth = baseSize.X;
        float minHeight = baseSize.Y;
        float maxAllowedHeight = minHeight * MaxHeightMultiplier;
        float targetHeight = _lastComputedWindowHeight > 0f
            ? Math.Clamp(_lastComputedWindowHeight, minHeight, maxAllowedHeight)
            : minHeight;
        desiredSize = new Vector2(baseWidth, targetHeight);

        return new ProfileWindowLayout(scale, baseWidth, minHeight, maxAllowedHeight);
    }

    private void UpdateTextures(
        ImageAsset profile,
        ImageAsset banner,
        ImageAsset supporter = default,
        ImageAsset portrait = default,
        ImageAsset portraitFrame = default)
    {
        _textureWrap = _imageAssets.GetTexture(profile);
        _supporterTextureWrap = _imageAssets.GetTexture(supporter);
        _bannerTextureWrap = _imageAssets.GetTexture(banner);
        _portraitTextureWrap = _imageAssets.GetTexture(portrait);
        _portraitFrameTextureWrap = _imageAssets.GetTexture(portraitFrame);
    }

    private void RenderProfileWindow(ProfileRenderContext context, ProfileWindowLayout layout)
    {
        var scale = layout.Scale;
        var drawList = ImGui.GetWindowDrawList();
        var style = ImGui.GetStyle();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var bannerTexture = context.BannerTexture;
        var bannerHeight = 260f * scale;
        var portraitSize = (context.PortraitLayout ? new Vector2(220f, 330f) : new Vector2(180f, 180f)) * scale;
        IDalamudTextureWrap? portraitFrameTexture = context.PortraitFrameTexture;
        bool hasPortraitFrame = context.PortraitLayout && portraitFrameTexture is not null;
        var portraitBorder = hasPortraitFrame ? 0f : 1.5f * scale;
        var portraitRounding = 1f * scale;
        var portraitFrameSize = portraitSize + new Vector2(portraitBorder * 2f);
        var portraitOverlap = context.PortraitLayout ? 166f * scale : portraitSize.Y * 0.35f;
        var portraitOffsetX = (context.PortraitLayout ? 28f : 35f) * scale;

        float windowBorder = MathF.Max(style.WindowBorderSize, 0f);
        Vector2 visualMin = windowPos + new Vector2(windowBorder);
        Vector2 visualMax = windowPos + windowSize - new Vector2(windowBorder);
        float contentTop = windowPos.Y + MathF.Max(0f, ImGui.GetWindowContentRegionMin().Y - style.WindowPadding.Y);
        Vector2 visualClipMin = new(windowPos.X, contentTop);
        Vector2 visualClipMax = windowPos + windowSize;

        drawList.PushClipRect(visualClipMin, visualClipMax, false);
        try
        {
            if (context.BackgroundColor.HasValue)
            {
                DrawProfileBackground(
                    drawList,
                    visualMin,
                    visualMax,
                    MathF.Max(0f, style.WindowRounding - windowBorder),
                    context.BackgroundColor.Value);
            }

            var bannerScrollOffset = new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());
            var bannerMin = new Vector2(visualMin.X - bannerScrollOffset.X, windowPos.Y - bannerScrollOffset.Y);
            var bannerMax = new Vector2(visualMax.X - bannerScrollOffset.X, bannerMin.Y + bannerHeight);
            DrawBannerArea(drawList, bannerMin, bannerMax, bannerTexture, context.BackgroundColor);

            if (context.DrawSupporterIcon && context.SupporterTexture != null)
            {
                const float iconBaseSize = 34f;
                var iconPadding = new Vector2(style.WindowPadding.X + 18f * scale, style.WindowPadding.Y + 18f * scale);
                var textureWidth = MathF.Max(1f, context.SupporterTexture.Width);
                var textureHeight = MathF.Max(1f, context.SupporterTexture.Height);
                var textureMaxEdge = MathF.Max(textureWidth, textureHeight);
                var iconScale = (iconBaseSize * scale) / textureMaxEdge;
                var iconSize = new Vector2(textureWidth * iconScale, textureHeight * iconScale);
                var iconMax = bannerMax - iconPadding;
                var iconMin = iconMax - iconSize;
                var backgroundPadding = 4f * scale;
                var iconBackgroundMin = iconMin - new Vector2(backgroundPadding);
                var iconBackgroundMax = iconMax + new Vector2(backgroundPadding);
                var profileBackground = context.BackgroundColor ?? style.Colors[(int)ImGuiCol.WindowBg];
                var iconBackgroundColor = ResolveBackgroundFill(profileBackground, style);
                var cornerRadius = MathF.Max(4f * scale, iconSize.Y * 0.25f);

                drawList.AddRectFilled(iconBackgroundMin, iconBackgroundMax, ImGui.GetColorU32(iconBackgroundColor), cornerRadius);
                drawList.AddImage(context.SupporterTexture.Handle, iconMin, iconMax);
            }
        }
        finally
        {
            drawList.PopClipRect();
        }

        var contentStartY = MathF.Max(style.WindowPadding.Y, bannerHeight - portraitOverlap);
        var topAreaStart = ImGui.GetCursorPos();

        var portraitBackgroundPadding = 12f * scale;
        var portraitAreaSize = portraitFrameSize + new Vector2(portraitBackgroundPadding * 2f);
        float contentGap = MathF.Max(
            style.ItemSpacing.X,
            style.ItemSpacing.X * 2f + 18f * scale - style.WindowPadding.X);
        FullProfileSideLayout sideLayout = FullProfileSideLayout.Calculate(
            context.ProfileSide,
            windowSize.X,
            style.WindowPadding.X,
            portraitOffsetX,
            portraitFrameSize.X,
            portraitBackgroundPadding,
            contentGap);
        bool alignRight = sideLayout.Side == ProfileSide.Right;
        var portraitAreaPos = new Vector2(sideLayout.MediaAreaX, contentStartY - portraitBackgroundPadding - 24f * scale);

        ImGui.SetCursorPos(portraitAreaPos);
        var portraitAreaScreenPos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(portraitAreaSize);
        var contentStart = ImGui.GetCursorPos();

        var portraitAreaMin = portraitAreaScreenPos;
        var portraitAreaMax = portraitAreaMin + portraitAreaSize;
        var portraitFrameMin = portraitAreaMin + new Vector2(portraitBackgroundPadding);
        var portraitFrameMax = portraitFrameMin + portraitFrameSize;

        var portraitAreaColor = style.Colors[(int)ImGuiCol.WindowBg];
        if (context.BackgroundColor.HasValue)
        {
            portraitAreaColor = ResolveBackgroundFill(context.BackgroundColor.Value, style);
        }
        else
        {
            portraitAreaColor.W = MathF.Min(1f, portraitAreaColor.W + 0.2f);
        }
        drawList.AddRectFilled(portraitAreaMin, portraitAreaMax, ImGui.GetColorU32(portraitAreaColor), portraitRounding + portraitBorder + portraitBackgroundPadding);

        var separatorFallback = style.Colors[(int)ImGuiCol.Border];
        var portraitFrameBorder = separatorFallback;
        if (context.BackgroundColor.HasValue)
            portraitFrameBorder = ResolveBackgroundFill(context.BackgroundColor.Value, style);
        var accentPalette = BuildAccentPalette(context.AccentColor, style, _tagBackgroundColor, _tagBorderColor, separatorFallback);
        int pushedStyles = 0;
        var baseTextColor = style.Colors[(int)ImGuiCol.Text];
        var baseDisabledColor = style.Colors[(int)ImGuiCol.TextDisabled];
        _profileBaseTextColor = baseTextColor;
        _profileBaseTextColorInitialized = true;
        if (context.BackgroundColor.HasValue)
        {
            if (!_profileTextColorsInitialized)
            {
                _profileTextColor = baseTextColor;
                _profileTextDisabledColor = baseDisabledColor;
                _profileTextColorsInitialized = true;
            }

            var background = context.BackgroundColor.Value;
            if (background.W < 1f)
            {
                var baseBg = style.Colors[(int)ImGuiCol.WindowBg];
                background = Vector4.Lerp(baseBg, background, background.W);
                background.W = 1f;
            }

            var textColor = Luminance.ForegroundContrast(background, baseTextColor, ref _profileTextColor);
            var disabledColor = Luminance.ForegroundContrast(background, baseDisabledColor, ref _profileTextDisabledColor);
            ImGui.PushStyleColor(ImGuiCol.Text, textColor);
            ImGui.PushStyleColor(ImGuiCol.TextDisabled, disabledColor);
            pushedStyles = 2;
        }
        else
        {
            _profileTextColorsInitialized = false;
        }

        if (context.ProfileTexture != null)
        {
            Vector2 portraitImageSize = portraitFrameMax - portraitFrameMin - new Vector2(portraitBorder * 2f);
            (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                context.ProfileTexture.Width,
                context.ProfileTexture.Height,
                portraitImageSize.X,
                portraitImageSize.Y);
            drawList.AddImageRounded(
                context.ProfileTexture.Handle,
                portraitFrameMin + new Vector2(portraitBorder, portraitBorder),
                portraitFrameMax - new Vector2(portraitBorder, portraitBorder),
                uvMin,
                uvMax,
                0xFFFFFFFF,
                portraitRounding);
        }
        else
        {
            drawList.AddRect(
                portraitFrameMin + new Vector2(portraitBorder, portraitBorder),
                portraitFrameMax - new Vector2(portraitBorder, portraitBorder),
                ImGui.GetColorU32(portraitFrameBorder),
                portraitRounding);
        }

        if (!hasPortraitFrame && (context.DrawPortraitFrameOutline || context.BackgroundColor.HasValue))
            drawList.AddRect(portraitFrameMin, portraitFrameMax, ImGui.GetColorU32(portraitFrameBorder), portraitRounding);

        if (context.PortraitLayout && portraitFrameTexture is not null)
        {
            Vector2 portraitImageSize = portraitFrameMax - portraitFrameMin - new Vector2(portraitBorder * 2f);
            (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                portraitFrameTexture.Width,
                portraitFrameTexture.Height,
                portraitImageSize.X,
                portraitImageSize.Y);
            drawList.AddImageRounded(
                portraitFrameTexture.Handle,
                portraitFrameMin + new Vector2(portraitBorder, portraitBorder),
                portraitFrameMax - new Vector2(portraitBorder, portraitBorder),
                uvMin,
                uvMax,
                uint.MaxValue,
                portraitRounding);
        }

        var portraitAreaLocalMax = portraitAreaMax - windowPos;
        var portraitFrameLocalMin = portraitFrameMin - windowPos;
        var portraitFrameLocalMax = portraitFrameMax - windowPos;
        var portraitBlockBottom = windowPos.Y + portraitAreaLocalMax.Y;

        ImGui.SetCursorPos(contentStart);

        var infoStartY = MathF.Max(contentStartY, bannerHeight + style.WindowPadding.Y);
        float headerGap = style.ItemSpacing.X + 25f * scale;
        float contentWidth = sideLayout.ContentMaxX - sideLayout.ContentMinX;
        float minimumTagsWidth = context.Tags.Count > 0 ? MathF.Min(180f * scale, contentWidth * 0.45f) : 1f;
        float maximumIdentityWidth = MathF.Max(1f, contentWidth - minimumTagsWidth - headerGap);
        float identityWidth = MathF.Min(MeasureProfileHeaderWidth(context, scale, style), maximumIdentityWidth);
        FullProfileHeaderLayout headerLayout = sideLayout.CreateHeaderLayout(
            identityWidth,
            headerGap);
        (Vector2 aliasGroupRectMin, Vector2 aliasGroupRectMax) = RenderProfileHeader(
            context,
            headerLayout,
            infoStartY,
            scale,
            style,
            alignRight);
        var aliasGroupLocalMin = aliasGroupRectMin - windowPos;
        var aliasGroupLocalMax = aliasGroupRectMax - windowPos;

        var tagsStartLocal = new Vector2(headerLayout.TagsMinX, aliasGroupLocalMin.Y + style.FramePadding.Y + 2f * scale);
        ImGui.SetCursorPos(tagsStartLocal);
        RenderProfileTags(
            context.Tags,
            scale,
            accentPalette.TagBackground,
            accentPalette.TagBorder,
            MathF.Max(1f, headerLayout.TagsMaxX - headerLayout.TagsMinX),
            alignRight);
        var tagsEndLocal = ImGui.GetCursorPos();
        var tagsBlockBottom = windowPos.Y + tagsEndLocal.Y;
        var aliasBlockBottom = windowPos.Y + aliasGroupLocalMax.Y;
        var aliasAndTagsBottomLocal = MathF.Max(aliasGroupLocalMax.Y, tagsEndLocal.Y);
        var aliasAndTagsBlockBottom = MathF.Max(aliasBlockBottom, tagsBlockBottom);

        var descriptionStartSpacing = style.ItemSpacing.Y * context.DescriptionStartSpacingFactor;
        var descriptionExtraOffset = style.ItemSpacing.Y * context.DescriptionExtraOffsetFactor;
        var descriptionSeparatorSpacing = style.ItemSpacing.Y * context.DescriptionSeparatorSpacingFactor;
        var descriptionStartLocal = new Vector2(sideLayout.ContentMinX, aliasAndTagsBottomLocal + descriptionStartSpacing + descriptionExtraOffset);
        var horizontalInset = style.ItemSpacing.X * 0.5f;
        var descriptionSeparatorThickness = MathF.Max(1f, scale);
        var descriptionSeparatorStart = windowPos + new Vector2(sideLayout.ContentMinX - horizontalInset, descriptionStartLocal.Y);
        var descriptionSeparatorEnd = new Vector2(windowPos.X + sideLayout.ContentMaxX + horizontalInset, descriptionSeparatorStart.Y);
        drawList.AddLine(descriptionSeparatorStart, descriptionSeparatorEnd, ImGui.GetColorU32(accentPalette.Separator), descriptionSeparatorThickness);

        var descriptionContentStartLocal = descriptionStartLocal + new Vector2(0f, descriptionSeparatorThickness + descriptionSeparatorSpacing + style.FramePadding.Y * 0.75f);
        ImGui.SetCursorPos(descriptionContentStartLocal);
        if (alignRight)
            ImGui.SetCursorPosX(sideLayout.ContentMaxX - ImGui.CalcTextSize("Description").X);
        ImGui.TextDisabled("Description");
        ImGui.SetCursorPosX(sideLayout.ContentMinX);
        var descriptionRegionWidth = sideLayout.ContentMaxX - sideLayout.ContentMinX;
        if (descriptionRegionWidth <= 0f)
            descriptionRegionWidth = 1f;
        var measurementWrapWidth = MathF.Max(1f, descriptionRegionWidth - style.WindowPadding.X * 2f);
        var hasDescription = !string.IsNullOrWhiteSpace(context.Description);
        float descriptionContentHeight;
        float lineHeightWithSpacing;
        using (_uiSharedService.GameFont.Push())
        {
            lineHeightWithSpacing = ImGui.GetTextLineHeightWithSpacing();
            descriptionContentHeight = hasDescription
                ? SeStringUtils.MeasureSeStringMarkup(context.Description, measurementWrapWidth).Y
                : ImGui.CalcTextSize(context.DescriptionPlaceholder, wrapWidth: measurementWrapWidth).Y;
            if (descriptionContentHeight <= 0f)
                descriptionContentHeight = lineHeightWithSpacing;
        }

        var maxDescriptionHeight = lineHeightWithSpacing * DescriptionMaxVisibleLines;
        var descriptionNeedsScroll = descriptionContentHeight > maxDescriptionHeight;
        var descriptionChildHeight = Math.Clamp(descriptionContentHeight, lineHeightWithSpacing, maxDescriptionHeight)
            + style.WindowPadding.Y * 2f;

        RenderDescriptionChild(
            context.DescriptionChildId,
            new Vector2(descriptionRegionWidth, descriptionChildHeight),
            hasDescription ? context.Description : null,
            context.DescriptionPlaceholder,
            descriptionNeedsScroll,
            alignRight);

        var descriptionEndLocal = ImGui.GetCursorPos();
        var descriptionBlockBottom = windowPos.Y + descriptionEndLocal.Y;
        aliasAndTagsBlockBottom = MathF.Max(aliasAndTagsBlockBottom, descriptionBlockBottom);

        var presenceLabelSpacing = style.ItemSpacing.Y * 0.35f;
        var presenceAnchorY = portraitFrameLocalMax.Y;
        var presenceStartLocal = new Vector2(
            portraitFrameLocalMin.X,
            presenceAnchorY + presenceLabelSpacing);
        ImGui.SetCursorPos(presenceStartLocal);
        if (alignRight)
            ImGui.SetCursorPosX(portraitFrameLocalMax.X - ImGui.CalcTextSize("Presence").X);
        ImGui.TextDisabled("Presence");
        ImGui.SetCursorPosX(portraitFrameLocalMin.X);
        if (context.PresenceTokens.Count > 0)
        {
            var presenceColumnWidth = MathF.Max(1f, portraitFrameLocalMax.X - portraitFrameLocalMin.X);
            RenderPresenceTokens(context.PresenceTokens, scale, accentPalette, presenceColumnWidth, alignRight);
        }
        else
        {
            ImGui.SetCursorPosX(alignRight
                ? portraitFrameLocalMax.X - ImGui.CalcTextSize(context.PresenceEmptyText).X
                : portraitFrameLocalMin.X);
            ImGui.TextDisabled(context.PresenceEmptyText);
            ImGui.SetCursorPosX(portraitFrameLocalMin.X);
            ImGui.Dummy(new Vector2(0f, style.ItemSpacing.Y * 0.25f));
        }

        var presenceContentEnd = ImGui.GetCursorPos();
        var separatorSpacing = style.ItemSpacing.Y * 0.2f;
        var separatorThickness = MathF.Max(1f, scale);
        var separatorStartLocal = new Vector2(portraitFrameLocalMin.X, presenceContentEnd.Y + separatorSpacing);
        var separatorStart = windowPos + separatorStartLocal;
        var separatorEnd = new Vector2(portraitFrameMax.X, separatorStart.Y);
        drawList.AddLine(separatorStart, separatorEnd, ImGui.GetColorU32(accentPalette.Separator), separatorThickness);
        var afterSeparatorLocal = separatorStartLocal + new Vector2(0f, separatorThickness + separatorSpacing * 0.75f);

        var columnStartLocalY = afterSeparatorLocal.Y;
        var mediaColumnX = portraitFrameLocalMin.X;
        var mediaWrapPos = portraitFrameLocalMax.X;

        ImGui.SetCursorPos(new Vector2(mediaColumnX, columnStartLocalY));
        float mediaColumnEndY = columnStartLocalY;

        if (!string.IsNullOrEmpty(context.NoteText))
        {
            if (alignRight)
                ImGui.SetCursorPosX(portraitFrameLocalMax.X - ImGui.CalcTextSize("Notes").X);
            ImGui.TextDisabled("Notes");
            ImGui.SetCursorPosX(mediaColumnX);
            ImGui.PushTextWrapPos(mediaWrapPos);
            if (alignRight)
                AlignPlainTextRight(context.NoteText, portraitFrameLocalMax.X - portraitFrameLocalMin.X);
            ImGui.TextUnformatted(context.NoteText);
            ImGui.PopTextWrapPos();
            ImGui.SetCursorPos(new Vector2(mediaColumnX, ImGui.GetCursorPosY() + style.ItemSpacing.Y * 0.5f));
            mediaColumnEndY = ImGui.GetCursorPosY();
        }

        mediaColumnEndY = MathF.Max(mediaColumnEndY, ImGui.GetCursorPosY());

        var columnsBottomLocal = mediaColumnEndY;
        var columnsBottom = windowPos.Y + columnsBottomLocal;
        var topAreaBase = windowPos.Y + topAreaStart.Y;
        var contentBlockBottom = MathF.Max(columnsBottom, aliasAndTagsBlockBottom);
        var profileBlockBottom = MathF.Max(portraitBlockBottom, contentBlockBottom);
        var topAreaHeight = profileBlockBottom - topAreaBase;
        if (topAreaHeight < 0f)
            topAreaHeight = 0f;

        ImGui.SetCursorPos(new Vector2(mediaColumnX, topAreaStart.Y + topAreaHeight + style.ItemSpacing.Y));

        var finalCursorY = ImGui.GetCursorPosY();
        var paddingY = style.WindowPadding.Y;
        var computedHeight = finalCursorY + paddingY;
        var adjustedHeight = Math.Clamp(computedHeight, layout.MinHeight, layout.MaxHeight);
        _lastComputedWindowHeight = adjustedHeight;

        var finalSize = new Vector2(layout.BaseWidth, adjustedHeight);
        Size = finalSize;
        ImGui.SetWindowSize(finalSize, ImGuiCond.Always);

        if (pushedStyles > 0)
            ImGui.PopStyleColor(pushedStyles);
    }

    private bool DrawInlineIcon(uint iconId, float scale, string? tooltip)
    {
        var lineHeight = ImGui.GetTextLineHeight();
        var cursor = ImGui.GetCursorScreenPos();
        if (!_uiSharedService.DrawGameIconAt(iconId, ImGui.GetWindowDrawList(), cursor, scale, out Vector2 iconSize))
            return false;

        ImGui.InvisibleButton($"##inlineIcon_{iconId}", new Vector2(iconSize.X, lineHeight));
        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered())
        {
            DrawWhiteTooltip(tooltip);
        }
        return true;
    }

    private float MeasureProfileHeaderWidth(ProfileRenderContext context, float scale, ImGuiStylePtr style)
    {
        float width;
        using (_uiSharedService.UidFont.Push())
            width = ImGui.CalcTextSize(context.PrimaryHeaderText).X;

        foreach (ProfileHeaderLine line in context.SecondaryHeaderLines)
            width = MathF.Max(width, MeasureProfileHeaderLineWidth(line, scale, style));

        return MathF.Max(1f, width);
    }

    private static float MeasureProfileHeaderLineWidth(ProfileHeaderLine line, float scale, ImGuiStylePtr style)
    {
        float textWidth = string.IsNullOrWhiteSpace(line.Text) ? 0f : ImGui.CalcTextSize(line.Text).X;
        float inlineSpacing = style.ItemSpacing.X * 0.5f;
        if (line.DayAvailabilityMask.HasValue)
        {
            float badgesWidth = TimeDayShortLabels.Length * TimeDayBadgeSize * scale
                + (TimeDayShortLabels.Length - 1) * style.ItemSpacing.X * 0.6f;
            return textWidth > 0f ? textWidth + inlineSpacing + badgesWidth : badgesWidth;
        }

        if (line.MacroIconId.HasValue || line.IconId.HasValue)
            return ImGui.GetTextLineHeight() + inlineSpacing + textWidth;

        return textWidth;
    }

    private (Vector2 Min, Vector2 Max) RenderProfileHeader(
        ProfileRenderContext context,
        FullProfileHeaderLayout layout,
        float startY,
        float scale,
        ImGuiStylePtr style,
        bool alignRight)
    {
        float LineX(float width)
            => alignRight ? MathF.Max(layout.IdentityMinX, layout.IdentityMaxX - width) : layout.IdentityMinX;

        ImGui.SetCursorPos(new Vector2(layout.IdentityMinX, startY));
        ImGui.BeginGroup();
        using (_uiSharedService.UidFont.Push())
        {
            ImGui.SetCursorPosX(LineX(ImGui.CalcTextSize(context.PrimaryHeaderText).X));
            if (context.UseVanityColors)
            {
                var seString = SeStringUtils.BuildFormattedPlayerName(context.PrimaryHeaderText, context.VanityTextColor, context.VanityGlowColor);
                SeStringUtils.RenderSeStringWithHitbox(seString, ImGui.GetCursorScreenPos(), ImGui.GetFont());
            }
            else
            {
                ImGui.TextUnformatted(context.PrimaryHeaderText);
            }
        }

        foreach (ProfileHeaderLine line in context.SecondaryHeaderLines)
        {
            ImGui.SetCursorPosX(LineX(MeasureProfileHeaderLineWidth(line, scale, style)));
            if (line.DayAvailabilityMask.HasValue)
            {
                RenderDayAvailabilityLine(line, scale, style, context.AccentColor);
                continue;
            }
            if (line.MacroIconId.HasValue)
            {
                RenderMacroIconLine(line, context, style);
                continue;
            }
            if (line.IconId.HasValue && DrawInlineIcon(line.IconId.Value, scale, line.IconTooltip))
                ImGui.SameLine(0f, style.ItemSpacing.X * 0.5f);

            if (line.UseVanityColor && context.UseVanityColors)
            {
                var seString = SeStringUtils.BuildFormattedPlayerName(line.Text, context.VanityTextColor, context.VanityGlowColor);
                SeStringUtils.RenderSeStringWithHitbox(seString, ImGui.GetCursorScreenPos(), ImGui.GetFont());
            }
            else if (line.Disabled)
            {
                ImGui.TextDisabled(line.Text);
            }
            else
            {
                ImGui.TextUnformatted(line.Text);
            }
        }
        ImGui.EndGroup();

        return (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
    }

    private void AddLocationHeaderLines(
        List<ProfileHeaderLine> lines,
        ProfileWorldInfo? worldInfo,
        ProfileHousingAddress? housingAddress,
        ProfileTimeInfo? timeInfo,
        bool isGroup)
    {
        if (worldInfo is { } world)
        {
            string worldLine = _uiSharedService.FormatProfileWorld(world);
            if (!string.IsNullOrWhiteSpace(worldLine))
                lines.Add(new ProfileHeaderLine(worldLine, false, true, null, ProfileLocationText.WorldIconId));
        }

        if (housingAddress is { } housing)
        {
            string housingLine = ProfileLocationText.FormatHousing(housing);
            if (!string.IsNullOrWhiteSpace(housingLine))
            {
                lines.Add(new ProfileHeaderLine(
                    housingLine,
                    false,
                    true,
                    housing.IconId,
                    IconTooltip: ProfileLocationText.FormatHousingTooltip(housing)));
            }
        }

        if (timeInfo is not { } time)
            return;

        string timeLine = ProfileLocationText.FormatTime(time);
        if (!string.IsNullOrWhiteSpace(timeLine))
        {
            lines.Add(new ProfileHeaderLine(
                timeLine,
                false,
                true,
                null,
                ProfileLocationText.TimeIconId,
                IconTooltip: ProfileLocationText.FormatTimeTooltip(time, isGroup)));
        }

        if (time.HasDayAvailability)
        {
            lines.Add(new ProfileHeaderLine(
                string.Empty,
                false,
                true,
                DayAvailabilityMask: ProfileTimeInfo.NormalizeDaysMask(time.AvailableDaysMask)));
        }
    }

    private void RenderMacroIconLine(ProfileHeaderLine line, ProfileRenderContext context, ImGuiStylePtr style)
    {
        if (!line.MacroIconId.HasValue)
            return;

        var iconMacro = $"<icon({line.MacroIconId.Value})>";
        var lineHeight = ImGui.GetTextLineHeight();
        var startLocal = ImGui.GetCursorPos();
        var startScreen = ImGui.GetCursorScreenPos();
        var spacing = style.ItemSpacing.X * 0.5f;
        Vector2 iconSize = SeStringUtils.DrawMacroAt(
            iconMacro,
            ImGui.GetWindowDrawList(),
            startScreen,
            uint.MaxValue,
            lineHeight);

        if (!string.IsNullOrWhiteSpace(line.IconTooltip))
        {
            ImGui.SetCursorScreenPos(startScreen);
            ImGui.PushID(line.MacroIconId.Value);
            ImGui.PushID(line.Text);
            ImGui.InvisibleButton("##macroIconHitbox", new Vector2(iconSize.X, lineHeight));
            if (ImGui.IsItemHovered())
            {
                DrawWhiteTooltip(line.IconTooltip);
            }
            ImGui.PopID();
            ImGui.PopID();
        }

        var textPosLocal = startLocal + new Vector2(iconSize.X + spacing, 0f);
        ImGui.SetCursorPos(textPosLocal);
        if (line.UseVanityColor && context.UseVanityColors)
        {
            var seString = SeStringUtils.BuildFormattedPlayerName(line.Text, context.VanityTextColor, context.VanityGlowColor);
            SeStringUtils.RenderSeStringWithHitbox(seString, ImGui.GetCursorScreenPos(), ImGui.GetFont());
        }
        else
        {
            if (line.Disabled)
                ImGui.TextDisabled(line.Text);
            else
                ImGui.TextUnformatted(line.Text);
        }

        ImGui.SetCursorPosX(startLocal.X);
    }

    private void RenderDayAvailabilityLine(ProfileHeaderLine line, float scale, ImGuiStylePtr style, Vector4? accentColor)
    {
        if (!line.DayAvailabilityMask.HasValue)
            return;

        var startLocal = ImGui.GetCursorPos();

        if (!string.IsNullOrWhiteSpace(line.Text))
        {
            if (line.Disabled)
                ImGui.TextDisabled(line.Text);
            else
                ImGui.TextUnformatted(line.Text);
            ImGui.SameLine(0f, style.ItemSpacing.X * 0.5f);
        }

        DrawDayAvailabilitySquares(line.DayAvailabilityMask.Value, scale, style, accentColor);
        ImGui.SetCursorPosX(startLocal.X);
    }

    private void DrawDayAvailabilitySquares(byte dayMask, float scale, ImGuiStylePtr style, Vector4? accentColor)
    {
        var drawList = ImGui.GetWindowDrawList();
        var boxSize = new Vector2(TimeDayBadgeSize * scale, TimeDayBadgeSize * scale);
        var borderColor = ImGui.GetColorU32(ImGuiCol.Border);
        var activeFill = accentColor ?? UIColors.Get("LightlessPurple");
        activeFill.W = MathF.Max(activeFill.W, accentColor.HasValue ? 0.85f : 0.75f);
        var activeColor = ImGui.GetColorU32(activeFill);
        var inactiveFill = UIColors.Get("LightlessGrey");
        inactiveFill.W = 0.25f;
        var inactiveColor = ImGui.GetColorU32(inactiveFill);
        var baseTextColor = style.Colors[(int)ImGuiCol.Text];
        var baseTextDisabledColor = style.Colors[(int)ImGuiCol.TextDisabled];
        var windowBg = style.Colors[(int)ImGuiCol.WindowBg];
        var rounding = style.FrameRounding;

        for (int i = 0; i < TimeDayShortLabels.Length; i++)
        {
            if (i > 0)
                ImGui.SameLine(0f, style.ItemSpacing.X * 0.6f);

            ImGui.InvisibleButton($"##dayAvail{i}", boxSize);
            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();

            var selected = (dayMask & (1 << i)) != 0;
            var fill = selected ? activeFill : inactiveFill;
            drawList.AddRectFilled(rectMin, rectMax, selected ? activeColor : inactiveColor, rounding);
            drawList.AddRect(rectMin, rectMax, borderColor, rounding);

            var label = TimeDayShortLabels[i];
            var textSize = ImGui.CalcTextSize(label);
            var textPos = new Vector2(
                rectMin.X + (boxSize.X - textSize.X) * 0.5f,
                rectMin.Y + (boxSize.Y - textSize.Y) * 0.5f);
            if (fill.W < 1f)
            {
                fill = Vector4.Lerp(windowBg, fill, fill.W);
                fill.W = 1f;
            }

            var baseText = selected ? baseTextColor : baseTextDisabledColor;
            var textColor = ResolveContrastText(fill, baseText);
            drawList.AddText(textPos, ImGui.GetColorU32(textColor), label);

            if (ImGui.IsItemHovered())
            {
                var stateLabel = selected ? "Available" : "Unavailable";
                DrawWhiteTooltip($"{TimeDayFullLabels[i]} \u00B7 {stateLabel}");
            }
        }
    }

    private void RenderDescriptionChild(
        string childId,
        Vector2 childSize,
        string? description,
        string placeholderText,
        bool allowScroll,
        bool alignRight)
    {
        var childFlags = ImGuiWindowFlags.NoBackground;
        if (!allowScroll)
            childFlags |= ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildBorderSize, 0f))
        using (var child = ImRaii.Child(childId, childSize, false, childFlags))
        {
            if (child)
            {
                using (_uiSharedService.GameFont.Push())
                {
                    using (ImRaiiScope.TextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X))
                    {
                        if (string.IsNullOrWhiteSpace(description))
                        {
                            if (alignRight)
                                AlignPlainTextRight(placeholderText, ImGui.GetContentRegionAvail().X);
                            ImGui.TextUnformatted(placeholderText);
                        }
                        else
                            SeStringUtils.RenderSeStringMarkupAtCursor(description, alignRight);
                    }
                }
            }
        }
    }

    private static void AlignPlainTextRight(string text, float availableWidth)
    {
        if (text.Contains('\n'))
            return;

        float textWidth = ImGui.CalcTextSize(text).X;
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, availableWidth - textWidth));
    }

    private void RenderProfileTags(
        IReadOnlyList<ProfileTagDefinition> tags,
        float scale,
        Vector4 tagBackgroundColor,
        Vector4 tagBorderColor,
        float? availableWidth = null,
        bool alignRight = false)
    {
        if (tags.Count == 0)
        {
            if (alignRight && availableWidth.HasValue)
                AlignPlainTextRight("-- No tags set --", availableWidth.Value);
            ImGui.TextDisabled("-- No tags set --");
            return;
        }

        var style = ImGui.GetStyle();
        var baseTextColor = _profileBaseTextColorInitialized
            ? _profileBaseTextColor
            : style.Colors[(int)ImGuiCol.Text];

        if (!_profileTagTextColorInitialized)
        {
            _profileTagTextColor = baseTextColor;
            _profileTagTextColorInitialized = true;
        }

        var tagTextColor = ResolveAccentTextColor(tagBackgroundColor, baseTextColor, ref _profileTagTextColor);
        var startScreen = ImGui.GetCursorScreenPos();
        var context = new ProfileTagRenderContext(
            scale,
            ImGui.GetWindowDrawList(),
            style,
            tagBackgroundColor,
            tagBorderColor,
            tagTextColor,
            _seResolvedSegments,
            _uiSharedService.GetIconOrNull,
            _logger);
        ImGui.Dummy(ProfileTagRenderer.RenderWrapped(
            tags,
            startScreen,
            availableWidth ?? ImGui.GetContentRegionAvail().X,
            context,
            alignRight: alignRight));
    }

    private void DrawGroupProfileWindow()
    {
        if (_groupData is null)
            return;

        float scale = ImGuiHelpers.GlobalScale;
        bool linked = IsLinkedProfile();
        ProfileWindowLayout layout = CalculateProfileWindowLayout(scale, out _);

        var profile = _lightlessProfileManager.GetLightlessGroupProfile(_groupData, allowNsfw: linked);
        if (linked)
            profile = ProfileEditorPreviewStore.Apply(_groupData.GID, profile);
        IReadOnlyList<ProfileTagDefinition> profileTags = ProfileTagService.ResolveTags(profile.Tags);
        Vector4? customBackgroundColor = UIColors.HexToRgbaOrNull(profile.Colors?.BackgroundColorHex);
        Vector4? customAccentColor = UIColors.HexToRgbaOrNull(profile.Colors?.AccentColorHex);

        UpdateTextures(profile.AvatarImage, profile.BannerImage);

        var noteText = _serverManager.GetNoteForGid(_groupData.GID);

        string availability = profile.IsModerationDisabled
            ? "Disabled by Moderation"
            : profile.IsHidden
                ? "Hidden"
                : "Active";
        var presenceTokens = new List<PresenceToken>
        {
            new(availability, profile.IsModerationDisabled || profile.IsHidden)
        };

        if (profile.IsNSFW)
            presenceTokens.Add(new PresenceToken("NSFW", Emphasis: true));

        var snapshot = _pairUiService.GetSnapshot();
        GroupFullInfoDto? groupInfo = null;
        if (snapshot.GroupsByGid.TryGetValue(_groupData.GID, out var refreshedGroupInfo))
            groupInfo = refreshedGroupInfo;

        int? memberCount = groupInfo?.GroupUserCount ?? profile.MemberCount;
        if (memberCount.HasValue)
        {
            string memberLabel = memberCount == 1 ? "1 Member" : $"{memberCount} Members";
            presenceTokens.Add(new PresenceToken(memberLabel, false));
        }

        if (groupInfo?.GroupPermissions.IsDisableInvites() ?? false)
        {
            presenceTokens.Add(new PresenceToken(
                "Invites Locked",
                true,
                new[]
                {
                    "New members cannot join while this lock is active."
                },
                "Syncshell Status"));
        }

        List<ProfileHeaderLine> secondaryHeaderLines =
        [
            new ProfileHeaderLine(_groupData.GID, false, true)
        ];

        if (groupInfo is not null)
            secondaryHeaderLines.Add(new ProfileHeaderLine($"Owner: {groupInfo.Owner.AliasOrUID}", false, true));
        else
            secondaryHeaderLines.Add(new ProfileHeaderLine("Unknown Owner", false, true));

        AddLocationHeaderLines(
            secondaryHeaderLines,
            profile.WorldInfo,
            profile.HousingAddress,
            profile.TimeInfo,
            isGroup: true);

        float descriptionExtraOffsetFactor = groupInfo?.Owner is not null ? 0.6f : 0f;
        var bannerTexture = _bannerTextureWrap ?? _textureWrap;

        var context = new ProfileRenderContext(
            BackgroundColor: customBackgroundColor,
            AccentColor: customAccentColor,
            ProfileTexture: _textureWrap,
            PortraitFrameTexture: null,
            SupporterTexture: null,
            BannerTexture: bannerTexture,
            Tags: profileTags,
            PrimaryHeaderText: _groupData.AliasOrGID,
            SecondaryHeaderLines: secondaryHeaderLines,
            UseVanityColors: false,
            VanityTextColor: null,
            VanityGlowColor: null,
            Description: ResolveProfileDescription(profile.Description, profile.State),
            DescriptionPlaceholder: GroupDescriptionPlaceholder,
            DescriptionChildId: "##StandaloneGroupDescription",
            PresenceTokens: presenceTokens,
            PresenceEmptyText: "-- No status flags --",
            NoteText: noteText,
            DescriptionStartSpacingFactor: 0.35f,
            DescriptionSeparatorSpacingFactor: 0.35f,
            DescriptionExtraOffsetFactor: descriptionExtraOffsetFactor,
            DrawPortraitFrameOutline: true,
            DrawSupporterIcon: false,
            PortraitLayout: false,
            ProfileSide: ProfileSide.Left);

        RenderProfileWindow(context, layout);
    }

    private static string ResolveProfileDescription(string description, ProfileDataState state)
        => state switch
        {
            ProfileDataState.Loading => "Loading profile information...",
            ProfileDataState.Unavailable => "Profile information is temporarily unavailable.",
            _ => description,
        };

    private bool IsLinkedProfile()
    {
        if (_isGroupProfile)
            return _groupData is not null && ProfileEditorLayoutCoordinator.IsActive(_groupData.GID);

        return !_isLightfinderContext
               && Pair is null
               && _userData is not null
               && ProfileEditorLayoutCoordinator.IsActive(_userData.UID);
    }

    private static Vector4 ResolveAccentTextColor(Vector4 background, Vector4 defaultTextColor, ref Vector4 currentText)
    {
        var resolved = background;
        if (resolved.W < 1f)
        {
            var baseBg = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
            resolved = Vector4.Lerp(baseBg, resolved, resolved.W);
            resolved.W = 1f;
        }

        return Luminance.ForegroundContrast(resolved, defaultTextColor, ref currentText);
    }

    private static Vector4 ResolveBackgroundFill(Vector4 background, ImGuiStylePtr style)
    {
        var resolved = background;
        if (resolved.W < 1f)
        {
            var baseBg = style.Colors[(int)ImGuiCol.WindowBg];
            resolved = Vector4.Lerp(baseBg, resolved, resolved.W);
            resolved.W = 1f;
        }

        return resolved;
    }

    private static Vector4 ResolveContrastText(Vector4 backgroundColor, Vector4 baseTextColor)
    {
        float bgBrightness = Brightness(backgroundColor);
        float fgBrightness = Brightness(baseTextColor);
        float diff = MathF.Abs(bgBrightness - fgBrightness);

        if (diff >= Luminance.BrightnessThreshold)
            return baseTextColor;

        bool useDarkText = bgBrightness > 0.5f;
        float tone = useDarkText ? 0f : 1f;
        return new Vector4(tone, tone, tone, baseTextColor.W);
    }

    private static void DrawWhiteTooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushStyleColor(ImGuiCol.Text, Vector4.One);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
        ImGui.EndTooltip();
    }

    private static float Brightness(Vector4 color)
        => MathF.Max(color.X, MathF.Max(color.Y, color.Z));

    private static Vector4 AdjustBrightness(Vector4 color, float factor)
    {
        return new Vector4(
            Math.Clamp(color.X * factor, 0f, 1f),
            Math.Clamp(color.Y * factor, 0f, 1f),
            Math.Clamp(color.Z * factor, 0f, 1f),
            color.W);
    }

    private static ProfileAccentPalette BuildAccentPalette(
        Vector4? accentColor,
        ImGuiStylePtr style,
        Vector4 tagBackgroundFallback,
        Vector4 tagBorderFallback,
        Vector4 separatorFallback)
    {
        var presenceBase = new Vector4(0.16f, 0.16f, 0.16f, 0.95f);
        var presenceBorder = style.Colors[(int)ImGuiCol.Border];
        presenceBorder.W *= 0.35f;
        var presenceAlert = new Vector4(0.32f, 0.2f, 0.2f, 0.95f);
        var presenceAlertBorder = Vector4.Lerp(presenceBorder, new Vector4(0.9f, 0.5f, 0.5f, presenceBorder.W), 0.6f);

        if (!accentColor.HasValue)
        {
            return new ProfileAccentPalette(
                tagBackgroundFallback,
                tagBorderFallback,
                presenceBase,
                presenceBorder,
                presenceAlert,
                presenceAlertBorder,
                separatorFallback);
        }

        var accent = accentColor.Value;

        var tagBackground = ProfileColorMath.BlendTint(tagBackgroundFallback, accent, ProfileColorMath.BoostBlend(accent, 0.35f));
        var tagBorder = ProfileColorMath.BlendTint(tagBorderFallback, accent, ProfileColorMath.BoostBlend(accent, 0.6f));
        var presenceBackground = ProfileColorMath.BlendTint(presenceBase, accent, ProfileColorMath.BoostBlend(accent, 0.35f));
        var presenceBorderTint = ProfileColorMath.BlendTint(presenceBorder, accent, ProfileColorMath.BoostBlend(accent, 0.55f));
        var presenceAlertBackground = ProfileColorMath.BlendTint(presenceAlert, accent, ProfileColorMath.BoostBlend(accent, 0.25f));
        var presenceAlertBorderTint = ProfileColorMath.BlendTint(presenceAlertBorder, accent, ProfileColorMath.BoostBlend(accent, 0.5f));
        var separatorTint = ProfileColorMath.BlendTint(separatorFallback, accent, ProfileColorMath.BoostBlend(accent, 0.55f));

        return new ProfileAccentPalette(
            tagBackground,
            tagBorder,
            presenceBackground,
            presenceBorderTint,
            presenceAlertBackground,
            presenceAlertBorderTint,
            separatorTint);
    }

    private void DrawBannerArea(ImDrawListPtr drawList, Vector2 bannerMin, Vector2 bannerMax, IDalamudTextureWrap? bannerTexture, Vector4? backgroundColor)
    {
        if (bannerTexture != null)
        {
            Vector2 area = bannerMax - bannerMin;
            (Vector2 uvMin, Vector2 uvMax) = ProfileMediaLayout.Cover(
                bannerTexture.Width,
                bannerTexture.Height,
                area.X,
                area.Y);
            drawList.AddImage(bannerTexture.Handle, bannerMin, bannerMax, uvMin, uvMax);
            return;
        }

        Vector4 topColor;
        Vector4 bottomColor;

        if (backgroundColor.HasValue)
        {
            topColor = backgroundColor.Value;
            bottomColor = AdjustBrightness(topColor, 0.8f);
        }
        else
        {
            var headerBase = ImGui.ColorConvertU32ToFloat4(ImGui.GetColorU32(ImGuiCol.Header));
            topColor = ResolveThemeColor("ProfileBodyGradientTop", Vector4.Lerp(headerBase, Vector4.One, 0.25f));
            bottomColor = ResolveThemeColor("ProfileBodyGradientBottom", Vector4.Lerp(headerBase, Vector4.Zero, 0.35f));
            topColor.W = 1f;
            bottomColor.W = 1f;
        }

        drawList.AddRectFilledMultiColor(
            bannerMin,
            bannerMax,
            ImGui.ColorConvertFloat4ToU32(topColor),
            ImGui.ColorConvertFloat4ToU32(topColor),
            ImGui.ColorConvertFloat4ToU32(bottomColor),
            ImGui.ColorConvertFloat4ToU32(bottomColor));
    }

    private static void DrawProfileBackground(
        ImDrawListPtr drawList,
        Vector2 min,
        Vector2 max,
        float rounding,
        Vector4 backgroundColor)
    {
        if (max.X <= min.X || max.Y <= min.Y)
            return;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(backgroundColor), rounding);
    }

    private void RenderPresenceTokens(
        IReadOnlyList<PresenceToken> tokens,
        float scale,
        ProfileAccentPalette palette,
        float? maxWidth = null,
        bool alignRight = false)
    {
        if (tokens.Count == 0)
            return;

        var drawList = ImGui.GetWindowDrawList();
        var style = ImGui.GetStyle();

        var startPos = ImGui.GetCursorPos();
        float startX = startPos.X;
        float cursorX = startX;
        float cursorY = startPos.Y;
        float availWidth = maxWidth ?? ImGui.GetContentRegionAvail().X;
        if (availWidth <= 0f)
            availWidth = ImGui.GetContentRegionAvail().X;
        if (availWidth <= 0f)
            availWidth = 1f;
        float spacingX = style.ItemSpacing.X;
        float spacingY = style.ItemSpacing.Y;
        float rounding = style.FrameRounding > 0f ? style.FrameRounding : 6f * scale;

        var padding = new Vector2(8f * scale, 4f * scale);
        float MeasureRowWidth(int startIndex)
        {
            float width = 0f;
            for (int i = startIndex; i < tokens.Count; i++)
            {
                float tokenWidth = ImGui.CalcTextSize(tokens[i].Text).X + padding.X * 2f;
                float nextWidth = width <= 0f ? tokenWidth : width + spacingX + tokenWidth;
                if (width > 0f && nextWidth > availWidth)
                    break;
                width = nextWidth;
            }
            return width;
        }

        if (alignRight)
            cursorX = startX + MathF.Max(0f, availWidth - MeasureRowWidth(0));

        var baseColor = palette.PresenceBackground;
        var baseBorder = palette.PresenceBorder;
        var alertColor = palette.PresenceEmphasisBackground;
        var alertBorder = palette.PresenceEmphasisBorder;
        var baseTextColor = _profileBaseTextColorInitialized
            ? _profileBaseTextColor
            : style.Colors[(int)ImGuiCol.Text];

        if (!_presenceTextColorsInitialized)
        {
            _presenceTextColor = baseTextColor;
            _presenceEmphasisTextColor = baseTextColor;
            _presenceTextColorsInitialized = true;
        }

        var presenceText = ResolveAccentTextColor(baseColor, baseTextColor, ref _presenceTextColor);
        var presenceEmphasisText = ResolveAccentTextColor(alertColor, baseTextColor, ref _presenceEmphasisTextColor);
        var presenceTextU32 = ImGui.ColorConvertFloat4ToU32(presenceText);
        var presenceEmphasisTextU32 = ImGui.ColorConvertFloat4ToU32(presenceEmphasisText);

        float rowHeight = 0f;
        float rowWidth = 0f;

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var textSize = ImGui.CalcTextSize(token.Text);
            var tagSize = textSize + padding * 2f;

            float nextWidth = rowWidth <= 0f ? tagSize.X : rowWidth + spacingX + tagSize.X;
            if (rowWidth > 0f && nextWidth > availWidth)
            {
                cursorY += rowHeight + spacingY;
                rowHeight = 0f;
                rowWidth = 0f;
                cursorX = alignRight
                    ? startX + MathF.Max(0f, availWidth - MeasureRowWidth(i))
                    : startX;
            }

            ImGui.SetCursorPos(new Vector2(cursorX, cursorY));
            ImGui.InvisibleButton($"##presenceTag_{i}", tagSize);

            var tagMin = ImGui.GetItemRectMin();
            var tagMax = ImGui.GetItemRectMax();

            var fillColor = token.Emphasis ? alertColor : baseColor;
            var borderColor = token.Emphasis ? alertBorder : baseBorder;
            var textColorU32 = token.Emphasis ? presenceEmphasisTextU32 : presenceTextU32;

            drawList.AddRectFilled(tagMin, tagMax, ImGui.GetColorU32(fillColor), rounding);
            drawList.AddRect(tagMin, tagMax, ImGui.GetColorU32(borderColor), rounding);
            drawList.AddText(tagMin + padding, textColorU32, token.Text);

            if (token.Tooltip is { Count: > 0 })
            {
                if (ImGui.IsItemHovered())
                {
                    ImGui.BeginTooltip();
                    if (!string.IsNullOrEmpty(token.TooltipTitle))
                    {
                        ImGui.TextUnformatted(token.TooltipTitle);
                        ImGui.Separator();
                    }

                    foreach (var line in token.Tooltip)
                        ImGui.TextUnformatted(line);
                    ImGui.EndTooltip();
                }
            }

            cursorX += tagSize.X + spacingX;
            rowWidth = rowWidth <= 0f ? tagSize.X : rowWidth + spacingX + tagSize.X;
            rowHeight = MathF.Max(rowHeight, tagSize.Y);
        }

        ImGui.SetCursorPos(new Vector2(startX, cursorY + rowHeight));
        ImGui.Dummy(new Vector2(0f, spacingY * 0.25f));
    }

    public override void OnClose()
    {
        Mediator.Publish(new RemoveWindowMessage(this));
    }

    private readonly record struct ProfileWindowLayout(
        float Scale,
        float BaseWidth,
        float MinHeight,
        float MaxHeight);

    private readonly record struct ProfileHeaderLine(
        string Text,
        bool UseVanityColor,
        bool Disabled,
        uint? IconId = null,
        int? MacroIconId = null,
        string? IconTooltip = null,
        byte? DayAvailabilityMask = null);

    private readonly record struct ProfileRenderContext(
        Vector4? BackgroundColor,
        Vector4? AccentColor,
        IDalamudTextureWrap? ProfileTexture,
        IDalamudTextureWrap? PortraitFrameTexture,
        IDalamudTextureWrap? SupporterTexture,
        IDalamudTextureWrap? BannerTexture,
        IReadOnlyList<ProfileTagDefinition> Tags,
        string PrimaryHeaderText,
        IReadOnlyList<ProfileHeaderLine> SecondaryHeaderLines,
        bool UseVanityColors,
        Vector4? VanityTextColor,
        Vector4? VanityGlowColor,
        string Description,
        string DescriptionPlaceholder,
        string DescriptionChildId,
        IReadOnlyList<PresenceToken> PresenceTokens,
        string PresenceEmptyText,
        string? NoteText,
        float DescriptionStartSpacingFactor,
        float DescriptionSeparatorSpacingFactor,
        float DescriptionExtraOffsetFactor,
        bool DrawPortraitFrameOutline,
        bool DrawSupporterIcon,
        bool PortraitLayout,
        ProfileSide ProfileSide);

    private readonly record struct ProfileAccentPalette(
        Vector4 TagBackground,
        Vector4 TagBorder,
        Vector4 PresenceBackground,
        Vector4 PresenceBorder,
        Vector4 PresenceEmphasisBackground,
        Vector4 PresenceEmphasisBorder,
        Vector4 Separator);

    private readonly record struct PresenceToken(
        string Text,
        bool Emphasis,
        IReadOnlyList<string>? Tooltip = null,
        string? TooltipTitle = null);
}
