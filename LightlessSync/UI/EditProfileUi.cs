using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Components;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.ImGuiSeStringRenderer;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lifestream.Enums;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.User;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.UI.Style;
using LightlessSync.UI.Tags;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp.Formats;
using System.Globalization;
using System.Numerics;
using LightlessSync.Services.Profiles;

namespace LightlessSync.UI;

public partial class EditProfileUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly FileDialogManager _fileDialogManager;
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly UiSharedService _uiSharedService;
    private readonly ProfileTagService _profileTagService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly NotificationService _notificationService;
    private const string LoadingProfileDescription = "Loading Profile Data from server...";
    private const int MaxDescriptionLength = 1500;
    private static readonly Vector4 TooltipHeaderColor = new(0.85f, 0.85f, 0.9f, 1f);
    private static readonly Vector4 TooltipMacroColor = new(0.52f, 0.78f, 1f, 1f);
    private static readonly Vector4 TooltipAccentColor = new(0.98f, 0.74f, 0.36f, 1f);
    private static readonly Vector4 TooltipNoteColor = new(0.7f, 0.7f, 0.7f, 1f);

    private static readonly HashSet<string> _supportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "png",
        "jpg",
        "jpeg",
        "webp",
        "bmp"
    };
    private static readonly string[] _descriptionStyleOptions =
    {
        "Bold",
        "Italic",
        "Shadow",
        "Edge"
    };
    private static readonly string[] _descriptionStyleStateOptions =
    {
        "On",
        "Off"
    };
    private const int TimeOptionStepMinutes = 30;
    private const int TimeOptionsPerDay = (24 * 60) / TimeOptionStepMinutes;
    private const int DefaultPlayWindowStartMinutes = 19 * 60;
    private const int DefaultPlayWindowEndMinutes = (23 * 60) + 30;
    private static readonly string[] TimeFormatOptions = { "24h", "12h" };
    private static readonly string[] TimeDayShortLabels = { "M", "T", "W", "T", "F", "S", "S" };
    private static readonly string[] TimeDayFullLabels = { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" };
    private const float TimeDayBoxSize = 24f;
    private static readonly string[] TimeOptionLabels24 = BuildTimeOptionLabels(use24Hour: true);
    private static readonly string[] TimeOptionLabels12 = BuildTimeOptionLabels(use24Hour: false);
    private static readonly IReadOnlyList<KeyValuePair<int, string>> UtcOffsetOptions = BuildUtcOffsetOptions();
    private static readonly string[] UtcOffsetLabels = BuildUtcOffsetLabels();
    private const int DescriptionMacroIconColumns = 10;
    private readonly record struct DescriptionMacroIconEntry(int Id, string Name);
    private static readonly DescriptionMacroIconEntry[] DescriptionMacroIconEntries = BuildDescriptionMacroIconEntries();
    private static readonly HashSet<string> _hiddenDataCenters = new(StringComparer.OrdinalIgnoreCase)
    {
        "Beta",
        "NA Cloud DC (Beta)",
        "Shadow"
    };
    private const string _imageFileDialogFilter = "Images{.png,.jpg,.jpeg,.webp,.bmp}";
    private static readonly UiSharedService.TabOption<EditorTopSection>[] UserTopSectionOptions =
    [
        new UiSharedService.TabOption<EditorTopSection>("Guidelines", EditorTopSection.Guidelines),
        new UiSharedService.TabOption<EditorTopSection>("Profile", EditorTopSection.Profile),
        new UiSharedService.TabOption<EditorTopSection>("Vanity", EditorTopSection.Vanity),
    ];
    private static readonly UiSharedService.TabOption<EditorTopSection>[] GroupTopSectionOptions =
    [
        new UiSharedService.TabOption<EditorTopSection>("Guidelines", EditorTopSection.Guidelines),
        new UiSharedService.TabOption<EditorTopSection>("Profile", EditorTopSection.Profile),
        new UiSharedService.TabOption<EditorTopSection>("Vanity", EditorTopSection.Vanity, false),
    ];
    private static readonly UiSharedService.TabOption<ProfileSection>[] ProfileSectionOptions =
    [
        new UiSharedService.TabOption<ProfileSection>("Preview", ProfileSection.Preview),
        new UiSharedService.TabOption<ProfileSection>("Media", ProfileSection.Media),
        new UiSharedService.TabOption<ProfileSection>("Details", ProfileSection.Details),
        new UiSharedService.TabOption<ProfileSection>("Style", ProfileSection.Style),
        new UiSharedService.TabOption<ProfileSection>("Location", ProfileSection.Location),
        new UiSharedService.TabOption<ProfileSection>("Visibility", ProfileSection.Visibility),
    ];
    private readonly List<int> _tagEditorSelection;
    private int[] _profileTagIds = [];
    private readonly List<SeStringUtils.SeStringSegment> _tagPreviewSegments = new();
    private enum ProfileEditorMode
    {
        User,
        Group
    }

    private enum EditorTopSection
    {
        Guidelines,
        Profile,
        Vanity
    }

    private enum ProfileSection
    {
        Preview,
        Media,
        Details,
        Style,
        Location,
        Visibility
    }

    private ProfileEditorMode _mode = ProfileEditorMode.User;
    private EditorTopSection _selectedTopSection = EditorTopSection.Profile;
    private EditorTopSection _selectedGroupTopSection = EditorTopSection.Profile;
    private ProfileSection _selectedProfileSection = ProfileSection.Preview;
    private ProfileSection _selectedGroupProfileSection = ProfileSection.Preview;
    private GroupFullInfoDto? _groupInfo;
    private LightlessGroupProfileData? _groupProfileData;
    private bool _groupIsNsfw;
    private bool _groupIsDisabled;
    private bool _groupServerIsNsfw;
    private bool _groupServerIsDisabled;
    private bool _groupVisibilityInitialized;
    private bool _groupColorsInitialized;
    private bool _groupHousingInitialized;
    private bool _groupWorldInitialized;
    private bool _groupTimeInitialized;
    private bool _groupBackgroundEnabled;
    private bool _groupAccentEnabled;
    private Vector4 _groupBackgroundColor = DefaultProfileBackgroundFallback;
    private Vector4 _groupAccentColor = DefaultProfileAccentColor;
    private ProfileColorState? _savedGroupColors;
    private bool _groupHousingEnabled;
    private ProfileHousingDistrict _groupHousingDistrict = ProfileHousingDistrict.Mist;
    private int _groupHousingWard = 1;
    private int _groupHousingPlot = 1;
    private bool _groupHousingLocked;
    private ProfileHousingAddress? _savedGroupHousing;
    private bool _groupWorldEnabled;
    private uint _groupWorldDataCenterId;
    private ushort _groupWorldId;
    private ProfileWorldInfo? _savedGroupWorld;
    private bool _groupTimeEnabled;
    private int _groupTimeOffsetMinutes;
    private bool _groupTimeUse24Hour = true;
    private bool _groupPlayWindowEnabled;
    private int _groupPlayWindowStartMinutes = DefaultPlayWindowStartMinutes;
    private int _groupPlayWindowEndMinutes = DefaultPlayWindowEndMinutes;
    private bool _groupTimeDaysEnabled;
    private byte _groupTimeDaysMask = ProfileTimeInfo.AllDaysMask;
    private ProfileTimeInfo? _savedGroupTime;
    private byte[]? _queuedProfileImage;
    private byte[]? _queuedBannerImage;
    private readonly Vector4 _tagBackgroundColor = new(0.18f, 0.18f, 0.18f, 0.95f);
    private readonly Vector4 _tagBorderColor = DefaultProfileAccentColor;
    private const int _maxProfileTags = 12;
    private const int _availableTagsPerPage = 6;
    private int _availableTagPage;
    private readonly Dictionary<string, string> _tagSearchFilters = new(StringComparer.Ordinal);
    private UserData? _selfProfileUserData;
    private string _descriptionText = string.Empty;
    private IDalamudTextureWrap? _pfpTextureWrap;
    private IDalamudTextureWrap? _bannerTextureWrap;
    private string _profileDescription = string.Empty;
    private byte[] _profileImage = [];
    private byte[] _bannerImage = [];
    private bool _showProfileImageError = false;
    private bool _showBannerImageError = false;
    private bool _descriptionEditorOpen;
    private bool _descriptionEditorIsGroup;
    private int _descriptionCursorPos;
    private int _descriptionSelectionStart;
    private int _descriptionSelectionEnd;
    private int _pendingDescriptionCursorPos = -1;
    private bool _focusDescriptionInputNextFrame;
    private int _descriptionMacroIconId = 1;
    private bool _descriptionMacroUseIcon2;
    private string _descriptionMacroIconFilter = string.Empty;
    private string _descriptionMacroColor = "#FFFFFF";
    private string _descriptionMacroEdgeColor = "#FFFFFF";
    private Vector4 _descriptionMacroColorValue = Vector4.One;
    private Vector4 _descriptionMacroEdgeColorValue = Vector4.One;
    private int _descriptionMacroColorType;
    private int _descriptionMacroEdgeColorType;
    private int _descriptionMacroStyleIndex;
    private int _descriptionMacroStyleState;
    private string _descriptionMacroLinkUrl = "https://";
    private string _descriptionMacroLinkText = string.Empty;
    private bool _wasOpen;
    private bool _userServerIsNsfw;
    private bool _isNsfwInitialized;
    private bool _isNsfw;
    private bool _profileColorsInitialized;
    private bool _profileHousingInitialized;
    private bool _profileWorldInitialized;
    private bool _profileTimeInitialized;
    private bool _profileBackgroundEnabled;
    private bool _profileAccentEnabled;
    private Vector4 _profileBackgroundColor = DefaultProfileBackgroundFallback;
    private Vector4 _profileAccentColor = DefaultProfileAccentColor;
    private bool _profileHousingEnabled;
    private ProfileHousingDistrict _profileHousingDistrict = ProfileHousingDistrict.Mist;
    private int _profileHousingWard = 1;
    private int _profileHousingPlot = 1;
    private bool _profileHousingLocked;
    private ProfileHousingAddress? _savedProfileHousing;
    private bool _profileWorldEnabled;
    private uint _profileWorldDataCenterId;
    private ushort _profileWorldId;
    private ProfileWorldInfo? _savedProfileWorld;
    private bool _profileTimeEnabled;
    private int _profileTimeOffsetMinutes;
    private bool _profileTimeUse24Hour = true;
    private bool _profilePlayWindowEnabled;
    private int _profilePlayWindowStartMinutes = DefaultPlayWindowStartMinutes;
    private int _profilePlayWindowEndMinutes = DefaultPlayWindowEndMinutes;
    private bool _profileTimeDaysEnabled;
    private byte _profileTimeDaysMask = ProfileTimeInfo.AllDaysMask;
    private ProfileTimeInfo? _savedProfileTime;

    private Vector4 _currentBg = new(0.15f, 0.15f, 0.15f, 1f);
    private bool _textEnabled;
    private bool _glowEnabled;
    private Vector4 _textColor;
    private Vector4 _glowColor;

    private static readonly Vector4 DefaultProfileBackgroundFallback = UIColors.Get("ProfileBodyGradientTop");
    private static readonly Vector4 DefaultProfileAccentColor = new(0.35f, 0.35f, 0.35f, 0.4f);
    private Vector4 _defaultProfileBackgroundColor;
    private bool _defaultProfileBackgroundCached;

    private sealed record VanityState(bool TextEnabled, bool GlowEnabled, Vector4 TextColor, Vector4 GlowColor);
    private VanityState? _savedVanity;
    private sealed record ProfileColorState(bool BackgroundEnabled, Vector4 BackgroundColor, bool AccentEnabled, Vector4 AccentColor);
    private ProfileColorState? _savedProfileColors;

    public EditProfileUi(ILogger<EditProfileUi> logger, LightlessMediator mediator,
        ApiController apiController, UiSharedService uiSharedService, FileDialogManager fileDialogManager,
        LightlessProfileManager lightlessProfileManager, ProfileTagService profileTagService, PerformanceCollectorService performanceCollectorService,
        DalamudUtilService dalamudUtilService, NotificationService notificationService)
        : base(logger, mediator, "Lightless Sync Edit Profile###LightlessSyncEditProfileUI", performanceCollectorService)
    {
        IsOpen = false;
        var editorSize = ProfileEditorLayoutCoordinator.GetEditorSize(1f);
        Size = editorSize;
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new()
        {
            MinimumSize = editorSize,
            MaximumSize = editorSize
        };
        Flags |= ImGuiWindowFlags.NoResize;
        _apiController = apiController;
        _uiSharedService = uiSharedService;
        _fileDialogManager = fileDialogManager;
        _lightlessProfileManager = lightlessProfileManager;
        _profileTagService = profileTagService;
        _dalamudUtilService = dalamudUtilService;
        _notificationService = notificationService;
        _tagEditorSelection = new List<int>(_maxProfileTags);

        Mediator.Subscribe<GposeStartMessage>(this, (_) => { _wasOpen = IsOpen; IsOpen = false; });
        Mediator.Subscribe<GposeEndMessage>(this, (_) => IsOpen = _wasOpen);
        Mediator.Subscribe<DisconnectedMessage>(this, (_) =>
        {
            IsOpen = false;
            _selfProfileUserData = null;
        });
        Mediator.Subscribe<ClearProfileUserDataMessage>(this, (msg) =>
        {
            if (msg.UserData == null || string.Equals(msg.UserData.UID, _apiController.UID, StringComparison.Ordinal))
            {
                _pfpTextureWrap?.Dispose();
                _pfpTextureWrap = null;
            }
        });
        Mediator.Subscribe<ConnectedMessage>(this, msg =>
        {
            _selfProfileUserData = msg.Connection.User with
            {
                IsAdmin = msg.Connection.IsAdmin,
                IsModerator = msg.Connection.IsModerator,
                HasVanity = msg.Connection.HasVanity,
                TextColorHex = msg.Connection.TextColorHex,
                TextGlowColorHex = msg.Connection.TextGlowColorHex
            };
            LoadVanity();
        });
        Mediator.Subscribe<UserDecorationUpdatedMessage>(this, msg =>
        {
            if (!string.Equals(msg.UserData.UID, _apiController.UID, StringComparison.Ordinal))
            {
                return;
            }

            _selfProfileUserData = msg.UserData;
            LoadVanity();
        });
        Mediator.Subscribe<OpenGroupProfileEditorMessage>(this, msg => OpenGroupEditor(msg.Group));
    }

    private void LoadVanity()
    {
        _textEnabled = !string.IsNullOrEmpty(_apiController.TextColorHex);
        _glowEnabled = !string.IsNullOrEmpty(_apiController.TextGlowColorHex);

        _textColor = _textEnabled ? UIColors.HexToRgba(_apiController.TextColorHex!) : Vector4.One;
        _glowColor = _glowEnabled ? UIColors.HexToRgba(_apiController.TextGlowColorHex!) : Vector4.Zero;

        _savedVanity = new VanityState(_textEnabled, _glowEnabled, _textColor, _glowColor);
    }

    public override async void OnOpen()
    {
        if (_mode == ProfileEditorMode.Group)
        {
            if (_groupInfo is not null)
            {
                var scale = ImGuiHelpers.GlobalScale;
                var viewport = ImGui.GetMainViewport();
                ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);
            }
            return;
        }

        _selectedTopSection = EditorTopSection.Profile;
        _selectedProfileSection = ProfileSection.Preview;
        _isNsfwInitialized = false;
        _profileColorsInitialized = false;
        _profileHousingInitialized = false;
        _profileWorldInitialized = false;
        _profileTimeInitialized = false;

        var user = await EnsureSelfProfileUserDataAsync().ConfigureAwait(false);
        if (user is not null)
        {
            ProfileEditorLayoutCoordinator.Enable(user.UID);
            var scale = ImGuiHelpers.GlobalScale;
            var viewport = ImGui.GetMainViewport();
            ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);
            Mediator.Publish(new OpenSelfProfilePreviewMessage(user));
        }
    }

    public override void OnClose()
    {
        _descriptionEditorOpen = false;
        if (_mode == ProfileEditorMode.Group)
        {
            if (_groupInfo is not null)
            {
                ProfileEditorLayoutCoordinator.Disable(_groupInfo.Group.GID);
                Mediator.Publish(new CloseGroupProfilePreviewMessage(_groupInfo));
            }

            ResetGroupEditorState();
            _mode = ProfileEditorMode.User;
            return;
        }

        if (_selfProfileUserData is not null)
        {
            ProfileEditorLayoutCoordinator.Disable(_selfProfileUserData.UID);
            Mediator.Publish(new CloseSelfProfilePreviewMessage(_selfProfileUserData));
        }
    }

    private async Task<UserData?> EnsureSelfProfileUserDataAsync()
    {
        if (_selfProfileUserData is not null)
            return _selfProfileUserData;

        try
        {
            var connection = await _apiController.GetConnectionDtoAsync(publishConnected: false).ConfigureAwait(false);
            _selfProfileUserData = connection.User with
            {
                IsAdmin = connection.IsAdmin,
                IsModerator = connection.IsModerator,
                HasVanity = connection.HasVanity,
                TextColorHex = connection.TextColorHex,
                TextGlowColorHex = connection.TextGlowColorHex
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to acquire connection information for profile preview.");
        }

        return _selfProfileUserData;
    }

    protected override void DrawInternal()
    {
        var scale = ImGuiHelpers.GlobalScale;

        if (_mode == ProfileEditorMode.Group)
        {
            DrawGroupEditor(scale);
            DrawDescriptionEditorWindow(
                isGroup: true,
                windowTitle: "Syncshell Description Editor###LightlessSyncGroupDescriptionEditor",
                inputId: "##GroupDescriptionEditorInput",
                previewId: "##GroupDescriptionEditorPreview",
                useGameFont: false,
                previewPlaceholder: "-- Description preview --",
                canSave: !string.Equals(_descriptionText, _profileDescription, StringComparison.Ordinal),
                saveTooltip: "Apply the text above to the syncshell profile description.",
                onSave: () => _ = SubmitGroupDescription(_descriptionText),
                clearTooltip: "Remove the profile description.",
                onClear: () => _ = SubmitGroupDescription(string.Empty),
                scale: scale);
            return;
        }

        var viewport = ImGui.GetMainViewport();
        var linked = _selfProfileUserData is not null && ProfileEditorLayoutCoordinator.IsActive(_selfProfileUserData.UID);

        if (linked)
        {
            ProfileEditorLayoutCoordinator.EnsureAnchor(viewport.WorkPos, scale);

            var desiredSize = ProfileEditorLayoutCoordinator.GetEditorSize(scale);
            if (!ProfileEditorLayoutCoordinator.NearlyEquals(ImGui.GetWindowSize(), desiredSize))
                ImGui.SetWindowSize(desiredSize, ImGuiCond.Always);

            var currentPos = ImGui.GetWindowPos();
            if (IsWindowBeingDragged())
                ProfileEditorLayoutCoordinator.UpdateAnchorFromEditor(currentPos, scale);

            var desiredPos = ProfileEditorLayoutCoordinator.GetEditorPosition(scale);
            if (!ProfileEditorLayoutCoordinator.NearlyEquals(currentPos, desiredPos))
                ImGui.SetWindowPos(desiredPos, ImGuiCond.Always);
        }
        else
        {
            var defaultProfilePos = viewport.WorkPos + new Vector2(50f, 70f) * scale;
            var defaultEditorPos = defaultProfilePos + ProfileEditorLayoutCoordinator.GetEditorOffset(scale);
            ImGui.SetWindowPos(defaultEditorPos, ImGuiCond.FirstUseEver);
        }

        var profile = _lightlessProfileManager.GetLightlessUserProfile(new UserData(_apiController.UID));

        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.015f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.07f);

        using var panelBg = ImRaii.PushColor(ImGuiCol.ChildBg, accentBg);
        using var panelBorder = ImRaii.PushColor(ImGuiCol.ChildBg, accentBorder);
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
        using (var canvas = ImRaii.Child("##ProfileEditorCanvas", -Vector2.One, true))
        {
            if (canvas)
            {
                DrawMainSectionInterface(profile, scale);
            }
        }

        DrawDescriptionEditorWindow(
            isGroup: false,
            windowTitle: "Profile Description Editor###LightlessSyncProfileDescriptionEditor",
            inputId: "##ProfileDescriptionEditorInput",
            previewId: "##ProfileDescriptionEditorPreview",
            useGameFont: true,
            previewPlaceholder: "-- Description preview --",
            canSave: !string.Equals(_descriptionText, _profileDescription, StringComparison.Ordinal),
            saveTooltip: "Apply the text above to your profile.",
            onSave: () =>
            {
                _ = _apiController.UserSetProfile(new UserProfileDto(
                    new UserData(_apiController.UID),
                    Disabled: false,
                    IsNSFW: null,
                    ProfilePictureBase64: GetCurrentProfilePictureBase64(profile),
                    BannerPictureBase64: GetCurrentProfileBannerBase64(profile),
                    _descriptionText,
                    Tags: GetServerTagPayload()));
            },
            clearTooltip: "Remove the description from your profile.",
            onClear: () =>
            {
                _descriptionText = string.Empty;
                _ = _apiController.UserSetProfile(new UserProfileDto(
                    new UserData(_apiController.UID),
                    Disabled: false,
                    IsNSFW: null,
                    ProfilePictureBase64: GetCurrentProfilePictureBase64(profile),
                    BannerPictureBase64: GetCurrentProfileBannerBase64(profile),
                    Description: string.Empty,
                    Tags: GetServerTagPayload()));
            },
            scale: scale);
    }

    private void DrawGuidelinesSection(float scale)
    {
        DrawSectionHeader("Guidelines", scale);
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(1, 1)))
        {
            _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), "All users that are paired and unpaused with you will be able to see your profile pictures, tags and description.");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Other users have the possibility to report your profile for breaking the rules.");
            _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "AVOID: Anything as profile image that can be considered highly illegal or obscene (bestiality, anything that could be considered a sexual act with a minor (that includes Lalafells), etc.)");
            _uiSharedService.DrawNoteLine("!!! ", UIColors.Get("DimRed"), "AVOID: Slurs of any kind in the description that can be considered highly offensive");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "In case of valid reports from other users this can lead to disabling your profile forever or terminating your Lightless account indefinitely.");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessYellow"), "Judgement of your profile validity from reports through staff is not up to debate and the decisions to disable your profile/account permanent.");
            _uiSharedService.DrawNoteLine("! ", UIColors.Get("LightlessBlue"), "If your profile picture or profile description could be considered NSFW, enable the toggle in visibility settings.");
        }
    }

    private void DrawMainSectionInterface(LightlessUserProfileData profile, float scale)
    {
        var selected = _selectedTopSection;
        UiSharedService.Tab("##ProfileEditorTopSections", UserTopSectionOptions, ref selected);
        _selectedTopSection = selected;

        if (_selectedTopSection == EditorTopSection.Profile)
            DrawSectionRowSeparator(scale);
        else
            ImGuiHelpers.ScaledDummy(6f);

        switch (_selectedTopSection)
        {
            case EditorTopSection.Guidelines:
                DrawGuidelinesSection(scale);
                break;
            case EditorTopSection.Profile:
                DrawProfileSectionInterface(profile, scale);
                break;
            case EditorTopSection.Vanity:
                DrawVanitySectionInterface(scale);
                break;
        }
    }

    private void DrawProfileSectionInterface(LightlessUserProfileData profile, float scale)
    {
        if (profile.IsFlagged)
        {
            DrawSectionHeader("Moderation Status", scale);
            UiSharedService.ColorTextWrapped(profile.Description, ImGuiColors.DalamudRed);
            return;
        }

        SyncProfileState(profile);

        var section = _selectedProfileSection;
        UiSharedService.Tab("##ProfileEditorProfileSections", ProfileSectionOptions, ref section);
        _selectedProfileSection = section;

        ImGuiHelpers.ScaledDummy(6f);

        switch (_selectedProfileSection)
        {
            case ProfileSection.Preview:
                DrawSectionHeader("Profile Preview", scale);
                DrawProfileSnapshot(profile, scale);
                break;
            case ProfileSection.Media:
                DrawSectionHeader("Profile Image", scale);
                DrawProfileImageControls(profile);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Banner", scale);
                DrawProfileBannerControls(profile);
                break;
            case ProfileSection.Details:
                DrawSectionHeader("Profile Description", scale);
                DrawProfileDescriptionEditor(profile, scale);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Tags", scale);
                DrawProfileTagsEditor(profile, scale);
                break;
            case ProfileSection.Style:
                DrawSectionHeader("Profile Colors", scale);
                if (_profileColorsInitialized)
                    DrawProfileColorControls(scale);
                break;
            case ProfileSection.Location:
                DrawSectionHeader("World/Server", scale);
                DrawProfileWorldControls(scale);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Time Zone", scale);
                DrawProfileTimeControls(scale);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("House Address", scale);
                DrawProfileHousingControls(scale);
                break;
            case ProfileSection.Visibility:
                DrawSectionHeader("Visibility", scale);
                DrawProfileVisibilityControls();
                break;
        }
    }

    private void DrawProfileSnapshot(LightlessUserProfileData profile, float scale)
    {
        var bannerHeight = 140f * scale;
        DrawBannerPreviewCore("##ProfileBannerPreview", _bannerTextureWrap, bannerHeight, "No Profile Banner", scale);

        ImGui.Dummy(new Vector2(0f, 6f * scale));

        DrawProfileImagePreviewCore("##ProfileImagePlaceholder", _pfpTextureWrap, 150f, "No Profile Picture", scale);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        DrawDescriptionPreviewCore(
            "##CurrentProfileDescription",
            profile.Description,
            "-- No description --",
            120f * scale,
            scale,
            useGameFont: true);
    }

    private void DrawBannerPreviewCore(string childId, IDalamudTextureWrap? texture, float height, string emptyText, float scale)
    {
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
        using (var child = ImRaii.Child(childId, new Vector2(-1f, height), true))
        {
            if (child)
            {
                if (texture != null)
                {
                    var childSize = ImGui.GetWindowSize();
                    var padding = ImGui.GetStyle().WindowPadding;
                    var contentSize = new Vector2(
                        MathF.Max(childSize.X - padding.X * 2f, 1f),
                        MathF.Max(childSize.Y - padding.Y * 2f, 1f));

                    var imageSize = ImGuiHelpers.ScaledVector2(texture.Width, texture.Height);
                    if (imageSize.X > contentSize.X || imageSize.Y > contentSize.Y)
                    {
                        var ratio = MathF.Min(contentSize.X / MathF.Max(imageSize.X, 1f), contentSize.Y / MathF.Max(imageSize.Y, 1f));
                        imageSize *= ratio;
                    }

                    var offset = new Vector2(
                        MathF.Max((contentSize.X - imageSize.X) * 0.5f, 0f),
                        MathF.Max((contentSize.Y - imageSize.Y) * 0.5f, 0f));
                    ImGui.SetCursorPos(padding + offset);
                    ImGui.Image(texture.Handle, imageSize);
                }
                else
                {
                    ImGui.TextColored(UIColors.Get("LightlessPurple"), emptyText);
                }
            }
        }
    }

    private void DrawProfileImagePreviewCore(string childId, IDalamudTextureWrap? texture, float maxEdge, string emptyText, float scale)
    {
        if (texture != null)
        {
            var size = ImGuiHelpers.ScaledVector2(texture.Width, texture.Height);
            var scaledMaxEdge = maxEdge * scale;
            if (size.X > scaledMaxEdge || size.Y > scaledMaxEdge)
            {
                var ratio = MathF.Min(scaledMaxEdge / MathF.Max(size.X, 1f), scaledMaxEdge / MathF.Max(size.Y, 1f));
                size *= ratio;
            }

            ImGui.Image(texture.Handle, size);
        }
        else
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
            using (var child = ImRaii.Child(childId, new Vector2(maxEdge * scale, maxEdge * scale), true))
            {
                if (child)
                {
                    ImGui.TextColored(UIColors.Get("LightlessPurple"), emptyText);
                }
            }
        }
    }

    private void DrawDescriptionPreviewCore(string childId, string? description, string emptyText, float height, float scale, bool useGameFont)
    {
        void DrawContent()
        {
            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
            using (var child = ImRaii.Child(childId, new Vector2(-1f, height), true))
            {
                if (child)
                {
                    var hasDescription = !string.IsNullOrWhiteSpace(description);
                    using (ImRaiiScope.TextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X))
                    {
                        if (!hasDescription)
                        {
                            ImGui.TextDisabled(emptyText);
                        }
                        else if (!SeStringUtils.TryRenderSeStringMarkupAtCursor(description!))
                        {
                            UiSharedService.TextWrapped(description!);
                        }
                    }
                }
            }
        }

        if (useGameFont)
        {
            using (_uiSharedService.GameFont.Push())
            {
                DrawContent();
            }
        }
        else
        {
            DrawContent();
        }
    }

    private void DrawImageControlsCore(
        string noteText,
        string uploadText,
        string uploadTooltip,
        string clearText,
        string clearTooltip,
        bool showError,
        string errorText,
        Action onUpload,
        Action onClear)
    {
        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), noteText);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileUpload, uploadText))
            onUpload();
        UiSharedService.AttachToolTip(uploadTooltip);

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, clearText))
            onClear();
        UiSharedService.AttachToolTip(clearTooltip);

        if (showError)
            UiSharedService.ColorTextWrapped(errorText, ImGuiColors.DalamudRed);
    }

    private void DrawDescriptionHeader(string text, bool disabled)
    {
        if (disabled)
            ImGui.TextDisabled(text);
        else
            ImGui.TextUnformatted(text);

        ImGui.SameLine();
        DrawDescriptionMacroHelpMarker();
    }

    private void DrawDescriptionMacroHelpMarker()
    {
        using (ImRaii.PushFont(UiBuilder.IconFont))
        {
            ImGui.TextDisabled(FontAwesomeIcon.InfoCircle.ToIconString());
        }
        if (!ImGui.IsItemHovered())
            return;

        ImGui.BeginTooltip();
        ImGui.TextColored(TooltipHeaderColor, "SeString markup");
        ImGui.Spacing();

        DrawMacroTooltipLine(TooltipMacroColor, "<br> / <->", "Line break / soft hyphen (Enter inserts <br>).");
        DrawMacroTooltipLine(TooltipMacroColor, "<icon(99)> / <icon2(99)>", "Game icons by numeric id.");

        DrawMacroTooltipLine(TooltipAccentColor, "<color(0xAARRGGBB)>text<color(stackcolor)>", "Text color.");
        DrawMacroTooltipLine(TooltipAccentColor, "<edgecolor(0xAARRGGBB)>text<edgecolor(stackcolor)>", "Text Outline color.");
        DrawMacroTooltipLine(TooltipAccentColor, "<colortype(n)> / <edgecolortype(n)>", "Palette indices.");

        DrawMacroTooltipLine(TooltipMacroColor, "<bold(1|0)> <italic(1|0)> <shadow(1|0)> <edge(1|0)>", "Style toggles.");
        DrawMacroTooltipLine(TooltipMacroColor, "<link(0x0E,0,0,0,[\"text\",\"https://\"])>label<link(0xCE)>", "Clickable link.");

        ImGui.EndTooltip();
    }

    private static void DrawMacroTooltipLine(Vector4 macroColor, string macroText, string description)
    {
        ImGui.TextColored(macroColor, macroText);
        ImGui.SameLine();
        ImGui.TextUnformatted(description);
    }

    private void DrawDescriptionInput(string inputId, ref string text, int maxLength, Vector2 size, bool useGameFont, Vector2? framePadding = null)
    {
        if (framePadding.HasValue)
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, framePadding.Value);

        if (_focusDescriptionInputNextFrame)
        {
            ImGui.SetKeyboardFocusHere();
            _focusDescriptionInputNextFrame = false;
        }

        if (useGameFont)
        {
            using (_uiSharedService.GameFont.Push())
            {
                ImGui.InputTextMultiline(inputId, ref text, maxLength, size, ImGuiInputTextFlags.CallbackAlways, DescriptionInputCallback);
            }
        }
        else
        {
            ImGui.InputTextMultiline(inputId, ref text, maxLength, size, ImGuiInputTextFlags.CallbackAlways, DescriptionInputCallback);
        }

        if (framePadding.HasValue)
            ImGui.PopStyleVar();
    }

    private void DrawDescriptionActions(
        bool canSave,
        string saveText,
        string saveTooltip,
        Action onSave,
        string clearText,
        string clearTooltip,
        Action onClear)
    {
        if (!canSave)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, saveText))
            onSave();
        UiSharedService.AttachToolTip(saveTooltip);

        if (!canSave)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, clearText))
            onClear();
        UiSharedService.AttachToolTip(clearTooltip);
    }


    private void DrawProfileImageControls(LightlessUserProfileData profile)
    {
        DrawImageControlsCore(
            "Profile pictures must be 512x512 and under 2 MiB.", "Upload new profile picture",
            "Select an image up to 512x512 pixels and <= 2 MiB (PNG/JPG/JPEG/WEBP/BMP).",
            "Clear profile picture", "Remove your current profile picture.",
            _showProfileImageError,
            "Your profile picture must be no larger than 512x512 pixels and under 2 MiB.",
            () =>
            {
                var existingBanner = GetCurrentProfileBannerBase64(profile);
                _fileDialogManager.OpenFileDialog("Select new Profile picture", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success)
                        return;
                    _ = Task.Run(async () =>
                    {
                        var fileContent = await TryReadValidatedImageAsync(file, 512, 512, () => _showProfileImageError = true).ConfigureAwait(false);
                        if (fileContent is null)
                            return;

                        _showProfileImageError = false;
                        var currentTags = GetServerTagPayload();
                        _queuedProfileImage = fileContent;
                        await _apiController.UserSetProfile(new UserProfileDto(
                            new UserData(_apiController.UID),
                            Disabled: false,
                            IsNSFW: null,
                            ProfilePictureBase64: Convert.ToBase64String(fileContent),
                            BannerPictureBase64: existingBanner,
                            Description: null,
                            Tags: currentTags)).ConfigureAwait(false);
                    });
                });
            },
            () =>
            {
                _ = _apiController.UserSetProfile(new UserProfileDto(
                    new UserData(_apiController.UID),
                    Disabled: false,
                    IsNSFW: null,
                    ProfilePictureBase64: string.Empty,
                    BannerPictureBase64: GetCurrentProfileBannerBase64(profile),
                    Description: null,
                    Tags: GetServerTagPayload()));
            });
    }

    private void DrawProfileBannerControls(LightlessUserProfileData profile)
    {
        DrawImageControlsCore(
            "Profile banners must be 840x260 and under 2 MiB.", "Upload new profile banner",
            "Select an image up to 840x260 pixels and <= 2 MiB (PNG/JPG/JPEG/WEBP/BMP).",
            "Clear profile banner", "Remove your current profile banner.",
            _showBannerImageError,
            "Your banner image must be no larger than 840x260 pixels and under 2 MiB.",
            () =>
            {
                var existingProfile = GetCurrentProfilePictureBase64(profile);
                _fileDialogManager.OpenFileDialog("Select new Profile banner", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success)
                        return;
                    _ = Task.Run(async () =>
                    {
                        var fileContent = await TryReadValidatedImageAsync(file, 840, 260, () => _showBannerImageError = true).ConfigureAwait(false);
                        if (fileContent is null)
                            return;

                        _showBannerImageError = false;
                        var currentTags = GetServerTagPayload();
                        await _apiController.UserSetProfile(new UserProfileDto(
                            new UserData(_apiController.UID),
                            Disabled: false,
                            IsNSFW: null,
                            ProfilePictureBase64: existingProfile,
                            BannerPictureBase64: Convert.ToBase64String(fileContent),
                            Description: null,
                            Tags: currentTags)).ConfigureAwait(false);
                    });
                });
            },
            () =>
            {
                _ = _apiController.UserSetProfile(new UserProfileDto(
                    new UserData(_apiController.UID),
                    Disabled: false,
                    IsNSFW: null,
                    ProfilePictureBase64: GetCurrentProfilePictureBase64(profile),
                    BannerPictureBase64: string.Empty,
                    Description: null,
                    Tags: GetServerTagPayload()));
            });
    }

    private void DrawProfileDescriptionEditor(LightlessUserProfileData profile, float scale)
    {
        DrawDescriptionHeader($"Description {_descriptionText.Length}/{MaxDescriptionLength}", disabled: false);
        DrawDescriptionEditorLauncher(isGroup: false, scale);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Preview");
        DrawDescriptionPreviewCore(
            "##profileDescriptionPreviewInline",
            _descriptionText,
            "-- Description preview --",
            120f * scale,
            scale,
            useGameFont: true);
    }

    private void DrawProfileTagsEditor(LightlessUserProfileData profile, float scale)
    {
        DrawTagEditor(
            scale,
            contextPrefix: "user",
            saveTooltip: "Apply the selected tags to your profile.",
            submitAction: payload => _apiController.UserSetProfile(new UserProfileDto(
                new UserData(_apiController.UID),
                Disabled: false,
                IsNSFW: null,
                ProfilePictureBase64: GetCurrentProfilePictureBase64(profile),
                BannerPictureBase64: GetCurrentProfileBannerBase64(profile),
                Description: null,
                Tags: payload)),
            allowReorder: true,
            sortPayloadBeforeSubmit: false);
    }

    private void DrawProfileColorControls(float scale)
    {
        DrawProfileColorControlsCore(
            "profile",
            ref _profileBackgroundEnabled,
            ref _profileBackgroundColor,
            ref _profileAccentEnabled,
            ref _profileAccentColor,
            ref _savedProfileColors,
            SubmitProfileColors,
            ApplyProfileColorState,
            UpdateLiveProfileColors,
            scale);
    }

    private void DrawProfileWorldControls(float scale)
    {
        DrawWorldControlsCore(
            "profile",
            ref _profileWorldEnabled,
            ref _profileWorldDataCenterId,
            ref _profileWorldId,
            ref _savedProfileWorld,
            SubmitProfileWorldInfo,
            UpdateLiveProfileWorldInfo,
            scale);
    }

    private void DrawProfileTimeControls(float scale)
    {
        DrawTimeControlsCore(
            "profile",
            ref _profileTimeEnabled,
            ref _profileTimeOffsetMinutes,
            ref _profileTimeUse24Hour,
            ref _profilePlayWindowEnabled,
            ref _profilePlayWindowStartMinutes,
            ref _profilePlayWindowEndMinutes,
            ref _profileTimeDaysEnabled,
            ref _profileTimeDaysMask,
            ref _savedProfileTime,
            SubmitProfileTimeInfo,
            UpdateLiveProfileTimeInfo,
            scale);
    }

    private void DrawProfileHousingControls(float scale)
    {
        DrawHousingControlsCore(
            "profile",
            ref _profileHousingEnabled,
            ref _profileHousingDistrict,
            ref _profileHousingWard,
            ref _profileHousingPlot,
            ref _profileHousingLocked,
            ref _savedProfileHousing,
            SubmitProfileHousingAddress,
            UpdateLiveProfileHousingAddress,
            scale);
    }

    private void SubmitProfileWorldInfo(ProfileWorldInfo? worldInfo)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        var payload = worldInfo.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileWorldDto(worldInfo.Value.DataCenterId, worldInfo.Value.WorldId)
            : new LightlessSync.API.Dto.Profile.ProfileWorldDto(null, null);

        _ = _apiController.UserSetProfile(new UserProfileDto(
            new UserData(_apiController.UID),
            Disabled: false,
            IsNSFW: null,
            ProfilePictureBase64: null,
            BannerPictureBase64: null,
            Description: null,
            Tags: null,
            World: payload));
    }

    private void SubmitProfileTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        var payload = timeInfo.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileTimeDto(
                timeInfo.Value.UtcOffsetMinutes,
                timeInfo.Value.Use24Hour,
                timeInfo.Value.HasPlayWindow,
                timeInfo.Value.PlayWindowStartMinutes,
                timeInfo.Value.PlayWindowEndMinutes,
                timeInfo.Value.HasDayAvailability,
                timeInfo.Value.AvailableDaysMask)
            : new LightlessSync.API.Dto.Profile.ProfileTimeDto();

        _ = _apiController.UserSetProfile(new UserProfileDto(
            new UserData(_apiController.UID),
            Disabled: false,
            IsNSFW: null,
            ProfilePictureBase64: null,
            BannerPictureBase64: null,
            Description: null,
            Tags: null,
            Time: payload));
    }

    private void SubmitProfileHousingAddress(ProfileHousingAddress? address)
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        var payload = address.HasValue
            ? new LightlessSync.API.Dto.Profile.ProfileHousingDto(
                (int)address.Value.District,
                address.Value.Ward,
                address.Value.Plot,
                address.Value.IsLocked)
            : new LightlessSync.API.Dto.Profile.ProfileHousingDto();

        _ = _apiController.UserSetProfile(new UserProfileDto(
            new UserData(_apiController.UID),
            Disabled: false,
            IsNSFW: null,
            ProfilePictureBase64: null,
            BannerPictureBase64: null,
            Description: null,
            Tags: null,
            Housing: payload));
    }

    private void UpdateLiveProfileWorldInfo(ProfileWorldInfo? worldInfo)
    {
        if (_selfProfileUserData is null && string.IsNullOrEmpty(_apiController.UID))
            return;

        var userData = _selfProfileUserData ?? new UserData(_apiController.UID);
        _lightlessProfileManager.UpdateProfileWorldInfo(userData, worldInfo);
    }

    private void UpdateLiveProfileTimeInfo(ProfileTimeInfo? timeInfo)
    {
        if (_selfProfileUserData is null && string.IsNullOrEmpty(_apiController.UID))
            return;

        var userData = _selfProfileUserData ?? new UserData(_apiController.UID);
        _lightlessProfileManager.UpdateProfileTimeInfo(userData, timeInfo);
    }

    private void UpdateLiveProfileHousingAddress(ProfileHousingAddress? address)
    {
        if (_selfProfileUserData is null && string.IsNullOrEmpty(_apiController.UID))
            return;

        var userData = _selfProfileUserData ?? new UserData(_apiController.UID);
        _lightlessProfileManager.UpdateProfileHousingAddress(userData, address);
    }

    private void DrawWorldControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref uint dataCenterId,
        ref ushort worldId,
        ref ProfileWorldInfo? savedInfo,
        Action<ProfileWorldInfo?> saveAction,
        Action<ProfileWorldInfo?> liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;
        if (DrawCheckboxRow("Show data center & world", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled)
                EnsureWorldDefaults(ref dataCenterId, ref worldId);
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        var dataCenters = BuildDataCenterOptions();
        if (dataCenters.Count == 0)
        {
            ImGui.TextDisabled("No data centers available.");
        }
        else
        {
            int dcIndex = -1;
            for (int i = 0; i < dataCenters.Count; i++)
            {
                if (dataCenters[i].Key == dataCenterId)
                {
                    dcIndex = i;
                    break;
                }
            }

            if (dcIndex < 0)
            {
                dataCenterId = dataCenters[0].Key;
                dcIndex = 0;
                liveChanged = true;
            }

            var dcLabels = dataCenters.ConvertAll(dc => dc.Value);
            ImGui.SetNextItemWidth(220f * scale);
            if (ImGui.Combo($"Data Center##{contextSuffix}DataCenter", ref dcIndex, dcLabels.ToArray(), dcLabels.Count))
            {
                dataCenterId = dataCenters[dcIndex].Key;
                liveChanged = true;
            }

            var worldOptions = BuildWorldOptions(dataCenterId);
            if (worldOptions.Count == 0)
            {
                ImGui.TextDisabled("No worlds found for selected data center.");
            }
            else
            {
                bool worldValid = false;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == worldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (worldId == 0 || !worldValid)
                {
                    worldId = worldOptions[0].Key;
                    liveChanged = true;
                }

                int worldIndex = 0;
                for (int i = 0; i < worldOptions.Count; i++)
                {
                    if (worldOptions[i].Key == worldId)
                    {
                        worldIndex = i;
                        break;
                    }
                }

                var worldLabels = worldOptions.ConvertAll(world => world.Value);
                ImGui.SetNextItemWidth(220f * scale);
                if (ImGui.Combo($"World/Server##{contextSuffix}World", ref worldIndex, worldLabels.ToArray(), worldLabels.Count))
                {
                    worldId = worldOptions[worldIndex].Key;
                    liveChanged = true;
                }
            }
        }

        ImGui.EndDisabled();

        var currentInfo = enabled && dataCenterId != 0 && worldId != 0
            ? new ProfileWorldInfo(dataCenterId, worldId)
            : (ProfileWorldInfo?)null;

        bool hasChanges = savedInfo != currentInfo;
        if (liveChanged)
            liveUpdateAction(currentInfo);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save World/Server"))
        {
            savedInfo = currentInfo;
            liveUpdateAction(currentInfo);
            saveAction(currentInfo);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (savedInfo is null)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset World/Server"))
        {
            ApplyWorldState(savedInfo, ref enabled, ref dataCenterId, ref worldId);
            liveUpdateAction(savedInfo);
        }

        if (savedInfo is null)
            ImGui.EndDisabled();
    }

    private void DrawTimeControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref int utcOffsetMinutes,
        ref bool use24Hour,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref bool daysEnabled,
        ref byte daysMask,
        ref ProfileTimeInfo? savedInfo,
        Action<ProfileTimeInfo?> saveAction,
        Action<ProfileTimeInfo?> liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;

        if (DrawCheckboxRow("Show time zone", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled)
                EnsureTimeDefaults(ref utcOffsetMinutes, ref playWindowEnabled, ref playWindowStartMinutes, ref playWindowEndMinutes, ref daysMask);
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        int offsetIndex = FindUtcOffsetIndex(utcOffsetMinutes);
        if (offsetIndex < 0 && UtcOffsetOptions.Count > 0)
        {
            utcOffsetMinutes = UtcOffsetOptions[0].Key;
            offsetIndex = 0;
            liveChanged = true;
        }

        if (UtcOffsetOptions.Count == 0)
        {
            ImGui.TextDisabled("No UTC offsets available.");
        }
        else
        {
            ImGui.SetNextItemWidth(180f * scale);
            if (ImGui.Combo($"UTC Offset##{contextSuffix}UtcOffset", ref offsetIndex, UtcOffsetLabels, UtcOffsetLabels.Length))
            {
                utcOffsetMinutes = UtcOffsetOptions[offsetIndex].Key;
                liveChanged = true;
            }
        }
        ImGui.Dummy(new Vector2(0f, 2f * scale));
        int formatIndex = use24Hour ? 0 : 1;
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.Combo($"Time format##{contextSuffix}TimeFormat", ref formatIndex, TimeFormatOptions, TimeFormatOptions.Length))
        {
            use24Hour = formatIndex == 0;
            liveChanged = true;
        }

        if (DrawCheckboxRow("Show play time", playWindowEnabled, out var newPlayWindow))
        {
            playWindowEnabled = newPlayWindow;
            if (playWindowEnabled)
                EnsurePlayWindowDefaults(ref playWindowStartMinutes, ref playWindowEndMinutes);
            liveChanged = true;
        }

        if (playWindowEnabled)
        {
            var timeLabels = use24Hour ? TimeOptionLabels24 : TimeOptionLabels12;
            int startIndex = ClampTimeIndex(playWindowStartMinutes);
            int endIndex = ClampTimeIndex(playWindowEndMinutes);

            if (playWindowStartMinutes != startIndex * TimeOptionStepMinutes)
            {
                playWindowStartMinutes = startIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            if (playWindowEndMinutes != endIndex * TimeOptionStepMinutes)
            {
                playWindowEndMinutes = endIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            ImGui.TextUnformatted("Start");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayStart", ref startIndex, timeLabels, timeLabels.Length))
            {
                playWindowStartMinutes = startIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }

            ImGui.SameLine();
            ImGui.TextUnformatted("->");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160f * scale);
            if (ImGui.Combo($"##{contextSuffix}PlayEnd", ref endIndex, timeLabels, timeLabels.Length))
            {
                playWindowEndMinutes = endIndex * TimeOptionStepMinutes;
                liveChanged = true;
            }
            ImGui.SameLine();
            ImGui.TextUnformatted("End");
        }

        if (DrawCheckboxRow("Specify days", daysEnabled, out var newDaysEnabled))
        {
            daysEnabled = newDaysEnabled;
            daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
            liveChanged = true;
        }

        if (daysEnabled)
        {
            daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
            ImGui.Dummy(new Vector2(0f, 2f * scale));
            if (DrawTimeDayAvailabilityRow($"##{contextSuffix}DayAvailability", ref daysMask, scale))
                liveChanged = true;
        }

        ImGui.EndDisabled();

        var currentInfo = enabled
            ? new ProfileTimeInfo(utcOffsetMinutes, use24Hour, playWindowEnabled, playWindowStartMinutes, playWindowEndMinutes, daysEnabled, ProfileTimeInfo.NormalizeDaysMask(daysMask))
            : (ProfileTimeInfo?)null;

        bool hasChanges = savedInfo != currentInfo;
        if (liveChanged)
            liveUpdateAction(currentInfo);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Time Zone"))
        {
            savedInfo = currentInfo;
            liveUpdateAction(currentInfo);
            saveAction(currentInfo);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (savedInfo is null)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset Time Zone"))
        {
            ApplyTimeState(savedInfo, ref enabled, ref utcOffsetMinutes, ref use24Hour, ref playWindowEnabled, ref playWindowStartMinutes, ref playWindowEndMinutes, ref daysEnabled, ref daysMask);
            liveUpdateAction(savedInfo);
        }

        if (savedInfo is null)
            ImGui.EndDisabled();
    }

    private static int FindUtcOffsetIndex(int utcOffsetMinutes)
    {
        for (int i = 0; i < UtcOffsetOptions.Count; i++)
        {
            if (UtcOffsetOptions[i].Key == utcOffsetMinutes)
                return i;
        }

        return -1;
    }

    private static void EnsureTimeDefaults(
        ref int utcOffsetMinutes,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref byte daysMask)
    {
        if (utcOffsetMinutes < ProfileTimeInfo.MinUtcOffsetMinutes || utcOffsetMinutes > ProfileTimeInfo.MaxUtcOffsetMinutes)
            utcOffsetMinutes = 0;

        if (playWindowEnabled)
            EnsurePlayWindowDefaults(ref playWindowStartMinutes, ref playWindowEndMinutes);

        daysMask = ProfileTimeInfo.NormalizeDaysMask(daysMask);
    }

    private static void EnsurePlayWindowDefaults(ref int playWindowStartMinutes, ref int playWindowEndMinutes)
    {
        if (!ProfileTimeInfo.IsValidTime(playWindowStartMinutes))
            playWindowStartMinutes = DefaultPlayWindowStartMinutes;

        if (!ProfileTimeInfo.IsValidTime(playWindowEndMinutes))
            playWindowEndMinutes = DefaultPlayWindowEndMinutes;
    }

    private static void ApplyTimeState(
        ProfileTimeInfo? info,
        ref bool enabled,
        ref int utcOffsetMinutes,
        ref bool use24Hour,
        ref bool playWindowEnabled,
        ref int playWindowStartMinutes,
        ref int playWindowEndMinutes,
        ref bool daysEnabled,
        ref byte daysMask)
    {
        if (info.HasValue && info.Value.IsValid)
        {
            enabled = true;
            utcOffsetMinutes = info.Value.UtcOffsetMinutes;
            use24Hour = info.Value.Use24Hour;
            playWindowEnabled = info.Value.HasPlayWindow;
            playWindowStartMinutes = Math.Clamp(info.Value.PlayWindowStartMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
            playWindowEndMinutes = Math.Clamp(info.Value.PlayWindowEndMinutes, 0, ProfileTimeInfo.MaxTimeMinutes);
            daysEnabled = info.Value.HasDayAvailability;
            daysMask = daysEnabled
                ? ProfileTimeInfo.NormalizeDaysMask(info.Value.AvailableDaysMask)
                : ProfileTimeInfo.AllDaysMask;
        }
        else
        {
            enabled = false;
            utcOffsetMinutes = 0;
            use24Hour = true;
            playWindowEnabled = false;
            playWindowStartMinutes = DefaultPlayWindowStartMinutes;
            playWindowEndMinutes = DefaultPlayWindowEndMinutes;
            daysEnabled = false;
            daysMask = ProfileTimeInfo.AllDaysMask;
        }
    }

    private static int ClampTimeIndex(int minutes)
    {
        minutes = Math.Clamp(minutes, 0, ProfileTimeInfo.MaxTimeMinutes);
        var index = minutes / TimeOptionStepMinutes;
        if (index < 0)
            return 0;
        if (index >= TimeOptionsPerDay)
            return TimeOptionsPerDay - 1;
        return index;
    }

    private bool DrawTimeDayAvailabilityRow(string id, ref byte daysMask, float scale)
    {
        var style = ImGui.GetStyle();
        var drawList = ImGui.GetWindowDrawList();
        var boxSize = new Vector2(TimeDayBoxSize * scale, TimeDayBoxSize * scale);
        var borderColor = ImGui.GetColorU32(ImGuiCol.Border);
        var activeColor = ImGui.GetColorU32(UIColors.Get("LightlessPurple"));
        var inactiveFill = UIColors.Get("LightlessGrey");
        inactiveFill.W = 0.35f;
        var inactiveColor = ImGui.GetColorU32(inactiveFill);
        var textColor = ImGui.GetColorU32(ImGuiCol.Text);
        var textDisabledColor = ImGui.GetColorU32(ImGuiCol.TextDisabled);
        var changed = false;

        using (ImRaii.PushId(id))
        {
            for (int i = 0; i < TimeDayShortLabels.Length; i++)
            {
                if (i > 0)
                    ImGui.SameLine(0f, style.ItemSpacing.X);

                ImGui.InvisibleButton($"##day{i}", boxSize);
                var rectMin = ImGui.GetItemRectMin();
                var rectMax = ImGui.GetItemRectMax();

                byte dayBit = (byte)(1 << i);
                bool selected = (daysMask & dayBit) != 0;
                if (ImGui.IsItemClicked())
                {
                    daysMask = selected ? (byte)(daysMask & ~dayBit) : (byte)(daysMask | dayBit);
                    changed = true;
                    selected = !selected;
                }

                drawList.AddRectFilled(rectMin, rectMax, selected ? activeColor : inactiveColor, style.FrameRounding);
                drawList.AddRect(rectMin, rectMax, borderColor, style.FrameRounding);

                var label = TimeDayShortLabels[i];
                var textSize = ImGui.CalcTextSize(label);
                var textPos = new Vector2(
                    rectMin.X + (boxSize.X - textSize.X) * 0.5f,
                    rectMin.Y + (boxSize.Y - textSize.Y) * 0.5f);
                drawList.AddText(textPos, selected ? textColor : textDisabledColor, label);

                if (ImGui.IsItemHovered())
                {
                    var stateLabel = selected ? "Available" : "Unavailable";
                    ImGui.BeginTooltip();
                    ImGui.TextUnformatted($"{TimeDayFullLabels[i]} \u00B7 {stateLabel}");
                    ImGui.EndTooltip();
                }
            }
        }

        return changed;
    }

    private static IReadOnlyList<KeyValuePair<int, string>> BuildUtcOffsetOptions()
    {
        var entries = new List<KeyValuePair<int, string>>();
        for (int offset = ProfileTimeInfo.MinUtcOffsetMinutes; offset <= ProfileTimeInfo.MaxUtcOffsetMinutes; offset += 60)
        {
            entries.Add(new KeyValuePair<int, string>(offset, FormatUtcOffsetLabel(offset)));
        }

        return entries;
    }

    private static string[] BuildUtcOffsetLabels()
    {
        var labels = new string[UtcOffsetOptions.Count];
        for (int i = 0; i < UtcOffsetOptions.Count; i++)
            labels[i] = UtcOffsetOptions[i].Value;
        return labels;
    }

    private static string[] BuildTimeOptionLabels(bool use24Hour)
    {
        var labels = new string[TimeOptionsPerDay];
        for (int i = 0; i < TimeOptionsPerDay; i++)
        {
            var minutes = i * TimeOptionStepMinutes;
            labels[i] = FormatTimeLabel(minutes, use24Hour);
        }

        return labels;
    }

    private static string FormatUtcOffsetLabel(int utcOffsetMinutes)
    {
        var sign = utcOffsetMinutes >= 0 ? "+" : "-";
        var totalMinutes = Math.Abs(utcOffsetMinutes);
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

    private void OpenDescriptionEditor(bool isGroup)
    {
        _descriptionEditorIsGroup = isGroup;
        _descriptionEditorOpen = true;
        _descriptionCursorPos = Math.Clamp(_descriptionSelectionEnd, 0, _descriptionText.Length);
        _pendingDescriptionCursorPos = _descriptionCursorPos;
        _focusDescriptionInputNextFrame = true;
    }

    private void DrawDescriptionEditorLauncher(bool isGroup, float scale)
    {
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, "Open Description Editor"))
            OpenDescriptionEditor(isGroup);
        UiSharedService.AttachToolTip("Open a resizable editor window with macro tools and live preview.");

        ImGui.SameLine(0f, 8f * scale);
        ImGui.TextDisabled("Opens in a new window.");
    }

    private void DrawDescriptionEditorWindow(
        bool isGroup,
        string windowTitle,
        string inputId,
        string previewId,
        bool useGameFont,
        string previewPlaceholder,
        bool canSave,
        string saveTooltip,
        Action onSave,
        string clearTooltip,
        Action onClear,
        float scale)
    {
        if (!_descriptionEditorOpen || _descriptionEditorIsGroup != isGroup)
            return;

        ImGui.SetNextWindowSize(new Vector2(700f, 640f) * scale, ImGuiCond.FirstUseEver);
        if (!ImGui.Begin(windowTitle, ref _descriptionEditorOpen, ImGuiWindowFlags.NoCollapse))
        {
            ImGui.End();
            return;
        }

        DrawDescriptionHeader($"Description {_descriptionText.Length}/{MaxDescriptionLength}", disabled: false);
        DrawDescriptionMacroToolbar(scale);

        var style = ImGui.GetStyle();
        var available = ImGui.GetContentRegionAvail();
        var actionHeight = ImGui.GetFrameHeight();
        var previewLabelHeight = ImGui.GetTextLineHeight();
        var dummyHeight = 4f * scale;
        var spacing = style.ItemSpacing.Y * 5f;
        var fixedHeight = actionHeight + previewLabelHeight + (dummyHeight * 2f) + spacing;
        var remaining = MathF.Max(0f, available.Y - fixedHeight);

        var minInputHeight = 160f * scale;
        var minPreviewHeight = 120f * scale;
        var minTotal = minInputHeight + minPreviewHeight;
        if (remaining < minTotal && minTotal > 0f)
        {
            var factor = remaining / minTotal;
            minInputHeight *= factor;
            minPreviewHeight *= factor;
        }

        var inputHeight = MathF.Max(minInputHeight, remaining * 0.55f);
        var previewHeight = MathF.Max(minPreviewHeight, remaining - inputHeight);
        if (inputHeight + previewHeight > remaining)
            previewHeight = MathF.Max(0f, remaining - inputHeight);

        DrawDescriptionInput(
            inputId,
            ref _descriptionText,
            MaxDescriptionLength,
            new Vector2(-1f, inputHeight),
            useGameFont: useGameFont,
            framePadding: useGameFont ? null : new Vector2(6f, 4f) * scale);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Preview");
        DrawDescriptionPreviewCore(
            previewId,
            _descriptionText,
            previewPlaceholder,
            previewHeight,
            scale,
            useGameFont: true);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        DrawDescriptionActions(
            canSave: canSave,
            saveText: "Save Description",
            saveTooltip: saveTooltip,
            onSave: onSave,
            clearText: "Clear Description",
            clearTooltip: clearTooltip,
            onClear: onClear);

        ImGui.End();
    }

    private void DrawDescriptionMacroToolbar(float scale)
    {
        DrawMacroToolbarButton(FontAwesomeIcon.Plus, "Quick inserts", "##descQuickPopup", DrawDescriptionQuickInsertPopup);
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Images, "Insert icon macro", "##descIconPopup", () => DrawDescriptionIconPopup(scale), GetDescriptionIconPopupSize(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Palette, "Color and edge macros", "##descColorPopup", () => DrawDescriptionColorPopup(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Edit, "Style toggles", "##descStylePopup", () => DrawDescriptionStylePopup(scale));
        ImGui.SameLine();
        DrawMacroToolbarButton(FontAwesomeIcon.Link, "Insert link macro", "##descLinkPopup", () => DrawDescriptionLinkPopup(scale));
    }

    private void DrawMacroToolbarButton(FontAwesomeIcon icon, string tooltip, string popupId, Action drawPopup, Vector2? popupSize = null)
    {
        var requestedOpen = _uiSharedService.IconButton(icon);
        if (requestedOpen)
            ImGui.OpenPopup(popupId);
        UiSharedService.AttachToolTip(tooltip);

        if (popupSize.HasValue && (requestedOpen || ImGui.IsPopupOpen(popupId)))
            ImGui.SetNextWindowSize(popupSize.Value, ImGuiCond.Appearing);

        if (ImGui.BeginPopup(popupId))
        {
            drawPopup();
            ImGui.EndPopup();
        }
    }

    private void DrawDescriptionQuickInsertPopup()
    {
        if (ImGui.Selectable("Line Break (<br>)"))
        {
            TryInsertDescriptionMacro("<br>");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Soft Hyphen (<->)"))
        {
            TryInsertDescriptionMacro("<->");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Reset Color (<color(stackcolor)>)"))
        {
            TryInsertDescriptionMacro("<color(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        if (ImGui.Selectable("Reset Edge (<edgecolor(stackcolor)>)"))
        {
            TryInsertDescriptionMacro("<edgecolor(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionIconPopup(float scale)
    {
        ImGui.TextUnformatted("Icon");
        ImGui.SetNextItemWidth(200f * scale);
        ImGui.InputInt("##descIconId", ref _descriptionMacroIconId);
        if (_descriptionMacroIconId < 0)
            _descriptionMacroIconId = 0;
        ImGui.SameLine();
        ImGui.Checkbox("icon2", ref _descriptionMacroUseIcon2);

        if (_descriptionMacroIconId <= 0)
            ImGui.BeginDisabled();
        if (ImGui.Button("Insert"))
        {
            var macro = _descriptionMacroUseIcon2 ? $"<icon2({_descriptionMacroIconId})>" : $"<icon({_descriptionMacroIconId})>";
            TryInsertDescriptionMacro(macro);
            ImGui.CloseCurrentPopup();
        }
        if (_descriptionMacroIconId <= 0)
            ImGui.EndDisabled();

        ImGui.Separator();
        ImGui.TextUnformatted("Icon Browser");
        ImGui.SetNextItemWidth(220f * scale);
        ImGui.InputTextWithHint("##descIconFilter", "Filter by id or name", ref _descriptionMacroIconFilter, 64);

        var listHeight = 260f * scale;
        using var list = ImRaii.Child("##descIconList", new Vector2(0f, listHeight), true);
        if (list)
        {
            DrawDescriptionIconGrid(scale);
        }
    }

    private void DrawDescriptionIconGrid(float scale)
    {
        var filter = _descriptionMacroIconFilter?.Trim() ?? string.Empty;
        var filterActive = filter.Length > 0;
        var cellEdge = GetDescriptionIconCellEdge(scale);
        var cellSize = new Vector2(cellEdge, cellEdge);
        var columns = Math.Max(1, DescriptionMacroIconColumns);

        const ImGuiTableFlags tableFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.NoPadOuterX | ImGuiTableFlags.NoPadInnerX;
        using var table = ImRaii.Table("##descIconTable", columns, tableFlags);
        if (!table)
        {
            return;
        }

        foreach (var entry in DescriptionMacroIconEntries)
        {
            if (filterActive && !DescriptionMacroIconMatchesFilter(entry, filter))
                continue;

            ImGui.TableNextColumn();
            DrawDescriptionIconCell(entry, cellSize);
        }

    }

    private void DrawDescriptionIconCell(DescriptionMacroIconEntry entry, Vector2 cellSize)
    {
        using (ImRaii.PushId(entry.Id))
        {
            var selected = _descriptionMacroIconId == entry.Id;
            if (ImGui.Selectable("##iconCell", selected, ImGuiSelectableFlags.None, cellSize))
                _descriptionMacroIconId = entry.Id;

            var cellMin = ImGui.GetItemRectMin();
            var macro = _descriptionMacroUseIcon2 ? $"<icon2({entry.Id})>" : $"<icon({entry.Id})>";
            var font = ImGui.GetFont();
            var baseFontSize = ImGui.GetFontSize();
            var iconFontSize = MathF.Min(baseFontSize, MathF.Min(cellSize.X, cellSize.Y));
            var iconSize = new Vector2(iconFontSize, iconFontSize);
            var iconPos = cellMin + new Vector2((cellSize.X - iconSize.X) * 0.5f, (cellSize.Y - iconSize.Y) * 0.5f);
            var drawParams = new SeStringDrawParams
            {
                Font = font,
                FontSize = iconFontSize,
                Color = 0xFFFFFFFF,
                WrapWidth = float.MaxValue,
                TargetDrawList = ImGui.GetWindowDrawList(),
                ScreenOffset = iconPos
            };
            ImGuiHelpers.CompileSeStringWrapped(macro, drawParams);

            if (ImGui.IsItemHovered())
            {
                using var tooltip = ImRaii.Tooltip();
                ImGui.TextUnformatted($"{entry.Id}: {entry.Name}");
            }
        }
    }

    private static bool DescriptionMacroIconMatchesFilter(DescriptionMacroIconEntry entry, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        if (int.TryParse(filter, out var id))
            return entry.Id == id;

        return entry.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || entry.Id.ToString(CultureInfo.InvariantCulture).Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static float GetDescriptionIconCellEdge(float scale)
        => MathF.Max(28f * scale, ImGui.GetTextLineHeight() + 10f * scale);

    private static Vector2 GetDescriptionIconPopupSize(float scale)
    {
        var style = ImGui.GetStyle();
        var cellEdge = GetDescriptionIconCellEdge(scale);
        var columns = Math.Max(1, DescriptionMacroIconColumns);
        var rowWidth = columns * cellEdge + Math.Max(0, columns - 1) * style.ItemSpacing.X + style.ScrollbarSize;
        var paddingX = style.WindowPadding.X;
        var width = rowWidth + paddingX * 4f;
        var height = 360f * scale;
        return new Vector2(width, height);
    }

    private static DescriptionMacroIconEntry[] BuildDescriptionMacroIconEntries()
    {
        var values = (BitmapFontIcon[])Enum.GetValues(typeof(BitmapFontIcon));
        var entries = new List<DescriptionMacroIconEntry>(values.Length);

        foreach (var value in values)
        {
            if (value == BitmapFontIcon.None)
                continue;

            var id = (int)value;
            if (id <= 0)
                continue;

            entries.Add(new DescriptionMacroIconEntry(id, value.ToString()));
        }

        entries.Sort((left, right) => left.Id.CompareTo(right.Id));
        return entries.ToArray();
    }

    private void DrawDescriptionColorPopup(float scale)
    {
        const ImGuiColorEditFlags pickerFlags = ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoAlpha;

        ImGui.TextUnformatted("Color");
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.InputText("##descColor", ref _descriptionMacroColor, 16))
        {
            if (TryParseMacroColorString(_descriptionMacroColor, out var parsed))
                _descriptionMacroColorValue = parsed;
        }
        ImGui.SameLine();
        var colorValue = _descriptionMacroColorValue;
        if (ImGui.ColorEdit4("##descColorPicker", ref colorValue, pickerFlags))
        {
            colorValue.W = 1f;
            _descriptionMacroColorValue = colorValue;
            _descriptionMacroColor = FormatRgbHex(colorValue);
        }
        if (ImGui.Button("Wrap Color"))
        {
            TryInsertDescriptionMacro(BuildColorMacro(_descriptionMacroColor), "<color(stackcolor)>", wrapSelection: true);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Wraps the current selection, or inserts open/close tags with the cursor between them.");
        if (ImGui.Button("Stack Color"))
        {
            TryInsertDescriptionMacro("<color(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Reverts to the previous stacked color (like closing a nested color).");

        ImGui.TextUnformatted("Edge Color");
        ImGui.SetNextItemWidth(180f * scale);
        if (ImGui.InputText("##descEdgeColor", ref _descriptionMacroEdgeColor, 16))
        {
            if (TryParseMacroColorString(_descriptionMacroEdgeColor, out var parsed))
                _descriptionMacroEdgeColorValue = parsed;
        }
        ImGui.SameLine();
        var edgeColorValue = _descriptionMacroEdgeColorValue;
        if (ImGui.ColorEdit4("##descEdgeColorPicker", ref edgeColorValue, pickerFlags))
        {
            edgeColorValue.W = 1f;
            _descriptionMacroEdgeColorValue = edgeColorValue;
            _descriptionMacroEdgeColor = FormatRgbHex(edgeColorValue);
        }
        if (ImGui.Button("Wrap Edge"))
        {
            TryInsertDescriptionMacro(BuildEdgeColorMacro(_descriptionMacroEdgeColor), "<edgecolor(stackcolor)>", wrapSelection: true);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Wraps the current selection, or inserts open/close tags with the cursor between them.");
        if (ImGui.Button("Stack Edge"))
        {
            TryInsertDescriptionMacro("<edgecolor(stackcolor)>");
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Reverts to the previous stacked edge color.");

        ImGui.Separator();
        ImGui.TextUnformatted("Palette types");
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("Uses the game UI palette indices. 0 resets to default. Indices depend on UI theme.");
        ImGui.SetNextItemWidth(90f * scale);
        ImGui.InputInt("##descColorType", ref _descriptionMacroColorType);
        if (_descriptionMacroColorType < 0)
            _descriptionMacroColorType = 0;
        ImGui.SameLine();
        if (ImGui.Button("colortype"))
        {
            TryInsertDescriptionMacro($"<colortype({_descriptionMacroColorType})>");
            ImGui.CloseCurrentPopup();
        }

        ImGui.SetNextItemWidth(90f * scale);
        ImGui.InputInt("##descEdgeColorType", ref _descriptionMacroEdgeColorType);
        if (_descriptionMacroEdgeColorType < 0)
            _descriptionMacroEdgeColorType = 0;
        ImGui.SameLine();
        if (ImGui.Button("edgecolortype"))
        {
            TryInsertDescriptionMacro($"<edgecolortype({_descriptionMacroEdgeColorType})>");
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionStylePopup(float scale)
    {
        ImGui.TextUnformatted("Style");
        ImGui.SetNextItemWidth(140f * scale);
        ImGui.Combo("##descStyle", ref _descriptionMacroStyleIndex, _descriptionStyleOptions, _descriptionStyleOptions.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(90f * scale);
        ImGui.Combo("##descStyleState", ref _descriptionMacroStyleState, _descriptionStyleStateOptions, _descriptionStyleStateOptions.Length);

        if (ImGui.Button("Insert"))
        {
            TryInsertDescriptionMacro(BuildStyleMacro(_descriptionMacroStyleIndex, _descriptionMacroStyleState));
            ImGui.CloseCurrentPopup();
        }
    }

    private void DrawDescriptionLinkPopup(float scale)
    {
        ImGui.TextUnformatted("Link");
        ImGui.SetNextItemWidth(260f * scale);
        ImGui.InputText("##descLinkUrl", ref _descriptionMacroLinkUrl, 200);
        ImGui.TextUnformatted("Text (optional)");
        ImGui.SetNextItemWidth(260f * scale);
        ImGui.InputText("##descLinkText", ref _descriptionMacroLinkText, 200);
        ImGui.SameLine();
        ImGuiComponents.HelpMarker("If optional text is added, link will be embedded into the said text.");
        if (string.IsNullOrWhiteSpace(_descriptionMacroLinkUrl))
            ImGui.BeginDisabled();
        if (ImGui.Button("Insert"))
        {
            TryInsertLinkMacro(_descriptionMacroLinkUrl, _descriptionMacroLinkText);
            ImGui.CloseCurrentPopup();
        }
        if (string.IsNullOrWhiteSpace(_descriptionMacroLinkUrl))
            ImGui.EndDisabled();
    }

    private static string BuildColorMacro(string raw)
    {
        var value = NormalizeMacroColorToArgb(raw);
        return $"<color({value})>";
    }

    private static string BuildEdgeColorMacro(string raw)
    {
        var value = NormalizeMacroColorToArgb(raw);
        return $"<edgecolor({value})>";
    }

    private static string NormalizeMacroColorToArgb(string raw)
    {
        var trimmed = raw.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return "0xFFFFFFFF";

        bool startedWith0x = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        bool startedWithHash = trimmed.StartsWith("#", StringComparison.Ordinal);
        var hex = startedWith0x ? trimmed[2..] : (startedWithHash ? trimmed[1..] : trimmed);

        if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return "0xFFFFFFFF";

        if (hex.Length == 6)
            return $"0xFF{hex}";

        if (hex.Length == 8)
        {
            if (startedWith0x)
                return $"0x{hex}";

            var argb = $"{hex[6..8]}{hex[..6]}";
            return $"0x{argb}";
        }

        return "0xFFFFFFFF";
    }

    private static string FormatRgbHex(Vector4 color)
    {
        int r = (int)(color.X * 255f);
        int g = (int)(color.Y * 255f);
        int b = (int)(color.Z * 255f);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    private static bool TryParseMacroColorString(string raw, out Vector4 color)
    {
        color = Vector4.One;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = trimmed[2..];
            if (!uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed))
                return false;

            if (hex.Length <= 6)
            {
                byte r = (byte)(parsed >> 16);
                byte g = (byte)(parsed >> 8);
                byte b = (byte)parsed;
                color = new Vector4(r / 255f, g / 255f, b / 255f, 1f);
                return true;
            }

            byte a = (byte)(parsed >> 24);
            byte rr = (byte)(parsed >> 16);
            byte gg = (byte)(parsed >> 8);
            byte bb = (byte)parsed;
            color = new Vector4(rr / 255f, gg / 255f, bb / 255f, a / 255f);
            return true;
        }

        var hexValue = trimmed.StartsWith("#", StringComparison.Ordinal) ? trimmed[1..] : trimmed;
        if (!uint.TryParse(hexValue, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedHex))
            return false;

        if (hexValue.Length == 6)
        {
            byte r = (byte)(parsedHex >> 16);
            byte g = (byte)(parsedHex >> 8);
            byte b = (byte)parsedHex;
            color = new Vector4(r / 255f, g / 255f, b / 255f, 1f);
            return true;
        }

        if (hexValue.Length == 8)
        {
            byte r = (byte)(parsedHex >> 24);
            byte g = (byte)(parsedHex >> 16);
            byte b = (byte)(parsedHex >> 8);
            byte a = (byte)parsedHex;
            color = new Vector4(r / 255f, g / 255f, b / 255f, a / 255f);
            return true;
        }

        return false;
    }

    private static string BuildStyleMacro(int styleIndex, int stateIndex)
    {
        var token = styleIndex switch
        {
            0 => "bold",
            1 => "italic",
            2 => "shadow",
            _ => "edge"
        };

        var state = stateIndex == 0 ? 1 : 0;
        return $"<{token}({state})>";
    }

    private bool TryInsertDescriptionMacro(string insert, string? close = null, bool wrapSelection = false)
    {
        if (string.IsNullOrEmpty(insert))
            return false;

        var text = _descriptionText ?? string.Empty;
        int cursor = Math.Clamp(_descriptionCursorPos, 0, text.Length);
        int start;
        int end;
        if (wrapSelection)
        {
            start = Math.Clamp(Math.Min(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
            end = Math.Clamp(Math.Max(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
            if (start == end)
            {
                start = cursor;
                end = cursor;
            }
        }
        else
        {
            start = cursor;
            end = cursor;
        }
        bool hasSelection = start != end;

        int removeLength = end - start;
        int required = insert.Length + (wrapSelection && close is not null ? close.Length : 0);

        int available = MaxDescriptionLength - (text.Length - removeLength);
        if (available < required)
            return false;

        string updated;
        int cursorPos;
        if (wrapSelection && close is not null)
        {
            if (hasSelection)
            {
                updated = text[..start] + insert + text[start..end] + close + text[end..];
                cursorPos = start + insert.Length + (end - start) + close.Length;
            }
            else
            {
                updated = text[..start] + insert + close + text[start..];
                cursorPos = start + insert.Length;
            }
        }
        else
        {
            updated = text[..start] + insert + text[end..];
            cursorPos = start + insert.Length;
        }

        _descriptionText = updated;
        _pendingDescriptionCursorPos = cursorPos;
        _descriptionSelectionStart = cursorPos;
        _descriptionSelectionEnd = cursorPos;
        _descriptionCursorPos = cursorPos;
        _focusDescriptionInputNextFrame = true;
        return true;
    }

    private bool TryInsertLinkMacro(string url, string? label)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        var text = _descriptionText ?? string.Empty;
        int cursor = Math.Clamp(_descriptionCursorPos, 0, text.Length);
        int start = Math.Clamp(Math.Min(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
        int end = Math.Clamp(Math.Max(_descriptionSelectionStart, _descriptionSelectionEnd), 0, text.Length);
        bool hasSelection = start != end;

        string selected = hasSelection ? text[start..end] : string.Empty;
        string visibleText = hasSelection ? selected : (string.IsNullOrWhiteSpace(label) ? url : label);
        string payloadLabel = string.IsNullOrWhiteSpace(label) ? (hasSelection ? selected : url) : label;
        if (string.IsNullOrWhiteSpace(payloadLabel))
            payloadLabel = url;

        string args = BuildLinkArgs(payloadLabel, url);
        string open = $"<link(0x0E,{args})>";
        const string close = "<link(0xCE)>";

        int removeLength = hasSelection ? end - start : 0;
        int required = open.Length + close.Length + visibleText.Length;
        int available = MaxDescriptionLength - (text.Length - removeLength);
        if (available < required)
            return false;

        string updated;
        int cursorPos;
        if (hasSelection)
        {
            updated = text[..start] + open + selected + close + text[end..];
            cursorPos = start + open.Length + selected.Length + close.Length;
        }
        else
        {
            updated = text[..cursor] + open + visibleText + close + text[cursor..];
            cursorPos = cursor + open.Length + visibleText.Length + close.Length;
        }

        _descriptionText = updated;
        _pendingDescriptionCursorPos = cursorPos;
        _descriptionSelectionStart = cursorPos;
        _descriptionSelectionEnd = cursorPos;
        _descriptionCursorPos = cursorPos;
        _focusDescriptionInputNextFrame = true;
        return true;
    }

    private static string BuildLinkArgs(string label, string url)
    {
        var safeLabel = EscapeMacroArgument(label);
        var safeUrl = EscapeMacroArgument(url);
        return $"0,0,0,\\[\"{safeLabel}\"\\, \"{safeUrl}\"\\]";
    }

    private static string EscapeMacroArgument(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        return value.Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("[", "\\[")
            .Replace("]", "\\]")
            .Replace(",", "\\,");
    }

    private unsafe int DescriptionInputCallback(ref ImGuiInputTextCallbackData data)
    {
        _descriptionCursorPos = data.CursorPos;
        _descriptionSelectionStart = data.SelectionStart;
        _descriptionSelectionEnd = data.SelectionEnd;

        if (_pendingDescriptionCursorPos < 0)
            return 0;

        int clampedCursor = Math.Clamp(_pendingDescriptionCursorPos, 0, data.BufTextLen);
        data.CursorPos = clampedCursor;
        data.SelectionStart = clampedCursor;
        data.SelectionEnd = clampedCursor;

        _pendingDescriptionCursorPos = -1;
        return 0;
    }

    private void EnsureWorldDefaults(ref uint dataCenterId, ref ushort worldId)
    {
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        if (worldId == 0)
        {
            var homeWorld = (ushort)_uiSharedService.WorldId;
            if (homeWorld != 0 && worldDataCenters.TryGetValue(homeWorld, out var homeDc))
            {
                worldId = homeWorld;
                dataCenterId = homeDc;
                return;
            }
        }

        if (dataCenterId == 0 || !_uiSharedService.DataCenterData.ContainsKey(dataCenterId))
        {
            var ordered = BuildDataCenterOptions();
            if (ordered.Count > 0)
                dataCenterId = ordered[0].Key;
        }

        if (dataCenterId != 0)
        {
            var worlds = BuildWorldOptions(dataCenterId);
            if (worlds.Count > 0)
            {
                bool worldValid = false;
                for (int i = 0; i < worlds.Count; i++)
                {
                    if (worlds[i].Key == worldId)
                    {
                        worldValid = true;
                        break;
                    }
                }

                if (worldId == 0 || !worldValid)
                    worldId = worlds[0].Key;
            }
        }
    }

    private List<KeyValuePair<uint, string>> BuildDataCenterOptions()
    {
        var dataCenters = _uiSharedService.DataCenterData;
        var list = new List<KeyValuePair<uint, string>>(dataCenters.Count);
        foreach (var kvp in dataCenters)
        {
            var name = kvp.Value.Trim();
            if (_hiddenDataCenters.Contains(name))
                continue;

            list.Add(new KeyValuePair<uint, string>(kvp.Key, name));
        }

        list.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.Ordinal));
        return list;
    }

    private List<KeyValuePair<ushort, string>> BuildWorldOptions(uint dataCenterId)
    {
        var worldData = _uiSharedService.WorldData;
        var worldDataCenters = _uiSharedService.WorldDataCenters;
        var list = new List<KeyValuePair<ushort, string>>();
        foreach (var kvp in worldData)
        {
            if (worldDataCenters.TryGetValue(kvp.Key, out var dcId) && dcId == dataCenterId)
                list.Add(new KeyValuePair<ushort, string>(kvp.Key, kvp.Value));
        }

        list.Sort((a, b) => string.Compare(a.Value, b.Value, StringComparison.Ordinal));
        return list;
    }

    private void DrawHousingControlsCore(
        string contextSuffix,
        ref bool enabled,
        ref ProfileHousingDistrict district,
        ref int ward,
        ref int plot,
        ref bool isLocked,
        ref ProfileHousingAddress? savedAddress,
        Action<ProfileHousingAddress?> saveAction,
        Action<ProfileHousingAddress?> liveUpdateAction,
        float scale)
    {
        bool liveChanged = false;
        if (DrawCheckboxRow("Show house address", enabled, out var newEnabled))
        {
            enabled = newEnabled;
            if (enabled && ward <= 0)
                ward = 1;
            if (enabled && plot <= 0)
                plot = 1;
            liveChanged = true;
        }

        ImGui.BeginDisabled(!enabled);

        if (DrawHousingDistrictSelector($"##{contextSuffix}HousingDistrict", ref district))
            liveChanged = true;

        var size = ProfileHousingAddress.GetSize(district, plot);
        DrawHousingSizeIndicator(size, isLocked, scale);

        if (DrawCheckboxRow("House is locked", isLocked, out var newLocked, "Toggle the locked/unlocked house icon."))
        {
            isLocked = newLocked;
            liveChanged = true;
        }

        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Ward", ref ward, 1f, 1, 30))
        {
            ward = Math.Clamp(ward, 1, 30);
            liveChanged = true;
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(120f * scale);
        if (ImGui.DragInt("Plot", ref plot, 1f, 1, 60))
        {
            plot = Math.Clamp(plot, 1, 60);
            size = ProfileHousingAddress.GetSize(district, plot);
            liveChanged = true;
        }

        if (ImGui.Button("Load your personal Estate"))
        {
            var houseId = _dalamudUtilService.GetOwnedHouse(EstateType.PersonalEstate);
            if (houseId.TerritoryTypeId != 0xFFFF)
            {
                district = ProfileHousingAddress.GetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId);
                ward = houseId.WardIndex + 1;
                plot = houseId.PlotIndex + 1;
                liveChanged = true;
            }
            else
            {
                _notificationService.ShowErrorNotification("Estate Loading failed.", "Can't load your personal estate, please retry on your homeworld.");
            }
        }

        ImGui.SameLine();

        if (ImGui.Button("Load your freecompany Estate"))
        {
            var houseId = _dalamudUtilService.GetOwnedHouse(EstateType.FreeCompanyEstate);
            if (houseId.TerritoryTypeId != 0xFFFF)
            {
                district = ProfileHousingAddress.GetDistrict((TerritoryTypeIdHousing)houseId.TerritoryTypeId);
                ward = houseId.WardIndex + 1;
                plot = houseId.PlotIndex + 1;
                liveChanged = true;
            }
            else
            {
                _notificationService.ShowErrorNotification("Estate Loading failed.", "Can't load your freecompany estate, please retry on your homeworld.");
            }
        }

        ImGui.EndDisabled();

        var currentAddress = enabled
            ? new ProfileHousingAddress(district, ward, plot, size, isLocked)
            : (ProfileHousingAddress?)null;

        bool hasChanges = savedAddress != currentAddress;
        if (liveChanged)
            liveUpdateAction(currentAddress);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save House Address"))
        {
            savedAddress = currentAddress;
            liveUpdateAction(currentAddress);
            saveAction(currentAddress);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (savedAddress is null)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset House Address"))
        {
            ApplyHousingState(savedAddress, ref enabled, ref district, ref ward, ref plot, ref isLocked);
            liveUpdateAction(savedAddress);
        }

        if (savedAddress is null)
            ImGui.EndDisabled();
    }

    private static void ApplyWorldState(
        ProfileWorldInfo? info,
        ref bool enabled,
        ref uint dataCenterId,
        ref ushort worldId)
    {
        if (info.HasValue && info.Value.IsValid)
        {
            enabled = true;
            dataCenterId = info.Value.DataCenterId;
            worldId = info.Value.WorldId;
        }
        else
        {
            enabled = false;
            dataCenterId = 0;
            worldId = 0;
        }
    }

    private static void ApplyHousingState(
        ProfileHousingAddress? address,
        ref bool enabled,
        ref ProfileHousingDistrict district,
        ref int ward,
        ref int plot,
        ref bool isLocked)
    {
        if (address.HasValue)
        {
            enabled = true;
            district = address.Value.District;
            ward = Math.Clamp(address.Value.Ward, 1, 30);
            plot = Math.Clamp(address.Value.Plot, 1, 60);
            isLocked = address.Value.IsLocked;
        }
        else
        {
            enabled = false;
            district = ProfileHousingDistrict.Mist;
            ward = 1;
            plot = 1;
            isLocked = false;
        }
    }

    private static bool DrawHousingDistrictSelector(string id, ref ProfileHousingDistrict district)
    {
        var currentIndex = district switch
        {
            ProfileHousingDistrict.Mist => 0,
            ProfileHousingDistrict.Empyreum => 1,
            ProfileHousingDistrict.Shirogane => 2,
            ProfileHousingDistrict.LavenderBeds => 3,
            ProfileHousingDistrict.Goblet => 4,
            _ => 0
        };

        var options = new[]
        {
            "Mist",
            "Empyreum",
            "Shirogane",
            "Lavender Beds",
            "The Goblet"
        };

        if (ImGui.Combo($"Residential District{id}", ref currentIndex, options, options.Length))
        {
            district = currentIndex switch
            {
                1 => ProfileHousingDistrict.Empyreum,
                2 => ProfileHousingDistrict.Shirogane,
                3 => ProfileHousingDistrict.LavenderBeds,
                4 => ProfileHousingDistrict.Goblet,
                _ => ProfileHousingDistrict.Mist
            };
            return true;
        }

        return false;
    }

    private void DrawHousingSizeIndicator(ProfileHousingSize size, bool isLocked, float scale)
    {
        ImGui.TextDisabled("House Size");
        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X * 0.5f);
        if (!DrawHousingIcon(ProfileHousingAddress.GetIconId(size, isLocked), scale))
            ImGui.Dummy(new Vector2(ImGui.GetTextLineHeight(), ImGui.GetTextLineHeight()));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemSpacing.X * 0.5f);
        ImGui.TextUnformatted(size.ToString());
    }

    private bool DrawHousingIcon(uint iconId, float scale)
    {
        if (!_uiSharedService.TryGetIcon(iconId, out var wrap) || wrap is null)
            return false;

        var iconSize = SeStringUtils.GetIconSize(wrap, scale);
        var lineHeight = ImGui.GetTextLineHeight();
        var cursor = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var yOffset = MathF.Max(0f, (lineHeight - iconSize.Y) * 0.5f);
        var min = cursor + new Vector2(0f, yOffset);
        var max = min + iconSize;
        var alpha = ImGui.GetStyle().Alpha;
        var tint = new Vector4(1f, 1f, 1f, alpha);
        drawList.AddImage(wrap.Handle, min, max, Vector2.Zero, Vector2.One, ImGui.ColorConvertFloat4ToU32(tint));
        ImGui.Dummy(new Vector2(iconSize.X, lineHeight));
        return true;
    }

    private async Task SubmitProfileColors()
    {
        if (string.IsNullOrEmpty(_apiController.UID))
            return;

        string? backgroundHex = _profileBackgroundEnabled ? UIColors.RgbaToHex(_profileBackgroundColor) : null;
        string? accentHex = _profileAccentEnabled ? UIColors.RgbaToHex(_profileAccentColor) : null;
        var payloadBackground = _profileBackgroundEnabled ? backgroundHex : string.Empty;
        var payloadAccent = _profileAccentEnabled ? accentHex : string.Empty;

        await _apiController.UserSetProfile(new UserProfileDto(
            new UserData(_apiController.UID),
            Disabled: false,
            IsNSFW: null,
            ProfilePictureBase64: null,
            BannerPictureBase64: null,
            Description: null,
            Tags: null,
            Colors: new LightlessSync.API.Dto.Profile.ProfileColorsDto(payloadBackground, payloadAccent))).ConfigureAwait(false);

        _savedProfileColors = BuildProfileColorState(_profileBackgroundEnabled, _profileBackgroundColor, _profileAccentEnabled, _profileAccentColor);
        _lightlessProfileManager.UpdateProfileColors(new UserData(_apiController.UID), backgroundHex, accentHex);
    }

    private void UpdateLiveProfileColors(bool backgroundEnabled, Vector4 backgroundColor, bool accentEnabled, Vector4 accentColor)
    {
        if (_selfProfileUserData is null && string.IsNullOrEmpty(_apiController.UID))
            return;

        var userData = _selfProfileUserData ?? new UserData(_apiController.UID);
        string? backgroundHex = backgroundEnabled ? UIColors.RgbaToHex(backgroundColor) : null;
        string? accentHex = accentEnabled ? UIColors.RgbaToHex(accentColor) : null;
        _lightlessProfileManager.UpdateProfileColors(userData, backgroundHex, accentHex);
    }

    private ProfileColorState BuildProfileColorState(bool backgroundEnabled, Vector4 backgroundColor, bool accentEnabled, Vector4 accentColor)
    {
        var normalizedBackground = backgroundEnabled ? backgroundColor : GetDefaultProfileBackgroundColor();
        var normalizedAccent = accentEnabled ? accentColor : DefaultProfileAccentColor;
        return new ProfileColorState(backgroundEnabled, normalizedBackground, accentEnabled, normalizedAccent);
    }

    private Vector4 GetDefaultProfileBackgroundColor()
    {
        if (!_defaultProfileBackgroundCached)
        {
            var styleColor = ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg];
            if (styleColor.W <= 0f)
                styleColor.W = 1f;

            _defaultProfileBackgroundColor = styleColor;
            _defaultProfileBackgroundCached = true;
        }

        return _defaultProfileBackgroundColor;
    }

    private void ApplyProfileColorState(ProfileColorState? state)
    {
        if (state is null)
            return;

        _profileBackgroundEnabled = state.BackgroundEnabled;
        _profileBackgroundColor = state.BackgroundColor;
        _profileAccentEnabled = state.AccentEnabled;
        _profileAccentColor = state.AccentColor;
    }

    private void DrawProfileColorControlsCore(
        string contextSuffix,
        ref bool backgroundEnabled,
        ref Vector4 backgroundColor,
        ref bool accentEnabled,
        ref Vector4 accentColor,
        ref ProfileColorState? savedState,
        Func<Task> submitAction,
        Action<ProfileColorState?> resetAction,
        Action<bool, Vector4, bool, Vector4> liveUpdateAction,
        float scale)
    {
        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), "Accent color affects tags, presence badges, and separators.");

        bool hasLiveChanges = false;
        if (DrawCheckboxRow("Enable background color", backgroundEnabled, out var newBackgroundEnabled))
        {
            backgroundEnabled = newBackgroundEnabled;
            if (backgroundEnabled && backgroundColor == default)
                backgroundColor = GetDefaultProfileBackgroundColor();
            hasLiveChanges = true;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!backgroundEnabled);
        if (ImGui.ColorEdit4($"Background Color##{contextSuffix}Background", ref backgroundColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
            hasLiveChanges = true;
        ImGui.EndDisabled();

        if (DrawCheckboxRow("Enable accent color", accentEnabled, out var newAccentEnabled))
        {
            accentEnabled = newAccentEnabled;
            if (accentEnabled && accentColor == default)
                accentColor = DefaultProfileAccentColor;
            hasLiveChanges = true;
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!accentEnabled);
        if (ImGui.ColorEdit4($"Accent Color##{contextSuffix}Accent", ref accentColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf))
            hasLiveChanges = true;
        if (accentEnabled && accentColor != default)
            OverdrawAccentSwatch(accentColor); // make the editor swatch match what gets rendered
        ImGui.EndDisabled();

        if (hasLiveChanges)
            liveUpdateAction(backgroundEnabled, backgroundColor, accentEnabled, accentColor);

        var currentState = BuildProfileColorState(backgroundEnabled, backgroundColor, accentEnabled, accentColor);
        bool hasChanges = savedState is null || !savedState.Equals(currentState);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, $"Save Colors##{contextSuffix}Save"))
            _ = submitAction();

        if (!hasChanges)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (savedState is null)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, $"Reset Colors##{contextSuffix}Reset"))
        {
            resetAction(savedState);
            liveUpdateAction(backgroundEnabled, backgroundColor, accentEnabled, accentColor);
        }

        if (savedState is null)
            ImGui.EndDisabled();

    }

    /// <summary>
    /// Overdraws the ColorEdit4 swatch with the blended accent color so the
    /// preview matches what profile badges actually look like.
    /// </summary>
    private static void OverdrawAccentSwatch(Vector4 accentColor)
    {
        var presenceBase = new Vector4(0.16f, 0.16f, 0.16f, 0.95f);
        var blended = StandaloneProfileUi.BlendTint(presenceBase, accentColor, StandaloneProfileUi.BoostBlend(accentColor, 0.35f));

        var swatchMin = ImGui.GetItemRectMin();
        var swatchSize = ImGui.GetFrameHeight();
        var swatchMax = swatchMin + new Vector2(swatchSize, swatchSize);
        ImGui.GetWindowDrawList().AddRectFilled(swatchMin, swatchMax, ImGui.GetColorU32(blended), ImGui.GetStyle().FrameRounding);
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

    private void DrawTagEditor(
        float scale,
        string contextPrefix,
        string saveTooltip,
        Func<int[], Task> submitAction,
        bool allowReorder,
        bool sortPayloadBeforeSubmit,
        Action<int[]>? onPayloadPrepared = null)
    {
        var tagLibrary = ProfileTagService.GetTagLibrary();
        if (tagLibrary.Count == 0)
        {
            ImGui.TextDisabled("No profile tags are available.");
            return;
        }

        var style = ImGui.GetStyle();
        var defaultTextColor = style.Colors[(int)ImGuiCol.Text];
        var defaultTextColorU32 = ImGui.GetColorU32(ImGuiCol.Text);

        var selectedCount = _tagEditorSelection.Count;
        ImGui.TextColored(UIColors.Get("LightlessBlue"), $"Selected Tags ({selectedCount}/{_maxProfileTags})");

        int? tagToRemove = null;
        int? moveUpRequest = null;
        int? moveDownRequest = null;

        if (selectedCount == 0)
        {
            ImGui.TextDisabled("-- No tags selected --");
        }
        else
        {
            var selectedFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchSame;
            var selectedTableId = $"##{contextPrefix}SelectedTagsTable";
            var columnCount = allowReorder ? 3 : 2;

            if (ImGui.BeginTable(selectedTableId, columnCount, selectedFlags))
            {
                ImGui.TableSetupColumn("Preview", ImGuiTableColumnFlags.WidthStretch, allowReorder ? 0.55f : 0.75f);
                if (allowReorder)
                    ImGui.TableSetupColumn("##order", ImGuiTableColumnFlags.WidthStretch, 0.1f);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 90f);
                ImGui.TableHeadersRow();

                for (int i = 0; i < _tagEditorSelection.Count; i++)
                {
                    var tagId = _tagEditorSelection[i];
                    if (!tagLibrary.TryGetValue(tagId, out var definition) || !definition.HasContent)
                        continue;

                    var displayName = GetTagDisplayName(definition, tagId);
                    var idLabel = $"ID {tagId}";
                    var previewSize = ProfileTagRenderer.MeasureTag(definition, scale, style, _tagBackgroundColor, _tagBorderColor, defaultTextColor, defaultTextColorU32, _tagPreviewSegments, ResolveIconWrap, _logger);
                    var textHeight = ImGui.CalcTextSize(displayName).Y + style.ItemSpacing.Y + ImGui.CalcTextSize(idLabel).Y;
                    var rowHeight = MathF.Max(previewSize.Y + style.CellPadding.Y * 2f, textHeight + style.CellPadding.Y * 2f);

                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    ImGui.TableNextColumn();
                    using (ImRaii.PushId($"{contextPrefix}-selected-tag-{tagId}-{i}"))
                        DrawCenteredTagCell(definition, scale, previewSize, rowHeight, defaultTextColor, defaultTextColorU32);
                    if (ImGui.IsItemHovered())
                    {
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted(displayName);
                        ImGui.TextDisabled(idLabel);
                        ImGui.EndTooltip();
                    }

                    if (allowReorder)
                    {
                        ImGui.TableNextColumn();
                        DrawReorderCell(contextPrefix, tagId, i, _tagEditorSelection.Count, rowHeight, scale, ref moveUpRequest, ref moveDownRequest);
                    }

                    ImGui.TableNextColumn();
                    DrawFullCellButton("Remove", UIColors.Get("DimRed"), ref tagToRemove, tagId, false, scale, rowHeight, $"{contextPrefix}-remove-{tagId}-{i}");
                }

                ImGui.EndTable();
            }
        }

        if (allowReorder)
        {
            if (moveUpRequest.HasValue && moveUpRequest.Value > 0)
            {
                var idx = moveUpRequest.Value;
                (_tagEditorSelection[idx - 1], _tagEditorSelection[idx]) = (_tagEditorSelection[idx], _tagEditorSelection[idx - 1]);
            }

            if (moveDownRequest.HasValue && moveDownRequest.Value < _tagEditorSelection.Count - 1)
            {
                var idx = moveDownRequest.Value;
                (_tagEditorSelection[idx], _tagEditorSelection[idx + 1]) = (_tagEditorSelection[idx + 1], _tagEditorSelection[idx]);
            }
        }

        if (tagToRemove.HasValue)
            _tagEditorSelection.Remove(tagToRemove.Value);

        bool limitReached = _tagEditorSelection.Count >= _maxProfileTags;
        if (limitReached)
            UiSharedService.ColorTextWrapped($"You have reached the maximum of {_maxProfileTags} tags. Remove one before adding more.", UIColors.Get("DimRed"));

        ImGui.Dummy(new Vector2(0f, 6f * scale));
        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Available Tags");

        if (!_tagSearchFilters.TryGetValue(contextPrefix, out var tagFilter))
            tagFilter = string.Empty;

        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f * scale);
        if (ImGui.InputTextWithHint($"##{contextPrefix}TagFilter", "Filter tags...", ref tagFilter, 64))
            _availableTagPage = 0;
        _tagSearchFilters[contextPrefix] = tagFilter;

        var trimmedFilter = tagFilter.Trim();
        bool hasFilter = !string.IsNullOrEmpty(trimmedFilter);

        var availableIds = new List<int>(tagLibrary.Count);
        var seenDefinitions = new HashSet<ProfileTagDefinition>();
        foreach (var kvp in tagLibrary)
        {
            var definition = kvp.Value;
            if (!definition.HasContent)
                continue;

            if (!seenDefinitions.Add(definition))
                continue;

            if (_tagEditorSelection.Contains(kvp.Key))
                continue;

            if (hasFilter && !TagMatchesFilter(definition, kvp.Key, trimmedFilter))
                continue;

            availableIds.Add(kvp.Key);
        }

        availableIds.Sort();
        int totalAvailable = availableIds.Count;
        if (totalAvailable == 0)
        {
            ImGui.TextDisabled("-- No additional tags available --");
        }
        else
        {
            int pageCount = Math.Max(1, (totalAvailable + _availableTagsPerPage - 1) / _availableTagsPerPage);
            _availableTagPage = Math.Clamp(_availableTagPage, 0, pageCount - 1);
            int start = _availableTagPage * _availableTagsPerPage;
            int end = Math.Min(totalAvailable, start + _availableTagsPerPage);

            ImGui.TextDisabled($"Page {_availableTagPage + 1}/{pageCount}");
            ImGui.SameLine();
            ImGui.BeginDisabled(_availableTagPage == 0);
            if (ImGui.SmallButton($"<##{contextPrefix}TagPagePrev"))
                _availableTagPage--;
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(_availableTagPage >= pageCount - 1);
            if (ImGui.SmallButton($">##{contextPrefix}TagPageNext"))
                _availableTagPage++;
            ImGui.EndDisabled();

            var availableFlags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchSame;
            int? tagToAdd = null;

            if (ImGui.BeginTable($"##{contextPrefix}AvailableTagsTable", 2, availableFlags))
            {
                ImGui.TableSetupColumn("Preview", ImGuiTableColumnFlags.WidthStretch, 0.75f);
                ImGui.TableSetupColumn("Actions", ImGuiTableColumnFlags.WidthFixed, 90f);
                ImGui.TableHeadersRow();

                for (int idx = start; idx < end; idx++)
                {
                    var tagId = availableIds[idx];
                    if (!tagLibrary.TryGetValue(tagId, out var definition) || !definition.HasContent)
                        continue;

                    var previewSize = ProfileTagRenderer.MeasureTag(definition, scale, style, _tagBackgroundColor, _tagBorderColor, defaultTextColor, defaultTextColorU32, _tagPreviewSegments, ResolveIconWrap, _logger);
                    var rowHeight = previewSize.Y + style.CellPadding.Y * 2f;

                    ImGui.TableNextRow(ImGuiTableRowFlags.None, rowHeight);
                    ImGui.TableNextColumn();
                    using (ImRaii.PushId($"{contextPrefix}-available-tag-{tagId}"))
                        DrawCenteredTagCell(definition, scale, previewSize, rowHeight, defaultTextColor, defaultTextColorU32);
                    if (ImGui.IsItemHovered())
                    {
                        var name = GetTagDisplayName(definition, tagId);
                        ImGui.BeginTooltip();
                        ImGui.TextUnformatted(name);
                        ImGui.TextDisabled($"ID {tagId}");
                        ImGui.EndTooltip();
                    }

                    ImGui.TableNextColumn();
                    DrawFullCellButton("Add", UIColors.Get("LightlessGreen"), ref tagToAdd, tagId, limitReached, scale, rowHeight, $"{contextPrefix}-add-{tagId}");
                }

                ImGui.EndTable();
            }

            if (tagToAdd.HasValue)
            {
                _tagEditorSelection.Add(tagToAdd.Value);
                if (_availableTagPage > 0 && (totalAvailable - 1) <= start)
                    _availableTagPage = Math.Max(0, _availableTagPage - 1);
            }
        }

        bool hasChanges = !TagsEqual(_tagEditorSelection, _profileTagIds);
        ImGui.Dummy(new Vector2(0f, 6f * scale));
        if (!hasChanges)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, $"Save Tags##{contextPrefix}"))
        {
            var payload = _tagEditorSelection.Count == 0 ? Array.Empty<int>() : _tagEditorSelection.ToArray();
            if (sortPayloadBeforeSubmit && payload.Length > 1)
                Array.Sort(payload);
            onPayloadPrepared?.Invoke(payload);
            _ = submitAction(payload);
        }

        if (!hasChanges)
            ImGui.EndDisabled();

        UiSharedService.AttachToolTip(saveTooltip);
    }

    private void DrawProfileVisibilityControls()
    {
        if (!_isNsfwInitialized)
            ImGui.BeginDisabled();

        bool changed = DrawCheckboxRow("Mark profile as NSFW", _isNsfw, out var newValue, "Enable when your profile could be considered NSFW.");

        if (changed)
            _isNsfw = newValue;

        bool visibilityChanged = _isNsfwInitialized && (_isNsfw != _userServerIsNsfw);

        if (!_isNsfwInitialized)
            ImGui.EndDisabled();

        if (!_isNsfwInitialized || !visibilityChanged)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Visibility Changes"))
        {
            _userServerIsNsfw = _isNsfw;

            _ = _apiController.UserSetProfile(new UserProfileDto(
                new UserData(_apiController.UID),
                Disabled: false,
                IsNSFW: _isNsfw,
                ProfilePictureBase64: null,
                BannerPictureBase64: null,
                Description: null,
                Tags: null));
        }

        UiSharedService.AttachToolTip("Apply the visibility toggles above.");

        if (!_isNsfwInitialized || !visibilityChanged)
            ImGui.EndDisabled();

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset") && _isNsfwInitialized)
            _isNsfw = _userServerIsNsfw;
    }

    private string? GetCurrentProfilePictureBase64(LightlessUserProfileData profile)
    {
        if (_queuedProfileImage is { Length: > 0 })
            return Convert.ToBase64String(_queuedProfileImage);

        if (!string.IsNullOrWhiteSpace(profile.Base64ProfilePicture) && !string.Equals(profile.Description, LoadingProfileDescription, StringComparison.Ordinal))
            return profile.Base64ProfilePicture;

        return _profileImage.Length > 0 ? Convert.ToBase64String(_profileImage) : null;
    }

    private string? GetCurrentProfileBannerBase64(LightlessUserProfileData profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.Base64BannerPicture) && !string.Equals(profile.Description, LoadingProfileDescription, StringComparison.Ordinal))
            return profile.Base64BannerPicture;

        return _bannerImage.Length > 0 ? Convert.ToBase64String(_bannerImage) : null;
    }


    private static bool IsSupportedImageFormat(IImageFormat? format)
    {
        if (format is null)
            return false;

        foreach (var ext in format.FileExtensions)
        {
            if (_supportedImageExtensions.Contains(ext))
                return true;
        }

        return false;
    }

    private void DrawCenteredTagCell(ProfileTagDefinition tag, float scale, Vector2 tagSize, float rowHeight, Vector4 defaultTextColor, uint defaultTextColorU32)
    {
        var style = ImGui.GetStyle();
        var cellStart = ImGui.GetCursorPos();
        var available = ImGui.GetContentRegionAvail();
        var innerHeight = MathF.Max(0f, rowHeight - style.CellPadding.Y * 2f);
        var offsetX = MathF.Max(0f, (available.X - tagSize.X) * 0.5f);
        var offsetY = MathF.Max(0f, innerHeight - tagSize.Y) * 0.5f;

        ImGui.SetCursorPos(new Vector2(cellStart.X + offsetX, cellStart.Y + style.CellPadding.Y + offsetY));
        ImGui.InvisibleButton("##tagPreview", tagSize);
        var rectMin = ImGui.GetItemRectMin();
        var drawList = ImGui.GetWindowDrawList();
        ProfileTagRenderer.RenderTag(tag, rectMin, scale, drawList, style, _tagBackgroundColor, _tagBorderColor, defaultTextColor, defaultTextColorU32, _tagPreviewSegments, ResolveIconWrap, _logger);
    }

    private void DrawReorderCell(
        string contextPrefix,
        int tagId,
        int index,
        int count,
        float rowHeight,
        float scale,
        ref int? moveUpTarget,
        ref int? moveDownTarget)
    {
        var style = ImGui.GetStyle();
        var cellStart = ImGui.GetCursorPos();
        var availableWidth = ImGui.GetContentRegionAvail().X;
        var innerHeight = MathF.Max(0f, rowHeight - style.CellPadding.Y * 2f);
        var spacing = MathF.Min(style.ItemSpacing.Y * 0.5f, innerHeight * 0.15f);
        var buttonHeight = MathF.Max(1f, (innerHeight - spacing) * 0.5f);
        var width = MathF.Max(1f, availableWidth);

        var upColor = UIColors.Get("LightlessBlue");
        using (ImRaii.PushId($"{contextPrefix}-order-{tagId}-{index}"))
        {
            ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y));
            if (ColoredButton("\u2191##tagMoveUp", upColor, new Vector2(width, buttonHeight), scale, index == 0))
                moveUpTarget = index;

            ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y + buttonHeight + spacing));
            if (ColoredButton("\u2193##tagMoveDown", upColor, new Vector2(width, buttonHeight), scale, index >= count - 1))
                moveDownTarget = index;
        }
    }

    private void DrawFullCellButton(string label, Vector4 baseColor, ref int? target, int tagId, bool disabled, float scale, float rowHeight, string idSuffix)
    {
        var style = ImGui.GetStyle();
        var cellStart = ImGui.GetCursorPos();
        var available = ImGui.GetContentRegionAvail();
        var buttonHeight = MathF.Max(1f, rowHeight - style.CellPadding.Y * 2f);

        ImGui.SetCursorPos(new Vector2(cellStart.X, cellStart.Y + style.CellPadding.Y));
        using (ImRaii.PushId(idSuffix))
        {
            if (ColoredButton(label, baseColor, new Vector2(MathF.Max(available.X, 1f), buttonHeight), scale, disabled))
                target = tagId;
        }
    }

    private static bool ColoredButton(string label, Vector4 baseColor, Vector2 size, float scale, bool disabled)
    {
        var style = ImGui.GetStyle();
        var hovered = BlendTowardsWhite(baseColor, 0.15f);
        var active = BlendTowardsWhite(baseColor, 0.3f);

        ImGui.PushStyleColor(ImGuiCol.Button, baseColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hovered);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, active);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, style.FrameRounding);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(MathF.Max(2f, style.FramePadding.X), MathF.Max(1f, style.FramePadding.Y * 0.3f)) * scale);

        ImGui.BeginDisabled(disabled);
        bool clicked = ImGui.Button(label, size);
        ImGui.EndDisabled();

        ImGui.PopStyleVar(2);
        ImGui.PopStyleColor(3);

        return clicked;
    }

    private static float Clamp01(float value)
        => value < 0f ? 0f : value > 1f ? 1f : value;

    private static Vector4 BlendTowardsWhite(Vector4 color, float amount)
    {
        var result = Vector4.Lerp(color, Vector4.One, Clamp01(amount));
        result.W = color.W;
        return result;
    }

    private static string GetTagDisplayName(ProfileTagDefinition tag, int tagId)
    {
        if (!string.IsNullOrWhiteSpace(tag.Text))
            return tag.Text!;

        if (!string.IsNullOrWhiteSpace(tag.SeStringPayload))
        {
            var stripped = SeStringUtils.StripMarkup(tag.SeStringPayload!);
            if (!string.IsNullOrWhiteSpace(stripped))
                return stripped;
        }

        return $"Tag {tagId}";
    }

    private static bool TagMatchesFilter(ProfileTagDefinition tag, int tagId, string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        if (tagId.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
            return true;

        var displayName = GetTagDisplayName(tag, tagId);
        return displayName.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private IDalamudTextureWrap? ResolveIconWrap(uint iconId)
    {
        if (_uiSharedService.TryGetIcon(iconId, out var wrap) && wrap != null)
            return wrap;
        return null;
    }

    private int[] GetServerTagPayload()
    {
        if (_profileTagIds.Length == 0)
            return Array.Empty<int>();

        var copy = new int[_profileTagIds.Length];
        Array.Copy(_profileTagIds, copy, _profileTagIds.Length);
        return copy;
    }

    private static bool TagsEqual(IReadOnlyList<int>? current, IReadOnlyList<int>? reference)
    {
        if (ReferenceEquals(current, reference))
            return true;
        if (current is null || reference is null)
            return false;
        if (current.Count != reference.Count)
            return false;

        for (int i = 0; i < current.Count; i++)
        {
            if (current[i] != reference[i])
                return false;
        }

        return true;
    }

    private void DrawVanitySectionInterface(float scale)
    {
        DrawSectionHeader("Colored UID", scale);

        var hasVanity = _apiController.HasVanity;
        if (!hasVanity)
        {
            UiSharedService.ColorTextWrapped("You do not currently have vanity access. Become a supporter to unlock these features. (If you already are, interact with the bot to update)", UIColors.Get("DimRed"));
        }

        var monoFont = UiBuilder.MonoFont;
        using (ImRaii.PushFont(monoFont))
        {
            var previewTextColor = _textEnabled ? _textColor : Vector4.One;
            var previewGlowColor = _glowEnabled ? _glowColor : Vector4.Zero;
            var seString = SeStringUtils.BuildFormattedPlayerName(_apiController.DisplayName, previewTextColor, previewGlowColor);

            var drawList = ImGui.GetWindowDrawList();
            var textSize = ImGui.CalcTextSize(seString.TextValue);
            float minWidth = 160f * ImGuiHelpers.GlobalScale;
            float paddingY = 5f * ImGuiHelpers.GlobalScale;
            float paddingX = 10f * ImGuiHelpers.GlobalScale;
            float bgWidth = Math.Max(textSize.X + paddingX * 2f, minWidth);

            var style = ImGui.GetStyle();
            var fontHeight = monoFont.FontSize > 0f ? monoFont.FontSize : ImGui.GetFontSize();
            float frameHeight = fontHeight + style.FramePadding.Y * 2f;
            float textBlockHeight = MathF.Max(frameHeight, textSize.Y);

            var cursor = ImGui.GetCursorScreenPos();
            var rectMin = cursor;
            var rectMax = rectMin + new Vector2(bgWidth, textBlockHeight + paddingY * 2f);

            float boost = Luminance.ComputeHighlight(previewTextColor, previewGlowColor);

            var baseBg = new Vector4(0.15f + boost, 0.15f + boost, 0.15f + boost, 1f);
            var bgColor = Luminance.BackgroundContrast(previewTextColor, previewGlowColor, baseBg, ref _currentBg);
            var borderColor = UIColors.Get("LightlessPurple");

            drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(bgColor), 5f);
            drawList.AddRect(rectMin, rectMax, ImGui.GetColorU32(borderColor), 5f, ImDrawFlags.None, 1.2f);

            var textOrigin = new Vector2(rectMin.X + (bgWidth - textSize.X) * 0.5f, rectMin.Y + paddingY);
            SeStringUtils.RenderSeStringWithHitbox(seString, textOrigin, monoFont);

            ImGui.Dummy(new Vector2(0f, 1.5f));
        }

        ImGui.TextColored(UIColors.Get("LightlessPurple"), "Colors");
        if (!hasVanity)
            ImGui.BeginDisabled();

        if (DrawCheckboxRow("Enable custom text color", _textEnabled, out var newTextEnabled))
            _textEnabled = newTextEnabled;

        ImGui.SameLine();
        ImGui.BeginDisabled(!_textEnabled);
        ImGui.ColorEdit4("Text Color##vanityTextColor", ref _textColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf);
        ImGui.EndDisabled();

        if (DrawCheckboxRow("Enable glow color", _glowEnabled, out var newGlowEnabled))
            _glowEnabled = newGlowEnabled;

        ImGui.SameLine();
        ImGui.BeginDisabled(!_glowEnabled);
        ImGui.ColorEdit4("Glow Color##vanityGlowColor", ref _glowColor, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.AlphaPreviewHalf);
        ImGui.EndDisabled();

        bool changed = !Equals(_savedVanity, new VanityState(_textEnabled, _glowEnabled, _textColor, _glowColor));
        if (!changed)
            ImGui.BeginDisabled();

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Vanity Changes"))
        {
            string? newText = _textEnabled ? UIColors.RgbaToHex(_textColor) : string.Empty;
            string? newGlow = _glowEnabled ? UIColors.RgbaToHex(_glowColor) : string.Empty;

            _ = _apiController.UserUpdateVanityColors(new UserVanityColorsDto(newText, newGlow));
            _savedVanity = new VanityState(_textEnabled, _glowEnabled, _textColor, _glowColor);
        }

        if (!changed)
            ImGui.EndDisabled();

        if (!hasVanity)
            ImGui.EndDisabled();
    }

    private static void DrawSectionHeader(string title, float scale)
    {
        ImGui.TextUnformatted(title);
        ImGui.Separator();
        ImGui.Dummy(new Vector2(0f, 4f * scale));
    }

    private static void DrawSectionRowSeparator(float scale)
    {
        var style = ImGui.GetStyle();
        var cursor = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        if (width <= 0f)
            width = 1f;

        var thickness = MathF.Max(1f, scale);
        var color = ImGui.GetColorU32(ImGuiCol.Separator);
        var start = new Vector2(cursor.X, cursor.Y + thickness * 0.5f);
        var end = new Vector2(cursor.X + width, start.Y);
        ImGui.GetWindowDrawList().AddLine(start, end, color, thickness);
        ImGui.Dummy(new Vector2(0f, thickness + style.ItemSpacing.Y * 0.25f));
    }

    private static bool DrawCheckboxRow(string label, bool currentValue, out bool newValue, string? tooltip = null)
    {
        bool value = currentValue;
        bool changed = UiSharedService.CheckboxWithBorder(label, ref value, UIColors.Get("LightlessPurple"), 1.5f);
        if (!string.IsNullOrEmpty(tooltip))
            UiSharedService.AttachToolTip(tooltip);

        newValue = value;
        return changed;
    }

    private void SyncProfileState(LightlessUserProfileData profile)
    {
        if (string.Equals(profile.Description, LoadingProfileDescription, StringComparison.Ordinal))
        {
            _isNsfwInitialized = false;
            _profileColorsInitialized = false;
            return;
        }

        if (!_isNsfwInitialized)
        {
            _userServerIsNsfw = profile.IsNSFW;
            _isNsfw = profile.IsNSFW;
            _isNsfwInitialized = true;
        }

        if (!_profileColorsInitialized)
        {
            if (TryParseProfileColor(profile.Colors?.BackgroundColorHex, out var backgroundColor))
            {
                _profileBackgroundEnabled = true;
                _profileBackgroundColor = backgroundColor;
            }
            else
            {
                _profileBackgroundEnabled = false;
                _profileBackgroundColor = GetDefaultProfileBackgroundColor();
            }

            if (TryParseProfileColor(profile.Colors?.AccentColorHex, out var accentColor))
            {
                _profileAccentEnabled = true;
                _profileAccentColor = accentColor;
            }
            else
            {
                _profileAccentEnabled = false;
                _profileAccentColor = DefaultProfileAccentColor;
            }

            _savedProfileColors = BuildProfileColorState(_profileBackgroundEnabled, _profileBackgroundColor, _profileAccentEnabled, _profileAccentColor);
            _profileColorsInitialized = true;
        }

        if (!_profileHousingInitialized)
        {
            _savedProfileHousing = profile.HousingAddress;
            ApplyHousingState(_savedProfileHousing, ref _profileHousingEnabled, ref _profileHousingDistrict, ref _profileHousingWard, ref _profileHousingPlot, ref _profileHousingLocked);
            _profileHousingInitialized = true;
        }

        if (!_profileWorldInitialized)
        {
            _savedProfileWorld = profile.WorldInfo;
            ApplyWorldState(_savedProfileWorld, ref _profileWorldEnabled, ref _profileWorldDataCenterId, ref _profileWorldId);
            _profileWorldInitialized = true;
        }

        if (!_profileTimeInitialized)
        {
            _savedProfileTime = profile.TimeInfo;
            ApplyTimeState(_savedProfileTime, ref _profileTimeEnabled, ref _profileTimeOffsetMinutes, ref _profileTimeUse24Hour, ref _profilePlayWindowEnabled, ref _profilePlayWindowStartMinutes, ref _profilePlayWindowEndMinutes, ref _profileTimeDaysEnabled, ref _profileTimeDaysMask);
            _profileTimeInitialized = true;
        }

        var profileBytes = profile.ImageData.Value;
        if (_pfpTextureWrap == null || !_profileImage.SequenceEqual(profileBytes))
        {
            _profileImage = profileBytes;
            _pfpTextureWrap?.Dispose();
            _pfpTextureWrap = _profileImage.Length > 0 ? _uiSharedService.LoadImage(_profileImage) : null;
            _queuedProfileImage = null;
        }

        var bannerBytes = profile.BannerImageData.Value;
        if (_bannerTextureWrap == null || !_bannerImage.SequenceEqual(bannerBytes))
        {
            _bannerImage = bannerBytes;
            _bannerTextureWrap?.Dispose();
            _bannerTextureWrap = _bannerImage.Length > 0 ? _uiSharedService.LoadImage(_bannerImage) : null;
        }

        if (!string.Equals(_profileDescription, profile.Description, StringComparison.Ordinal))
        {
            _profileDescription = profile.Description;
            _descriptionText = _profileDescription;
            _descriptionSelectionStart = _descriptionText.Length;
            _descriptionSelectionEnd = _descriptionText.Length;
            _descriptionCursorPos = _descriptionText.Length;
        }

        var serverTags = profile.Tags ?? [];
        if (!TagsEqual(serverTags, _profileTagIds))
        {
            var previous = _profileTagIds;
            _profileTagIds = serverTags.Count == 0 ? [] : [.. serverTags];

            if (TagsEqual(_tagEditorSelection, previous))
            {
                _tagEditorSelection.Clear();
                if (_profileTagIds.Length > 0)
                    _tagEditorSelection.AddRange(_profileTagIds);
            }
        }
    }

    private static bool IsWindowBeingDragged()
    {
        return ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows) && ImGui.GetIO().MouseDown[0];
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _pfpTextureWrap?.Dispose();
        _bannerTextureWrap?.Dispose();
    }
}
