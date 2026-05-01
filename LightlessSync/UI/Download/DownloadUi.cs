using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal partial class DownloadUi : WindowMediatorSubscriberBase
{
    private readonly LightlessConfigService _configService;
    private readonly DalamudUtilService _dalamudUtilService;
    private readonly DownloadUiNotificationController _notificationController;
    private readonly DownloadUiState _downloadUiState;
    private readonly FileUploadManager _fileTransferManager;
    private readonly PairManager _pairManager;
    private readonly PairProcessingLimiter _pairProcessingLimiter;
    private readonly TransferUiSnapshotBuilder _transferUiSnapshotBuilder;
    private readonly UiSharedService _uiShared;

    private byte _transferBoxTransparency = 100;

    public DownloadUi(
        ILogger<DownloadUi> logger,
        DalamudUtilService dalamudUtilService,
        LightlessConfigService configService,
        PairProcessingLimiter pairProcessingLimiter,
        PairManager pairManager,
        FileUploadManager fileTransferManager,
        LightlessMediator mediator,
        UiSharedService uiShared,
        DownloadUiState downloadUiState,
        TransferUiSnapshotBuilder transferUiSnapshotBuilder,
        DownloadUiNotificationController notificationController,
        PerformanceCollectorService performanceCollectorService)
        : base(logger, mediator, "Lightless Sync Downloads", performanceCollectorService)
    {
        _dalamudUtilService = dalamudUtilService;
        _configService = configService;
        _pairProcessingLimiter = pairProcessingLimiter;
        _pairManager = pairManager;
        _fileTransferManager = fileTransferManager;
        _uiShared = uiShared;
        _downloadUiState = downloadUiState;
        _transferUiSnapshotBuilder = transferUiSnapshotBuilder;
        _notificationController = notificationController;

        SizeConstraints = new WindowSizeConstraints()
        {
            MaximumSize = new Vector2(500, 90),
            MinimumSize = new Vector2(500, 90),
        };

        Flags |= ImGuiWindowFlags.NoMove;
        Flags |= ImGuiWindowFlags.NoBackground;
        Flags |= ImGuiWindowFlags.NoInputs;
        Flags |= ImGuiWindowFlags.NoNavFocus;
        Flags |= ImGuiWindowFlags.NoResize;
        Flags |= ImGuiWindowFlags.NoScrollbar;
        Flags |= ImGuiWindowFlags.NoTitleBar;
        Flags |= ImGuiWindowFlags.NoDecoration;
        Flags |= ImGuiWindowFlags.NoFocusOnAppearing;

        DisableWindowSounds = true;
        ForceMainWindow = true;
        IsOpen = true;

        Mediator.Subscribe<GposeStartMessage>(this, _ => IsOpen = false);
        Mediator.Subscribe<GposeEndMessage>(this, _ => IsOpen = true);
    }

    public override bool DrawConditions()
    {
        _downloadUiState.PruneInvalidTrackedActors();

        var drawTransferWindow = _configService.Current.ShowTransferWindow;
        var drawTransferBars   = _configService.Current.ShowTransferBars;
        var drawUploading      = _configService.Current.ShowUploading && (drawTransferWindow || drawTransferBars);

        if (_uiShared.EditTrackerPosition) return true;
        if (!drawTransferWindow && !drawTransferBars) return false;
        if (!_downloadUiState.HasDownloads
         && !_fileTransferManager.IsUploading
         && (!drawUploading || !_downloadUiState.HasTrackedUploads))
            return false;
        if (!IsOpen) return false;
        return true;
    }

    public override void PreDraw()
    {
        base.PreDraw();

        if (_uiShared.EditTrackerPosition)
        {
            Flags &= ~ImGuiWindowFlags.NoMove;
            Flags &= ~ImGuiWindowFlags.NoBackground;
            Flags &= ~ImGuiWindowFlags.NoInputs;
            Flags &= ~ImGuiWindowFlags.NoResize;
        }
        else
        {
            Flags |= ImGuiWindowFlags.NoMove;
            Flags |= ImGuiWindowFlags.NoBackground;
            Flags |= ImGuiWindowFlags.NoInputs;
            Flags |= ImGuiWindowFlags.NoResize;
        }

        var maxHeight = ImGui.GetTextLineHeight() * (_configService.Current.ParallelDownloads + 3);
        SizeConstraints = new()
        {
            MinimumSize = new Vector2(300, maxHeight),
            MaximumSize = new Vector2(300, maxHeight),
        };
    }
}
