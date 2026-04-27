using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Numerics;

namespace LightlessSync.UI;

public class StandaloneProfileUi : WindowMediatorSubscriberBase
{
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly PairUiService _pairUiService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ProfileTagService _profileTagService;
    private readonly ApiController _apiController;
    private readonly UiSharedService _uiSharedService;
    private UserData? _userData;
    private readonly GroupData? _groupData;
    private readonly bool _isGroupProfile;
    private readonly bool _isLightfinderContext;
    private readonly string? _lightfinderCid;
    private byte[] _lastProfilePicture = [];
    private byte[] _lastSupporterPicture = [];
    private byte[] _lastBannerPicture = [];
    private IDalamudTextureWrap? _supporterTextureWrap;
    private IDalamudTextureWrap? _textureWrap;
    private IDalamudTextureWrap? _bannerTextureWrap;
    private bool _bannerTextureLoaded;
    private Vector4 _tagBackgroundColor = new(0.18f, 0.18f, 0.18f, 0.95f);
    private Vector4 _tagBorderColor = new(0.35f, 0.35f, 0.35f, 0.4f);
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
    private const int WorldInfoIconId = 88;
    private const int TimeInfoIconId = 104;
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
        ProfileTagService profileTagService,
        DalamudUtilService dalamudUtilService,
        LightlessProfileManager lightlessProfileManager,
        PairUiService pairUiService,
        Pair? pair,
        UserData? userData,
        GroupData? groupData,
        bool isLightfinderContext,
        string? lightfinderCid,
        PerformanceCollectorService performanceCollector,
        ApiController apiController)
        : base(logger, mediator, BuildWindowTitle(
            userData,
            groupData,
            isLightfinderContext,
            isLightfinderContext ? ResolveLightfinderDisplayName(dalamudUtilService, lightfinderCid) : null),
            performanceCollector)
    {
        _uiSharedService = uiBuilder;
        _serverManager = serverManager;
        _profileTagService = profileTagService;
        _lightlessProfileManager = lightlessProfileManager;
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
        {
            if (_isGroupProfile || _userData == null || !string.Equals(_userData.UID, message.UserData.UID, StringComparison.Ordinal))
            {
                return;
            }

            _userData = message.UserData;
        });
    }

    public Pair? Pair { get; }
    public bool IsGroupProfile => _isGroupProfile;
    public GroupData? ProfileGroupData => _groupData;
    public bool IsLightfinderContext => _isLightfinderContext;
    public string? LightfinderCid => _lightfinderCid;
    public UserData ProfileUserData => _userData ?? throw new InvalidOperationException("ProfileUserData is only available for user profiles.");

    public void SetTagColorTheme(Vector4? background, Vector4? border)
    {
        if (background.HasValue)
            _tagBackgroundColor = background.Value;
        if (border.HasValue)
            _tagBorderColor = border.Value;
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

    private static string BuildWindowTitle(UserData? userData, GroupData? groupData, bool isLightfinderContext, string? lightfinderDisplayName)
    {
        if (groupData is not null)
        {
            var alias = groupData.AliasOrGID;
            return $"Syncshell Profile of {alias}##LightlessSyncStandaloneGroupProfileUI{groupData.GID}";
        }

        if (userData is null)
            return "Lightless Profile##LightlessSyncStandaloneProfileUI";

        var name = isLightfinderContext ? lightfinderDisplayName ?? LightfinderDisplayName : userData.AliasOrUID;
        var suffix = isLightfinderContext ? " (Lightfinder)" : string.Empty;
        return $"Lightless Profile of {name}{suffix}##LightlessSyncStandaloneProfileUI{name}";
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
                return;
            }

            if (_userData is null)
                return;
            DrawUserProfileWindow();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during standalone profile draw");
        }
    }

    private void DrawUserProfileWindow()
    {
        if (_userData is null)
            return;

        var userData = _userData;
        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        var linked = !_isLightfinderContext
                     && Pair is null
                     && ProfileEditorLayoutCoordinator.IsActive(userData.UID);

        var layout = ApplyProfileLayout(linked, viewport.WorkPos, scale);

        var profile = _lightlessProfileManager.GetLightlessProfile(userData);
        IReadOnlyList<ProfileTagDefinition> profileTags = profile.Tags.Count > 0
            ? ProfileTagService.ResolveTags(profile.Tags)
            : [];
        var (customBackgroundColor, customAccentColor) = GetProfileColors(
            profile.Colors?.BackgroundColorHex,
            profile.Colors?.AccentColorHex);

        UpdateUserTextures(profile);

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

        if (profile.WorldInfo is { } worldInfo)
        {
            var worldLine = FormatWorldInfo(worldInfo);
            if (!string.IsNullOrWhiteSpace(worldLine))
                secondaryHeaderLines.Add(new ProfileHeaderLine(worldLine, false, true, null, WorldInfoIconId));
        }

        if (!_isLightfinderContext && profile.HousingAddress is { } housing)
        {
            var housingLine = FormatHousingAddress(housing);
            if (!string.IsNullOrWhiteSpace(housingLine))
            {
                var housingTooltip = FormatHousingIconTooltip(housing);
                secondaryHeaderLines.Add(new ProfileHeaderLine(housingLine, false, true, housing.IconId, IconTooltip: housingTooltip));
            }
        }

        if (profile.TimeInfo is { } timeInfo)
        {
            var timeLine = FormatTimeInfo(timeInfo);
            if (!string.IsNullOrWhiteSpace(timeLine))
                secondaryHeaderLines.Add(new ProfileHeaderLine(timeLine, false, true, null, TimeInfoIconId, IconTooltip: FormatTimeIconTooltip(timeInfo, isGroup: false)));

            if (timeInfo.HasDayAvailability)
            {
                var dayMask = ProfileTimeInfo.NormalizeDaysMask(timeInfo.AvailableDaysMask);
                secondaryHeaderLines.Add(new ProfileHeaderLine(string.Empty, false, true, DayAvailabilityMask: dayMask));
            }
        }

        var bannerTexture = GetBannerTexture(_lastBannerPicture) ?? _textureWrap ?? _supporterTextureWrap;

        var context = new ProfileRenderContext(
            BackgroundColor: customBackgroundColor,
            AccentColor: customAccentColor,
            ProfileTexture: _textureWrap,
            SupporterTexture: _supporterTextureWrap,
            BannerTexture: bannerTexture,
            Tags: profileTags,
            PrimaryHeaderText: primaryHeaderText,
            SecondaryHeaderLines: secondaryHeaderLines,
            UseVanityColors: useVanityColors,
            VanityTextColor: vanityTextColor,
            VanityGlowColor: vanityGlowColor,
            Description: profile.Description,
            DescriptionPlaceholder: UserDescriptionPlaceholder,
            DescriptionChildId: "##StandaloneProfileDescription",
            PresenceTokens: presenceTokens,
            PresenceEmptyText: "-- No presence information --",
            NoteText: noteText,
            DescriptionStartSpacingFactor: 1.35f,
            DescriptionSeparatorSpacingFactor: 0.5f,
            DescriptionExtraOffsetFactor: 0f,
            DrawPortraitFrameOutline: false,
            DrawSupporterIcon: _supporterTextureWrap != null);

        RenderProfileWindow(context, layout);
    }

    private ProfileWindowLayout ApplyProfileLayout(bool linked, Vector2 viewportOrigin, float scale)
    {
        var baseSize = ProfileEditorLayoutCoordinator.GetProfileSize(scale);
        var baseWidth = baseSize.X;
        var minHeight = baseSize.Y;
        var maxAllowedHeight = minHeight * MaxHeightMultiplier;
        var targetHeight = _lastComputedWindowHeight > 0f
            ? Math.Clamp(_lastComputedWindowHeight, minHeight, maxAllowedHeight)
            : minHeight;
        var desiredSize = new Vector2(baseWidth, targetHeight);
        Size = desiredSize / scale;

        if (linked)
        {
            ProfileEditorLayoutCoordinator.EnsureAnchor(viewportOrigin, scale);

            var currentPos = ImGui.GetWindowPos();
            if (IsWindowBeingDragged())
                ProfileEditorLayoutCoordinator.UpdateAnchorFromProfile(currentPos);

            var desiredPos = ProfileEditorLayoutCoordinator.GetProfilePosition(scale);
            if (!ProfileEditorLayoutCoordinator.NearlyEquals(currentPos, desiredPos))
                ImGui.SetWindowPos(desiredPos, ImGuiCond.Always);

            if (!ProfileEditorLayoutCoordinator.NearlyEquals(ImGui.GetWindowSize(), desiredSize))
                ImGui.SetWindowSize(desiredSize, ImGuiCond.Always);
        }
        else
        {
            var defaultPosition = viewportOrigin + (new Vector2(50f, 70f) * scale);
            ImGui.SetWindowPos(defaultPosition, ImGuiCond.FirstUseEver);
            ImGui.SetWindowSize(desiredSize, ImGuiCond.Always);
        }

        return new ProfileWindowLayout(scale, baseWidth, minHeight, maxAllowedHeight);
    }

    private void UpdateUserTextures(LightlessProfileData profile)
    {
        if (_textureWrap == null || !profile.ImageData.Value.SequenceEqual(_lastProfilePicture))
        {
            _textureWrap?.Dispose();
            _textureWrap = null;
            _lastProfilePicture = profile.ImageData.Value;
            ResetBannerTexture();
            if (_lastProfilePicture.Length > 0)
                _textureWrap = _uiSharedService.LoadImage(_lastProfilePicture);
        }

        if (_supporterTextureWrap == null || !profile.SupporterImageData.Value.SequenceEqual(_lastSupporterPicture))
        {
            _supporterTextureWrap?.Dispose();
            _supporterTextureWrap = null;
            if (!string.IsNullOrEmpty(profile.Base64SupporterPicture))
            {
                _lastSupporterPicture = profile.SupporterImageData.Value;
                if (_lastSupporterPicture.Length > 0)
                    _supporterTextureWrap = _uiSharedService.LoadImage(_lastSupporterPicture);
            }
        }

        var bannerBytes = profile.BannerImageData.Value;
        if (!_lastBannerPicture.SequenceEqual(bannerBytes))
        {
            ResetBannerTexture();
            _lastBannerPicture = bannerBytes;
        }
    }

    private void UpdateGroupTextures(LightlessGroupProfileData profile)
    {
        if (_textureWrap == null || !profile.ProfileImageData.Value.SequenceEqual(_lastProfilePicture))
        {
            _textureWrap?.Dispose();
            _textureWrap = null;
            _lastProfilePicture = profile.ProfileImageData.Value;
            ResetBannerTexture();
            if (_lastProfilePicture.Length > 0)
                _textureWrap = _uiSharedService.LoadImage(_lastProfilePicture);
        }

        if (_supporterTextureWrap != null)
        {
            _supporterTextureWrap.Dispose();
            _supporterTextureWrap = null;
        }
        _lastSupporterPicture = Array.Empty<byte>();

        var bannerBytes = profile.BannerImageData.Value;
        if (!_lastBannerPicture.SequenceEqual(bannerBytes))
        {
            ResetBannerTexture();
            _lastBannerPicture = bannerBytes;
        }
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
        var portraitSize = new Vector2(180f, 180f) * scale;
        var portraitBorder = 1.5f * scale;
        var portraitRounding = 1f * scale;
        var portraitFrameSize = portraitSize + new Vector2(portraitBorder * 2f);
        var portraitOverlap = portraitSize.Y * 0.35f;
        var portraitOffsetX = 35f * scale;
        var infoOffsetX = portraitOffsetX + portraitFrameSize.X + style.ItemSpacing.X * 2f;

        if (context.BackgroundColor.HasValue)
            DrawProfileBackground(drawList, windowPos, windowSize, style, context.BackgroundColor.Value);

        var bannerScrollOffset = new Vector2(ImGui.GetScrollX(), ImGui.GetScrollY());
        var bannerMin = windowPos - bannerScrollOffset;
        var bannerMax = bannerMin + new Vector2(windowSize.X, bannerHeight);
        DrawBannerArea(drawList, bannerMin, bannerMax, bannerTexture, context.BackgroundColor);

        if (context.DrawSupporterIcon && context.SupporterTexture != null)
        {
            const float iconBaseSize = 40f;
            var iconPadding = new Vector2(style.WindowPadding.X + 18f * scale, style.WindowPadding.Y + 18f * scale);
            var textureWidth = MathF.Max(1f, context.SupporterTexture.Width);
            var textureHeight = MathF.Max(1f, context.SupporterTexture.Height);
            var textureMaxEdge = MathF.Max(textureWidth, textureHeight);
            var iconScale = (iconBaseSize * scale) / textureMaxEdge;
            var iconSize = new Vector2(textureWidth * iconScale, textureHeight * iconScale);
            var iconMax = bannerMax - iconPadding;
            var iconMin = iconMax - iconSize;
            var backgroundPadding = 6f * scale;
            var iconBackgroundMin = iconMin - new Vector2(backgroundPadding);
            var iconBackgroundMax = iconMax + new Vector2(backgroundPadding);
            var backgroundColor = new Vector4(0f, 0f, 0f, 0.65f);
            var cornerRadius = MathF.Max(4f * scale, iconSize.Y * 0.25f);

            drawList.AddRectFilled(iconBackgroundMin, iconBackgroundMax, ImGui.GetColorU32(backgroundColor), cornerRadius);
            drawList.AddImage(context.SupporterTexture.Handle, iconMin, iconMax);
        }

        var contentStartY = MathF.Max(style.WindowPadding.Y, bannerHeight - portraitOverlap);
        var topAreaStart = ImGui.GetCursorPos();

        var portraitBackgroundPadding = 12f * scale;
        var portraitAreaSize = portraitFrameSize + new Vector2(portraitBackgroundPadding * 2f);
        var portraitAreaPos = new Vector2(style.WindowPadding.X + portraitOffsetX - portraitBackgroundPadding, contentStartY - portraitBackgroundPadding - 24f * scale);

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
            drawList.AddImageRounded(
                context.ProfileTexture.Handle,
                portraitFrameMin + new Vector2(portraitBorder, portraitBorder),
                portraitFrameMax - new Vector2(portraitBorder, portraitBorder),
                Vector2.Zero,
                Vector2.One,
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

        if (context.DrawPortraitFrameOutline || context.BackgroundColor.HasValue)
            drawList.AddRect(portraitFrameMin, portraitFrameMax, ImGui.GetColorU32(portraitFrameBorder), portraitRounding);

        var portraitAreaLocalMax = portraitAreaMax - windowPos;
        var portraitFrameLocalMin = portraitFrameMin - windowPos;
        var portraitFrameLocalMax = portraitFrameMax - windowPos;
        var portraitBlockBottom = windowPos.Y + portraitAreaLocalMax.Y;

        ImGui.SetCursorPos(contentStart);

        var infoStartY = MathF.Max(contentStartY, bannerHeight + style.WindowPadding.Y);
        var aliasColumnX = infoOffsetX + 18f * scale;
        ImGui.SetCursorPos(new Vector2(aliasColumnX, infoStartY));

        ImGui.BeginGroup();
        using (_uiSharedService.UidFont.Push())
        {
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

        foreach (var line in context.SecondaryHeaderLines)
        {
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
            else if (line.IconId.HasValue)
            {
                if (DrawInlineIcon(line.IconId.Value, scale, line.IconTooltip))
                    ImGui.SameLine(0f, style.ItemSpacing.X * 0.5f);
            }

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
        }
        ImGui.EndGroup();

        var aliasGroupRectMin = ImGui.GetItemRectMin();
        var aliasGroupRectMax = ImGui.GetItemRectMax();
        var aliasGroupLocalMin = aliasGroupRectMin - windowPos;
        var aliasGroupLocalMax = aliasGroupRectMax - windowPos;

        var tagsStartLocal = new Vector2(aliasGroupLocalMax.X + style.ItemSpacing.X + 25f * scale, aliasGroupLocalMin.Y + style.FramePadding.Y + 2f * scale);
        ImGui.SetCursorPos(tagsStartLocal);
        RenderProfileTags(context.Tags, scale, accentPalette.TagBackground, accentPalette.TagBorder);
        var tagsEndLocal = ImGui.GetCursorPos();
        var tagsBlockBottom = windowPos.Y + tagsEndLocal.Y;
        var aliasBlockBottom = windowPos.Y + aliasGroupLocalMax.Y;
        var aliasAndTagsBottomLocal = MathF.Max(aliasGroupLocalMax.Y, tagsEndLocal.Y);
        var aliasAndTagsBlockBottom = MathF.Max(aliasBlockBottom, tagsBlockBottom);

        var descriptionStartSpacing = style.ItemSpacing.Y * context.DescriptionStartSpacingFactor;
        var descriptionExtraOffset = style.ItemSpacing.Y * context.DescriptionExtraOffsetFactor;
        var descriptionSeparatorSpacing = style.ItemSpacing.Y * context.DescriptionSeparatorSpacingFactor;
        var descriptionStartLocal = new Vector2(aliasColumnX, aliasAndTagsBottomLocal + descriptionStartSpacing + descriptionExtraOffset);
        var horizontalInset = style.ItemSpacing.X * 0.5f;
        var descriptionSeparatorThickness = MathF.Max(1f, scale);
        var descriptionSeparatorStart = windowPos + new Vector2(aliasColumnX - horizontalInset, descriptionStartLocal.Y);
        var descriptionSeparatorEnd = new Vector2(windowPos.X + windowSize.X - style.WindowPadding.X + horizontalInset, descriptionSeparatorStart.Y);
        drawList.AddLine(descriptionSeparatorStart, descriptionSeparatorEnd, ImGui.GetColorU32(accentPalette.Separator), descriptionSeparatorThickness);

        var descriptionContentStartLocal = descriptionStartLocal + new Vector2(0f, descriptionSeparatorThickness + descriptionSeparatorSpacing + style.FramePadding.Y * 0.75f);
        ImGui.SetCursorPos(descriptionContentStartLocal);
        ImGui.TextDisabled("Description");
        ImGui.SetCursorPosX(aliasColumnX);
        var descriptionRegionWidth = ImGui.GetContentRegionAvail().X;
        if (descriptionRegionWidth <= 0f)
            descriptionRegionWidth = 1f;
        var measurementWrapWidth = MathF.Max(1f, descriptionRegionWidth - style.WindowPadding.X * 2f);
        var hasDescription = !string.IsNullOrWhiteSpace(context.Description);
        float descriptionContentHeight;
        float lineHeightWithSpacing;
        using (_uiSharedService.GameFont.Push())
        {
            lineHeightWithSpacing = ImGui.GetTextLineHeightWithSpacing();
            var measurementText = hasDescription
                ? NormalizeDescriptionForMeasurement(context.Description)
                : context.DescriptionPlaceholder;
            if (string.IsNullOrWhiteSpace(measurementText))
                measurementText = context.DescriptionPlaceholder;

            descriptionContentHeight = ImGui.CalcTextSize(measurementText, wrapWidth: measurementWrapWidth).Y;
            if (descriptionContentHeight <= 0f)
                descriptionContentHeight = lineHeightWithSpacing;
        }

        var maxDescriptionHeight = lineHeightWithSpacing * DescriptionMaxVisibleLines;
        var descriptionNeedsScroll = descriptionContentHeight > maxDescriptionHeight;
        var descriptionChildHeight = Math.Clamp(descriptionContentHeight, lineHeightWithSpacing, maxDescriptionHeight);

        RenderDescriptionChild(
            context.DescriptionChildId,
            new Vector2(descriptionRegionWidth, descriptionChildHeight),
            hasDescription ? context.Description : null,
            context.DescriptionPlaceholder,
            descriptionNeedsScroll);

        var descriptionEndLocal = ImGui.GetCursorPos();
        var descriptionBlockBottom = windowPos.Y + descriptionEndLocal.Y;
        aliasAndTagsBottomLocal = MathF.Max(aliasAndTagsBottomLocal, descriptionEndLocal.Y);
        aliasAndTagsBlockBottom = MathF.Max(aliasAndTagsBlockBottom, descriptionBlockBottom);

        var presenceLabelSpacing = style.ItemSpacing.Y * 0.35f;
        var presenceAnchorY = portraitFrameLocalMax.Y;
        var presenceStartLocal = new Vector2(
            portraitFrameLocalMin.X,
            presenceAnchorY + presenceLabelSpacing);
        ImGui.SetCursorPos(presenceStartLocal);
        ImGui.TextDisabled("Presence");
        ImGui.SetCursorPosX(portraitFrameLocalMin.X);
        if (context.PresenceTokens.Count > 0)
        {
            var presenceColumnWidth = MathF.Max(1f, aliasColumnX - portraitFrameLocalMin.X - style.ItemSpacing.X);
            RenderPresenceTokens(context.PresenceTokens, scale, accentPalette, presenceColumnWidth);
        }
        else
        {
            ImGui.SetCursorPosX(portraitFrameLocalMin.X);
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
        var leftColumnX = portraitFrameLocalMin.X;
        var leftWrapPos = windowPos.X + aliasColumnX - style.ItemSpacing.X;

        ImGui.SetCursorPos(new Vector2(leftColumnX, columnStartLocalY));
        float leftColumnEndY = columnStartLocalY;

        if (!string.IsNullOrEmpty(context.NoteText))
        {
            ImGui.TextDisabled("Notes");
            ImGui.SetCursorPosX(leftColumnX);
            ImGui.PushTextWrapPos(leftWrapPos);
            ImGui.TextUnformatted(context.NoteText);
            ImGui.PopTextWrapPos();
            ImGui.SetCursorPos(new Vector2(leftColumnX, ImGui.GetCursorPosY() + style.ItemSpacing.Y * 0.5f));
            leftColumnEndY = ImGui.GetCursorPosY();
        }

        leftColumnEndY = MathF.Max(leftColumnEndY, ImGui.GetCursorPosY());

        var columnsBottomLocal = leftColumnEndY;
        var columnsBottom = windowPos.Y + columnsBottomLocal;
        var topAreaBase = windowPos.Y + topAreaStart.Y;
        var contentBlockBottom = MathF.Max(columnsBottom, aliasAndTagsBlockBottom);
        var leftBlockBottom = MathF.Max(portraitBlockBottom, contentBlockBottom);
        var topAreaHeight = leftBlockBottom - topAreaBase;
        if (topAreaHeight < 0f)
            topAreaHeight = 0f;

        ImGui.SetCursorPos(new Vector2(leftColumnX, topAreaStart.Y + topAreaHeight + style.ItemSpacing.Y));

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

    private IDalamudTextureWrap? GetIconWrap(uint iconId)
    {
        try
        {
            if (_uiSharedService.TryGetIcon(iconId, out var wrap) && wrap != null)
                return wrap;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to resolve icon {IconId} for profile tags", iconId);
        }

        return null;
    }

    private bool DrawInlineIcon(uint iconId, float scale, string? tooltip)
    {
        var wrap = GetIconWrap(iconId);
        if (wrap is null)
            return false;

        var iconSize = SeStringUtils.GetIconSize(wrap, scale);
        var lineHeight = ImGui.GetTextLineHeight();
        var cursor = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var yOffset = MathF.Max(0f, (lineHeight - iconSize.Y) * 0.5f);
        var min = cursor + new Vector2(0f, yOffset);
        var max = min + iconSize;
        drawList.AddImage(wrap.Handle, min, max);

        ImGui.InvisibleButton($"##inlineIcon_{iconId}", new Vector2(iconSize.X, lineHeight));
        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered())
        {
            DrawWhiteTooltip(tooltip);
        }
        return true;
    }

    private void RenderMacroIconLine(ProfileHeaderLine line, ProfileRenderContext context, ImGuiStylePtr style)
    {
        if (!line.MacroIconId.HasValue)
            return;

        var iconMacro = $"<icon({line.MacroIconId.Value})>";
        var font = ImGui.GetFont();
        var baseFontSize = ImGui.GetFontSize();
        var lineHeight = ImGui.GetTextLineHeight();
        var startLocal = ImGui.GetCursorPos();
        var startScreen = ImGui.GetCursorScreenPos();
        var spacing = style.ItemSpacing.X * 0.5f;

        Vector2 MeasureIcon(float fontSize)
        {
            var measureParams = new SeStringDrawParams
            {
                Font = font,
                FontSize = fontSize,
                Color = 0xFFFFFFFF,
                WrapWidth = float.MaxValue
            };

            var result = ImGuiHelpers.CompileSeStringWrapped(iconMacro, measureParams);
            var size = result.Size;
            if (size.X <= 0f || float.IsNaN(size.X) || float.IsInfinity(size.X))
                size.X = lineHeight;
            if (size.Y <= 0f || float.IsNaN(size.Y) || float.IsInfinity(size.Y))
                size.Y = lineHeight;
            return size;
        }

        var iconFontSize = baseFontSize;
        var iconSize = MeasureIcon(iconFontSize);
        if (iconSize.Y > lineHeight && iconSize.Y > 0f)
        {
            iconFontSize = baseFontSize * (lineHeight / iconSize.Y);
            iconSize = MeasureIcon(iconFontSize);
        }

        var iconOffsetY = MathF.Max(0f, (lineHeight - iconSize.Y) * 0.5f);
        var drawList = ImGui.GetWindowDrawList();
        var iconParams = new SeStringDrawParams
        {
            Font = font,
            FontSize = iconFontSize,
            Color = 0xFFFFFFFF,
            WrapWidth = float.MaxValue,
            TargetDrawList = drawList,
            ScreenOffset = startScreen + new Vector2(0f, iconOffsetY)
        };
        ImGuiHelpers.CompileSeStringWrapped(iconMacro, iconParams);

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
        bool allowScroll)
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
                            ImGui.TextUnformatted(placeholderText);
                        }
                        else if (!SeStringUtils.TryRenderSeStringMarkupAtCursor(description))
                        {
                            ImGui.TextUnformatted(description);
                        }
                    }
                }
            }
        }
    }

    private void RenderProfileTags(IReadOnlyList<ProfileTagDefinition> tags, float scale, Vector4 tagBackgroundColor, Vector4 tagBorderColor)
    {
        if (tags.Count == 0)
        {
            ImGui.TextDisabled("-- No tags set --");
            return;
        }

        var drawList = ImGui.GetWindowDrawList();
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
        var tagTextColorU32 = ImGui.ColorConvertFloat4ToU32(tagTextColor);

        var startLocal = ImGui.GetCursorPos();
        var startScreen = ImGui.GetCursorScreenPos();
        float availableWidth = ImGui.GetContentRegionAvail().X;
        if (availableWidth <= 0f)
            availableWidth = 1f;

        float cursorX = startScreen.X;
        float cursorY = startScreen.Y;
        float rowHeight = 0f;

        for (int i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            if (!tag.HasContent)
                continue;

            var tagSize = ProfileTagRenderer.MeasureTag(tag, scale, style, tagBackgroundColor, tagBorderColor, tagTextColor, tagTextColorU32, _seResolvedSegments, GetIconWrap, _logger);
            var tagWidth = tagSize.X;
            var tagHeight = tagSize.Y;

            if (cursorX > startScreen.X && cursorX + tagWidth > startScreen.X + availableWidth)
            {
                cursorX = startScreen.X;
                cursorY += rowHeight + style.ItemSpacing.Y;
                rowHeight = 0f;
            }

            var tagPos = new Vector2(cursorX, cursorY);
            ImGui.SetCursorScreenPos(tagPos);
            ImGui.InvisibleButton($"##profileTag_{i}", tagSize);
            ProfileTagRenderer.RenderTag(tag, tagPos, scale, drawList, style, tagBackgroundColor, tagBorderColor, tagTextColor, tagTextColorU32, _seResolvedSegments, GetIconWrap, _logger);

            cursorX += tagWidth + style.ItemSpacing.X;
            rowHeight = MathF.Max(rowHeight, tagHeight);
        }

        var totalHeight = (cursorY + rowHeight) - startScreen.Y;
        if (totalHeight < 0f)
            totalHeight = 0f;

        ImGui.SetCursorPos(new Vector2(startLocal.X, startLocal.Y + totalHeight));
    }

    private void DrawGroupProfileWindow()
    {
        if (_groupData is null)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var viewport = ImGui.GetMainViewport();
        var linked = ProfileEditorLayoutCoordinator.IsActive(_groupData.GID);

        var layout = ApplyProfileLayout(linked, viewport.WorkPos, scale);

        var profile = _lightlessProfileManager.GetLightlessGroupProfile(_groupData);
        IReadOnlyList<ProfileTagDefinition> profileTags = profile.Tags.Count > 0
            ? ProfileTagService.ResolveTags(profile.Tags)
            : Array.Empty<ProfileTagDefinition>();
        var (customBackgroundColor, customAccentColor) = GetProfileColors(
            profile.Colors?.BackgroundColorHex,
            profile.Colors?.AccentColorHex);

        UpdateGroupTextures(profile);

        var noteText = _serverManager.GetNoteForGid(_groupData.GID);

        var presenceTokens = new List<PresenceToken>
        {
            new(profile.IsDisabled ? "Disabled" : "Active", profile.IsDisabled)
        };

        if (profile.IsNsfw)
            presenceTokens.Add(new PresenceToken("NSFW", Emphasis: true));

        int memberCount = 0;
        var snapshot = _pairUiService.GetSnapshot();
        GroupFullInfoDto? groupInfo = null;
        if (snapshot.GroupsByGid.TryGetValue(_groupData.GID, out var refreshedGroupInfo))
            groupInfo = refreshedGroupInfo;

        if (groupInfo is not null && snapshot.GroupPairs.TryGetValue(groupInfo, out var pairsForGroup))
        {
            memberCount = pairsForGroup.Count;
        }
        else if (groupInfo?.GroupPairUserInfos is { Count: > 0 })
        {
            memberCount = groupInfo.GroupPairUserInfos.Count;
        }

        string memberLabel = memberCount == 1 ? "1 Member" : $"{memberCount} Members";
        presenceTokens.Add(new PresenceToken(memberLabel, false));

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

        if (profile.WorldInfo is { } worldInfo)
        {
            var worldLine = FormatWorldInfo(worldInfo);
            if (!string.IsNullOrWhiteSpace(worldLine))
                secondaryHeaderLines.Add(new ProfileHeaderLine(worldLine, false, true, null, WorldInfoIconId));
        }

        if (profile.HousingAddress is { } housing)
        {
            var housingLine = FormatHousingAddress(housing);
            if (!string.IsNullOrWhiteSpace(housingLine))
            {
                var housingTooltip = FormatHousingIconTooltip(housing);
                secondaryHeaderLines.Add(new ProfileHeaderLine(housingLine, false, true, housing.IconId, IconTooltip: housingTooltip));
            }
        }

        if (profile.TimeInfo is { } timeInfo)
        {
            var timeLine = FormatTimeInfo(timeInfo);
            if (!string.IsNullOrWhiteSpace(timeLine))
                secondaryHeaderLines.Add(new ProfileHeaderLine(timeLine, false, true, null, TimeInfoIconId, IconTooltip: FormatTimeIconTooltip(timeInfo, isGroup: true)));

            if (timeInfo.HasDayAvailability)
            {
                var dayMask = ProfileTimeInfo.NormalizeDaysMask(timeInfo.AvailableDaysMask);
                secondaryHeaderLines.Add(new ProfileHeaderLine(string.Empty, false, true, DayAvailabilityMask: dayMask));
            }
        }

        float descriptionExtraOffsetFactor = groupInfo?.Owner is not null ? 0.6f : 0f;
        var bannerTexture = GetBannerTexture(_lastBannerPicture) ?? _textureWrap;

        var context = new ProfileRenderContext(
            BackgroundColor: customBackgroundColor,
            AccentColor: customAccentColor,
            ProfileTexture: _textureWrap,
            SupporterTexture: null,
            BannerTexture: bannerTexture,
            Tags: profileTags,
            PrimaryHeaderText: _groupData.AliasOrGID,
            SecondaryHeaderLines: secondaryHeaderLines,
            UseVanityColors: false,
            VanityTextColor: null,
            VanityGlowColor: null,
            Description: profile.Description,
            DescriptionPlaceholder: GroupDescriptionPlaceholder,
            DescriptionChildId: "##StandaloneGroupDescription",
            PresenceTokens: presenceTokens,
            PresenceEmptyText: "-- No status flags --",
            NoteText: noteText,
            DescriptionStartSpacingFactor: 0.35f,
            DescriptionSeparatorSpacingFactor: 0.35f,
            DescriptionExtraOffsetFactor: descriptionExtraOffsetFactor,
            DrawPortraitFrameOutline: true,
            DrawSupporterIcon: false);

        RenderProfileWindow(context, layout);
    }

    private IDalamudTextureWrap? GetBannerTexture(byte[] bannerBytes)
    {
        if (_bannerTextureLoaded)
            return _bannerTextureWrap;

        _bannerTextureLoaded = true;

        if (bannerBytes.Length == 0)
            return null;

        _bannerTextureWrap = _uiSharedService.LoadImage(bannerBytes);
        return _bannerTextureWrap;
    }

    private void ResetBannerTexture()
    {
        _bannerTextureWrap?.Dispose();
        _bannerTextureWrap = null;
        _lastBannerPicture = [];
        _bannerTextureLoaded = false;
    }

    private static bool IsWindowBeingDragged()
    {
        return ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.GetIO().MouseDown[0];
    }

    private static string NormalizeDescriptionForMeasurement(string description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return string.Empty;

        var normalized = description.ReplaceLineEndings("\n");
        normalized = normalized
            .Replace("<br>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br/>", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("<br />", "\n", StringComparison.OrdinalIgnoreCase)
            .Replace("</br>", "\n", StringComparison.OrdinalIgnoreCase);

        return SeStringUtils.StripMarkup(normalized);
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

    private string FormatWorldInfo(ProfileWorldInfo info)
    {
        if (!info.IsValid)
            return string.Empty;

        _uiSharedService.DataCenterData.TryGetValue(info.DataCenterId, out var dataCenterName);
        _uiSharedService.WorldData.TryGetValue(info.WorldId, out var worldName);

        if (string.IsNullOrWhiteSpace(dataCenterName) && string.IsNullOrWhiteSpace(worldName))
            return string.Empty;

        if (string.IsNullOrWhiteSpace(dataCenterName))
            return string.IsNullOrWhiteSpace(worldName) ? string.Empty : worldName;

        if (string.IsNullOrWhiteSpace(worldName))
            return dataCenterName;

        return $"{dataCenterName} @ {worldName}";
    }

    private static string FormatTimeInfo(ProfileTimeInfo info)
    {
        if (!info.IsValid)
            return string.Empty;

        var utcLabel = FormatUtcOffset(info.UtcOffsetMinutes);
        if (!info.HasValidPlayWindow)
            return utcLabel;

        var start = FormatTimeLabel(info.PlayWindowStartMinutes, info.Use24Hour);
        var end = FormatTimeLabel(info.PlayWindowEndMinutes, info.Use24Hour);
        return $"{utcLabel} \u00B7 {start}\u2013{end}";
    }

    private static string FormatTimeIconTooltip(ProfileTimeInfo info, bool isGroup)
    {
        if (info.HasValidPlayWindow)
        {
            var label = isGroup ? "Opening time" : "Play time";
            var localLine = FormatLocalPlayWindowTooltip(info);
            return string.IsNullOrWhiteSpace(localLine)
                ? $"Timezone \u00B7 {label}"
                : $"Timezone \u00B7 {label}\n{localLine}";
        }

        return "Timezone";
    }

    private static string? FormatLocalPlayWindowTooltip(ProfileTimeInfo info)
    {
        if (!info.HasValidPlayWindow || !info.IsValid)
            return null;

        int localOffsetMinutes = GetLocalUtcOffsetMinutes();
        int deltaMinutes = localOffsetMinutes - info.UtcOffsetMinutes;
        int localStart = NormalizeTimeMinutes(info.PlayWindowStartMinutes + deltaMinutes);
        int localEnd = NormalizeTimeMinutes(info.PlayWindowEndMinutes + deltaMinutes);
        bool use24Hour = UseLocal24HourTimeFormat();

        var start = FormatTimeLabel(localStart, use24Hour);
        var end = FormatTimeLabel(localEnd, use24Hour);
        var offsetLabel = FormatUtcOffset(localOffsetMinutes);
        return $"Your time ({offsetLabel}): {start}\u2013{end}";
    }

    private static int GetLocalUtcOffsetMinutes()
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow);
        return (int)Math.Round(offset.TotalMinutes);
    }

    private static bool UseLocal24HourTimeFormat()
    {
        var formatInfo = DateTimeFormatInfo.CurrentInfo ?? CultureInfo.CurrentCulture.DateTimeFormat;
        return formatInfo.ShortTimePattern.Contains('H');
    }

    private static int NormalizeTimeMinutes(int minutes)
    {
        int maxMinutes = ProfileTimeInfo.MaxTimeMinutes + 1;
        int wrapped = minutes % maxMinutes;
        if (wrapped < 0)
            wrapped += maxMinutes;
        return wrapped;
    }

    private static string FormatUtcOffset(int offsetMinutes)
    {
        var sign = offsetMinutes >= 0 ? "+" : "-";
        var totalMinutes = Math.Abs(offsetMinutes);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;
        if (minutes == 0)
            return $"UTC{sign}{hours}";

        return $"UTC{sign}{hours}:{minutes:00}";
    }

    private static string FormatTimeLabel(int totalMinutes, bool use24Hour)
    {
        totalMinutes = Math.Clamp(totalMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (use24Hour)
            return $"{hours:00}:{minutes:00}";

        var period = hours >= 12 ? "PM" : "AM";
        var hour12 = hours % 12;
        if (hour12 == 0)
            hour12 = 12;

        return $"{hour12}:{minutes:00} {period}";
    }

    private static string FormatHousingAddress(ProfileHousingAddress address)
    {
        if (!address.IsValid)
            return string.Empty;

        var district = address.District switch
        {
            ProfileHousingDistrict.Empyreum => "Empyreum",
            ProfileHousingDistrict.Shirogane => "Shirogane",
            ProfileHousingDistrict.LavenderBeds => "Lavender Beds",
            ProfileHousingDistrict.Goblet => "The Goblet",
            _ => "Mist"
        };

        return $"{district} - Ward {address.Ward}, Plot {address.Plot}";
    }

    private static string FormatHousingIconTooltip(ProfileHousingAddress address)
    {
        var sizeLabel = address.Size switch
        {
            ProfileHousingSize.Large => "Large",
            ProfileHousingSize.Medium => "Medium",
            _ => "Small"
        };

        var stateLabel = address.IsLocked ? "Locked" : "Unlocked";
        return $"{sizeLabel}\n{stateLabel}";
    }

    private static bool TryParseProfileColor(string? hex, out Vector4 color)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            color = default;
            return false;
        }

        try
        {
            color = UIColors.HexToRgba(hex);
            return true;
        }
        catch (Exception)
        {
            color = default;
            return false;
        }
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

    private static (Vector4? Background, Vector4? Accent) GetProfileColors(string? backgroundHex, string? accentHex)
    {
        var background = TryParseProfileColor(backgroundHex, out var backgroundColor) ? backgroundColor : (Vector4?)null;
        var accent = TryParseProfileColor(accentHex, out var accentColor) ? accentColor : (Vector4?)null;
        return (background, accent);
    }

    internal static Vector4 BlendTint(Vector4 baseColor, Vector4 accentColor, float t)
    {
        var accentTint = new Vector4(accentColor.X, accentColor.Y, accentColor.Z, baseColor.W);
        var blended = Vector4.Lerp(baseColor, accentTint, t);
        blended.W = baseColor.W;
        return blended;
    }

    internal static float BoostBlend(Vector4 accentColor, float baseT)
    {
        var brightness = MathF.Max(accentColor.X, MathF.Max(accentColor.Y, accentColor.Z));
        if (brightness <= 0.5f)
            return baseT;

        var weight = Math.Clamp((brightness - 0.5f) / 0.5f, 0f, 1f);
        return MathF.Min(1f, baseT + (1f - baseT) * weight * weight);
    }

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

        var tagBackground = BlendTint(tagBackgroundFallback, accent, BoostBlend(accent, 0.35f));
        var tagBorder = BlendTint(tagBorderFallback, accent, BoostBlend(accent, 0.6f));
        var presenceBackground = BlendTint(presenceBase, accent, BoostBlend(accent, 0.35f));
        var presenceBorderTint = BlendTint(presenceBorder, accent, BoostBlend(accent, 0.55f));
        var presenceAlertBackground = BlendTint(presenceAlert, accent, BoostBlend(accent, 0.25f));
        var presenceAlertBorderTint = BlendTint(presenceAlertBorder, accent, BoostBlend(accent, 0.5f));
        var separatorTint = BlendTint(separatorFallback, accent, BoostBlend(accent, 0.55f));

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
            // Banners can be any aspect ratio with width<=840 and height<=260
            var areaW = bannerMax.X - bannerMin.X;
            var areaH = bannerMax.Y - bannerMin.Y;
            var texW = (float)bannerTexture.Width;
            var texH = (float)bannerTexture.Height;

            var fitScale = areaW / texW;
            var renderedH = texH * fitScale;

            if (renderedH >= areaH)
            {
                // Image is taller than area: crop top/bottom
                var visibleH = areaH / fitScale;
                var uvYMin = (texH - visibleH) * 0.5f / texH;
                var uvYMax = (texH + visibleH) * 0.5f / texH;
                drawList.AddImage(bannerTexture.Handle, bannerMin, bannerMax,
                    new Vector2(0f, uvYMin), new Vector2(1f, uvYMax));
            }
            else
            {
                // Image is shorter than area: center vertically, fill background behind
                if (backgroundColor.HasValue)
                {
                    var bg = backgroundColor.Value;
                    drawList.AddRectFilled(bannerMin, bannerMax, ImGui.GetColorU32(bg));
                }

                var yOffset = (areaH - renderedH) * 0.5f;
                var imgMin = new Vector2(bannerMin.X, bannerMin.Y + yOffset);
                var imgMax = new Vector2(bannerMax.X, bannerMin.Y + yOffset + renderedH);
                drawList.AddImage(bannerTexture.Handle, imgMin, imgMax);
            }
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
        Vector2 windowPos,
        Vector2 windowSize,
        ImGuiStylePtr style,
        Vector4 backgroundColor)
    {
        var border = MathF.Max(style.WindowBorderSize, 0f);
        var min = windowPos + new Vector2(border);
        var max = windowPos + windowSize - new Vector2(border);
        if (max.X <= min.X || max.Y <= min.Y)
            return;

        drawList.AddRectFilled(min, max, ImGui.GetColorU32(backgroundColor), style.WindowRounding);
    }

    private void RenderPresenceTokens(IReadOnlyList<PresenceToken> tokens, float scale, ProfileAccentPalette palette, float? maxWidth = null)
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

        for (int i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var textSize = ImGui.CalcTextSize(token.Text);
            var tagSize = textSize + padding * 2f;

            if (cursorX > startX && cursorX + tagSize.X > startX + availWidth)
            {
                cursorX = startX;
                cursorY += rowHeight + spacingY;
                rowHeight = 0f;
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
            rowHeight = MathF.Max(rowHeight, tagSize.Y);
        }

        ImGui.SetCursorPos(new Vector2(startX, cursorY + rowHeight));
        ImGui.Dummy(new Vector2(0f, spacingY * 0.25f));
    }

    public override void OnClose()
    {
        if (!_isGroupProfile
            && !_isLightfinderContext
            && Pair is null
            && _userData is not null
            && ProfileEditorLayoutCoordinator.IsActive(_userData.UID))
        {
            ProfileEditorLayoutCoordinator.Disable(_userData.UID);
        }
        else if (_isGroupProfile
                 && _groupData is not null
                 && ProfileEditorLayoutCoordinator.IsActive(_groupData.GID))
        {
            ProfileEditorLayoutCoordinator.Disable(_groupData.GID);
        }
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
        bool DrawSupporterIcon);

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
