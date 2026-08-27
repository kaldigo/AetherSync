using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using LightlessSync.API.Dto.CharaData;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services;
using LightlessSync.Services.CharaData;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Services;
using System.Numerics;

namespace LightlessSync.UI;

/// <summary>
/// Chara Data hub UI, its used for the sending and applying of character data of Lightless.
/// It's mostly used for Gpose related features, but also has some general features for managing character data and favorites.
/// </summary>
internal sealed partial class CharaDataHubUi : WindowMediatorSubscriberBase
{
    private const int _maxPoses = 10;
    private readonly CharaDataManager _charaDataManager;
    private readonly CharaDataNearbyManager _charaDataNearbyManager;
    private readonly CharaDataConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly GposeActorService _gposeActors;
    private readonly FileDialogManager _fileDialogManager;
    private readonly PairUiService _pairUiService;
    private readonly CharaDataGposeTogetherManager _charaDataGposeTogetherManager;
    private readonly ServerConfigurationManager _serverConfigurationManager;
    private readonly UiSharedService _uiSharedService;
    private CancellationTokenSource _closalCts = new();
    private bool _disableUI = false;
    private readonly CancellationTokenSource _disposalCts = new();
    private string _exportDescription = string.Empty;
    private string _filterCodeNote = string.Empty;
    private string _filterDescription = string.Empty;
    private Dictionary<string, List<CharaDataMetaInfoExtendedDto>>? _filteredDict;
    private Dictionary<string, (CharaDataFavorite Favorite, CharaDataMetaInfoExtendedDto? MetaInfo, bool DownloadedMetaInfo)> _filteredFavorites = [];
    private bool _filterPoseOnly = false;
    private bool _filterWorldOnly = false;
    private string _gposeTarget = string.Empty;
    private bool _hasValidGposeTarget;
    private ActorIdentity? _gposeTargetIdentity;
    private string _importCode = string.Empty;
    private bool _isHandlingSelf = false;
    private DateTime _lastFavoriteUpdateTime = DateTime.UtcNow;
    private PoseEntryExtended? _nearbyHovered;
    private bool _openMcdOnlineOnNextRun = false;
    private bool _readExport;
    private string _selectedDtoId = string.Empty;
    private string SelectedDtoId
    {
        get => _selectedDtoId;
        set
        {
            if (!string.Equals(_selectedDtoId, value, StringComparison.Ordinal))
            {
                _charaDataManager.UploadTask = null;
                _selectedDtoId = value;
            }

        }
    }
    private readonly Style.AnimatedHeader _animatedHeader = new();
    private readonly Style.SeluneBrush _seluneBrush = new();
    private readonly LightlessConfigService _lightlessConfigService;

    private enum TopLevelTab
    {
        GposeTogether,
        DataApplication,
        DataCreation,
        Settings
    }
    private TopLevelTab _selectedTopLevelTab = TopLevelTab.GposeTogether;
    private static readonly UiSharedService.TabOption<TopLevelTab>[] _topLevelTabOptions =
    [
        new("GPose Together", TopLevelTab.GposeTogether),
        new("Data Application", TopLevelTab.DataApplication),
        new("Data Creation", TopLevelTab.DataCreation),
        new("Settings", TopLevelTab.Settings),
    ];

    private enum ApplicationLevelTab
    {
        GposeActors,
        PosesNearby,
        ApplyData
    }
    private ApplicationLevelTab _selectedApplicationLevelTab = ApplicationLevelTab.GposeActors;
    private static readonly UiSharedService.TabOption<ApplicationLevelTab>[] _applicationLevelTabOptions =
    [
        new("GPose Actors", ApplicationLevelTab.GposeActors),
        new("Poses Nearby", ApplicationLevelTab.PosesNearby),
        new("Apply Data", ApplicationLevelTab.ApplyData),
    ];

    private enum CreationLevelTab
    {
        McdOnline,
        McdfExport
    }
    private CreationLevelTab _selectedCreationLevelTab = CreationLevelTab.McdOnline;
    private static readonly UiSharedService.TabOption<CreationLevelTab>[] _creationLevelTabOptions =
    [
        new("MCD Online", CreationLevelTab.McdOnline),
        new("MCDF Export", CreationLevelTab.McdfExport),
    ];

    private enum DataApplicationTab
    {
        Favorites,
        Code,
        YourOwn,
        SharedWithYou,
        FromMcdf
    }
    private DataApplicationTab _selectedDataApplicationTab = DataApplicationTab.Favorites;

    private string _selectedSpecificUserIndividual = string.Empty;
    private string _selectedSpecificGroupIndividual = string.Empty;
    private string _sharedWithYouDescriptionFilter = string.Empty;
    private bool _sharedWithYouDownloadableFilter = false;
    private string _sharedWithYouOwnerFilter = string.Empty;
    private string _specificIndividualAdd = string.Empty;
    private string _specificGroupAdd = string.Empty;
    private bool _abbreviateCharaName = false;
    private string? _openComboHybridId = null;
    private (string Id, string? Alias, string AliasOrId, string? Note)[]? _openComboHybridEntries = null;
    private bool _comboHybridUsedLastFrame = false;

    public CharaDataHubUi(ILogger<CharaDataHubUi> logger, LightlessMediator mediator, PerformanceCollectorService performanceCollectorService,
                         CharaDataManager charaDataManager, CharaDataNearbyManager charaDataNearbyManager, CharaDataConfigService configService,
                          UiSharedService uiSharedService, ServerConfigurationManager serverConfigurationManager,
                          DalamudUtilService dalamudUtilService, GposeActorService gposeActors,
                          FileDialogManager fileDialogManager, PairUiService pairUiService,
                         CharaDataGposeTogetherManager charaDataGposeTogetherManager, LightlessConfigService lightlessConfigService)
        : base(logger, mediator, "Lightless Sync Character Data Hub###LightlessSyncCharaDataUI", performanceCollectorService)
    {
        SetWindowSizeConstraints();

        _charaDataManager = charaDataManager;
        _charaDataNearbyManager = charaDataNearbyManager;
        _configService = configService;
        _uiSharedService = uiSharedService;
        _serverConfigurationManager = serverConfigurationManager;
        _dalamudUtilService = dalamudUtilService;
        _gposeActors = gposeActors;
        _fileDialogManager = fileDialogManager;
        _pairUiService = pairUiService;
        _charaDataGposeTogetherManager = charaDataGposeTogetherManager;
        _lightlessConfigService = lightlessConfigService;

        _animatedHeader.Height = 130f;

        Mediator.Subscribe<GposeStartMessage>(this, (_) => IsOpen |= _configService.Current.OpenLightlessHubOnGposeStart);
        Mediator.Subscribe<OpenCharaDataHubWithFilterMessage>(this, (msg) =>
        {
            IsOpen = true;
            _openDataApplicationShared = true;
            _sharedWithYouOwnerFilter = msg.UserData.AliasOrUID;
            UpdateFilteredItems();
        });
        Mediator.Subscribe<FrameworkUpdateMessage>(this, (_msg) =>
        {
            if (!IsOpen) return;
            UpdateGposeTarget();
        });
    }

    private bool _openDataApplicationShared = false;

    /// <summary>
    /// Helper for abbreviating character names.
    /// </summary>
    /// <param name="name">The character name to abbreviate.</param>
    /// <returns>The abbreviated character name.</returns>
    public string CharaName(string name)
    {
        if (_abbreviateCharaName)
        {
            var split = name.Split(" ");
            return split[0].First() + ". " + split[1].First() + ".";
        }

        return name;
    }

    /// <summary>
    /// On closeing the UI, resets all fields to their default state.
    /// </summary>
    public override void OnClose()
    {
        if (_disableUI)
        {
            IsOpen = true;
            return;
        }

        _closalCts.Cancel();
        _animatedHeader.ClearParticles();
        SelectedDtoId = string.Empty;
        _filteredDict = null;
        _sharedWithYouOwnerFilter = string.Empty;
        _importCode = string.Empty;
        _charaDataNearbyManager.ComputeNearbyData = false;
        _openComboHybridId = null;
        _openComboHybridEntries = null;
        _gposeTargetIdentity = null;
        _gposeTarget = string.Empty;
        _hasValidGposeTarget = false;
        _editEntryWindowOpen = false;
    }

    /// <summary>
    /// On opening the UI, resets the GPose Information and recreates the cancellation token.
    /// </summary>
    public override void OnOpen()
    {
        _closalCts = _closalCts.CancelRecreate();
        UpdateGposeTarget();
    }

    /// <summary>
    /// Updates the current GPose target from the native target state.
    /// </summary>
    private void UpdateGposeTarget()
    {
        try
        {
            var target = _gposeActors.GetTarget();
            _hasValidGposeTarget = target != null;
            _gposeTarget = target?.Name ?? "Invalid Target";
            _gposeTargetIdentity = target;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error updating GPose target");
        }
    }

    /// <summary>
    /// Disposes of the entire Data Hub UI
    /// </summary>
    /// <param name="disposing"></param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closalCts.CancelDispose();
            _disposalCts.CancelDispose();
            _disposalCts.Dispose();
            _closalCts.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Draws the entire UI of the Character Data Hub.
    /// </summary>
    protected override void DrawInternal()
    {
        var drawList = ImGui.GetWindowDrawList();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        using var selune = Style.Selune.Begin(_seluneBrush, drawList, windowPos, windowSize);

        var contentWidth = ImGui.GetContentRegionAvail().X;
        _animatedHeader.EnableBottomGradient = true;
        _animatedHeader.GradientHeight = 130f;
        _animatedHeader.EnableParticles = _lightlessConfigService.Current.EnableParticleEffects;
        _animatedHeader.DrawSimple(contentWidth, "Character Data Hub", "Manage and share your character appearance", _uiSharedService.UidFont);

        ImGuiHelpers.ScaledDummy(6f);

        if (!_comboHybridUsedLastFrame)
        {
            _openComboHybridId = null;
            _openComboHybridEntries = null;
        }
        _comboHybridUsedLastFrame = false;

        var dataApplicationTask = _charaDataManager.DataApplicationTask;
        var dataApplicationActive = dataApplicationTask is { IsCompleted: false };
        _disableUI = !(_charaDataManager.UiBlockingComputation?.IsCompleted ?? true);
        if (DateTime.UtcNow.Subtract(_lastFavoriteUpdateTime).TotalSeconds > 2)
        {
            _lastFavoriteUpdateTime = DateTime.UtcNow;
            UpdateFilteredFavoritesAsync();
        }

        // Handled asynchronously via FrameworkUpdateMessage cache

        if (!_charaDataManager.BrioAvailable)
        {
            ImGuiHelpers.ScaledDummy(3);
            UiSharedService.DrawGroupedCenteredColorText("To utilize any features related to posing or spawning characters, you are required to have Brio installed.", ImGuiColors.DalamudRed);
            UiSharedService.DistanceSeparator();
        }

        using var disabled = ImRaii.Disabled(_disableUI);

        DisableUI(() =>
        {
            if (dataApplicationActive)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Applying Data to Actor");
                ImGui.SameLine();
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Cancel Application"))
                {
                    _charaDataManager.CancelDataApplication();
                }
            }
            if (dataApplicationActive && !string.IsNullOrEmpty(_charaDataManager.DataApplicationProgress))
            {
                UiSharedService.ColorTextWrapped(_charaDataManager.DataApplicationProgress, UIColors.Get("LightlessYellow"));
            }
            if (dataApplicationActive)
            {
                UiSharedService.ColorTextWrapped("WARNING: During the data application avoid interacting with this actor to prevent potential crashes.", ImGuiColors.DalamudRed);
                ImGuiHelpers.ScaledDummy(5);
                ImGui.Separator();
            }
            else if (dataApplicationTask is { IsFaulted: true })
            {
                _ = dataApplicationTask.Exception;
                UiSharedService.ColorTextWrapped("Failed to apply character data. See /xllog for details.", UIColors.Get("DimRed"));
            }
        });

        _isHandlingSelf = _charaDataManager.HandledCharaData.Any(c => c.IsSelf);
        if (_isHandlingSelf) _openMcdOnlineOnNextRun = false;

        if (_openDataApplicationShared)
            _selectedTopLevelTab = TopLevelTab.DataApplication;

        var effectiveTopOptions = _topLevelTabOptions
            .Select(o => o.Value == TopLevelTab.DataCreation
                ? new UiSharedService.TabOption<TopLevelTab>(o.Label, o.Value, !_isHandlingSelf)
                : o)
            .ToList();

        UiSharedService.Tab("TopLevelTabs", effectiveTopOptions, ref _selectedTopLevelTab);
        if (_isHandlingSelf && _selectedTopLevelTab == TopLevelTab.DataCreation)
            UiSharedService.AttachToolTip("Cannot use creation tools while having Character Data applied to self.");

        ImGui.Separator();
        ImGuiHelpers.ScaledDummy(4f);

        switch (_selectedTopLevelTab)
        {
            case TopLevelTab.GposeTogether:
                DrawGposeTogether();
                break;

            case TopLevelTab.DataApplication:

                if (_openDataApplicationShared)
                {
                    _selectedApplicationLevelTab = ApplicationLevelTab.ApplyData;
                    _openDataApplicationShared = false;
                }

                var effectiveAppOptions = _applicationLevelTabOptions
                    .Select(o => o.Value == ApplicationLevelTab.GposeActors
                        ? new UiSharedService.TabOption<ApplicationLevelTab>(o.Label, o.Value, _uiSharedService.IsInGpose)
                        : o)
                    .ToList();

                UiSharedService.Tab("ApplicationLevelTabs", effectiveAppOptions, ref _selectedApplicationLevelTab);
                if (!_uiSharedService.IsInGpose && _selectedApplicationLevelTab == ApplicationLevelTab.GposeActors)
                    UiSharedService.AttachToolTip("Only available in GPose");

                ImGuiHelpers.ScaledDummy(4f);

                switch (_selectedApplicationLevelTab)
                {
                    case ApplicationLevelTab.GposeActors:
                        using (var id = ImRaii.PushId("gposeControls"))
                            DrawGposeControls();
                        _charaDataNearbyManager.ComputeNearbyData = false;
                        break;

                    case ApplicationLevelTab.PosesNearby:
                        _charaDataNearbyManager.ComputeNearbyData = true;
                        using (var id = ImRaii.PushId("nearbyPoseControls"))
                            DrawNearbyPoses();
                        break;

                    case ApplicationLevelTab.ApplyData:
                        _charaDataNearbyManager.ComputeNearbyData = false;
                        using (var id = ImRaii.PushId("applyData"))
                            DrawDataApplication();
                        break;
                }
                break;

            case TopLevelTab.DataCreation:
                if (_openMcdOnlineOnNextRun)
                {
                    _selectedCreationLevelTab = CreationLevelTab.McdOnline;
                    _openMcdOnlineOnNextRun = false;
                }

                UiSharedService.Tab("CreationLevelTabs", _creationLevelTabOptions, ref _selectedCreationLevelTab);
                ImGuiHelpers.ScaledDummy(4f);

                switch (_selectedCreationLevelTab)
                {
                    case CreationLevelTab.McdOnline:
                        using (var id = ImRaii.PushId("mcdOnline"))
                            DrawMcdOnline();
                        break;

                    case CreationLevelTab.McdfExport:
                        using (var id = ImRaii.PushId("mcdfExport"))
                            DrawMcdfExport();
                        break;
                }
                break;

            case TopLevelTab.Settings:
                using (var id = ImRaii.PushId("settings"))
                    DrawSettings();
                break;
        }

        if (_selectedTopLevelTab != TopLevelTab.DataApplication)
            _charaDataNearbyManager.ComputeNearbyData = false;

        DrawEditEntryWindow();

        SetWindowSizeConstraints();
        selune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
    }

    /// <summary>
    /// Draws the add or remove favorite button for the given character data full dto.
    /// </summary>
    /// <param name="dto"></param>
    private void DrawAddOrRemoveFavorite(CharaDataFullDto dto)
    {
        DrawFavorite(dto.Uploader.UID + ":" + dto.Id);
    }

    /// <summary>
    /// Draws the add or remove favorite button for the given character data meta info.
    /// </summary>
    /// <param name="dto"></param>
    private void DrawAddOrRemoveFavorite(CharaDataMetaInfoExtendedDto? dto)
    {
        if (dto == null) return;
        DrawFavorite(dto.FullId);
    }

    /// <summary>
    /// Draws favorite icon for the given id.
    /// </summary>
    /// <param name="id">The id of the character for which to draw the favorite icon.</param>
    private void DrawFavorite(string id)
    {
        bool isFavorite = _configService.Current.FavoriteCodes.TryGetValue(id, out var favorite);
        if (_configService.Current.FavoriteCodes.ContainsKey(id))
        {
            _uiSharedService.IconText(FontAwesomeIcon.Star, ImGuiColors.ParsedGold);
            UiSharedService.AttachToolTip($"Custom Description: {favorite?.CustomDescription ?? string.Empty}" + UiSharedService.TooltipSeparator
                + "Click to remove from Favorites");
        }
        else
        {
            _uiSharedService.IconText(FontAwesomeIcon.Star, ImGuiColors.DalamudGrey);
            UiSharedService.AttachToolTip("Click to add to Favorites");
        }
        if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            if (isFavorite) _configService.Current.FavoriteCodes.Remove(id);
            else _configService.Current.FavoriteCodes[id] = new();
            _configService.Save();
        }
    }

    /// <summary>
    /// Draws the controls related to GPose actors, allowing users to select a GPose target, see which characters in GPose are currently handled by Lightless Sync and apply or revert data to them.
    /// </summary>
    private void DrawGposeControls()
    {
        using var chromeScope = SettingsPageChromeScope.Push();
        using var buttonScope = SettingsActionButtonScope.Push();

        PageLineDivider.Draw("GPose Actors",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);
        ImGuiHelpers.ScaledDummy(5);
        using var indent = ImRaii.PushIndent(10f);

        foreach (var actor in _gposeActors.GetActors())
        {
            using var actorId = ImRaii.PushId(actor.TableIndex);
            UiSharedService.DrawGrouped(() =>
            {
                if (_uiSharedService.IconButton(FontAwesomeIcon.Crosshairs))
                {
                    if (_gposeActors.SetTarget(actor))
                        UpdateGposeTarget();
                }
                ImGui.SameLine();
                UiSharedService.AttachToolTip($"Target the GPose Character {CharaName(actor.Name)}");
                ImGui.AlignTextToFramePadding();
                var pos = ImGui.GetCursorPosX();
                using (ImRaii.PushColor(ImGuiCol.Text, UIColors.Get("LightlessBlue"),
                           actor.Address == _gposeTargetIdentity?.Address))
                {
                    ImGui.TextUnformatted(CharaName(actor.Name));
                }
                ImGui.SameLine(250);
                var handled = _charaDataManager.HandledCharaData.FirstOrDefault(c =>
                    c.Actor.TableIndex == actor.TableIndex && c.Actor.Address == actor.Address);
                using (ImRaii.Disabled(handled == null))
                {
                    _uiSharedService.IconText(FontAwesomeIcon.InfoCircle);
                    var id = string.IsNullOrEmpty(handled?.MetaInfo.Uploader.UID) ? handled?.MetaInfo.Id : handled.MetaInfo.FullId;
                    UiSharedService.AttachToolTip($"Applied Data: {id ?? "No data applied"}");

                    ImGui.SameLine();
                    using (ImRaii.Disabled(handled is not { SpawnedByLightless: true }))
                    {
                        if (_uiSharedService.IconButton(FontAwesomeIcon.Trash))
                        {
                            _charaDataManager.RemoveChara(handled!);
                        }
                        UiSharedService.AttachToolTip($"Remove character {CharaName(actor.Name)}");
                    }
                    ImGui.SameLine();
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Undo))
                    {
                        _charaDataManager.RevertChara(handled);
                    }
                    UiSharedService.AttachToolTip($"Revert applied data from {CharaName(actor.Name)}");
                    ImGui.SetCursorPosX(pos);
                    DrawPoseData(handled?.MetaInfo, actor, true);
                }
            });

            ImGuiHelpers.ScaledDummy(2);
        }
    }

    /// <summary>
    /// Draws the data application controls.
    /// </summary>
    private void DrawDataApplication()
    {
        // Pushing styles of the settings page to match it
        using var chromeScope = SettingsPageChromeScope.Push();
        using var buttonScope = SettingsActionButtonScope.Push();

        PageLineDivider.Draw("Apply Character Appearance",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        // Spacing
        ImGuiHelpers.ScaledDummy(5);

        if (_uiSharedService.IsInGpose)
        {
            ImGui.TextUnformatted("GPose Target");
            ImGui.SameLine(200);
            UiSharedService.ColorText(CharaName(_gposeTarget), UiSharedService.GetBoolColor(_hasValidGposeTarget));
        }

        if (!_hasValidGposeTarget)
        {
            ImGuiHelpers.ScaledDummy(3);
            UiSharedService.DrawGroupedCenteredColorText("Applying data is only available in GPose with a valid selected GPose target.", UIColors.Get("LightlessYellow"), 350);
        }

        // Spacing
        ImGuiHelpers.ScaledDummy(10);

        // Tabs for different application methods
        var dataAppOptions = new List<UiSharedService.TabOption<DataApplicationTab>>
        {
            new("Favorites", DataApplicationTab.Favorites),
            new("Code", DataApplicationTab.Code),
            new("Your Own", DataApplicationTab.YourOwn),
            new("Shared With You", DataApplicationTab.SharedWithYou),
            new("From MCDF", DataApplicationTab.FromMcdf)
        };

        // Disable tabs that require GPose when not in GPose
        UiSharedService.Tab("DataApplicationTabs", dataAppOptions, ref _selectedDataApplicationTab);

        ImGuiHelpers.ScaledDummy(4f);

        if (_selectedDataApplicationTab != DataApplicationTab.FromMcdf)
        {
            bool releaseMcdoCollection = _configService.Current.ReleaseMcdoCollectionAfterApply;
            if (ImGui.Checkbox("Use actor's Penumbra collection after applying MCDO", ref releaseMcdoCollection))
            {
                _configService.Current.ReleaseMcdoCollectionAfterApply = releaseMcdoCollection;
                _configService.Save();
            }
            UiSharedService.AttachToolTip(
                "Allows the actor's assigned Penumbra collection and custom animations to work after the MCDO appearance is loaded."
                + UiSharedService.TooltipSeparator
                + "A later redraw can remove the loaded MCDO appearance. Disable this to keep Lightless's temporary collection assigned instead.");

            ImGuiHelpers.ScaledDummy(4f);
        }

        switch (_selectedDataApplicationTab)
        {
            // Favorites tab, where users can see and apply their favorited codes, as well as manage them by adding custom descriptions or removing them from favorites
            case DataApplicationTab.Favorites:
                using (var id = ImRaii.PushId("byFavorite"))
                {
                    ImGuiHelpers.ScaledDummy(5);

                    var max = ImGui.GetWindowContentRegionMax();
                    UiSharedService.DrawTree("Filters", () =>
                    {
                        var maxIndent = ImGui.GetWindowContentRegionMax();
                        ImGui.SetNextItemWidth(maxIndent.X - ImGui.GetCursorPosX());
                        ImGui.InputTextWithHint("##ownFilter", "Code/Owner Filter", ref _filterCodeNote, 100);
                        ImGui.SetNextItemWidth(maxIndent.X - ImGui.GetCursorPosX());
                        ImGui.InputTextWithHint("##descFilter", "Custom Description Filter", ref _filterDescription, 100);
                        ImGui.Checkbox("Only show entries with pose data", ref _filterPoseOnly);
                        ImGui.Checkbox("Only show entries with world data", ref _filterWorldOnly);
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Reset Filter"))
                        {
                            _filterCodeNote = string.Empty;
                            _filterDescription = string.Empty;
                            _filterPoseOnly = false;
                            _filterWorldOnly = false;
                        }
                    });

                    PageLineDivider.Draw("Favorites",
                        UIColors.Get("LightlessPurple"),
                        UIColors.Get("LightlessPurple") with { W = 0.30f },
                        PageLineDividerAlignment.Start);
                    
                    using (var scrollableChild = ImRaii.Child("favorite"))
                    {
                        ImGuiHelpers.ScaledDummy(5);
                        using var totalIndent = ImRaii.PushIndent(5f);
                        max = ImGui.GetWindowContentRegionMax();
                        // Order by last downloaded, so the most recently used ones are at the top, making it more likely for users to find the one they want to apply quickly
                        foreach (var favorite in _filteredFavorites.OrderByDescending(k => k.Value.Favorite.LastDownloaded))
                        {
                            UiSharedService.DrawGrouped(() =>
                            {
                                var startPos = ImGui.GetCursorPosX();
                                var xPos = ImGui.GetCursorPosX();
                                ImGui.AlignTextToFramePadding();
                                DrawAddOrRemoveFavorite(favorite.Value.MetaInfo);

                                ImGui.SameLine();
                                var codeColor = favorite.Value.MetaInfo != null ? UiSharedService.GetBoolColor(favorite.Value.MetaInfo.CanBeDownloaded) : UIColors.Get("LightlessYellow");
                                UiSharedService.ColorText(favorite.Key, codeColor);
                                if (favorite.Value.MetaInfo != null && !favorite.Value.MetaInfo.CanBeDownloaded)
                                {
                                    UiSharedService.AttachToolTip("This data is incomplete on the server and cannot be downloaded. Contact the owner so they can fix it. If you are the owner, review the data in the MCD Online tab.");
                                }

                                var offsetFromRight = (max.X - ImGui.GetWindowPos().X) - _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ArrowRight).X
                                    - _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Plus).X - ImGui.GetStyle().ItemSpacing.X * 2;

                                ImGui.SameLine();
                                ImGui.SetCursorPosX(offsetFromRight);
                                GposeMetaInfoAction((meta) =>
                                {
                                    if (_uiSharedService.IconButton(FontAwesomeIcon.ArrowRight))
                                    {
                                        _ = _charaDataManager.ApplyCharaDataToGposeTarget(meta!);
                                    }
                                }, $"Apply Character data to {CharaName(_gposeTarget)}", favorite.Value.MetaInfo, _hasValidGposeTarget, false);
                                ImGui.SameLine();
                                GposeMetaInfoAction((meta) =>
                                {
                                    if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                                    {
                                        _ = _charaDataManager.SpawnAndApplyData(meta!);
                                    }
                                }, "Spawn and Apply Character data", favorite.Value.MetaInfo, _hasValidGposeTarget, true);

                                using var indent = ImRaii.PushIndent(xPos - startPos);
                                string uidText = string.Empty;
                                var uid = favorite.Key.Split(":")[0];
                                if (favorite.Value.MetaInfo != null)
                                {
                                    uidText = favorite.Value.MetaInfo.Uploader.AliasOrUID;
                                }
                                else
                                {
                                    uidText = uid;
                                }

                                var note = _serverConfigurationManager.GetNoteForUid(uid);
                                if (note != null)
                                {
                                    uidText = $"{note} ({uidText})";
                                }
                                ImGui.TextUnformatted(uidText);

                                ImGui.TextUnformatted("Last Use: ");
                                ImGui.SameLine();
                                ImGui.TextUnformatted(favorite.Value.Favorite.LastDownloaded == DateTime.MaxValue ? "Never" : favorite.Value.Favorite.LastDownloaded.ToString());

                                var desc = favorite.Value.Favorite.CustomDescription;
                                ImGui.SetNextItemWidth(max.X - xPos);
                                if (ImGui.InputTextWithHint("##desc", "Custom Description for Favorite", ref desc, 100))
                                {
                                    favorite.Value.Favorite.CustomDescription = desc;
                                    _configService.Save();
                                }

                                DrawPoseData(favorite.Value.MetaInfo, _gposeTargetIdentity, _hasValidGposeTarget);
                            });

                            ImGuiHelpers.ScaledDummy(5);
                        }

                        if (_configService.Current.FavoriteCodes.Count == 0)
                        {
                            UiSharedService.ColorTextWrapped("You have no favorites added. Add Favorites through the other tabs before you can use this tab.", UIColors.Get("LightlessYellow"));
                        }
                    }
                }
                break;

            case DataApplicationTab.Code:
                // Code application tab, where users can input a code to apply data
                using (var id = ImRaii.PushId("byCodeTab"))
                {
                    using var child = ImRaii.Child("sharedWithYouByCode", new(0, 0), false, ImGuiWindowFlags.AlwaysAutoResize);
                    DrawHelpFoldout("You can apply character data you have a code for in this tab. Provide the code in it's given format \"OwnerUID:DataId\" into the field below and click on " +
                                    "\"Get Info from Code\". This will provide you basic information about the data behind the code. Afterwards select an actor in GPose and press on \"Download and apply to <actor>\"." + Environment.NewLine + Environment.NewLine
                                    + "Description: as set by the owner of the code to give you more or additional information of what this code may contain." + Environment.NewLine
                                    + "Last Update: the date and time the owner of the code has last updated the data." + Environment.NewLine
                                    + "Is Downloadable: whether or not the code is downloadable and applicable. If the code is not downloadable, contact the owner so they can attempt to fix it." + Environment.NewLine + Environment.NewLine
                                    + "To download a code the code requires correct access permissions to be set by the owner. If getting info from the code fails, contact the owner to make sure they set their Access Permissions for the code correctly.");

                    ImGuiHelpers.ScaledDummy(5);
                    var metadataDownloadPending = _charaDataManager.DownloadMetaInfoTask is { IsCompleted: false };
                    using (ImRaii.Disabled(metadataDownloadPending))
                    {
                        ImGui.InputTextWithHint("##importCode", "Enter Data Code", ref _importCode, 100);
                    }
                    using (ImRaii.Disabled(string.IsNullOrEmpty(_importCode) || metadataDownloadPending))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleDown, "Get Info from Code"))
                        {
                            _charaDataManager.DownloadMetaInfo(_importCode);
                        }
                    }
                    GposeMetaInfoAction((meta) =>
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowRight, $"Download and Apply"))
                        {
                            _ = _charaDataManager.ApplyCharaDataToGposeTarget(meta!);
                        }
                    }, "Apply this Character Data to the current GPose actor", _charaDataManager.LastDownloadedMetaInfo, _hasValidGposeTarget, false);
                    ImGui.SameLine();
                    GposeMetaInfoAction((meta) =>
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, $"Download and Spawn"))
                        {
                            _ = _charaDataManager.SpawnAndApplyData(meta!);
                        }
                    }, "Spawn a new Brio actor and apply this Character Data", _charaDataManager.LastDownloadedMetaInfo, _hasValidGposeTarget, true);
                    ImGui.SameLine();
                    ImGui.AlignTextToFramePadding();
                    DrawAddOrRemoveFavorite(_charaDataManager.LastDownloadedMetaInfo);

                    ImGui.NewLine();
                    var downloadMetaInfoTask = _charaDataManager.DownloadMetaInfoTask;
                    if (downloadMetaInfoTask is { IsCompleted: false })
                    {
                        UiSharedService.ColorTextWrapped("Downloading meta info. Please wait.", UIColors.Get("LightlessYellow"));
                    }
                    else if (downloadMetaInfoTask is { IsCompletedSuccessfully: true } && !downloadMetaInfoTask.Result.Success)
                    {
                        UiSharedService.ColorTextWrapped(downloadMetaInfoTask.Result.Result, UIColors.Get("DimRed"));
                    }
                    else if (downloadMetaInfoTask is { IsCompleted: true })
                    {
                        _ = downloadMetaInfoTask.Exception;
                        UiSharedService.ColorTextWrapped("Failed to download character data metadata.", UIColors.Get("DimRed"));
                    }

                    using (ImRaii.Disabled(_charaDataManager.LastDownloadedMetaInfo == null))
                    {
                        ImGuiHelpers.ScaledDummy(5);
                        var metaInfo = _charaDataManager.LastDownloadedMetaInfo;
                        ImGui.TextUnformatted("Description");
                        ImGui.SameLine(150);
                        UiSharedService.TextWrapped(string.IsNullOrEmpty(metaInfo?.Description) ? "-" : metaInfo.Description);
                        ImGui.TextUnformatted("Last Update");
                        ImGui.SameLine(150);
                        ImGui.TextUnformatted(metaInfo?.UpdatedDate.ToLocalTime().ToString() ?? "-");
                        ImGui.TextUnformatted("Is Downloadable");
                        ImGui.SameLine(150);
                        _uiSharedService.BooleanToColoredIcon(metaInfo?.CanBeDownloaded ?? false, inline: false);
                        ImGui.TextUnformatted("Poses");
                        ImGui.SameLine(150);
                        if (metaInfo?.HasPoses ?? false)
                            DrawPoseData(metaInfo, _gposeTargetIdentity, _hasValidGposeTarget);
                        else
                            _uiSharedService.BooleanToColoredIcon(false, false);
                    }
                }
                break;

            case DataApplicationTab.YourOwn:
                // Your own data tab, where users can see and apply their own uploaded data
                using (var id = ImRaii.PushId("yourOwnTab"))
                {
                    DrawHelpFoldout("You can apply character data you created yourself in this tab. If the list is not populated press on \"Download your Character Data\"." + Environment.NewLine + Environment.NewLine
                                     + "To create new and edit your existing character data use the \"MCD Online\" tab.");

                    ImGuiHelpers.ScaledDummy(5);

                    using (ImRaii.Disabled(_charaDataManager.GetAllDataTask != null
                        || (_charaDataManager.DataGetTimeoutTask != null && !_charaDataManager.DataGetTimeoutTask.IsCompleted)))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowCircleDown, "Download your Character Data"))
                        {
                            _ = _charaDataManager.GetAllData(_disposalCts.Token);
                        }
                    }
                    if (_charaDataManager.DataGetTimeoutTask != null && !_charaDataManager.DataGetTimeoutTask.IsCompleted)
                    {
                        UiSharedService.AttachToolTip("You can only refresh all character data from server every minute. Please wait.");
                    }

                    PageLineDivider.Draw("Your Data",
                        UIColors.Get("LightlessPurple"),
                        UIColors.Get("LightlessPurple") with { W = 0.30f },
                        PageLineDividerAlignment.Start);

                    using var child = ImRaii.Child("ownDataChild", new(0, 0), false, ImGuiWindowFlags.AlwaysAutoResize);
                    using var indent = ImRaii.PushIndent(10f);
                    foreach (var data in _charaDataManager.OwnCharaData.Values)
                    {
                        var hasMetaInfo = _charaDataManager.TryGetMetaInfo(data.FullId, out var metaInfo);
                        if (!hasMetaInfo) continue;
                        DrawMetaInfoData(_gposeTarget, _hasValidGposeTarget, metaInfo!, true);
                    }

                    ImGuiHelpers.ScaledDummy(5);
                }
                break;

            case DataApplicationTab.SharedWithYou:
                // Shared with you Tab, shows the information of characters that been shared with you
                using (var id = ImRaii.PushId("sharedWithYouTab"))
                {
                    DrawHelpFoldout("You can apply character data shared with you implicitly in this tab. Shared Character Data are Character Data entries that have \"Sharing\" set to \"Shared\" and you have access through those by meeting the access restrictions, " +
                                    "i.e. you were specified by your UID to gain access or are paired with the other user according to the Access Restrictions setting." + Environment.NewLine + Environment.NewLine
                                    + "Filter if needed to find a specific entry, then just press on \"Apply to <actor>\" and it will download and apply the Character Data to the currently targeted GPose actor." + Environment.NewLine + Environment.NewLine
                                    + "Note: Shared Data of Pairs you have paused will not be shown here.");

                    ImGuiHelpers.ScaledDummy(5);

                    DrawUpdateSharedDataButton();
                    ImGuiHelpers.ScaledDummy(4);

                    var filterWidth = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
                    ImGui.SetNextItemWidth(filterWidth);
                    if (ImGui.InputTextWithHint("##filter", "Filter by UID/Note", ref _sharedWithYouOwnerFilter, 30))
                        UpdateFilteredItems();
                    ImGui.SetNextItemWidth(filterWidth);
                    if (ImGui.InputTextWithHint("##filterDesc", "Filter by Description", ref _sharedWithYouDescriptionFilter, 50))
                        UpdateFilteredItems();
                    if (ImGui.Checkbox("Only show downloadable", ref _sharedWithYouDownloadableFilter))
                        UpdateFilteredItems();

                    ImGuiHelpers.ScaledDummy(4);

                    // Filtering the shared data with the given settings
                    if (_filteredDict == null && _charaDataManager.GetSharedWithYouTask == null)
                    {
                        _filteredDict = _charaDataManager.SharedWithYouData
                            .ToDictionary(k =>
                            {
                                var note = _serverConfigurationManager.GetNoteForUid(k.Key.UID);
                                if (note == null) return k.Key.AliasOrUID;
                                return $"{note} ({k.Key.AliasOrUID})";
                            }, k => k.Value, StringComparer.OrdinalIgnoreCase)
                            .Where(k => string.IsNullOrEmpty(_sharedWithYouOwnerFilter) || k.Key.Contains(_sharedWithYouOwnerFilter))
                            .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase).ToDictionary();
                    }

                    using var child = ImRaii.Child("sharedWithYouChild", new(0, 0), border: false, ImGuiWindowFlags.AlwaysAutoResize);
                    ImGuiHelpers.ScaledDummy(2);
                    // For each filtered entry, draw a card to show information of it.
                    foreach (var entry in _filteredDict ?? [])
                    {
                        UiSharedService.DrawTree($"{entry.Key} - [{entry.Value.Count} Character Data Sets]##{entry.Key}", () =>
                        {
                            foreach (var data in entry.Value)
                            {
                                DrawMetaInfoData(_gposeTarget, _hasValidGposeTarget, data);
                            }
                            ImGuiHelpers.ScaledDummy(5);
                        });
                    }
                }
                break;

            case DataApplicationTab.FromMcdf:
                // From MCDF Tab, lets you load in characters with an MCDF file
                using (var id = ImRaii.PushId("applyMcdfTab"))
                {
                    using var child = ImRaii.Child("applyMcdf", new(0, 0), false, ImGuiWindowFlags.AlwaysAutoResize);
                    DrawHelpFoldout("You can apply character data shared with you using a MCDF file in this tab." + Environment.NewLine + Environment.NewLine
                                    + "Load the MCDF first via the \"Load MCDF\" button which will give you the basic description that the owner has set during export." + Environment.NewLine
                                    + "You can then apply it to any handled GPose actor." + Environment.NewLine + Environment.NewLine
                                    + "MCDF to share with others can be generated using the \"MCDF Export\" tab at the top.");

                    ImGuiHelpers.ScaledDummy(5);

                    if (_charaDataManager.LoadedMcdfHeader == null || _charaDataManager.LoadedMcdfHeader.IsCompleted)
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.FolderOpen, "Load MCDF"))
                        {
                            _fileDialogManager.OpenFileDialog("Pick MCDF file", ".mcdf", (success, paths) =>
                            {
                                if (!success) return;
                                if (paths.FirstOrDefault() is not string path) return;

                                _configService.Current.LastSavedCharaDataLocation = Path.GetDirectoryName(path) ?? string.Empty;
                                _configService.Save();

                                _charaDataManager.LoadMcdf(path);
                            }, 1, Directory.Exists(_configService.Current.LastSavedCharaDataLocation) ? _configService.Current.LastSavedCharaDataLocation : null);
                        }
                        UiSharedService.AttachToolTip("Load MCDF Metadata into memory");
                        if (_charaDataManager.LoadedMcdfHeader is { IsCompletedSuccessfully: true } loadedMcdfHeader)
                        {
                            ImGui.TextUnformatted("Loaded file");
                            ImGui.SameLine(200);
                            UiSharedService.TextWrapped(loadedMcdfHeader.Result.LoadedFile.FilePath);
                            ImGui.Text("Description");
                            ImGui.SameLine(200);
                            UiSharedService.TextWrapped(loadedMcdfHeader.Result.LoadedFile.CharaFileData.Description);

                            ImGuiHelpers.ScaledDummy(5);

                            bool releaseMcdfCollection = _configService.Current.ReleaseMcdfCollectionAfterApply;
                            if (ImGui.Checkbox("Use actor's Penumbra collection after applying MCDF", ref releaseMcdfCollection))
                            {
                                _configService.Current.ReleaseMcdfCollectionAfterApply = releaseMcdfCollection;
                                _configService.Save();
                            }
                            UiSharedService.AttachToolTip(
                                "Allows the actor's assigned Penumbra collection and custom animations to work after the MCDF appearance is loaded."
                                + UiSharedService.TooltipSeparator
                                + "A later redraw can remove the loaded MCDF appearance. Disable this to keep Lightless's temporary collection assigned instead.");

                            ImGuiHelpers.ScaledDummy(5);

                            using (ImRaii.Disabled(!_hasValidGposeTarget))
                            {
                                if (_uiSharedService.IconTextButton(FontAwesomeIcon.ArrowRight, "Apply"))
                                {
                                    _ = _charaDataManager.McdfApplyToGposeTarget();
                                }
                                UiSharedService.AttachToolTip($"Apply to {_gposeTarget}");
                                ImGui.SameLine();
                                using (ImRaii.Disabled(!_charaDataManager.BrioAvailable))
                                {
                                    if (_uiSharedService.IconTextButton(FontAwesomeIcon.Plus, "Spawn Actor and Apply"))
                                    {
                                        _ = _charaDataManager.McdfSpawnApplyToGposeTarget();
                                    }
                                }
                            }
                        }
                        if ((_charaDataManager.LoadedMcdfHeader?.IsFaulted ?? false) || (_charaDataManager.McdfApplicationTask?.IsFaulted ?? false))
                        {
                            UiSharedService.ColorTextWrapped("Failure to read MCDF file. MCDF file is possibly corrupt. Re-export the MCDF file and try again.",
                                UIColors.Get("DimRed"));
                            UiSharedService.ColorTextWrapped("Note: if this is your MCDF, try redrawing yourself, wait and re-export the file. " +
                                "If you received it from someone else have them do the same.", UIColors.Get("LightlessYellow"));
                        }
                    }
                    else
                    {
                        UiSharedService.ColorTextWrapped("Loading Character...", UIColors.Get("LightlessYellow"));
                    }
                }
                break;
        }
    }

    /// <summary>
    /// Draws MCDF Export page
    /// </summary>
    private void DrawMcdfExport()
    {
        // Applies the UI style of the Setings page into the MCDF Export Page.
        using var chromeScope = SettingsPageChromeScope.Push();
        using var buttonScope = SettingsActionButtonScope.Push();

        PageLineDivider.Draw("Lightless Character Data File Export",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);

        // Makes an foldout to not clutter up the screen with text if not needed
        DrawHelpFoldout("This feature allows you to pack your character into a MCDF file and manually send it to other people. MCDF files can officially only be imported during GPose through Lightless. " +
            "Be aware that the possibility exists that people write unofficial custom exporters to extract the containing data.");

        ImGuiHelpers.ScaledDummy(5);

        ImGui.Checkbox("##readExport", ref _readExport);
        ImGui.SameLine();
        UiSharedService.TextWrapped("I understand that by exporting my character data into a file and sending it to other people I am giving away my current character appearance irrevocably. People I am sharing my data with have the ability to share it with other people without limitations.");

        if (_readExport)
        {
            ImGui.Indent();

            ImGui.InputTextWithHint("Export Descriptor", "This description will be shown on loading the data", ref _exportDescription, 255);
            if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Export Character as MCDF"))
            {
                string defaultFileName = string.IsNullOrEmpty(_exportDescription)
                    ? "export.mcdf"
                    : string.Join('_', $"{_exportDescription}.mcdf".Split(Path.GetInvalidFileNameChars()));
                _uiSharedService.FileDialogManager.SaveFileDialog("Export Character to file", ".mcdf", defaultFileName, ".mcdf", (success, path) =>
                {
                    if (!success) return;

                    _configService.Current.LastSavedCharaDataLocation = Path.GetDirectoryName(path) ?? string.Empty;
                    _configService.Save();

                    _charaDataManager.SaveLightlessCharaFile(_exportDescription, path);
                    _exportDescription = string.Empty;
                }, Directory.Exists(_configService.Current.LastSavedCharaDataLocation) ? _configService.Current.LastSavedCharaDataLocation : null);
            }
            UiSharedService.ColorTextWrapped("Note: For best results make sure you have everything you want to be shared as well as the correct character appearance" +
                " equipped and redraw your character before exporting.", UIColors.Get("LightlessYellow"));

            ImGui.Unindent();
        }
    }

    /// <summary>
    /// Draws a card with the given character data information and application controls.
    /// </summary>
    /// <param name="selectedGposeActor">The currently selected GPose actor.</param>
    /// <param name="hasValidGposeTarget">Indicates if there is a valid GPose target.</param>
    /// <param name="data">The character data to display.</param>
    /// <param name="canOpen">Indicates if the data can be opened in the MCD Online Editor.</param>
    private void DrawMetaInfoData(string selectedGposeActor, bool hasValidGposeTarget, CharaDataMetaInfoExtendedDto data, bool canOpen = false)
    {
        ImGuiHelpers.ScaledDummy(5);
        using var entryId = ImRaii.PushId(data.FullId);

        var startPos = ImGui.GetCursorPosX();
        var maxPos = ImGui.GetWindowContentRegionMax().X;
        var availableWidth = maxPos - startPos;

        var cardDrawList = ImGui.GetWindowDrawList();
        cardDrawList.ChannelsSplit(2);
        cardDrawList.ChannelsSetCurrent(1);

        using (ImRaii.Group())
        {
            ImGuiHelpers.ScaledDummy(0, 4f);
            using var leftPad = ImRaii.PushIndent(8f);

            var btnColW = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.ArrowRight).X
                          + 4f * ImGuiHelpers.GlobalScale;
            var tableWidth = availableWidth - 8f * ImGuiHelpers.GlobalScale;
            using var layoutTable = ImRaii.Table("##metaCard", 2, ImGuiTableFlags.None, new Vector2(tableWidth, 0));
            if (layoutTable)
            {
                ImGui.TableSetupColumn("##cardContent", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("##cardButtons", ImGuiTableColumnFlags.WidthFixed, btnColW);
                ImGui.TableNextRow();

                
                ImGui.TableNextColumn();
                DrawAddOrRemoveFavorite(data);
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                UiSharedService.ColorText(data.FullId, UiSharedService.GetBoolColor(data.CanBeDownloaded));
                UiSharedService.AttachToolTip(data.CanBeDownloaded
                    ? $"Last Updated: {data.UpdatedDate}"
                    : "This data is incomplete on the server and cannot be downloaded. Contact the owner so they can fix it. If you are the owner, review the data in the MCD Online tab.");

                if (canOpen)
                {
                    using (ImRaii.Disabled(_isHandlingSelf))
                    {
                        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Edit, "Open in MCD Online Editor"))
                        {
                            OpenEditEntry(data.Id);
                            _openMcdOnlineOnNextRun = true;
                        }
                    }
                    if (_isHandlingSelf)
                    {
                        UiSharedService.AttachToolTip("Cannot use MCD Online while having Character Data applied to self.");
                    }
                }

                var colWidth = ImGui.GetContentRegionAvail().X;
                if (string.IsNullOrEmpty(data.Description))
                    UiSharedService.ColorTextWrapped("No description set", ImGuiColors.DalamudGrey, colWidth);
                else
                    UiSharedService.TextWrapped(data.Description, colWidth);

                DrawPoseData(data, _gposeTargetIdentity, hasValidGposeTarget);

                
                ImGui.TableNextColumn();
                GposeMetaInfoAction((meta) =>
                {
                    if (_uiSharedService.IconButton(FontAwesomeIcon.ArrowRight))
                        _ = _charaDataManager.ApplyCharaDataToGposeTarget(meta!);
                }, $"Apply Character data to {CharaName(selectedGposeActor)}", data, hasValidGposeTarget, false);

                GposeMetaInfoAction((meta) =>
                {
                    if (_uiSharedService.IconButton(FontAwesomeIcon.Plus))
                        _ = _charaDataManager.SpawnAndApplyData(meta!);
                }, "Spawn and Apply Character data", data, hasValidGposeTarget, true);
            }

            ImGuiHelpers.ScaledDummy(0, 4f);
        }

        // Drawing the card background after drawing the content, so the buttons are on top of the card background.
        var cardPad    = ImGui.GetStyle().ItemInnerSpacing;
        var cardMin    = ImGui.GetItemRectMin() - cardPad;
        var cardMax    = ImGui.GetItemRectMax() + cardPad;
        var cardAccent = UIColors.Get("LightlessPurple");
        var cardScale  = ImGuiHelpers.GlobalScale;
        var cardRound  = 6f * cardScale;

        cardDrawList.ChannelsSetCurrent(0);

        var bodyFill = Vector4.Lerp(new Vector4(0.08f, 0.08f, 0.11f, 0.97f), cardAccent, 0.09f);
        bodyFill.W = 0.97f;
        cardDrawList.AddRectFilled(cardMin, cardMax, ImGui.GetColorU32(bodyFill), cardRound);

        cardDrawList.AddRectFilled(
            cardMin,
            new Vector2(cardMin.X + (3f * cardScale), cardMax.Y),
            ImGui.GetColorU32(cardAccent with { W = 0.82f }),
            cardRound,
            ImDrawFlags.RoundCornersLeft);

        cardDrawList.AddRect(cardMin, cardMax, ImGui.GetColorU32(cardAccent with { W = 0.38f }), cardRound);

        // Merging the draw list channels back together to render the card background behind the content.
        cardDrawList.ChannelsMerge();
    }


    /// <summary>
    /// Draws pose data information and application controls for a given character data meta info.
    /// </summary>
    /// <param name="metaInfo">The character data meta info.</param>
    /// <param name="actor">The GPose actor.</param>
    /// <param name="hasValidGposeTarget">Indicates if there is a valid GPose target.</param>
    private void DrawPoseData(CharaDataMetaInfoExtendedDto? metaInfo, ActorIdentity? actor, bool hasValidGposeTarget)
    {
        // If there is no pose data, return early to not draw anything.
        if (metaInfo == null || !metaInfo.HasPoses) return;

        bool isInGpose = _uiSharedService.IsInGpose;
        var start = ImGui.GetCursorPosX();
        // For each pose, draw icons to indicate if pose data and world data is available, and application controls depending on the context (in GPose or not).
        foreach (var item in metaInfo.PoseExtended)
        {
            if (!item.HasPoseData) continue;

            float DrawIcon(float s)
            {
                // Draw the pose data and world data availability icons, with a special effect if world data is available to make it more visible.
                ImGui.SetCursorPosX(s);
                var posX = ImGui.GetCursorPosX();
                _uiSharedService.IconText(item.HasWorldData ? FontAwesomeIcon.Circle : FontAwesomeIcon.Running);
                if (item.HasWorldData)
                {
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(posX);
                    using var col = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.WindowBg));
                    _uiSharedService.IconText(FontAwesomeIcon.Running);
                    ImGui.SameLine();
                    ImGui.SetCursorPosX(posX);
                    _uiSharedService.IconText(FontAwesomeIcon.Running);
                }
                ImGui.SameLine();
                return ImGui.GetCursorPosX();
            }

            // Generate the tooltip text based on the available data and context, and draw the application controls for the pose data.
            string tooltip = string.IsNullOrEmpty(item.Description) ? "No description set" : "Pose Description: " + item.Description;
            if (!isInGpose)
            {
                start = DrawIcon(start);
                UiSharedService.AttachToolTip(tooltip + UiSharedService.TooltipSeparator + (item.HasWorldData ? GetWorldDataTooltipText(item) + UiSharedService.TooltipSeparator + "Click to show on Map" : string.Empty));
                if (item.HasWorldData && ImGui.IsItemClicked(ImGuiMouseButton.Left))
                {
                    _dalamudUtilService.SetMarkerAndOpenMap(item.Position, item.Map);
                }
            }
            else
            {
                var actorName = actor?.Name ?? "Invalid Target";
                tooltip += UiSharedService.TooltipSeparator + $"Left Click: Apply this pose to {CharaName(actorName)}";
                if (item.HasWorldData) tooltip += Environment.NewLine + $"CTRL+Right Click: Apply world position to {CharaName(actorName)}."
                        + UiSharedService.TooltipSeparator + "!!! CAUTION: Applying world position will likely yeet this actor into nirvana. Use at your own risk !!!";
                GposePoseAction(() =>
                {
                    start = DrawIcon(start);
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Left))
                    {
                        if (actor is { } target)
                            _ = _charaDataManager.ApplyPoseData(item, target);
                    }
                    if (ImGui.IsItemClicked(ImGuiMouseButton.Right) && UiSharedService.CtrlPressed())
                    {
                        if (actor is { } target)
                            _ = _charaDataManager.ApplyWorldDataToTarget(item, target);
                    }
                }, tooltip, hasValidGposeTarget);
                ImGui.SameLine();
            }
        }
        if (metaInfo.PoseExtended.Count != 0) ImGui.NewLine();
    }

    /// <summary>
    /// Draws the settings UI for the character data hub.
    /// </summary>
    private void DrawSettings()
    {
        // Applies the UI style of the Settings page into the Settings UI of character data hub.
        using var chromeScope = SettingsPageChromeScope.Push();
        using var buttonScope = SettingsActionButtonScope.Push();

        PageLineDivider.Draw("Settings",
            UIColors.Get("LightlessPurple"),
            UIColors.Get("LightlessPurple") with { W = 0.30f },
            PageLineDividerAlignment.Start);
        bool openInGpose = _configService.Current.OpenLightlessHubOnGposeStart;
        if (ImGui.Checkbox("Open Character Data Hub when GPose loads", ref openInGpose))
        {
            _configService.Current.OpenLightlessHubOnGposeStart = openInGpose;
            _configService.Save();
        }
        _uiSharedService.DrawHelpText("This will automatically open the import menu when loading into Gpose. If unchecked you can open the menu manually with /light gpose");
        bool downloadDataOnConnection = _configService.Current.DownloadMcdDataOnConnection;
        if (ImGui.Checkbox("Download MCD Online Data on connecting", ref downloadDataOnConnection))
        {
            _configService.Current.DownloadMcdDataOnConnection = downloadDataOnConnection;
            _configService.Save();
        }
        _uiSharedService.DrawHelpText("This will automatically download MCD Online data (Your Own and Shared with You) once a connection is established to the server.");

        bool showHelpTexts = _configService.Current.ShowHelpTexts;
        if (ImGui.Checkbox("Show \"What is this? (Explanation / Help)\" foldouts", ref showHelpTexts))
        {
            _configService.Current.ShowHelpTexts = showHelpTexts;
            _configService.Save();
        }

        ImGui.Checkbox("Abbreviate Chara Names", ref _abbreviateCharaName);
        _uiSharedService.DrawHelpText("This setting will abbreviate displayed names. This setting is not persistent and will reset between restarts.");

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted("Last Export Folder");
        ImGui.SameLine(300);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(string.IsNullOrEmpty(_configService.Current.LastSavedCharaDataLocation) ? "Not set" : _configService.Current.LastSavedCharaDataLocation);
        if (_uiSharedService.IconTextButton(FontAwesomeIcon.Ban, "Clear Last Export Folder"))
        {
            _configService.Current.LastSavedCharaDataLocation = string.Empty;
            _configService.Save();
        }
        _uiSharedService.DrawHelpText("Use this if the Load or Save MCDF file dialog does not open");
    }

    /// <summary>
    /// Draws a foldout with the given text if the user has enabled help texts in the settings.
    /// </summary>
    /// <param name="text">The text to display in the foldout.</param>
    private void DrawHelpFoldout(string text)
    {
        if (_configService.Current.ShowHelpTexts)
        {
            ImGuiHelpers.ScaledDummy(5);
            UiSharedService.DrawTree("What is this? (Explanation / Help)", () =>
            {
                UiSharedService.TextWrapped(text);
            });
        }
    }

    /// <summary>
    /// Disables the UI if the given condition is true, executes the provided draw action, and then re-enables the UI if it was disabled.
    /// </summary>
    /// <param name="drawAction"></param>
    private void DisableUI(Action drawAction)
    {
        if (_disableUI) ImGui.EndDisabled();
        drawAction();
        if (_disableUI) ImGui.BeginDisabled();
    }
}