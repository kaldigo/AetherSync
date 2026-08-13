using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Textures.TextureWraps;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Group;
using LightlessSync.API.Dto.Profile;
using LightlessSync.Services;
using LightlessSync.Services.Images;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.Profiles;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

public partial class EditProfileUi : WindowMediatorSubscriberBase
{
    private readonly ApiController _apiController;
    private readonly FileDialogManager _fileDialogManager;
    private readonly LightlessProfileManager _lightlessProfileManager;
    private readonly UiSharedService _uiSharedService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly NotificationService _notificationService;
    private readonly ImageAssetService _imageAssets;
    private readonly ProfileMediaClient _profileMediaClient;
    private const int MaxDescriptionLength = 1500;
    private static readonly Vector4 TooltipHeaderColor = new(0.85f, 0.85f, 0.9f, 1f);
    private static readonly Vector4 TooltipMacroColor = new(0.52f, 0.78f, 1f, 1f);
    private static readonly Vector4 TooltipAccentColor = new(0.98f, 0.74f, 0.36f, 1f);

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
    ];
    private static readonly UiSharedService.TabOption<ProfileSection>[] ProfileSectionOptions =
    [
        new UiSharedService.TabOption<ProfileSection>("Media", ProfileSection.Media),
        new UiSharedService.TabOption<ProfileSection>("Details", ProfileSection.Details),
        new UiSharedService.TabOption<ProfileSection>("Style", ProfileSection.Style),
        new UiSharedService.TabOption<ProfileSection>("Location", ProfileSection.Location),
        new UiSharedService.TabOption<ProfileSection>("Visibility", ProfileSection.Visibility),
    ];
    private readonly List<int> _tagEditorSelection;
    private int[] _profileTagIds = [];
    private readonly List<SeStringUtils.SeStringSegment> _tagPreviewSegments = [];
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
        Media,
        Details,
        Style,
        Location,
        Visibility
    }

    private ProfileEditorMode _mode = ProfileEditorMode.User;
    private int _profileOpenVersion;
    private EditorTopSection _selectedTopSection = EditorTopSection.Profile;
    private EditorTopSection _selectedGroupTopSection = EditorTopSection.Profile;
    private ProfileSection _selectedProfileSection = ProfileSection.Media;
    private ProfileSection _selectedGroupProfileSection = ProfileSection.Media;
    private GroupFullInfoDto? _groupInfo;
    private bool _groupIsNsfw;
    private bool _groupIsDisabled;
    private bool _groupServerIsNsfw;
    private bool _groupServerIsDisabled;
    private bool _groupVisibilityInitialized;
    private bool _groupProfileInitialized;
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
    private readonly Vector4 _tagBackgroundColor = new(0.18f, 0.18f, 0.18f, 0.95f);
    private readonly Vector4 _tagBorderColor = DefaultProfileAccentColor;
    private const int _maxProfileTags = 12;
    private const int _availableTagsPerPage = 6;
    private int _availableTagPage;
    private readonly Dictionary<string, string> _tagSearchFilters = new(StringComparer.Ordinal);
    private UserData? _selfProfileUserData;
    private string _descriptionText = string.Empty;
    private IDalamudTextureWrap? _portraitTexture;
    private ImageAsset _localPortraitPreviewAsset;
    private string _profileDescription = string.Empty;
    private bool _showProfileImageError = false;
    private bool _showBannerImageError = false;
    private bool _showPortraitImageError = false;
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
    private bool _editorSessionActive;
    private bool _userServerIsNsfw;
    private bool _isNsfwInitialized;
    private bool _isNsfw;
    private bool _profileColorsInitialized;
    private bool _profileLayoutInitialized;
    private ProfileLayoutMode _profileLayout;
    private ProfileLayoutMode _savedProfileLayout;
    private bool _profileOpenModeInitialized;
    private ProfileOpenMode _profileOpenMode;
    private ProfileOpenMode _savedProfileOpenMode;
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
    private readonly SemaphoreSlim _profileUpdateLock = new(1, 1);

    internal EditProfileUi(ILogger<EditProfileUi> logger, LightlessMediator mediator,
        ApiController apiController, UiSharedService uiSharedService, FileDialogManager fileDialogManager,
        LightlessProfileManager lightlessProfileManager, PerformanceCollectorService performanceCollectorService,
        DalamudUtilService dalamudUtilService, NotificationService notificationService,
        ImageAssetService imageAssets, ProfileMediaClient profileMediaClient)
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
        _dalamudUtilService = dalamudUtilService;
        _notificationService = notificationService;
        _imageAssets = imageAssets;
        _profileMediaClient = profileMediaClient;
        _tagEditorSelection = new List<int>(_maxProfileTags);

        Mediator.Subscribe<DisconnectedMessage>(this, _ => DispatchToFramework(() =>
        {
            CloseEditorSession();
            IsOpen = false;
        }));
        Mediator.Subscribe<ClearProfileUserDataMessage>(this, msg => DispatchToFramework(() =>
        {
            if (_mode == ProfileEditorMode.User
                && (msg.UserData is null || string.Equals(msg.UserData.UID, _apiController.UID, StringComparison.Ordinal)))
            {
                _portraitTexture = null;
            }
        }));
        Mediator.Subscribe<ConnectedMessage>(this, msg => DispatchToFramework(() =>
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
        }));
        Mediator.Subscribe<UserDecorationUpdatedMessage>(this, msg => DispatchToFramework(() =>
        {
            if (!string.Equals(msg.UserData.UID, _apiController.UID, StringComparison.Ordinal))
                return;

            _selfProfileUserData = msg.UserData;
            LoadVanity();
        }));
        Mediator.Subscribe<OpenGroupProfileEditorMessage>(this, msg => DispatchToFramework(() => OpenGroupEditor(msg.Group)));
        Mediator.Subscribe<ProfileEditorQuickPreviewRequestedMessage>(this, message =>
        {
            if (_mode != ProfileEditorMode.User
                || !IsOpen
                || !string.Equals(_selfProfileUserData?.UID, message.User.UID, StringComparison.Ordinal))
            {
                return;
            }

            UpdateProfilePresentationPreview();
            Mediator.Publish(new ProfileOpenRequestedMessage(message.User, Intent: ProfileOpenIntent.QuickProfile));
        });
    }

    private void DispatchToFramework(Action action)
        => _ = _dalamudUtilService.RunOnFrameworkThread(action);

    internal void ReopenEditorModals()
    {
        if (_profileImageEditorSession is not null)
            _profileImageEditorModal.Open();
        if (_portraitFrameSessionStart is not null)
            _portraitFrameEditorModal.Open();
    }

    private void LoadVanity()
    {
        _textEnabled = !string.IsNullOrEmpty(_apiController.TextColorHex);
        _glowEnabled = !string.IsNullOrEmpty(_apiController.TextGlowColorHex);

        _textColor = _textEnabled ? UIColors.HexToRgba(_apiController.TextColorHex!) : Vector4.One;
        _glowColor = _glowEnabled ? UIColors.HexToRgba(_apiController.TextGlowColorHex!) : Vector4.Zero;

        _savedVanity = new VanityState(_textEnabled, _glowEnabled, _textColor, _glowColor);
    }

    public override void OnOpen()
    {
        _editorSessionActive = true;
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

        ResetUserEditorState();

        _ = OpenSelfProfileAsync(++_profileOpenVersion);
    }

    private void ResetUserEditorState()
    {
        ReleaseLocalPortraitPreview();
        ReleaseLocalPortraitFramePreview();
        _selectedTopSection = EditorTopSection.Profile;
        _selectedProfileSection = ProfileSection.Media;
        _isNsfwInitialized = false;
        _profileColorsInitialized = false;
        _profileLayoutInitialized = false;
        _profileOpenModeInitialized = false;
        _profileHousingInitialized = false;
        _profileWorldInitialized = false;
        _profileTimeInitialized = false;
        _profileDescription = string.Empty;
        _descriptionText = string.Empty;
        _profileTagIds = [];
        _tagEditorSelection.Clear();
        _portraitTexture = null;
        _showProfileImageError = false;
        _showBannerImageError = false;
        _showPortraitImageError = false;
        _availableTagPage = 0;
        RestoreVanityState();
    }

    private void RestoreVanityState()
    {
        if (_savedVanity is not { } saved)
        {
            LoadVanity();
            return;
        }

        _textEnabled = saved.TextEnabled;
        _glowEnabled = saved.GlowEnabled;
        _textColor = saved.TextColor;
        _glowColor = saved.GlowColor;
    }

    private async Task OpenSelfProfileAsync(int openVersion)
    {
        try
        {
            var loadedUser = await GetSelfProfileUserDataAsync().ConfigureAwait(false);
            if (loadedUser is null)
            {
                return;
            }

            await _dalamudUtilService.RunOnFrameworkThread(() =>
            {
                if (openVersion != _profileOpenVersion || !IsOpen || _mode != ProfileEditorMode.User)
                {
                    return;
                }

                var user = _selfProfileUserData ?? loadedUser;
                _selfProfileUserData = user;
                ProfileEditorLayoutCoordinator.Enable(user.UID);
                ProfileEditorLayoutCoordinator.EnsureAnchor(ImGui.GetMainViewport().WorkPos, ImGuiHelpers.GlobalScale);
                Mediator.Publish(new OpenSelfProfilePreviewMessage(user));
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open the profile preview.");
        }
    }

    public override void OnClose()
        => CloseEditorSession();

    private void CloseEditorSession()
    {
        if (!_editorSessionActive)
            return;

        CloseProfileImageEditor(releaseImmediately: true);
        _editorSessionActive = false;
        _profileOpenVersion++;
        _descriptionEditorOpen = false;
        bool wasGroupEditor = _mode == ProfileEditorMode.Group;
        CloseCurrentProfilePreview();
        if (wasGroupEditor)
        {
            ResetGroupEditorState();
            _mode = ProfileEditorMode.User;
        }
    }

    private void CloseCurrentProfilePreview()
    {
        if (_mode == ProfileEditorMode.Group)
        {
            if (_groupInfo is null)
                return;

            ProfileEditorLayoutCoordinator.Disable(_groupInfo.Group.GID);
            Mediator.Publish(new CloseGroupProfilePreviewMessage(_groupInfo));
            return;
        }

        if (_selfProfileUserData is not null)
        {
            ProfileEditorLayoutCoordinator.Disable(_selfProfileUserData.UID);
            ReleaseLocalPortraitPreview();
            ReleaseLocalPortraitFramePreview();
            Mediator.Publish(new CloseSelfProfilePreviewMessage(_selfProfileUserData));
        }
    }

    private async Task<UserData?> GetSelfProfileUserDataAsync()
    {
        if (_selfProfileUserData is not null)
            return _selfProfileUserData;

        try
        {
            var connection = await _apiController.GetConnectionDto().ConfigureAwait(false);
            return connection.User with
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

        return null;
    }

    public override void PreDraw()
    {
        base.PreDraw();

        float scale = ImGuiHelpers.GlobalScale;
        Vector2 viewportOrigin = ImGui.GetMainViewport().WorkPos;
        if (IsLinkedEditor())
        {
            Vector2 position = ProfileEditorLayoutCoordinator.PrepareWindowPosition(
                LinkedProfileWindow.Editor,
                viewportOrigin,
                scale,
                ImGui.GetFrameCount(),
                ImGui.IsMouseDown(ImGuiMouseButton.Left),
                ImGui.GetIO().MouseDelta);
            ImGui.SetNextWindowPos(position, ImGuiCond.Always);
            ImGui.SetNextWindowSize(ProfileEditorLayoutCoordinator.GetEditorSize(scale), ImGuiCond.Always);
            return;
        }

        Vector2 defaultProfilePosition = viewportOrigin + new Vector2(50f, 70f) * scale;
        ImGui.SetNextWindowPos(
            defaultProfilePosition + ProfileEditorLayoutCoordinator.GetEditorOffset(scale),
            ImGuiCond.FirstUseEver);
    }

    protected override void DrawInternal()
    {
        float scale = ImGuiHelpers.GlobalScale;

        if (_mode == ProfileEditorMode.Group)
        {
            DrawGroupEditor(scale);
            if (IsLinkedEditor())
                ProfileEditorLayoutCoordinator.CaptureWindowDrag();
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
            DrawProfileImageEditor(scale);
            return;
        }

        var profile = _lightlessProfileManager.GetLightlessUserProfile(new UserData(_apiController.UID));
        PublishQuickPreviewState(profile);

        var accent = UIColors.Get("LightlessPurple");
        var accentBg = new Vector4(accent.X, accent.Y, accent.Z, 0.015f);
        var accentBorder = new Vector4(accent.X, accent.Y, accent.Z, 0.07f);

        using var panelBg = ImRaii.PushColor(ImGuiCol.ChildBg, accentBg);
        using var panelBorder = ImRaii.PushColor(ImGuiCol.Border, accentBorder);
        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 4f * scale))
        using (var canvas = ImRaii.Child("##ProfileEditorCanvas", -Vector2.One, true))
        {
            if (canvas)
            {
                DrawMainSectionInterface(profile, scale);
            }
        }

        if (IsLinkedEditor())
            ProfileEditorLayoutCoordinator.CaptureWindowDrag();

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
                _ = SubmitUserUpdateAsync(
                    new ProfileUpdate(Description: _descriptionText),
                    "update profile description");
            },
            clearTooltip: "Remove the description from your profile.",
            onClear: () =>
            {
                _descriptionText = string.Empty;
                _ = SubmitUserUpdateAsync(
                    new ProfileUpdate(Description: string.Empty),
                    "clear profile description");
            },
            scale: scale);
        DrawProfileImageEditor(scale);
        DrawPortraitFrameEditor(scale);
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

        if (!DrawProfileAvailability(profile.State, scale))
            return;

        SyncProfileState(profile);

        var section = _selectedProfileSection;
        UiSharedService.Tab("##ProfileEditorProfileSections", ProfileSectionOptions, ref section);
        _selectedProfileSection = section;

        ImGuiHelpers.ScaledDummy(6f);

        switch (_selectedProfileSection)
        {
            case ProfileSection.Media:
            {
#if DEBUG
                bool mediaAvailable = DrawProfileMediaAvailability(showReason: false);
#else
                bool mediaAvailable = DrawProfileMediaAvailability();
#endif
                if (mediaAvailable)
                {
                    DrawSectionHeader("Profile Image", scale);
                    DrawProfileImageControls();
                    ImGui.Dummy(new Vector2(0f, 8f * scale));
                    DrawSectionHeader("Profile Banner", scale);
                    DrawProfileBannerControls();
                    ImGui.Dummy(new Vector2(0f, 8f * scale));
                    DrawSectionHeader("Profile Portrait", scale);
                    DrawProfilePortraitControls();
                }
#if DEBUG
                else
                {
                    DrawLocalPortraitDebugControls(profile);
                }
#endif
                break;
            }
            case ProfileSection.Details:
                DrawSectionHeader("Profile Description", scale);
                DrawProfileDescriptionEditor(scale);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Tags", scale);
                DrawProfileTagsEditor(scale);
                break;
            case ProfileSection.Style:
                DrawSectionHeader("Profile Colors", scale);
                if (_profileColorsInitialized)
                    DrawProfileColorControls(scale);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Portrait Frame", scale);
                DrawPortraitFrameControls(profile);
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Profile Layout", scale);
                DrawProfileLayoutControls(profile);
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
                ImGui.Dummy(new Vector2(0f, 8f * scale));
                DrawSectionHeader("Default Profile Opening", scale);
                DrawProfileOpenModeControls(profile);
                break;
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
        DrawMacroTooltipLine(TooltipMacroColor, "<link(0x0E,0,0,0,\\[\"text\"\\, \"https://\"\\])>label<link(0xCE)>", "Clickable link.");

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


    private void DrawProfileImageControls()
    {
        DrawImageControlsCore(
            "Choose an image, then crop and position it before upload.", "Upload new profile picture",
            "Select a PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            "Clear profile picture", "Remove your current profile picture.",
            _showProfileImageError,
            "Choose a valid PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            () =>
            {
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select new Profile picture", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                        return;
                    BeginUserImageEdit(file, ProfileImageKind.Avatar, openVersion);
                });
            },
            () => _ = SubmitUserImageClearAsync(ProfileImageKind.Avatar, _profileOpenVersion));
    }

    private void DrawProfileBannerControls()
    {
        DrawImageControlsCore(
            "Choose an image, then crop and position it before upload.", "Upload new profile banner",
            "Select a PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            "Clear profile banner", "Remove your current profile banner.",
            _showBannerImageError,
            "Choose a valid PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            () =>
            {
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select new Profile banner", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                        return;
                    BeginUserImageEdit(file, ProfileImageKind.Banner, openVersion);
                });
            },
            () => _ = SubmitUserImageClearAsync(ProfileImageKind.Banner, _profileOpenVersion));
    }

    private void DrawProfilePortraitControls()
    {
        DrawImageControlsCore(
            "Your portrait is used by quick profile cards and the optional portrait layout.",
            "Upload new profile portrait",
            "Select a PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            "Clear profile portrait",
            "Remove your portrait and return the full profile to the standard layout.",
            _showPortraitImageError,
            "Choose a valid PNG/JPG/JPEG/WEBP/BMP image up to 4096x4096 pixels and 16 MiB.",
            () =>
            {
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select new Profile portrait", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                        return;
                    BeginUserImageEdit(file, ProfileImageKind.Portrait, openVersion);
                });
            },
            () => _ = SubmitUserImageClearAsync(ProfileImageKind.Portrait, _profileOpenVersion));
    }

    private bool DrawProfileMediaAvailability(bool showReason = true)
    {
        string? unavailableReason = _profileMediaClient.UnavailableReason;
        if (unavailableReason is null)
            return true;

        if (showReason)
            UiSharedService.ColorTextWrapped(unavailableReason, UIColors.Get("DimRed"));
        return false;
    }

    private void DrawProfileLayoutControls(LightlessUserProfileData profile)
    {
        if (!_profileLayoutInitialized)
            return;

        ImGui.TextWrapped("Choose your profile layout.");
        bool standard = _profileLayout == ProfileLayoutMode.Standard;
        if (ImGui.RadioButton("Standard", standard))
        {
            _profileLayout = ProfileLayoutMode.Standard;
            UpdateProfilePresentationPreview();
        }

        bool hasPortrait = HasProfilePortrait(profile);
        using (ImRaii.Disabled(!hasPortrait))
        {
            bool portrait = _profileLayout == ProfileLayoutMode.Portrait;
            if (ImGui.RadioButton("Portrait", portrait))
            {
                _profileLayout = ProfileLayoutMode.Portrait;
                UpdateProfilePresentationPreview();
            }
        }
        if (!hasPortrait)
            UiSharedService.AttachToolTip("Upload a profile portrait before enabling this layout.");

        bool changed = _profileLayout != _savedProfileLayout;
        using (ImRaii.Disabled(!changed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Layout"))
                _ = SubmitUserLayoutAsync(_profileLayout, _profileOpenVersion);
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!changed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset"))
            {
                _profileLayout = _savedProfileLayout;
                UpdateProfilePresentationPreview();
            }
        }
    }

    private void DrawProfileOpenModeControls(LightlessUserProfileData profile)
    {
        if (!_profileOpenModeInitialized)
            return;

        ImGui.TextWrapped("Choose what other users see first when they explicitly open your profile.");
        if (ImGui.RadioButton("Open full profile", _profileOpenMode == ProfileOpenMode.FullProfile))
        {
            _profileOpenMode = ProfileOpenMode.FullProfile;
            UpdateProfilePresentationPreview();
        }

        bool hasPortrait = HasProfilePortrait(profile);
        using (ImRaii.Disabled(!hasPortrait))
        {
            if (ImGui.RadioButton("Open quick portrait first", _profileOpenMode == ProfileOpenMode.QuickPortrait))
            {
                _profileOpenMode = ProfileOpenMode.QuickPortrait;
                UpdateProfilePresentationPreview();
            }
        }
        if (!hasPortrait)
            UiSharedService.AttachToolTip("Upload a profile portrait before selecting this option.");

        bool changed = _profileOpenMode != _savedProfileOpenMode;
        using (ImRaii.Disabled(!changed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Apply Opening Preference"))
                _ = SubmitUserOpenModeAsync(_profileOpenMode, _profileOpenVersion);
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!changed))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.SyncAlt, "Reset"))
            {
                _profileOpenMode = _savedProfileOpenMode;
                UpdateProfilePresentationPreview();
            }
        }

    }

    private void DrawProfileDescriptionEditor(float scale)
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

    private void DrawProfileTagsEditor(float scale)
    {
        DrawTagEditor(
            scale,
            contextPrefix: "user",
            saveTooltip: "Apply the selected tags to your profile.",
            submitAction: payload => SubmitUserUpdateAsync(new ProfileUpdate(Tags: payload), "update profile tags"));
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
            UpdateProfilePresentationPreview,
            scale);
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
            _ = SubmitVanityColorsAsync(new VanityState(_textEnabled, _glowEnabled, _textColor, _glowColor));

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

    private static bool DrawProfileAvailability(ProfileDataState state, float scale)
    {
        if (state == ProfileDataState.Ready)
            return true;

        string title = state == ProfileDataState.Loading ? "Loading Profile" : "Profile Unavailable";
        string message = state switch
        {
            ProfileDataState.Loading => "Loading profile information...",
            ProfileDataState.Blocked => "This profile is hidden by your content settings.",
            _ => "The profile could not be loaded. Lightless will retry automatically.",
        };
        DrawSectionHeader(title, scale);
        ImGui.TextDisabled(message);
        return false;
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
        ImageAsset portraitImage = _localPortraitPreviewAsset.IsEmpty
            ? profile.PortraitImage
            : _localPortraitPreviewAsset;
        _portraitTexture = _imageAssets.GetTexture(portraitImage);

        if (profile.State != ProfileDataState.Ready)
            return;

        if (!_isNsfwInitialized || _isNsfw == _userServerIsNsfw)
            _isNsfw = profile.IsNSFW;
        _userServerIsNsfw = profile.IsNSFW;
        _isNsfwInitialized = true;

        ProfileColorState serverColors = BuildProfileColorState(profile.Colors);
        ProfileColorState currentColors = BuildProfileColorState(
            _profileBackgroundEnabled,
            _profileBackgroundColor,
            _profileAccentEnabled,
            _profileAccentColor);
        if (!_profileColorsInitialized || Equals(currentColors, _savedProfileColors))
            ApplyProfileColorState(serverColors);
        _savedProfileColors = serverColors;
        _profileColorsInitialized = true;

        if (!_profileLayoutInitialized || _profileLayout == _savedProfileLayout)
            _profileLayout = profile.Layout;
        _savedProfileLayout = profile.Layout;
        _profileLayoutInitialized = true;

        if (!_profileOpenModeInitialized || _profileOpenMode == _savedProfileOpenMode)
            _profileOpenMode = profile.OpenMode;
        _savedProfileOpenMode = profile.OpenMode;
        _profileOpenModeInitialized = true;

        ProfileHousingAddress? currentHousing = CreateHousingAddress(
            _profileHousingEnabled,
            _profileHousingDistrict,
            _profileHousingWard,
            _profileHousingPlot,
            _profileHousingLocked);
        if (!_profileHousingInitialized || currentHousing == _savedProfileHousing)
            ApplyHousingState(profile.HousingAddress, ref _profileHousingEnabled, ref _profileHousingDistrict, ref _profileHousingWard, ref _profileHousingPlot, ref _profileHousingLocked);
        _savedProfileHousing = profile.HousingAddress;
        _profileHousingInitialized = true;

        ProfileWorldInfo? currentWorld = CreateWorldInfo(_profileWorldEnabled, _profileWorldDataCenterId, _profileWorldId);
        if (!_profileWorldInitialized || currentWorld == _savedProfileWorld)
            ApplyWorldState(profile.WorldInfo, ref _profileWorldEnabled, ref _profileWorldDataCenterId, ref _profileWorldId);
        _savedProfileWorld = profile.WorldInfo;
        _profileWorldInitialized = true;

        ProfileTimeInfo? currentTime = CreateTimeInfo(
            _profileTimeEnabled,
            _profileTimeOffsetMinutes,
            _profileTimeUse24Hour,
            _profilePlayWindowEnabled,
            _profilePlayWindowStartMinutes,
            _profilePlayWindowEndMinutes,
            _profileTimeDaysEnabled,
            _profileTimeDaysMask);
        if (!_profileTimeInitialized || currentTime == _savedProfileTime)
            ApplyTimeState(profile.TimeInfo, ref _profileTimeEnabled, ref _profileTimeOffsetMinutes, ref _profileTimeUse24Hour, ref _profilePlayWindowEnabled, ref _profilePlayWindowStartMinutes, ref _profilePlayWindowEndMinutes, ref _profileTimeDaysEnabled, ref _profileTimeDaysMask);
        _savedProfileTime = profile.TimeInfo;
        _profileTimeInitialized = true;

        SyncDescription(profile.Description);
        SyncTagSelection(profile.Tags);
        UpdateProfilePresentationPreview();
    }

    private void ApplySavedProfileLayout(ProfileLayoutMode layout)
    {
        _profileLayout = layout;
        _savedProfileLayout = layout;
        _profileLayoutInitialized = true;
        UpdateProfilePresentationPreview();
    }

    private void ApplySavedProfileOpenMode(ProfileOpenMode openMode)
    {
        _profileOpenMode = openMode;
        _savedProfileOpenMode = openMode;
        _profileOpenModeInitialized = true;
        UpdateProfilePresentationPreview();
    }

    private bool HasProfilePortrait(LightlessUserProfileData profile)
        => !_localPortraitPreviewAsset.IsEmpty || !profile.PortraitImage.IsEmpty;

    private void PublishQuickPreviewState(LightlessUserProfileData profile)
    {
        if (_selfProfileUserData is not { } user)
            return;

        Mediator.Publish(new ProfileEditorQuickPreviewStateMessage(
            user,
            HasProfilePortrait(profile),
            ImGui.GetWindowPos(),
            ImGui.GetWindowSize()));
    }

    private void UpdateProfilePresentationPreview()
    {
        if (_selfProfileUserData is null || !_profileLayoutInitialized || !_profileOpenModeInitialized)
            return;

        ImageAsset? portraitImage = _localPortraitPreviewAsset.IsEmpty ? null : _localPortraitPreviewAsset;
        ImageAsset? portraitFrameImage = null;
        if (!_localPortraitFrameAsset.IsEmpty)
            portraitFrameImage = _localPortraitFrameAsset;
        ProfileColorsInfo? colors = _profileBackgroundEnabled || _profileAccentEnabled
            ? new ProfileColorsInfo(
                _profileBackgroundEnabled ? UIColors.RgbaToHex(_profileBackgroundColor) : null,
                _profileAccentEnabled ? UIColors.RgbaToHex(_profileAccentColor) : null)
            : null;
        ProfileEditorLayoutCoordinator.SetUserPreview(
            _selfProfileUserData.UID,
            portraitImage,
            portraitFrameImage,
            colors,
            new ProfileLocationInfo(
                CreateHousingAddress(
                    _profileHousingEnabled,
                    _profileHousingDistrict,
                    _profileHousingWard,
                    _profileHousingPlot,
                    _profileHousingLocked),
                CreateWorldInfo(_profileWorldEnabled, _profileWorldDataCenterId, _profileWorldId),
                CreateTimeInfo(
                    _profileTimeEnabled,
                    _profileTimeOffsetMinutes,
                    _profileTimeUse24Hour,
                    _profilePlayWindowEnabled,
                    _profilePlayWindowStartMinutes,
                    _profilePlayWindowEndMinutes,
                    _profileTimeDaysEnabled,
                    _profileTimeDaysMask)),
            _profileLayout,
            _profileOpenMode);
    }

    private void ReleaseLocalPortraitPreview()
    {
        if (_localPortraitPreviewAsset.IsEmpty)
            return;

        _imageAssets.Remove(_localPortraitPreviewAsset);
        _localPortraitPreviewAsset = ImageAsset.Empty;
        _portraitTexture = null;
    }

    private bool IsLinkedEditor()
    {
        string? editorKey = _mode == ProfileEditorMode.Group
            ? _groupInfo?.Group.GID
            : _selfProfileUserData?.UID;
        return editorKey is not null && ProfileEditorLayoutCoordinator.IsActive(editorKey);
    }

}
