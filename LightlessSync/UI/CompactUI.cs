using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using LightlessSync.API.Data.Extensions;
using LightlessSync.API.Dto.Group;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.LightFinder;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.OAuth;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI.Components;
using LightlessSync.UI.FreyjaUI;
using LightlessSync.UI.Handlers;
using LightlessSync.UI.Models;
using LightlessSync.UI.Services;
using LightlessSync.UI.Style;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.SignalR.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Reflection;

namespace LightlessSync.UI;

public class CompactUi : WindowMediatorSubscriberBase
{
    #region Constants

    private const float CompactUiWidth = 430f;
    private const float InitialFooterHeightEstimate = 82f;
    private const float CompactSidebarRailRounding = 4f;
    private const float CompactSidebarRailBorderThickness = 8f;
    private const float CompactSidebarRailBackgroundAlpha = 0.14f;
    private const float CompactSidebarRailBorderAlpha = 0.18f;
    private const float CompactSidebarRailHighlightAlpha = 0.10f;
    private const int CompactSidebarDotColumns = 5;
    private const float CompactSidebarDotSpacing = 8f;
    private const float CompactSidebarDotRadius = 0.8f;
    private const float CompactSidebarDotInset = 6f;
    private const float CompactSidebarDotAlpha = 0.16f;
    private const float CompactSidebarToggleHeight = 16f;
    private const float CompactSidebarToggleBottomPadding = 6f;
    private const float CompactSidebarToggleHorizontalInset = 4f;
    private const float CompactSidebarToggleRounding = 6f;
    private const float ConnectButtonHighlightThickness = 14f;
    private const float CompactWarningBannerSpacing = 0f;
    private static readonly TimeSpan DrawFolderRefreshDelay = TimeSpan.FromMilliseconds(150);

    #endregion

    #region Services

    private readonly ApiController _apiController;
    private readonly CharacterAnalyzer _characterAnalyzer;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly DrawEntityFactory _drawEntityFactory;
    private readonly FileUploadManager _fileTransferManager;
    private readonly IpcManager _ipcManager;
    private readonly LightFinderService _broadcastService;
    private readonly ChatConfigService _chatConfigService;
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator _lightlessMediator;
    private readonly PlayerPerformanceConfigService _playerPerformanceConfig;
    private readonly PairUiService _pairUiService;
    private readonly ServerConfigurationManager _serverManager;
    private readonly TagHandler _tagHandler;
    private readonly ITextureProvider _textureProvider;
    private readonly UiSharedService _uiSharedService;
    private readonly ZoneChatUi _zoneChatUi;
    private readonly OAuth2StatusPanel _oauthPanel;

    #endregion

    #region UI Components

    private readonly AnimatedHeader _animatedHeader = new();
    private readonly DotBackdropRenderer _sidebarDotRenderer = new();
    private readonly RenamePairTagUi _renamePairTagUi;
    private readonly RenameSyncshellTagUi _renameSyncshellTagUi;
    private readonly SelectPairForTagUi _selectPairsForGroupUi;
    private readonly SelectSyncshellForTagUi _selectSyncshellForTagUi;
    private readonly SelectTagForPairUi _selectTagForPairUi;
    private readonly SelectTagForSyncshellUi _selectTagForSyncshellUi;
    private readonly SeluneBrush _mainColumnBrush = new();
    private readonly SeluneBrush _seluneBrush = new();
    private readonly SeluneBrush _sidebarButtonBrush = new();
    private readonly SeluneBrush _sidebarRailBrush = new();
    private readonly TopTabMenu _tabMenu;
    private readonly OptimizationSummaryCard _optimizationSummaryCard;
    private readonly Banner _freyjaBanner;

    #endregion

    #region State

    private readonly ConcurrentDictionary<string, DownloadUiTrackedEntry> _currentDownloads = new(StringComparer.Ordinal);
    private List<IDrawFolder> _drawFolders = [];
    private bool _drawFoldersDirty = true;
    private DateTime _drawFoldersRefreshNotBeforeUtc = DateTime.MinValue;
    private Pair? _focusedPair;
    private Pair? _lastAddedUser;
    private string _lastAddedUserComment = string.Empty;
    private Vector2 _lastPosition = Vector2.One;
    private Vector2 _lastSize = Vector2.One;
    private int _pendingFocusFrame = -1;
    private Pair? _pendingFocusPair;
    private bool _showModalForUserAddition;
    private float _footerPartHeight;
    private bool _hasFooterPartHeight;
    private bool _showCompactChat;
    private bool _wasOpen;
    private float _windowContentWidth;

    #endregion

    #region Constructor

    public CompactUi(
        ILogger<CompactUi> logger,
        UiSharedService uiShared,
        BlacklistService blacklistService,
        LightlessConfigService configService,
        ApiController apiController,
        PairUiService pairUiService,
        ServerConfigurationManager serverManager,
        LightlessMediator mediator,
        FileUploadManager fileTransferManager,
        TagHandler tagHandler,
        DrawEntityFactory drawEntityFactory,
        SelectTagForPairUi selectTagForPairUi,
        SelectPairForTagUi selectPairForTagUi,
        RenamePairTagUi renameTagUi,
        SelectTagForSyncshellUi selectTagForSyncshellUi,
        SelectSyncshellForTagUi selectSyncshellForTagUi,
        RenameSyncshellTagUi renameSyncshellTagUi,
        PerformanceCollectorService performanceCollectorService,
        IpcManager ipcManager,
        LightFinderService broadcastService,
        CharacterAnalyzer characterAnalyzer,
        PlayerPerformanceConfigService playerPerformanceConfig,
        PairRequestService pairRequestService,
        DalamudUtilService dalamudUtilService,
        NotificationService lightlessNotificationService,
        LightFinderScannerService lightFinderScannerService,
        ChatConfigService chatConfigService,
        ZoneChatUi zoneChatUi,
        TextureProcessingQueue textureProcessingQueue,
        ModelProcessingQueue modelProcessingQueue,
        ITextureProvider textureProvider,
        OAuth2StatusPanel oauthPanel,
        OAuth2StateService oauthState)
        : base(logger, mediator, "###LightlessSyncMainUI", performanceCollectorService)
    {
        _uiSharedService = uiShared;
        _textureProvider = textureProvider;
        _chatConfigService = chatConfigService;
        _configService = configService;
        _apiController = apiController;
        _pairUiService = pairUiService;
        _serverManager = serverManager;
        _fileTransferManager = fileTransferManager;
        _tagHandler = tagHandler;
        _drawEntityFactory = drawEntityFactory;
        _selectTagForPairUi = selectTagForPairUi;
        _selectTagForSyncshellUi = selectTagForSyncshellUi;
        _selectSyncshellForTagUi = selectSyncshellForTagUi;
        _renameSyncshellTagUi = renameSyncshellTagUi;
        _selectPairsForGroupUi = selectPairForTagUi;
        _renamePairTagUi = renameTagUi;
        _ipcManager = ipcManager;
        _broadcastService = broadcastService;
        _dalamudUtilService = dalamudUtilService;
        _zoneChatUi = zoneChatUi;
        _oauthPanel = oauthPanel;
            _tabMenu = new TopTabMenu(
            Mediator,
            _apiController,
            _uiSharedService,
            pairRequestService,
            dalamudUtilService,
            broadcastService,
            lightFinderScannerService,
            blacklistService,
            chatConfigService,
            ToggleCompactChat,
            IsCompactChatOpen,
            GetCompactSidebarPosition);
        Mediator.Subscribe<PairFocusCharacterMessage>(this, msg => RegisterFocusCharacter(msg.Pair));

        WindowBuilder.For(this)
            .AllowPinning(true)
            .AllowClickthrough(false)
            .SetSizeConstraints(new Vector2(CompactUiWidth, 400), new Vector2(CompactUiWidth, 2000))
            .AddFlags(ImGuiWindowFlags.NoDocking)
            .AddTitleBarButton(FontAwesomeIcon.Cog, "Open Lightless Settings", () => Mediator.Publish(new UiToggleMessage(typeof(SettingsUi))))
            .AddTitleBarButton(FontAwesomeIcon.Book, "Open Lightless Event Viewer", () => Mediator.Publish(new UiToggleMessage(typeof(EventViewerUI))))
            .Apply();

        InvalidateDrawFolders(immediate: true);

        _animatedHeader.Height = 120f;

#if DEBUG
        string dev = "Dev Build";
        WindowName = $"Lightless {dev} ({GetTitlebarBuildVersion()})###LightlessSyncMainUI";
        Toggle();
#else
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        WindowName = $"Lightless {ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}###LightlessSyncMainUI";
#endif
        Mediator.Subscribe<SwitchToMainUiMessage>(this, (_) => IsOpen = true);
        Mediator.Subscribe<SwitchToIntroUiMessage>(this, (_) => IsOpen = false);
        Mediator.Subscribe<CutsceneStartMessage>(this, (_) => UiSharedService_GposeStart());
        Mediator.Subscribe<CutsceneEndMessage>(this, (_) => UiSharedService_GposeEnd());
        Mediator.Subscribe<OpenCompactChatPanelMessage>(this, _ =>
        {
            if (!_chatConfigService.Current.UseCompactUiChat)
            {
                return;
            }

            IsOpen = true;
            _showCompactChat = true;
            _zoneChatUi.IsOpen = false;
        });
        Mediator.Subscribe<DownloadStartedMessage>(this, msg =>
        {
            _currentDownloads[msg.DownloadKey] = new DownloadUiTrackedEntry(
                msg.Handler,
                msg.OwnerKey,
                msg.DisplayName,
                new Dictionary<string, FileDownloadStatus>(msg.DownloadStatus, StringComparer.Ordinal));
        });
        Mediator.Subscribe<DownloadFinishedMessage>(this, msg => _currentDownloads.TryRemove(msg.DownloadKey, out _));
        Mediator.Subscribe<DownloadClearedMessage>(this, msg =>
        {
            if (string.IsNullOrWhiteSpace(msg.DownloadKey))
            {
                _currentDownloads.Clear();
                return;
            }

            _currentDownloads.TryRemove(msg.DownloadKey, out _);
        });
        Mediator.Subscribe<RefreshUiMessage>(this, _ => InvalidateDrawFolders(immediate: true));
        Mediator.Subscribe<PairDataChangedMessage>(this, _ => InvalidateDrawFolders());
        Mediator.Subscribe<ConnectedMessage>(this, _ => InvalidateDrawFolders(immediate: true));

        _characterAnalyzer = characterAnalyzer;
        _playerPerformanceConfig = playerPerformanceConfig;
        _lightlessMediator = mediator;
        _optimizationSummaryCard = new OptimizationSummaryCard(
            _uiSharedService,
            _pairUiService,
            _playerPerformanceConfig,
            _fileTransferManager,
            _lightlessMediator,
            textureProcessingQueue,
            modelProcessingQueue);
        _freyjaBanner = new Banner(_uiSharedService);
    }

    #endregion

    #region Lifecycle

    public override void OnClose()
    {
        ForceReleaseFocus();
        _animatedHeader.ClearParticles();
        base.OnClose();
    }

    protected override void DrawInternal()
    {
        PruneInvalidDownloads();

        var drawList = ImGui.GetWindowDrawList();
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        using var selune = Selune.Begin(_seluneBrush, drawList, windowPos, windowSize);

        _windowContentWidth = UiSharedService.GetWindowContentRegionWidth();
        var style = ImGui.GetStyle();
        var gradientInset = 4f * ImGuiHelpers.GlobalScale;

        if (_apiController.ServerState is ServerState.Connected)
        {
            var pairSnapshot = _pairUiService.GetSnapshot();
            RefreshDrawFoldersIfNeeded(pairSnapshot);

            _animatedHeader.EnableParticles = _configService.Current.EnableParticleEffects;
            _animatedHeader.EnableBottomGradient = true;
            _animatedHeader.GradientHeight = 250f;

            var startCursorY = ImGui.GetCursorPosY();
            _animatedHeader.Draw(_windowContentWidth, (_, _) => { });
            ImGui.SetCursorPosY(startCursorY);

            if (!_chatConfigService.Current.UseCompactUiChat)
            {
                _showCompactChat = false;
            }

            EnsureDrawFoldersUpToDate(pairSnapshot);
            Vector2 sidebarRailWindowPos;
            Vector2 sidebarRailWindowSize;
            var bodyHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y);
            var availableBodyWidth = UiSharedService.GetWindowContentRegionWidth();
            var sidebarWidth = _tabMenu.GetSidebarWidth();
            var sidebarGap = style.ItemSpacing.X;
            var mainColumnWidth = MathF.Max(1f, availableBodyWidth - sidebarWidth - sidebarGap);

            if (IsCompactSidebarOnRight())
            {
                DrawCompactMainColumn(drawList, mainColumnWidth, bodyHeight, gradientInset);
                ImGui.SameLine(0f, sidebarGap);
                DrawCompactSidebarColumn(pairSnapshot, drawList, sidebarWidth, bodyHeight, out sidebarRailWindowPos, out sidebarRailWindowSize);
            }
            else
            {
                DrawCompactSidebarColumn(pairSnapshot, drawList, sidebarWidth, bodyHeight, out sidebarRailWindowPos, out sidebarRailWindowSize);
                ImGui.SameLine(0f, sidebarGap);
                DrawCompactMainColumn(drawList, mainColumnWidth, bodyHeight, gradientInset);
            }

            selune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
            DrawSidebarRailHighlight(drawList, sidebarRailWindowPos, sidebarRailWindowSize);
            using (ImRaii.PushId("group-pair-popup")) _selectPairsForGroupUi.Draw(pairSnapshot.DirectPairs);
            using (ImRaii.PushId("group-syncshell-popup")) _selectSyncshellForTagUi.Draw(pairSnapshot.Groups);
            using (ImRaii.PushId("group-pair-edit")) _renamePairTagUi.Draw();
            using (ImRaii.PushId("group-syncshell-edit")) _renameSyncshellTagUi.Draw();
            using (ImRaii.PushId("grouping-pair-popup")) _selectTagForPairUi.Draw();
            using (ImRaii.PushId("grouping-syncshell-popup")) _selectTagForSyncshellUi.Draw();
        }
        else
        {
            using (ImRaii.PushId("disconnected-state")) DrawCompactDisconnectedStateScreen();
            selune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
            selune.Animate(ImGui.GetIO().DeltaTime);
        }

        ProcessFocusTracker();

        var lastAddedPair = _pairUiService.GetLastAddedPair();
        if (_configService.Current.OpenPopupOnAdd && lastAddedPair is not null)
        {
            _lastAddedUser = lastAddedPair;
            _pairUiService.ClearLastAddedPair();
            ImGui.OpenPopup("Set Notes for New User");
            _showModalForUserAddition = true;
            _lastAddedUserComment = string.Empty;
        }

        if (ImGui.BeginPopupModal("Set Notes for New User", ref _showModalForUserAddition, UiSharedService.PopupWindowFlags))
        {
            if (_lastAddedUser == null)
            {
                _showModalForUserAddition = false;
            }
            else
            {
                UiSharedService.TextWrapped($"You have successfully added {_lastAddedUser.UserData.AliasOrUID}. Set a local note for the user in the field below:");
                ImGui.InputTextWithHint("##noteforuser", $"Note for {_lastAddedUser.UserData.AliasOrUID}", ref _lastAddedUserComment, 100);
                if (_uiSharedService.IconTextButton(FontAwesomeIcon.Save, "Save Note"))
                {
                    _serverManager.SetNoteForUid(_lastAddedUser.UserData.UID, _lastAddedUserComment);
                    _lastAddedUser = null;
                    _lastAddedUserComment = string.Empty;
                    _showModalForUserAddition = false;
                }
            }
            UiSharedService.SetScaledWindowSize(275);
            ImGui.EndPopup();
        }

        var pos = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        if (_lastSize != size || _lastPosition != pos)
        {
            _lastSize = size;
            _lastPosition = pos;
            Mediator.Publish(new CompactUiChange(_lastSize, _lastPosition));
        }
    }

    private void PruneInvalidDownloads()
    {
        foreach (var entry in _currentDownloads.ToArray())
        {
            if (entry.Value.Statuses.Count > 0)
            {
                continue;
            }

            _currentDownloads.TryRemove(entry.Key, out _);
        }
    }

    private void InvalidateDrawFolders(bool immediate = false)
    {
        var wasDirty = _drawFoldersDirty;
        _drawFoldersDirty = true;

        if (immediate || _drawFolders.Count == 0)
        {
            _drawFoldersRefreshNotBeforeUtc = DateTime.MinValue;
            return;
        }

        if (!wasDirty)
        {
            _drawFoldersRefreshNotBeforeUtc = DateTime.UtcNow + DrawFolderRefreshDelay;
        }
    }

    private void RefreshDrawFolders(PairCollectionView snapshot)
    {
        try
        {
            _drawFolders = BuildDrawFolders(snapshot);
            _drawFoldersDirty = false;
            _drawFoldersRefreshNotBeforeUtc = DateTime.MinValue;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to refresh draw folders, will retry next frame");
        }
    }

    private void RefreshDrawFoldersIfNeeded(PairCollectionView snapshot)
    {
        if (!_drawFoldersDirty)
        {
            return;
        }

        if (_drawFolders.Count > 0 && DateTime.UtcNow < _drawFoldersRefreshNotBeforeUtc)
        {
            return;
        }

        RefreshDrawFolders(snapshot);
    }

    private void EnsureDrawFoldersUpToDate(PairCollectionView snapshot)
    {
        if (_drawFolders.Count > 0 || !string.IsNullOrEmpty(_tabMenu.Filter))
        {
            return;
        }

        if (snapshot.PairsByUid.Count == 0 && snapshot.Groups.Count == 0)
        {
            return;
        }

        RefreshDrawFolders(snapshot);
    }

    #endregion

    #region Content Drawing

    private CompactUiSidebarPosition GetCompactSidebarPosition()
        => _configService.Current.CompactUiSidebarPosition;

    private bool IsCompactSidebarOnRight()
        => GetCompactSidebarPosition() == CompactUiSidebarPosition.Right;

    private void ToggleCompactSidebarSide()
    {
        _configService.Current.CompactUiSidebarPosition = GetCompactSidebarPosition() == CompactUiSidebarPosition.Right
            ? CompactUiSidebarPosition.Left
            : CompactUiSidebarPosition.Right;
        _configService.Save();
    }

    private void DrawCompactSidebarColumn(PairCollectionView pairSnapshot, ImDrawListPtr drawList, float sidebarWidth, float bodyHeight, out Vector2 sidebarRailWindowPos, out Vector2 sidebarRailWindowSize)
    {
        sidebarRailWindowPos = Vector2.Zero;
        sidebarRailWindowSize = Vector2.Zero;

        using var sidebarColumn = ImRaii.Child("compact-sidebar-column", new Vector2(sidebarWidth, bodyHeight), false);
        if (sidebarColumn)
        {
            DrawSidebarColumnPattern(ImGui.GetWindowDrawList(), ImGui.GetWindowPos(), ImGui.GetWindowSize());

            using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, CompactSidebarRailRounding * ImGuiHelpers.GlobalScale))
            using (ImRaii.PushColor(ImGuiCol.ChildBg, UIColors.Get("ButtonDefault").WithAlpha(CompactSidebarRailBackgroundAlpha)))
            using (ImRaii.PushColor(ImGuiCol.Border, UIColors.Get("LightlessPurple").WithAlpha(CompactSidebarRailBorderAlpha)))
            {
                using var sidebarRail = ImRaii.Child("compact-sidebar-rail", new Vector2(0f, 0f), true);
                if (sidebarRail)
                {
                    using var sidebarButtonSelune = Selune.Begin(_sidebarButtonBrush, drawList, ImGui.GetWindowPos(), ImGui.GetWindowSize());
                    sidebarRailWindowPos = ImGui.GetWindowPos();
                    sidebarRailWindowSize = ImGui.GetWindowSize();

                    var scale = ImGuiHelpers.GlobalScale;
                    var footerReserve = (CompactSidebarToggleHeight + CompactSidebarToggleBottomPadding) * scale;
                    var sidebarContentHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - footerReserve);
                    using (var sidebarButtons = ImRaii.Child("compact-sidebar-buttons-content", new Vector2(0f, sidebarContentHeight), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                    {
                        if (sidebarButtons)
                        {
                            using (ImRaii.PushId("compact-sidebar-buttons"))
                            {
                                _tabMenu.DrawSidebar(pairSnapshot);
                            }
                        }
                    }

                    var toggleHeight = CompactSidebarToggleHeight * scale;
                    var remainingHeight = ImGui.GetContentRegionAvail().Y;
                    if (remainingHeight > toggleHeight)
                    {
                        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (remainingHeight - toggleHeight));
                    }

                    DrawCompactSidebarSideToggleButton();
                    sidebarButtonSelune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
                }
            }
        }
    }

    private void DrawCompactMainColumn(ImDrawListPtr drawList, float mainColumnWidth, float bodyHeight, float gradientInset)
    {
        using var mainColumn = ImRaii.Child("compact-main-column", new Vector2(mainColumnWidth, bodyHeight), false);
        if (mainColumn)
        {
            using var mainColumnSelune = Selune.Begin(_mainColumnBrush, drawList, ImGui.GetWindowPos(), ImGui.GetWindowSize());
            _windowContentWidth = UiSharedService.GetWindowContentRegionWidth();
            var style = ImGui.GetStyle();

            var drewTopWarnings = DrawCompactTopWarnings();
            if (drewTopWarnings)
            {
                ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            }

            using (ImRaii.PushId("header"))
            {
                DrawUIDHeader();
            }

            var contentMinY = ImGui.GetWindowPos().Y + ImGui.GetWindowContentRegionMin().Y;
            var gradientTop = MathF.Max(contentMinY, ImGui.GetCursorScreenPos().Y - style.ItemSpacing.Y + gradientInset);

            using (ImRaii.PushId("compact-main-controls"))
            {
                _tabMenu.DrawMainControls(_windowContentWidth);
            }

            if (_showCompactChat)
            {
                ImGui.Dummy(new Vector2(1f, style.ItemSpacing.Y));
                using (ImRaii.PushId("compact-chat-panel")) DrawCompactChatPanel();
                var chatBottom = ImGui.GetCursorScreenPos().Y;
                var gradientBottom = MathF.Max(gradientTop, chatBottom - style.ItemSpacing.Y - gradientInset);
                mainColumnSelune.DrawGradient(gradientTop, gradientBottom, ImGui.GetIO().DeltaTime);
                _footerPartHeight = 0f;
                _hasFooterPartHeight = true;
            }
            else
            {
                _tabMenu.DrawIncomingPairRequestsSection(_windowContentWidth);
                ImGui.Dummy(new Vector2(1f, style.ItemSpacing.Y));
                using (ImRaii.PushId("pairlist")) DrawPairs();
                var footerTop = ImGui.GetCursorScreenPos().Y;
                var gradientBottom = MathF.Max(gradientTop, footerTop - style.ItemSpacing.Y - gradientInset);
                mainColumnSelune.DrawGradient(gradientTop, gradientBottom, ImGui.GetIO().DeltaTime);
                float pairlistEnd = ImGui.GetCursorPosY();
                bool drewFooter;
                using (ImRaii.PushId("optimization-summary"))
                {
                    var downloadSummary = GetDownloadSummary();
                    drewFooter = _optimizationSummaryCard.Draw(_currentDownloads.Count, downloadSummary);
                }
                _footerPartHeight = drewFooter ? ImGui.GetCursorPosY() - pairlistEnd : 0f;
                _hasFooterPartHeight = true;
            }

            mainColumnSelune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
        }
    }

    private void DrawCompactSidebarSideToggleButton()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var buttonHeight = CompactSidebarToggleHeight * scale;
        var contentWidth = UiSharedService.GetWindowContentRegionWidth();
        var buttonWidth = MathF.Max(1f, contentWidth - (CompactSidebarToggleHorizontalInset * 2f * scale));
        var contentMinX = ImGui.GetWindowContentRegionMin().X;
        var offsetX = MathF.Max(0f, (contentWidth - buttonWidth) * 0.5f);
        var buttonLabel = IsCompactSidebarOnRight() ? "<<" : ">>";
        var tooltip = IsCompactSidebarOnRight()
            ? "Move to the left"
            : "Move to the right";
        var rounding = CompactSidebarToggleRounding * scale;
        var buttonSize = new Vector2(buttonWidth, buttonHeight);

        ImGui.SetCursorPosX(contentMinX + offsetX);
        var clicked = ImGui.InvisibleButton("##compact_sidebar_side_toggle", buttonSize);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);
        var active = ImGui.IsItemActive();
        var drawList = ImGui.GetWindowDrawList();
        var fillColor = active
            ? UIColors.Get("LightlessPurple").WithAlpha(0.22f)
            : hovered
                ? UIColors.Get("ButtonDefault").WithAlpha(0.26f)
                : UIColors.Get("ButtonDefault").WithAlpha(0.14f);

        drawList.AddRectFilled(rectMin, rectMax, ImGui.GetColorU32(fillColor), rounding);

        var textSize = ImGui.CalcTextSize(buttonLabel);
        var textPos = new Vector2(
            rectMin.X + ((buttonSize.X - textSize.X) * 0.5f),
            rectMin.Y + ((buttonSize.Y - textSize.Y) * 0.5f));
        drawList.AddText(textPos, ImGui.GetColorU32(ImGui.GetStyle().Colors[(int)ImGuiCol.Text]), buttonLabel);

        if (clicked)
        {
            ToggleCompactSidebarSide();
        }

        if (hovered || active)
        {
            Selune.RegisterHighlight(
                rectMin,
                rectMax,
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: 4f,
                exactSize: true,
                clipToElement: true,
                roundingOverride: rounding,
                highlightColorOverride: UIColors.Get("LightlessPurple"),
                highlightAlphaOverride: active ? 1.2f : 0.8f);
        }

        _uiSharedService.AttachLightlessToolTip(tooltip, "compact_sidebar_side_toggle");
    }

    private void DrawSidebarColumnPattern(ImDrawListPtr drawList, Vector2 columnWindowPos, Vector2 columnWindowSize)
    {
        if (columnWindowSize.X <= 0f || columnWindowSize.Y <= 0f)
            return;

        var scale = ImGuiHelpers.GlobalScale;
        var inset = CompactSidebarDotInset * scale;
        var patternWidth = columnWindowSize.X - inset * 2f;
        var dotColumns = Math.Max(2, CompactSidebarDotColumns);
        var dynamicSpacing = patternWidth / (dotColumns - 1);

        _sidebarDotRenderer.DrawCached(
            drawList,
            columnWindowPos,
            columnWindowSize,
            new DotBackdropStyle(UIColors.Get("LightlessPurple").WithAlpha(CompactSidebarDotAlpha))
            {
                Inset = CompactSidebarDotInset,
                Spacing = dynamicSpacing / scale, // DotBackdropStyle spacing is pre-scale
                Radius = CompactSidebarDotRadius,
            },
            _textureProvider);
    }

    private void DrawSidebarRailHighlight(ImDrawListPtr drawList, Vector2 railWindowPos, Vector2 railWindowSize)
    {
        if (railWindowSize.X <= 0f || railWindowSize.Y <= 0f)
        {
            return;
        }

        var railSettings = new SeluneGradientSettings
        {
            GradientColor = UIColors.Get("LightlessPurple"),
            HighlightColor = UIColors.Get("LightlessPurple"),
            HighlightMode = SeluneHighlightMode.Both,
            HighlightPeakAlpha = CompactSidebarRailHighlightAlpha,
            HighlightEdgeAlpha = 0f,
            HighlightBorderThickness = CompactSidebarRailBorderThickness,
            HighlightBorderRounding = CompactSidebarRailRounding,
        };

        using var railSelune = Selune.Begin(_sidebarRailBrush, drawList, railWindowPos, railWindowSize, railSettings);
        Selune.RegisterHighlight(
            railWindowPos,
            railWindowPos + railWindowSize,
            SeluneHighlightMode.Both,
            borderOnly: true,
            borderThicknessOverride: CompactSidebarRailBorderThickness,
            exactSize: true,
            clipToElement: true,
            roundingOverride: CompactSidebarRailRounding,
            highlightColorOverride: UIColors.Get("LightlessPurple"),
            highlightAlphaOverride: CompactSidebarRailHighlightAlpha);
        railSelune.DrawHighlightOnly(ImGui.GetIO().DeltaTime);
    }

    private void DrawPairs()
    {
        var footerHeight = _hasFooterPartHeight
            ? _footerPartHeight
            : InitialFooterHeightEstimate * ImGuiHelpers.GlobalScale;
        float ySize = MathF.Max(1f, ImGui.GetContentRegionAvail().Y - footerHeight);

        using (ImRaii.PushStyle(ImGuiStyleVar.ChildRounding, 2f * ImGuiHelpers.GlobalScale))
        using (var list = ImRaii.Child("list", new Vector2(_windowContentWidth, ySize), border: false))
        {
            if (list)
            {
                foreach (var item in _drawFolders)
                {
                    item.Draw();
                }
            }
        }
    }

    private void DrawCompactChatPanel()
    {
        float availableHeight = MathF.Max(1f, ImGui.GetContentRegionAvail().Y);
        using var chat = ImRaii.Child("compact_chat_content", new Vector2(-1f, availableHeight), false);
        if (chat)
        {
            _zoneChatUi.DrawEmbedded();
        }
    }

    private bool IsCompactChatOpen()
        => _showCompactChat;

    private void ToggleCompactChat()
    {
        if (!_chatConfigService.Current.UseCompactUiChat)
        {
            return;
        }

        _showCompactChat = !_showCompactChat;
        if (_showCompactChat)
        {
            _zoneChatUi.IsOpen = false;
        }
    }

    private OptimizationSummaryCard.DownloadSummary GetDownloadSummary()
    {
        long totalBytes = 0;
        long transferredBytes = 0;
        int totalFiles = 0;
        int transferredFiles = 0;

        foreach (var kvp in _currentDownloads)
        {
            if (kvp.Value.Statuses is not { Count: > 0 } statuses)
            {
                continue;
            }

            foreach (var status in statuses.Values)
            {
                totalBytes += status.TotalBytes;
                transferredBytes += status.TransferredBytes;
                totalFiles += status.TotalFiles;
                transferredFiles += status.TransferredFiles;
            }
        }

        return new OptimizationSummaryCard.DownloadSummary(totalFiles, transferredFiles, transferredBytes, totalBytes);
    }

    #endregion

    #region Header Drawing


    private void DrawTextTooltip(string stableId, bool hoveredThisFrame, string text)
    {
        _uiSharedService.AttachLightlessTextTooltip(stableId, hoveredThisFrame, text);
    }

    private static void DrawCopyHintLine(string text = "Click to copy UID")
    {
        using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.85f))
            ImGui.TextUnformatted(text);
    }

    private void DrawSelfPerfTooltip(string stableId, bool showCopyHint, bool hoveredThisFrame)
    {
        if (!_uiSharedService.LightlessTooltipReady(stableId, hoveredThisFrame))
            return;

        var analysisSummary = _characterAnalyzer.LatestSummary;
        if (_apiController.ServerState is not ServerState.Connected || !analysisSummary.HasData)
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                if (showCopyHint) DrawCopyHintLine();
            });
            return;
        }

        var obj = analysisSummary.Objects.Values.FirstOrDefault(s => s.HasEntries);
        if (!obj.HasEntries)
        {
            UiSharedService.DrawLightlessTooltip(() =>
            {
                if (showCopyHint) DrawCopyHintLine();
            });
            return;
        }

        long vramBytes = obj.TexOriginalBytes;
        long tris = obj.TotalTriangles;

        long vramLimit = _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024L * 1024L;
        long trisLimit = _playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000L;

        float vramRatio = vramLimit > 0 ? (float)vramBytes / vramLimit : 0f;
        float trisRatio = trisLimit > 0 ? (float)tris / trisLimit : 0f;

        static Vector4 PickColor(float ratio)
            => ratio >= 1f ? UIColors.Get("DimRed")
             : ratio >= 0.85f ? UIColors.Get("LightlessYellow")
             : UIColors.Get("LightlessGreen");

        var vramColor = PickColor(vramRatio);
        var trisColor = PickColor(trisRatio);

        float scale = ImGuiHelpers.GlobalScale;
        var accent = UIColors.Get("LightlessPurple");

        UiSharedService.DrawLightlessTooltip(() =>
        {
            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("PairBlue"));
            ImGui.TextUnformatted("Your own player load");
            ImGui.PopStyleColor();

            UiSharedService.ColoredSeparator(accent, 2f);
            ImGuiHelpers.ScaledDummy(0.2f);

            if (ImGui.BeginTable("##self-perf", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX))
            {
                const string vramLabel = "VRAM usage";
                const string trisLabel = "Triangles";

                float keyWidth = MathF.Max(
                    ImGui.CalcTextSize(vramLabel).X,
                    ImGui.CalcTextSize(trisLabel).X
                ) + (16f * scale);

                ImGui.TableSetupColumn("k", ImGuiTableColumnFlags.WidthFixed, keyWidth);
                ImGui.TableSetupColumn("v", ImGuiTableColumnFlags.WidthStretch);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.TextUnformatted(vramLabel);
                ImGui.TableSetColumnIndex(1);
                ImGui.TextColored(vramColor, UiSharedService.ByteToString(vramBytes));
                ImGui.PushStyleColor(ImGuiCol.PlotHistogram, vramColor);
                ImGui.ProgressBar(Math.Clamp(vramRatio, 0f, 1f), new Vector2(-1, 6f * scale), string.Empty);
                ImGui.PopStyleColor();
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.75f))
                    ImGui.TextUnformatted($"Limit: {UiSharedService.ByteToString(vramLimit)}");

                ImGuiHelpers.ScaledDummy(0.2f);

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGui.TextUnformatted(trisLabel);
                ImGui.TableSetColumnIndex(1);
                ImGui.TextColored(trisColor, tris.ToString("N0", CultureInfo.InvariantCulture));
                ImGui.PushStyleColor(ImGuiCol.PlotHistogram, trisColor);
                ImGui.ProgressBar(Math.Clamp(trisRatio, 0f, 1f), new Vector2(-1, 6f * scale), string.Empty);
                ImGui.PopStyleColor();
                using (ImRaii.PushStyle(ImGuiStyleVar.Alpha, 0.75f))
                    ImGui.TextUnformatted($"Limit: {trisLimit.ToString("N0", CultureInfo.InvariantCulture)}");

                ImGui.EndTable();
            }

            UiSharedService.ColoredSeparator(accent, 2f);

            if (showCopyHint)
            {
                ImGuiHelpers.ScaledDummy(0.2f);
                DrawCopyHintLine();
            }
        });
    }

    private static string GetTitlebarBuildVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            return FormatTitlebarBuildVersion(informationalVersion);
        }

        var version = assembly.GetName().Version;
        return version is null
            ? "unknown"
            : $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}";
    }

    private static string FormatTitlebarBuildVersion(string informationalVersion)
    {
        const string dirtySuffix = "-dirty";

        bool isDirty = informationalVersion.EndsWith(dirtySuffix, StringComparison.Ordinal);
        if (isDirty)
        {
            informationalVersion = informationalVersion[..^dirtySuffix.Length];
        }

        int metadataIndex = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        if (metadataIndex < 0 || metadataIndex >= informationalVersion.Length - 1)
        {
            return isDirty ? informationalVersion + "*" : informationalVersion;
        }

        string version = informationalVersion[..metadataIndex];
        string sourceRevision = informationalVersion[(metadataIndex + 1)..];
        int hashIndex = sourceRevision.LastIndexOf("-g", StringComparison.Ordinal);
        int countIndex = hashIndex > 0 ? sourceRevision.LastIndexOf('-', hashIndex - 1) : -1;
        string displayVersion = countIndex >= 0
            && int.TryParse(sourceRevision[(countIndex + 1)..hashIndex], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? $"{version}-{sourceRevision[(countIndex + 1)..]}"
            : $"{version}+{sourceRevision}";

        return isDirty ? displayVersion + "*" : displayVersion;
    }

    private void DrawUIDHeader()
    {
        var uidText = _apiController.ServerState.GetUidText(_apiController.DisplayName);
        var uidColor = _apiController.ServerState.GetUidColor();

        Vector4? vanityTextColor = null;
        Vector4? vanityGlowColor = null;
        bool useVanityColors = false;

        if (_configService.Current.useColoredUIDs && _apiController.HasVanity)
        {
            if (!string.IsNullOrWhiteSpace(_apiController.TextColorHex))
            {
                vanityTextColor = UIColors.HexToRgba(_apiController.TextColorHex);
            }

            if (!string.IsNullOrWhiteSpace(_apiController.TextGlowColorHex))
            {
                vanityGlowColor = UIColors.HexToRgba(_apiController.TextGlowColorHex);
            }

            useVanityColors = vanityTextColor is not null || vanityGlowColor is not null;
        }

        //Getting information of character and triangles threshold to show overlimit status in UID bar.
        var analysisSummary = _characterAnalyzer.LatestSummary;

        Vector2 uidTextSize, iconSize;
        using (_uiSharedService.UidFont.Push())
            uidTextSize = ImGui.CalcTextSize(uidText);

        using (_uiSharedService.IconFont.Push())
            iconSize = ImGui.CalcTextSize(FontAwesomeIcon.PersonCirclePlus.ToIconString());

        float uidStartX = 25f;
        float cursorY = ImGui.GetCursorPosY();

        ImGui.SetCursorPosY(cursorY);
        ImGui.SetCursorPosX(uidStartX);

        bool headerItemClicked;
        using (_uiSharedService.UidFont.Push())
        {
            if (useVanityColors)
            {
                var seString = SeStringUtils.BuildFormattedPlayerName(uidText, vanityTextColor, vanityGlowColor);
                var cursorPos = ImGui.GetCursorScreenPos();
                var targetFontSize = ImGui.GetFontSize();
                var font = ImGui.GetFont();
                SeStringUtils.RenderSeStringWithHitbox(seString, cursorPos, targetFontSize ,font , "uid-header");
            }
            else
            {
                ImGui.TextColored(uidColor, uidText);
            }
        }

        // Get the actual rendered text rect for proper icon alignment
        var uidTextRect = ImGui.GetItemRectMax() - ImGui.GetItemRectMin();
        var uidTextRectMin = ImGui.GetItemRectMin();
        var uidTextHovered = ImGui.IsItemHovered();
        headerItemClicked = ImGui.IsItemClicked();

        // Track position for icons next to UID text
        float nextIconX = uidTextRectMin.X + uidTextRect.X + 10f;
        float iconYOffset = (uidTextSize.Y - iconSize.Y) * 0.5f;
        float textVerticalOffset = (uidTextRect.Y - uidTextSize.Y) * 0.5f;
        var buttonSize = new Vector2(iconSize.X, uidTextSize.Y);

        if (_configService.Current.BroadcastEnabled && _apiController.IsConnected)
        {
            ImGui.SetCursorScreenPos(new Vector2(nextIconX, uidTextRectMin.Y + textVerticalOffset));
            ImGui.InvisibleButton("lightfinder_icon_header", buttonSize);

            var rectMin = ImGui.GetItemRectMin();
            var rectMax = ImGui.GetItemRectMax();

            var hovered = ImGui.IsItemHovered();
            var clicked = ImGui.IsItemClicked();

            var iconPos = ImGui.GetItemRectMin() + new Vector2(0f, iconYOffset);
            using (_uiSharedService.IconFont.Push())
                ImGui.GetWindowDrawList().AddText(iconPos, ImGui.GetColorU32(UIColors.Get("LightlessGreen")), FontAwesomeIcon.Wifi.ToIconString());

            nextIconX = rectMax.X + 6f;

            _uiSharedService.LightlessTooltipReady("lightfinder_icon_hover", hovered);

            if (hovered)
            {
                var padding = new Vector2(10f * ImGuiHelpers.GlobalScale);
                Selune.RegisterHighlight(rectMin - padding, rectMax + padding, SeluneHighlightMode.Point,
                    exactSize: true, clipToElement: true, clipPadding: padding,
                    highlightColorOverride: UIColors.Get("LightlessGreen"),
                    highlightAlphaOverride: 0.2f);

                if (_uiSharedService.LightlessTooltipReady("lightfinder_icon_hover", hovered))
                {
                    UiSharedService.DrawLightlessTooltip(() =>
                    {
                        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 32f);

                        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("PairBlue"));
                        ImGui.Text("Lightfinder");
                        ImGui.PopStyleColor();

                        ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("DimRed"));
                        ImGui.TextWrapped("Use Lightfinder when you're okay with being visible to other users and understand that you are responsible for your own experience.");
                        ImGui.PopStyleColor();

                        ImGuiHelpers.ScaledDummy(0.2f);
                        UiSharedService.ColoredSeparator(UIColors.Get("LightlessPurple"), 2f);

                        if (_configService.Current.BroadcastEnabled)
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessGreen"));
                            ImGui.Text("The Lightfinder calls, and somewhere, a soul may answer."); // cringe..
                            ImGui.PopStyleColor();

                            var ttl = _broadcastService.RemainingTtl;
                            if (ttl is { } remaining && remaining > TimeSpan.Zero)
                            {
                                ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("LightlessYellow"));
                                ImGui.Text($"Still shining, for {remaining:hh\\:mm\\:ss}");
                                ImGui.PopStyleColor();
                            }
                            else
                            {
                                ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("DimRed"));
                                ImGui.Text("The Lightfinder's light wanes, but not in vain."); // cringe..
                                ImGui.PopStyleColor();
                            }
                        }
                        else
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("DimRed"));
                            ImGui.Text("The Lightfinder rests, waiting to shine again."); // cringe..
                            ImGui.PopStyleColor();
                        }

                        var cooldown = _broadcastService.RemainingCooldown;
                        if (cooldown is { } cd)
                        {
                            ImGui.PushStyleColor(ImGuiCol.Text, UIColors.Get("DimRed"));
                            ImGui.Text($"The Lightfinder gathers its strength... ({Math.Ceiling(cd.TotalSeconds)}s)");
                            ImGui.PopStyleColor();
                        }

                        ImGui.PopTextWrapPos();
                    });
                }
            }

            if (clicked)
                _lightlessMediator.Publish(new UiToggleMessage(typeof(LightFinderUI)));
        }

        // Warning threshold icon (next to lightfinder or UID text)
        if (_apiController.ServerState is ServerState.Connected && analysisSummary.HasData)
        {
            var objectSummary = analysisSummary.Objects.Values.FirstOrDefault(summary => summary.HasEntries);
            if (objectSummary.HasEntries)
            {
                var actualVramUsage = objectSummary.TexOriginalBytes;
                var actualTriCount = objectSummary.TotalTriangles;

                var isOverVRAMUsage = _playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024 < actualVramUsage;
                var isOverTriHold = actualTriCount > (_playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000);

                if ((isOverTriHold || isOverVRAMUsage) && _playerPerformanceConfig.Current.WarnOnExceedingThresholds)
                {
                    ImGui.SetCursorScreenPos(new Vector2(nextIconX, uidTextRectMin.Y + textVerticalOffset));

                    ImGui.InvisibleButton("WarningThresholdIcon", buttonSize);
                    var warningIconPos = ImGui.GetItemRectMin() + new Vector2(0f, iconYOffset);
                    using (_uiSharedService.IconFont.Push())
                        ImGui.GetWindowDrawList().AddText(warningIconPos, ImGui.GetColorU32(UIColors.Get("LightlessYellow")), FontAwesomeIcon.ExclamationTriangle.ToIconString());


                    string warningMessage = "";
                    if (isOverTriHold)
                    {
                        warningMessage += $"You exceed your own triangles threshold by " +
                            $"{actualTriCount - _playerPerformanceConfig.Current.TrisWarningThresholdThousands * 1000} triangles.";
                        warningMessage += Environment.NewLine;
                    }
                    if (isOverVRAMUsage)
                    {
                        warningMessage += $"You exceed your own VRAM threshold by " +
                                $"{UiSharedService.ByteToString(actualVramUsage - (_playerPerformanceConfig.Current.VRAMSizeWarningThresholdMiB * 1024 * 1024))}.";
                    }

                    var isHovered = ImGui.IsItemHovered();
                    if (isHovered)
                    {
                        DrawTextTooltip("warning-tris-vram", isHovered, warningMessage);
                    }

                    if (ImGui.IsItemClicked())
                    {
                        _lightlessMediator.Publish(new UiToggleMessage(typeof(DataAnalysisUi)));
                    }
                }
            }
        }

        if (uidTextHovered)
        {
            var padding = new Vector2(35f * ImGuiHelpers.GlobalScale);
            Selune.RegisterHighlight(
                uidTextRectMin - padding,
                uidTextRectMin + uidTextRect + padding,
                SeluneHighlightMode.Point,
                exactSize: true,
                clipToElement: true,
                clipPadding: padding,
                highlightColorOverride: vanityGlowColor,
                highlightAlphaOverride: 0.05f);

            DrawSelfPerfTooltip("self-alias-perf", showCopyHint: true, hoveredThisFrame: uidTextHovered);
        }

        if (headerItemClicked)
        {
            ImGui.SetClipboardText(uidText);
        }

        // Connect/Disconnect button next to big UID (use screen pos to avoid affecting layout)
        DrawConnectButton(uidTextRectMin.Y + textVerticalOffset, uidTextSize.Y);

        // Add spacing below the big UID
        ImGuiHelpers.ScaledDummy(5f);

        if (_apiController.ServerState is ServerState.Connected)
        {
            if (headerItemClicked)
            {
                ImGui.SetClipboardText(_apiController.DisplayName);
            }

            // Only show smaller UID line if DisplayName differs from UID (custom vanity name)
            bool hasCustomName = !string.Equals(_apiController.DisplayName, _apiController.UID, StringComparison.OrdinalIgnoreCase);

            if (hasCustomName)
            {
                ImGui.SetCursorPosX(uidStartX);

                if (useVanityColors)
                {
                    var seString = SeStringUtils.BuildFormattedPlayerName(_apiController.UID, vanityTextColor, vanityGlowColor);
                    var cursorPos = ImGui.GetCursorScreenPos();
                    var targetFontSize = ImGui.GetFontSize();
                    var font = ImGui.GetFont();
                    SeStringUtils.RenderSeStringWithHitbox(seString, cursorPos, targetFontSize, font, "uid-footer");
                }
                else
                {
                    ImGui.TextColored(uidColor, _apiController.UID);
                }

                if (ImGui.IsItemHovered())
                {
                    var padding = new Vector2(30f * ImGuiHelpers.GlobalScale);
                    Selune.RegisterHighlight(
                        ImGui.GetItemRectMin() - padding,
                        ImGui.GetItemRectMax() + padding,
                        SeluneHighlightMode.Point,
                        exactSize: true,
                        clipToElement: true,
                        clipPadding: padding,
                        highlightColorOverride: vanityGlowColor,
                        highlightAlphaOverride: 0.05f);
                }

                bool uidFooterClicked = ImGui.IsItemClicked();
                bool uidFooterHovered = ImGui.IsItemHovered();

                if (_uiSharedService.LightlessTooltipReady("self-footer-uid", uidFooterHovered, 0.15f))
                {
                    UiSharedService.DrawLightlessTooltip(() =>
                    {
                        DrawCopyHintLine();
                    });
                }

                if (uidFooterClicked)
                {
                    ImGui.SetClipboardText(_apiController.UID);
                }

                // Users Online on same line as smaller UID (with separator)
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("|");
                ImGui.SameLine();
                ImGui.TextColored(UIColors.Get("LightlessGreen"), _apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture));
                ImGui.SameLine();
                ImGui.TextUnformatted("Users Online");
            }
            else
            {
                // No custom name - just show Users Online aligned to uidStartX
                ImGui.SetCursorPosX(uidStartX);
                ImGui.TextColored(UIColors.Get("LightlessGreen"), _apiController.OnlineUsers.ToString(CultureInfo.InvariantCulture));
                ImGui.SameLine();
                ImGui.TextUnformatted("Users Online");
            }
        }
    }

    private bool DrawCompactTopWarnings()
    {
        var drewBanner = false;

        if (TryCreateCompactVersionBannerContent(out var versionBanner))
        {
            DrawCompactWarningBanner(versionBanner);
            drewBanner = true;
        }

        if (TryCreateCompactDependencyBannerContent(out var dependencyBanner))
        {
            if (drewBanner)
            {
                ImGuiHelpers.ScaledDummy(CompactWarningBannerSpacing);
            }

            DrawCompactWarningBanner(dependencyBanner);
            drewBanner = true;
        }

        return drewBanner;
    }

    private bool TryCreateCompactVersionBannerContent(out BannerContent content)
    {
        if (_apiController.IsCurrentVersion)
        {
            content = default;
            return false;
        }

        var ver = _apiController.CurrentClientVersion;
        content = new BannerContent(
            "compact-warning-version",
            "UNSUPPORTED VERSION",
            $"Your Lightless Sync installation is out of date, the current version is {ver.Major}.{ver.Minor}.{ver.Build}. Open /xlplugins and update the plugin.",
            UIColors.Get("DimRed"));
        return true;
    }

    private bool TryCreateCompactDependencyBannerContent(out BannerContent content)
    {
        if (_ipcManager.Initialized)
        {
            content = default;
            return false;
        }

        var missingPlugins = new List<string>();
        if (!_ipcManager.Penumbra.APIAvailable)
        {
            missingPlugins.Add("Penumbra");
        }

        if (!_ipcManager.Glamourer.APIAvailable)
        {
            missingPlugins.Add("Glamourer");
        }

        var missingList = missingPlugins.Count > 0
            ? string.Join(", ", missingPlugins)
            : "Required plugins";

        content = new BannerContent(
            "compact-warning-dependencies",
            "MISSING ESSENTIAL PLUGINS",
            $"One or more plugins essential for Lightless operation are unavailable. Enable or update: {missingList}.",
            UIColors.Get("DimRed"));
        return true;
    }

    private BannerContent CreateCompactServerStateBannerContent()
    {
        var state = _apiController.ServerState;
        var baseContent = new BannerContent(
            "compact-warning-server-state",
            state.GetUidText(_apiController.DisplayName),
            state.GetServerError(_apiController.AuthFailureMessage),
            state.GetUidColor());

        var server = _serverManager.CurrentServer;
        switch (state)
        {
            case ServerState.OAuthNotSignedIn:
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: false) };

            case ServerState.OAuthLoginTokenStale:
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: true) };

            case ServerState.OAuthCharacterNotRegistered:
                return baseContent with { Button = _oauthPanel.CreateAddCharacterBannerButton(server) };

            case ServerState.OAuthUidNotAssigned:
                return baseContent with
                {
                    CustomActionRenderer = () => _oauthPanel.Draw(server, verbose: false, centered: true),
                };

            case ServerState.OAuthUidNotOnAccount:
                return baseContent with
                {
                    CustomActionRenderer = () => _oauthPanel.Draw(server, verbose: false, centered: true),
                };

            case ServerState.Unauthorized when server.UseOAuth2:
                // 401s invalidate the OAuth session, so show the sign-in button now
                return baseContent with { Button = _oauthPanel.CreateSignInBannerButton(server, signInAgain: true) };

            case ServerState.Forbidden:
                // No way to recover from Forbidden, either their Discord/Xivauth account(s) are gone
                // or they've been banned from the service. But re-signing in isn't going to help.
                return baseContent;
        }

        return baseContent with { Button = CreateCompactConnectBannerButton() };
    }

    private BannerContent CreateCompactDisconnectedBannerContent()
    {
        if (TryCreateCompactVersionBannerContent(out var versionBanner))
        {
            return versionBanner;
        }

        if (TryCreateCompactDependencyBannerContent(out var dependencyBanner))
        {
            return dependencyBanner;
        }

        return CreateCompactServerStateBannerContent();
    }

    private void DrawCompactWarningBanner(in BannerContent content)
    {
        _freyjaBanner.DrawFullWidthChild(content);
    }

    private void DrawCompactDisconnectedStateScreen()
    {
        _freyjaBanner.DrawCenteredStateScreen(CreateCompactDisconnectedBannerContent());
    }

    private BannerButton? CreateCompactConnectBannerButton()
    {
        if (_apiController.ServerState is ServerState.Disconnecting)
        {
            return null;
        }

        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;
        var color = UiSharedService.GetBoolColor(!isConnectingOrConnected);
        var connectedIcon = isConnectingOrConnected ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Link;
        var textTooltip = isConnectingOrConnected ? "Click to disconnect from " + _serverManager.CurrentServer.ServerName : "Click to connect " + _serverManager.CurrentServer.ServerName;

        return new BannerButton(
            "compact-warning-connect",
            connectedIcon,
            color,
            ToggleCompactBannerConnection)
        {
            Text = isConnectingOrConnected ? "Disconnect" : "Connect",
            TooltipText = textTooltip,
            HighlightThickness = ConnectButtonHighlightThickness,
        };
    }

    private void ToggleCompactBannerConnection()
    {
        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;
        if (isConnectingOrConnected && !_serverManager.CurrentServer.FullPause)
        {
            _serverManager.CurrentServer.FullPause = true;
            _serverManager.Save();
        }
        else if (!isConnectingOrConnected && _serverManager.CurrentServer.FullPause)
        {
            _serverManager.CurrentServer.FullPause = false;
            _serverManager.Save();
        }

        _ = _apiController.CreateConnectionsAsync();
    }

    private void DrawConnectButton(float screenY, float textHeight)
    {
        if (_apiController.ServerState is ServerState.Disconnecting)
        {
            return;
        }

        var buttonSize = _uiSharedService.GetIconButtonSize(FontAwesomeIcon.Link);
        bool isConnectingOrConnected = _apiController.ServerState is ServerState.Connected or ServerState.Connecting or ServerState.Reconnecting;
        var color = UiSharedService.GetBoolColor(!isConnectingOrConnected);
        var connectedIcon = isConnectingOrConnected ? FontAwesomeIcon.Unlink : FontAwesomeIcon.Link;
        var windowPos = ImGui.GetWindowPos();
        var screenX = windowPos.X + UiSharedService.GetWindowContentRegionWidth() - buttonSize.X - 13f;
        var yOffset = (textHeight - buttonSize.Y) * 0.5f;
        ImGui.SetCursorScreenPos(new Vector2(screenX, screenY + yOffset));

        using (ImRaii.PushColor(ImGuiCol.Text, color))
        using (ImRaii.PushColor(ImGuiCol.Button, ImGui.ColorConvertFloat4ToU32(new Vector4(0f, 0f, 0f, 0f))))
        {
            if (_uiSharedService.IconButton(connectedIcon, buttonSize.Y))
            {
                ToggleCompactBannerConnection();
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem) || ImGui.IsItemActive())
        {
            Selune.RegisterHighlight(
                ImGui.GetItemRectMin(),
                ImGui.GetItemRectMax(),
                SeluneHighlightMode.Both,
                borderOnly: true,
                borderThicknessOverride: ConnectButtonHighlightThickness,
                exactSize: true,
                clipToElement: true,
                roundingOverride: ImGui.GetStyle().FrameRounding);
        }

        var hovered = ImGui.IsItemHovered();
        if (hovered)
        {
            var textTooltip = isConnectingOrConnected
                ? "Click to disconnect from " + _serverManager.CurrentServer.ServerName
                : "Click to connect " + _serverManager.CurrentServer.ServerName;
            DrawTextTooltip("lightless_connected_tooltip", hovered, textTooltip);
        }
    }

    #endregion

    #region Folder Building

    private List<IDrawFolder> BuildDrawFolders(PairCollectionView pairSnapshot)
    {
        var drawFolders = new List<IDrawFolder>();
        var filter = _tabMenu.Filter;
        var hasTextFilter = !string.IsNullOrEmpty(filter);

        var allEntries = _drawEntityFactory.GetAllEntries(pairSnapshot).ToList();

        var filteredEntries = hasTextFilter
            ? allEntries.Where(e => PassesFilter(e, filter)).ToList()
            : allEntries;

        var groupInfos = pairSnapshot.Groups
            .OrderBy(g => g.GroupAliasOrGID, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var groupEntriesByGid = BuildGroupEntryLookup(allEntries);
        IReadOnlyDictionary<string, List<PairUiEntry>> filteredGroupEntriesByGid = hasTextFilter
            ? BuildGroupEntryLookup(filteredEntries)
            : groupEntriesByGid;

            //Filter of online/visible pairs
        if (_configService.Current.ShowVisibleUsersSeparately)
        {
            var allVisiblePairs = SortVisibleEntries(allEntries.Where(FilterVisibleUsers));
            if (allVisiblePairs.Count > 0)
            {
                var filteredVisiblePairs = hasTextFilter
                    ? SortVisibleEntries(filteredEntries.Where(FilterVisibleUsers))
                    : allVisiblePairs;
                drawFolders.Add(_drawEntityFactory.CreateTagFolder(TagHandler.CustomVisibleTag, filteredVisiblePairs, allVisiblePairs));
            }
        }

            //Filter of not foldered syncshells
        var groupFolders = new List<GroupFolder>();
        foreach (var group in groupInfos)
        {
            if (!FilterNotTaggedSyncshells(group))
            {
                continue;
            }

            var allGroupEntries = ResolveGroupEntries(groupEntriesByGid, group, applyFilters: false);
            var filteredGroupEntries = ResolveGroupEntries(filteredGroupEntriesByGid, group, applyFilters: true);
            // Always create the folder so empty syncshells remain visible in the UI.
            var drawGroupFolder = _drawEntityFactory.CreateGroupFolder(group.Group.GID, group, filteredGroupEntries, allGroupEntries);
            groupFolders.Add(new GroupFolder(group, drawGroupFolder));
        }

            //Filter of grouped up syncshells (All Syncshells Folder)
        if (_configService.Current.GroupUpSyncshells)
            drawFolders.Add(new DrawGroupedGroupFolder(groupFolders, _tagHandler, _apiController, _uiSharedService,
                _selectSyncshellForTagUi, _renameSyncshellTagUi, ""));
        else
            drawFolders.AddRange(groupFolders.Select(v => v.GroupDrawFolder));

            //Filter of grouped/foldered pairs
        foreach (var tag in _tagHandler.GetAllPairTagsSorted())
        {
            var taggedUids = _tagHandler.GetOtherUidsForTag(tag);
            var allTagPairs = SortEntries(allEntries.Where(e => FilterTagUsers(e, taggedUids)));
            if (allTagPairs.Count > 0)
            {
                var filteredTagPairs = SortEntries(filteredEntries.Where(e => FilterTagUsers(e, taggedUids) && FilterOnlineOrPausedSelf(e)));
                drawFolders.Add(_drawEntityFactory.CreateTagFolder(tag, filteredTagPairs, allTagPairs));
            }
        }

            //Filter of grouped/foldered syncshells
        foreach (var syncshellTag in _tagHandler.GetAllSyncshellTagsSorted())
        {
            var taggedGroupIds = _tagHandler.GetOtherSyncshellsForTag(syncshellTag);
            var syncshellFolderTags = new List<GroupFolder>();
            foreach (var group in groupInfos)
            {
                if (!taggedGroupIds.Contains(group.Group.GID))
                {
                    continue;
                }

                var allGroupEntries = ResolveGroupEntries(groupEntriesByGid, group, applyFilters: false);
                var filteredGroupEntries = ResolveGroupEntries(filteredGroupEntriesByGid, group, applyFilters: true);
                // Keep tagged syncshells rendered regardless of whether membership info has loaded.
                var taggedGroupFolder = _drawEntityFactory.CreateGroupFolder($"tag_{group.Group.GID}", group, filteredGroupEntries, allGroupEntries);
                syncshellFolderTags.Add(new GroupFolder(group, taggedGroupFolder));
            }

            drawFolders.Add(new DrawGroupedGroupFolder(syncshellFolderTags, _tagHandler, _apiController, _uiSharedService, _selectSyncshellForTagUi, _renameSyncshellTagUi, syncshellTag));
        }

            //Filter of not grouped/foldered and offline pairs
        var allOnlineNotTaggedPairs = SortEntries(allEntries.Where(FilterNotTaggedUsers));
        if (allOnlineNotTaggedPairs.Count > 0 && _configService.Current.ShowOfflineUsersSeparately)
        {
            var filteredOnlineEntries = SortOnlineEntries(filteredEntries.Where(e => FilterNotTaggedUsers(e) && FilterOnlineOrPausedSelf(e)));
            drawFolders.Add(_drawEntityFactory.CreateTagFolder(
                TagHandler.CustomOnlineTag,
                filteredOnlineEntries,
                allOnlineNotTaggedPairs));
        }
        else if (allOnlineNotTaggedPairs.Count > 0 && !_configService.Current.ShowOfflineUsersSeparately)
        {
            var onlineNotTaggedPairs = hasTextFilter
                ? SortEntries(filteredEntries.Where(FilterNotTaggedUsers))
                : allOnlineNotTaggedPairs;
            drawFolders.Add(_drawEntityFactory.CreateTagFolder(
                TagHandler.CustomAllTag,
                onlineNotTaggedPairs,
                allOnlineNotTaggedPairs));
        }

        if (_configService.Current.ShowOfflineUsersSeparately)
        {
            var allOfflinePairs = SortEntries(allEntries.Where(FilterOfflineUsers));
            if (allOfflinePairs.Count > 0)
            {
                var filteredOfflinePairs = hasTextFilter
                    ? SortOfflineEntries(filteredEntries.Where(FilterOfflineUsers))
                    : allOfflinePairs;
                drawFolders.Add(_drawEntityFactory.CreateTagFolder(TagHandler.CustomOfflineTag, filteredOfflinePairs, allOfflinePairs));
            }

            if (_configService.Current.ShowSyncshellOfflineUsersSeparately)
            {
                var allOfflineSyncshellUsers = SortEntries(allEntries.Where(FilterOfflineSyncshellUsers));
                if (allOfflineSyncshellUsers.Count > 0)
                {
                    var filteredOfflineSyncshellUsers = hasTextFilter
                        ? SortOfflineEntries(filteredEntries.Where(FilterOfflineSyncshellUsers))
                        : allOfflineSyncshellUsers;
                    drawFolders.Add(_drawEntityFactory.CreateTagFolder(TagHandler.CustomOfflineSyncshellTag, filteredOfflineSyncshellUsers, allOfflineSyncshellUsers));
                }
            }
        }

        var unpairedAllEntries = SortEntries(allEntries.Where(e => e.IsOneSided));
        if (unpairedAllEntries.Count > 0)
        {
            var unpairedFiltered = hasTextFilter
                ? SortEntries(filteredEntries.Where(e => e.IsOneSided))
                : unpairedAllEntries;
            drawFolders.Add(_drawEntityFactory.CreateTagFolder(TagHandler.CustomUnpairedTag, unpairedFiltered, unpairedAllEntries));
        }

        return drawFolders;
    }

    #endregion

    #region Filtering & Sorting

    private static bool PassesFilter(PairUiEntry entry, string filter)
    {
        if (string.IsNullOrEmpty(filter)) return true;

        return entry.AliasOrUid.Contains(filter, StringComparison.OrdinalIgnoreCase)
               || (!string.IsNullOrEmpty(entry.Note) && entry.Note.Contains(filter, StringComparison.OrdinalIgnoreCase))
               || (!string.IsNullOrEmpty(entry.DisplayName) && entry.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    private string AlphabeticalSortKey(PairUiEntry entry)
    {
        var config = _configService.Current;
        if (config.ShowCharacterNameInsteadOfNotesForVisible && !string.IsNullOrEmpty(entry.DisplayName))
        {
            if (config.PreferNotesOverNamesForVisible && !string.IsNullOrEmpty(entry.Note))
                return entry.Note;

            if (!string.IsNullOrEmpty(entry.DisplayName))
                return entry.DisplayName;

            if (!string.IsNullOrEmpty(entry.Note))
                return entry.Note;

            return config.PreferNotesOverNamesForVisible ? (entry.Note ?? string.Empty) : entry.DisplayName;
        }

        return !string.IsNullOrEmpty(entry.Note) ? entry.Note : (entry.AliasOrUid ?? string.Empty);
    }

    private bool FilterOnlineOrPausedSelf(PairUiEntry entry) => entry.IsOnline || (!entry.IsOnline && !_configService.Current.ShowOfflineUsersSeparately) || entry.IsPaused;

    private bool FilterVisibleUsers(PairUiEntry entry) => entry.IsVisible && entry.IsOnline && (_configService.Current.ShowSyncshellUsersInVisible || entry.IsDirectlyPaired);

    private static bool FilterTagUsers(PairUiEntry entry, IReadOnlySet<string> taggedUids)
        => entry.IsDirectlyPaired && !entry.IsOneSided && taggedUids.Contains(entry.DisplayEntry.Ident.UserId);

    private bool FilterNotTaggedUsers(PairUiEntry entry) => entry.IsDirectlyPaired && !entry.IsOneSided && !_tagHandler.HasAnyPairTag(entry.DisplayEntry.Ident.UserId);

    private bool FilterNotTaggedSyncshells(GroupFullInfoDto group) => !_tagHandler.HasAnySyncshellTag(group.GID) || _configService.Current.ShowGroupedSyncshellsInAll;

    private bool FilterOfflineUsers(PairUiEntry entry)
    {
        var groups = entry.DisplayEntry.Groups;
        var includeDirect = _configService.Current.ShowSyncshellOfflineUsersSeparately ? entry.IsDirectlyPaired : true;
        var includeGroup = !entry.IsOneSided || groups.Count != 0;
        return includeDirect && includeGroup && !entry.IsOnline && !entry.IsPaused;
    }

    private static bool FilterOfflineSyncshellUsers(PairUiEntry entry) => !entry.IsDirectlyPaired && !entry.IsOnline && !entry.IsPaused;

    private ImmutableList<PairUiEntry> SortEntries(IEnumerable<PairUiEntry> entries)
    {
        return [.. entries
            .OrderByDescending(e => e.IsVisible)
            .ThenByDescending(e => e.IsOnline)
            .ThenBy(e => AlphabeticalSortKey(e), StringComparer.OrdinalIgnoreCase)];
    }

    private ImmutableList<PairUiEntry> SortVisibleEntries(IEnumerable<PairUiEntry> entries)
    {
        var entryList = entries.ToList();

        var sortMode = _configService.Current.VisiblePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == VisiblePairSortMode.RecentSoundActivity)
        {
            sortMode = VisiblePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            VisiblePairSortMode.VramUsage =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.LastAppliedApproximateVramBytes)),

            VisiblePairSortMode.EffectiveVramUsage =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.LastAppliedApproximateEffectiveVramBytes)),

            VisiblePairSortMode.TriangleCount =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.LastAppliedDataTris)),

            VisiblePairSortMode.EffectiveTriangleCount =>
                SortVisibleByStatus(entryList, e => SortByMetric(e, x => x.LastAppliedApproximateEffectiveTris)),

            VisiblePairSortMode.Alphabetical =>
                SortVisibleByStatus(entryList, e => SortAlphabetically(e, descending: false)),

            VisiblePairSortMode.AlphhabeticalDecending =>
                SortVisibleByStatus(entryList, e => SortAlphabetically(e, descending: true)),

            VisiblePairSortMode.PreferredDirectPairs =>
                SortVisibleByStatus(entryList, SortByPreferred),

            VisiblePairSortMode.RecentSoundActivity =>
                SortByRecentSoundActivity(entryList),

            _ =>
                SortVisibleByStatus(entryList, SortEntries),
        };
    }

    private ImmutableList<PairUiEntry> SortOnlineEntries(IEnumerable<PairUiEntry> entries)
    {
        var entryList = entries.ToList();
        var sortMode = _configService.Current.OnlinePairSortMode;
        if (!_configService.Current.ShowRecentSoundActivityInPairList
            && sortMode == OnlinePairSortMode.RecentSoundActivity)
        {
            sortMode = OnlinePairSortMode.Alphabetical;
        }

        return sortMode switch
        {
            OnlinePairSortMode.Alphabetical => [.. SortAlphabetically(entryList, descending: false)],
            OnlinePairSortMode.AlphhabeticalDecending => [.. SortAlphabetically(entryList, descending: true)],
            OnlinePairSortMode.PreferredDirectPairs => [.. SortByPreferred(entryList)],
            OnlinePairSortMode.PreferredNotes => [.. SortByNotes(entryList)],
            OnlinePairSortMode.RecentSoundActivity => SortByRecentSoundActivity(entryList),
            _ => SortEntries(entryList),
        };
    }

    private ImmutableList<PairUiEntry> SortOfflineEntries(IEnumerable<PairUiEntry> entries)
    {
        var entryList = entries.ToList();

        return _configService.Current.OfflinePairSortMode switch
        {
            OfflinePairSortMode.Alphabetical => [.. SortAlphabetically(entryList, descending: false)],
            OfflinePairSortMode.AlphabeticalDescending => [.. SortAlphabetically(entryList, descending: true)],
            OfflinePairSortMode.PreferredDirectPairs => [.. SortByPreferred(entryList)],
            OfflinePairSortMode.PerferredNotes => [.. SortByNotes(entryList)],
            _ => SortEntries(entryList),
        };
    }

    private static ImmutableList<PairUiEntry> SortVisibleByStatus(
        IEnumerable<PairUiEntry> entries,
        Func<IEnumerable<PairUiEntry>, IEnumerable<PairUiEntry>> sortWithinStatus)
    {
        var online = sortWithinStatus(entries.Where(e => e.IsOnline));
        var offline = sortWithinStatus(entries.Where(e => !e.IsOnline));

        return [.. online, .. offline];
    }

    private ImmutableList<PairUiEntry> SortAlphabetically(IEnumerable<PairUiEntry> entries, bool descending)
    {
        return descending
            ? [.. entries.OrderByDescending(e => AlphabeticalSortKey(e), StringComparer.OrdinalIgnoreCase)]
            : [.. entries.OrderBy(e => AlphabeticalSortKey(e), StringComparer.OrdinalIgnoreCase)];
    }

    private IEnumerable<PairUiEntry> SortByMetric(
        IEnumerable<PairUiEntry> entries,
        Func<PairUiEntry, long> selector)
    {
        return entries
            .OrderByDescending(entry => selector(entry) >= 0)
            .ThenByDescending(selector)
            .ThenBy(entry => AlphabeticalSortKey(entry), StringComparer.OrdinalIgnoreCase);
    }

    private IEnumerable<PairUiEntry> SortByPreferred(IEnumerable<PairUiEntry> entries)
    {
        return entries
            .OrderByDescending(entry => entry.IsDirectlyPaired && entry.SelfPermissions.IsSticky())
            .ThenByDescending(entry => entry.IsDirectlyPaired)
            .ThenBy(entry => AlphabeticalSortKey(entry), StringComparer.OrdinalIgnoreCase);
    }

    private IEnumerable<PairUiEntry> SortByNotes(IEnumerable<PairUiEntry> entries)
    {
        return entries
            .OrderByDescending(entry => !entry.Note.IsNullOrEmpty())
            .ThenBy(entry => AlphabeticalSortKey(entry), StringComparer.OrdinalIgnoreCase);
    }

    private ImmutableList<PairUiEntry> SortByRecentSoundActivity(IEnumerable<PairUiEntry> entries)
    {
        return [.. entries
            .OrderByDescending(entry => entry.LastSoundActivityAt.HasValue)
            .ThenByDescending(entry => entry.IsOnline)
            .ThenBy(AlphabeticalSortKey, StringComparer.OrdinalIgnoreCase)];
    }

    private ImmutableList<PairUiEntry> SortGroupEntries(IEnumerable<PairUiEntry> entries, GroupFullInfoDto group)
    {
        return [.. entries
            .OrderByDescending(e => e.IsOnline)
            .ThenBy(e => GroupSortWeight(e, group))
            .ThenBy(AlphabeticalSortKey, StringComparer.OrdinalIgnoreCase)];
    }

    private int GroupSortWeight(PairUiEntry entry, GroupFullInfoDto group)
    {
        if (string.Equals(entry.DisplayEntry.Ident.UserId, group.OwnerUID, StringComparison.Ordinal))
        {
            return 0;
        }

        if (group.GroupPairUserInfos.TryGetValue(entry.DisplayEntry.Ident.UserId, out var info))
        {
            if (info.IsModerator()) return 1;
            if (info.IsPinned()) return 2;
        }

        return entry.IsVisible ? 3 : 4;
    }

    private static Dictionary<string, List<PairUiEntry>> BuildGroupEntryLookup(IEnumerable<PairUiEntry> entries)
    {
        var groupEntries = new Dictionary<string, List<PairUiEntry>>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var group in entry.DisplayEntry.Groups)
            {
                if (!groupEntries.TryGetValue(group.Group.GID, out var groupList))
                {
                    groupList = [];
                    groupEntries[group.Group.GID] = groupList;
                }

                groupList.Add(entry);
            }
        }

        return groupEntries;
    }

    private ImmutableList<PairUiEntry> ResolveGroupEntries(
        IReadOnlyDictionary<string, List<PairUiEntry>> groupEntriesByGid,
        GroupFullInfoDto group,
        bool applyFilters)
    {
        if (!groupEntriesByGid.TryGetValue(group.Group.GID, out var groupEntries))
        {
            return [];
        }

        IEnumerable<PairUiEntry> entries = groupEntries;

        if (applyFilters && _configService.Current.ShowOfflineUsersSeparately)
        {
            entries = entries.Where(entry => !FilterOfflineUsers(entry));
        }

        if (applyFilters && _configService.Current.ShowSyncshellOfflineUsersSeparately)
        {
            entries = entries.Where(entry => !FilterOfflineSyncshellUsers(entry));
        }

        return SortGroupEntries(entries, group);
    }

    #endregion

    #region GPose Handlers

    private void UiSharedService_GposeEnd() => IsOpen = _wasOpen;

    private void UiSharedService_GposeStart()
    {
        _wasOpen = IsOpen;
        IsOpen = false;
    }

    #endregion

    #region Focus Tracking

    private void RegisterFocusCharacter(Pair pair)
    {
        _pendingFocusPair = pair;
        _pendingFocusFrame = ImGui.GetFrameCount();
    }

    private void ProcessFocusTracker()
    {
        var frame = ImGui.GetFrameCount();
        Pair? character = _pendingFocusFrame == frame ? _pendingFocusPair : null;
        if (!ReferenceEquals(character, _focusedPair))
        {
            if (character is null)
            {
                _dalamudUtilService.ReleaseVisiblePairFocus();
            }
            else
            {
                _dalamudUtilService.FocusVisiblePair(character);
            }

            _focusedPair = character;
        }

        if (_pendingFocusFrame == frame)
        {
            _pendingFocusPair = null;
            _pendingFocusFrame = -1;
        }
    }

    private void ForceReleaseFocus()
    {
        if (_focusedPair is null)
        {
            _pendingFocusPair = null;
            _pendingFocusFrame = -1;
            return;
        }

        _dalamudUtilService.ReleaseVisiblePairFocus();
        _focusedPair = null;
        _pendingFocusPair = null;
        _pendingFocusFrame = -1;
    }

    #endregion

}
