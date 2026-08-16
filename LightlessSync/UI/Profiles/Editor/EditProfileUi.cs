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
    private readonly List<int> _tagEditorSelection;
    private int[] _profileTagIds = [];
    private readonly List<SeStringUtils.SeStringSegment> _tagPreviewSegments = [];
    private enum ProfileEditorMode
    {
        User,
        Group
    }

    private ProfileEditorMode _mode = ProfileEditorMode.User;
    private int _profileOpenVersion;
    private GroupFullInfoDto? _groupInfo;
    private bool _groupIsNsfw;
    private bool _groupIsHidden;
    private bool _groupServerIsNsfw;
    private bool _groupServerIsHidden;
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
    private ProfileEditorColors? _savedGroupColors;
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
    private readonly ProfileMediaDraft _profileMediaDraft = new();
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
    private readonly ProfilePresentationDraft _presentationDraft = new();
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
    private ProfileEditorColors? _savedProfileColors;
    private readonly SemaphoreSlim _profileUpdateLock = new(1, 1);

    internal EditProfileUi(ILogger<EditProfileUi> logger, LightlessMediator mediator,
        ApiController apiController, UiSharedService uiSharedService, FileDialogManager fileDialogManager,
        LightlessProfileManager lightlessProfileManager, PerformanceCollectorService performanceCollectorService,
        DalamudUtilService dalamudUtilService, NotificationService notificationService,
        ImageAssetService imageAssets, ProfileMediaClient profileMediaClient)
        : base(logger, mediator, "Profile Editor###LightlessSyncEditProfileUI", performanceCollectorService)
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

            UpdateUserProfilePreview();
            Mediator.Publish(new ProfileOpenRequestedMessage(message.User, Intent: ProfileOpenIntent.QuickProfile));
        });
        Mediator.Subscribe<ProfileEditorSaveRequestedMessage>(this, _message =>
        {
            if (_editorSessionActive && IsOpen)
                _ = SaveProfileChangesAsync();
        });
        Mediator.Subscribe<ProfileEditorRevertRequestedMessage>(this, _message =>
        {
            if (_editorSessionActive && IsOpen)
                RevertProfileChanges();
        });
    }

    private void DispatchToFramework(Action action)
        => _ = _dalamudUtilService.RunOnFrameworkThread(action);

    internal void ReopenEditorModals()
    {
        if (_profileImageEditorSession is not null)
            _profileImageEditorModal.Open();
        if (_frameSessionStart is not null)
            _frameEditorModal.Open();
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
        ReleaseProfileMediaDraft();
        ReleaseProfileFramePreviews();
        _selectedUserPage = ProfileEditorPage.Media;
        _isNsfwInitialized = false;
        _profileColorsInitialized = false;
        _presentationDraft.Clear();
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
        _profileChangesSaving = false;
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
                ProfileEditorPreviewStore.Enable(user.UID);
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
        _profileChangesSaving = false;
        bool wasGroupEditor = _mode == ProfileEditorMode.Group;
        CloseCurrentProfilePreview();
        Mediator.Publish(new ProfileEditorToolbarClosedMessage());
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
            ProfileEditorPreviewStore.Disable(_groupInfo.Group.GID);
            Mediator.Publish(new CloseGroupProfilePreviewMessage(_groupInfo));
            return;
        }

        if (_selfProfileUserData is not null)
        {
            ProfileEditorLayoutCoordinator.Disable(_selfProfileUserData.UID);
            ProfileEditorPreviewStore.Disable(_selfProfileUserData.UID);
            ReleaseProfileMediaDraft();
            ReleaseProfileFramePreviews();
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
            PublishEditorToolbarState(user: null);
            if (IsLinkedEditor())
                ProfileEditorLayoutCoordinator.CaptureWindowDrag();
            DrawDescriptionEditorWindow(
                isGroup: true,
                windowTitle: "Syncshell Description Editor###LightlessSyncGroupDescriptionEditor",
                inputId: "##GroupDescriptionEditorInput",
                previewId: "##GroupDescriptionEditorPreview",
                useGameFont: false,
                previewPlaceholder: "-- Description preview --",
                scale: scale);
            DrawProfileImageEditor(scale);
            UpdateGroupProfilePreview();
            return;
        }

        var profile = _lightlessProfileManager.GetLightlessUserProfile(new UserData(_apiController.UID));
        DrawUserEditor(profile, scale);
        PublishEditorToolbarState(_selfProfileUserData);

        if (IsLinkedEditor())
            ProfileEditorLayoutCoordinator.CaptureWindowDrag();

        DrawDescriptionEditorWindow(
            isGroup: false,
            windowTitle: "Profile Description Editor###LightlessSyncProfileDescriptionEditor",
            inputId: "##ProfileDescriptionEditorInput",
            previewId: "##ProfileDescriptionEditorPreview",
            useGameFont: true,
            previewPlaceholder: "-- Description preview --",
            scale: scale);
        DrawProfileImageEditor(scale);
        DrawProfileFrameEditor(scale);
        UpdateUserProfilePreview();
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
                        else
                            SeStringUtils.RenderSeStringMarkupAtCursor(description!);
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
        ProfileImageKind kind,
        string imageName,
        string noteText,
        bool showError,
        Action onUpload,
        string? clearTooltip = null)
    {
        _uiSharedService.DrawNoteLine("# ", UIColors.Get("LightlessBlue"), noteText);

        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FileUpload, $"Choose {imageName}"))
            onUpload();
        UiSharedService.AttachToolTip($"Select a PNG, JPEG, WebP, or BMP image up to 4096x4096 pixels and 16 MiB for the {imageName}.");

        ImGui.SameLine();
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Clear"))
            SetProfileMediaClear(kind);
        UiSharedService.AttachToolTip(clearTooltip ?? $"Remove the current {imageName}.");

        if (showError)
            UiSharedService.ColorTextWrapped("Choose a valid PNG, JPEG, WebP, or BMP image up to 4096x4096 pixels and 16 MiB.", ImGuiColors.DalamudRed);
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

    private void DrawDescriptionDraftActions()
    {
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Check, "Done"))
            _descriptionEditorOpen = false;
        UiSharedService.AttachToolTip("Return to the profile editor.");

        ImGui.SameLine();
        using (ImRaii.Disabled(string.IsNullOrEmpty(_descriptionText)))
        {
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Trash, "Clear"))
                _descriptionText = string.Empty;
        }
        UiSharedService.AttachToolTip("Clear the description draft.");
    }


    private void DrawProfileImageControls()
    {
        DrawImageControlsCore(
            ProfileImageKind.Avatar,
            "avatar",
            "Usual square profile avatar used across the full and quick profiles.",
            _showProfileImageError,
            () =>
            {
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select new Profile picture", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                        return;
                    BeginUserImageEdit(file, ProfileImageKind.Avatar, openVersion);
                });
            });
    }

    private void DrawProfileBannerControls()
    {
        DrawImageControlsCore(
            ProfileImageKind.Banner,
            "banner",
            "Flat banner for the full profile.",
            _showBannerImageError,
            () =>
            {
                int openVersion = _profileOpenVersion;
                _fileDialogManager.OpenFileDialog("Select new Profile banner", _imageFileDialogFilter, (success, file) =>
                {
                    if (!success || string.IsNullOrEmpty(file) || !IsCurrentUserEditor(openVersion))
                        return;
                    BeginUserImageEdit(file, ProfileImageKind.Banner, openVersion);
                });
            });
    }

    private void DrawProfilePortraitControls()
    {
        DrawImageControlsCore(
            ProfileImageKind.Portrait,
            "portrait",
            "Vertical portrait used for the portrait layout of full profile and as the full portrait background for the quick profile.",
            _showPortraitImageError,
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
            "Remove the portrait and return the full profile to the standard layout.");
    }

    private void DrawProfileLayoutControls(LightlessUserProfileData profile)
    {
        if (!_presentationDraft.IsInitialized)
            return;

        ProfilePresentation current = _presentationDraft.Current;
        bool hasPortrait = HasProfilePortrait(profile);
        ImGui.TextUnformatted("Profile layout");
        ProfileLayoutMode layout = current.Layout;
        IReadOnlyList<UiSharedService.TabOption<ProfileLayoutMode>> layoutOptions = hasPortrait
            ? ProfileLayoutOptions
            : ProfileLayoutOptionsWithoutPortrait;
        UiSharedService.Tab("ProfileLayout", layoutOptions, ref layout);
        if (layout != current.Layout)
            SetPresentationDraft(current with { Layout = layout });

        ImGui.TextDisabled(layout == ProfileLayoutMode.Portrait
            ? "Uses the vertical portrait as the replacement for the avatar picture."
            : "The standard avatar + banner layout.");
        if (!hasPortrait)
            ImGui.TextDisabled("Upload a portrait to enable the portrait layout.");

        ImGui.Dummy(new Vector2(0f, 6f * ImGuiHelpers.GlobalScale));
        ImGui.TextUnformatted("Content placement");
        ImGui.TextDisabled("Choose which side the contents of your profiles are aligned to.");

        current = _presentationDraft.Current;
        ProfileSide profileSide = DrawProfileSideSelector(
            "Full Profile",
            "profileSide",
            current.ProfileSide);
        if (profileSide != current.ProfileSide)
            SetPresentationDraft(current with { ProfileSide = profileSide });

        ImGui.Dummy(new Vector2(0f, 4f * ImGuiHelpers.GlobalScale));
        current = _presentationDraft.Current;
        ProfileSide quickProfileSide = DrawProfileSideSelector(
            "Quick Profile",
            "quickProfileSide",
            current.QuickProfileSide);
        if (quickProfileSide != current.QuickProfileSide)
            SetPresentationDraft(current with { QuickProfileSide = quickProfileSide });

        ImGui.Dummy(new Vector2(0f, 4f * ImGuiHelpers.GlobalScale));
        current = _presentationDraft.Current;
        ImGui.TextUnformatted("Quick Profile vertical position");
        UiSharedService.TextWrapped(
            "Change the vertical alignment/position of the contents of your quick profile.",
            color: ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        int contentOffset = current.QuickProfileContentOffset;
        string offsetPreview = contentOffset switch
        {
            < 0 => $"{-contentOffset}px higher",
            > 0 => $"{contentOffset}px lower",
            _ => "Default"
        };
        ImGui.SetNextItemWidth(-1f);
        bool contentOffsetChanged = ImGui.SliderInt(
                "##quickProfileContentOffset",
                ref contentOffset,
                ProfilePresentationDto.MinimumQuickProfileContentOffset,
                ProfilePresentationDto.MaximumQuickProfileContentOffset,
                offsetPreview);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            contentOffset = 0;
            contentOffsetChanged = true;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Right click to reset to default.");
        if (contentOffsetChanged)
            SetPresentationDraft(current with { QuickProfileContentOffset = contentOffset });

    }

    private void DrawProfileOpenModeControls(LightlessUserProfileData profile)
    {
        if (!_presentationDraft.IsInitialized)
            return;

        ProfilePresentation current = _presentationDraft.Current;
        if (ImGui.RadioButton("Open full profile", current.OpenMode == ProfileOpenMode.FullProfile))
            SetPresentationDraft(current with { OpenMode = ProfileOpenMode.FullProfile });

        bool hasPortrait = HasProfilePortrait(profile);
        using (ImRaii.Disabled(!hasPortrait))
        {
            if (ImGui.RadioButton("Open quick portrait first", current.OpenMode == ProfileOpenMode.QuickPortrait))
                SetPresentationDraft(current with { OpenMode = ProfileOpenMode.QuickPortrait });
        }
        if (!hasPortrait)
            UiSharedService.AttachToolTip("Upload a profile portrait before selecting this option.");

    }

    private static ProfileSide DrawProfileSideSelector(
        string label,
        string id,
        ProfileSide side)
    {
        ImGui.TextUnformatted(label);
        UiSharedService.Tab(id, ProfileSideOptions, ref side);
        return side;
    }

    private void DrawProfileDescriptionEditor(bool isGroup, float scale)
    {
        DrawDescriptionHeader($"{_descriptionText.Length}/{MaxDescriptionLength} characters", disabled: true);
        DrawDescriptionEditorLauncher(isGroup);

        ImGui.Dummy(new Vector2(0f, 4f * scale));
        ImGui.TextColored(UIColors.Get("LightlessBlue"), "Preview");
        DrawDescriptionPreviewCore(
            isGroup ? "##groupDescriptionPreviewInline" : "##profileDescriptionPreviewInline",
            _descriptionText,
            "-- Description preview --",
            120f * scale,
            scale,
            useGameFont: true);
    }

    private void DrawProfileTagsEditor(float scale)
    {
        DrawTagEditor(scale, contextPrefix: "user");
    }

    private void DrawProfileColorControls(float scale)
    {
        DrawProfileColorControlsCore(
            "profile",
            ref _profileBackgroundEnabled,
            ref _profileBackgroundColor,
            ref _profileAccentEnabled,
            ref _profileAccentColor,
            UpdateUserProfilePreview,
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
        Vector4 accent = UIColors.Get("LightlessPurple");
        Vector2 start = ImGui.GetCursorScreenPos();
        float textHeight = ImGui.GetTextLineHeight();
        float height = textHeight + (10f * scale);
        float width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        Vector2 end = start + new Vector2(width, height);
        ImDrawListPtr drawList = ImGui.GetWindowDrawList();

        drawList.AddRectFilled(
            start,
            end,
            ImGui.GetColorU32(accent with { W = 0.075f }),
            4f * scale);
        drawList.AddRect(
            start,
            end,
            ImGui.GetColorU32(accent with { W = 0.16f }),
            4f * scale,
            ImDrawFlags.None,
            1f * scale);
        drawList.AddRectFilled(
            start + new Vector2(4f, 4f) * scale,
            new Vector2(start.X + (7f * scale), end.Y - (4f * scale)),
            ImGui.GetColorU32(accent with { W = 0.82f }),
            1.5f * scale);

        ImGui.SetCursorScreenPos(start + new Vector2(13f * scale, (height - textHeight) * 0.5f));
        ImGui.TextUnformatted(title);
        ImGui.SetCursorScreenPos(new Vector2(start.X, end.Y));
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
        ImageAsset portraitImage = _profileMediaDraft
            .GetPreview(ProfileImageKind.Portrait)
            .Apply(profile.PortraitImage);
        _portraitTexture = _imageAssets.GetTexture(portraitImage);

        if (profile.State != ProfileDataState.Ready)
            return;

        if (!_isNsfwInitialized || _isNsfw == _userServerIsNsfw)
            _isNsfw = profile.IsNSFW;
        _userServerIsNsfw = profile.IsNSFW;
        _isNsfwInitialized = true;

        ProfileEditorColors serverColors = CreateEditorColors(profile.Colors);
        ProfileEditorColors currentColors = CreateEditorColors(
            _profileBackgroundEnabled,
            _profileBackgroundColor,
            _profileAccentEnabled,
            _profileAccentColor);
        if (!_profileColorsInitialized || currentColors == _savedProfileColors)
            ApplyUserEditorColors(serverColors);
        _savedProfileColors = serverColors;
        _profileColorsInitialized = true;

        _presentationDraft.Sync(profile.Presentation);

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
    }

    private void SetPresentationDraft(ProfilePresentation presentation)
    {
        _presentationDraft.Set(presentation);
        UpdateUserProfilePreview();
    }

    private void ReplaceProfilePresentation(ProfilePresentation presentation)
    {
        _presentationDraft.Replace(presentation);
        UpdateUserProfilePreview();
    }

    private bool HasProfilePortrait(LightlessUserProfileData profile)
        => !_profileMediaDraft
            .GetPreview(ProfileImageKind.Portrait)
            .Apply(profile.PortraitImage)
            .IsEmpty;

    private void PublishEditorToolbarState(UserData? user)
    {
        if (!AreProfileSettingsReady())
            return;

        Mediator.Publish(new ProfileEditorToolbarStateMessage(
            user,
            HasUnsavedProfileChanges(),
            _profileChangesSaving,
            GetProfileSaveUnavailableReason(),
            ImGui.GetWindowPos(),
            ImGui.GetWindowSize()));
    }

    private void UpdateUserProfilePreview()
    {
        if (_mode != ProfileEditorMode.User
            || _selfProfileUserData is null
            || !AreProfileSettingsReady())
        {
            return;
        }

        ProfileImageOverride portraitImage = _profileMediaDraft.GetPreview(ProfileImageKind.Portrait);
        bool portraitIsCleared = portraitImage.IsSet && portraitImage.Image.IsEmpty;
        ProfileImageOverride portraitFrameImage = portraitIsCleared
            ? new ProfileImageOverride(IsSet: true, ImageAsset.Empty)
            : _portraitFrameDraft.PreviewAsset.IsEmpty
                ? default
                : new ProfileImageOverride(IsSet: true, _portraitFrameDraft.PreviewAsset);
        ProfileImageOverride quickProfileFrameImage = _quickProfileFrameDraft.PreviewAsset.IsEmpty
            ? default
            : new ProfileImageOverride(IsSet: true, _quickProfileFrameDraft.PreviewAsset);
        UserData previewUser = _selfProfileUserData with
        {
            TextColorHex = _textEnabled ? UIColors.RgbaToHex(_textColor) : string.Empty,
            TextGlowColorHex = _glowEnabled ? UIColors.RgbaToHex(_glowColor) : string.Empty
        };
        ProfileEditorPreviewStore.SetUser(
            previewUser,
            _profileMediaDraft.GetPreview(ProfileImageKind.Avatar),
            _profileMediaDraft.GetPreview(ProfileImageKind.Banner),
            portraitImage,
            portraitFrameImage,
            CaptureCurrentUserSettings(),
            _presentationDraft.Current,
            quickProfileFrameImage);
    }

    private void ReleaseProfileMediaDraft()
    {
        foreach (ImageAsset image in _profileMediaDraft.Reset())
            _imageAssets.Remove(image);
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
