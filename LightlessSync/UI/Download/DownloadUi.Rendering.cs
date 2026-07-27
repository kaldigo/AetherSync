using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.PlayerData.Handlers;
using Microsoft.Extensions.Logging;
using System.Numerics;

namespace LightlessSync.UI;

internal partial class DownloadUi
{
    protected override void DrawInternal()
    {
        var frame = CreateFrameContext();
        var snapshot = frame.DrawTransferWindow || frame.DrawTransferBars
            ? _transferUiSnapshotBuilder.Build(frame.Now)
            : DownloadUiTransferSnapshot.Empty;

        if (frame.DrawTransferWindow)
        {
            RenderTransferWindow(frame, snapshot);
        }

        if (frame.DrawTransferBars)
        {
            DrawTransferBar(frame, snapshot);
        }

        if (frame.DrawUploading)
        {
            DrawUploadingLabels(frame);
        }
    }

    private DownloadUiFrameContext CreateFrameContext()
    {
        var drawTransferWindow = _configService.Current.ShowTransferWindow;
        var drawTransferBars = _configService.Current.ShowTransferBars;
        var drawUploading = _configService.Current.ShowUploading && (drawTransferWindow || drawTransferBars);
        var useNotifications =
            drawTransferWindow &&
            _configService.Current.UseLightlessNotifications &&
            _configService.Current.LightlessDownloadNotification == NotificationLocation.LightlessUi;

        return new DownloadUiFrameContext(
            ImGui.GetTime(),
            ImGui.GetBackgroundDrawList(),
            ImGui.GetWindowPos(),
            ImGui.GetTextLineHeight(),
            drawTransferWindow,
            drawTransferBars,
            _configService.Current.TransferBarsShowText,
            _configService.Current.TransferBarsHeight,
            _configService.Current.TransferBarsWidth,
            drawUploading,
            useNotifications,
            _configService.Current.ShowPlayerLinesTransferWindow,
            _configService.Current.ShowPlayerSpeedBarsTransferWindow
        );
    }

    private void RenderTransferWindow(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        if (frame.UseNotifications)
        {
            if (snapshot.HasEntries)
            {
                _notificationController.UpdateIfChanged(snapshot, _pairProcessingLimiter.GetSnapshot());
            }
            else
            {
                _notificationController.DismissIfNeeded();
            }
        }

        DrawDownloadSummaryBox(frame, snapshot);
    }

    private void DrawTransferBar(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        if (!snapshot.HasEntries)
        {
            return;
        }

        const int dlBarBorder = 3;
        const float rounding = 6f;
        var shadowOffset = new Vector2(2, 2);

        foreach (var transfer in snapshot.Entries)
        {
            if (transfer.Handler is null)
            {
                _downloadUiState.ClearSmoothedPosition(transfer.DownloadKey);
                continue;
            }

            var gameObject = transfer.Handler.GetGameObject();
            if (gameObject == null)
            {
                _downloadUiState.ClearSmoothedPosition(transfer.DownloadKey);
                continue;
            }

            var rawPos = _dalamudUtilService.WorldToScreen(gameObject);
            if (rawPos == Vector2.Zero)
            {
                _downloadUiState.ClearSmoothedPosition(transfer.DownloadKey);
                continue;
            }

            Vector2 screenPos;
            if (_downloadUiState.TryGetSmoothedPosition(transfer.DownloadKey, out var lastPos) && (rawPos - lastPos).Length() < 4f)
            {
                screenPos = lastPos;
            }
            else
            {
                screenPos = rawPos;
            }

            _downloadUiState.SetSmoothedPosition(transfer.DownloadKey, screenPos);

            var maxDlText = $"{UiSharedService.ByteToString(transfer.Metrics.TotalBytes, addSuffix: false)}/{UiSharedService.ByteToString(transfer.Metrics.TotalBytes)}";
            var textSize = frame.TransferBarsShowText
                ? ImGui.CalcTextSize(maxDlText)
                : new Vector2(10, 10);

            var dlBarHeight = Math.Max(frame.TransferBarsHeight, (int)textSize.Y + 5);
            var dlBarWidth = Math.Max(frame.TransferBarsWidth, (int)textSize.X + 10);

            var dlBarStart = new Vector2(screenPos.X - dlBarWidth / 2f, screenPos.Y - dlBarHeight / 2f);
            var dlBarEnd = new Vector2(screenPos.X + dlBarWidth / 2f, screenPos.Y + dlBarHeight / 2f);
            var outerStart = new Vector2(dlBarStart.X - dlBarBorder - 1, dlBarStart.Y - dlBarBorder - 1);
            var outerEnd = new Vector2(dlBarEnd.X + dlBarBorder + 1, dlBarEnd.Y + dlBarBorder + 1);
            var borderStart = new Vector2(dlBarStart.X - dlBarBorder, dlBarStart.Y - dlBarBorder);
            var borderEnd = new Vector2(dlBarEnd.X + dlBarBorder, dlBarEnd.Y + dlBarBorder);

            frame.DrawList.AddRectFilled(
                outerStart + shadowOffset,
                outerEnd + shadowOffset,
                UiSharedService.Color(0, 0, 0, 50),
                rounding + 2
            );
            frame.DrawList.AddRectFilled(
                outerStart,
                outerEnd,
                UiSharedService.Color(0, 0, 0, 100),
                rounding + 2
            );
            frame.DrawList.AddRectFilled(
                borderStart,
                borderEnd,
                UiSharedService.Color(ImGuiColors.DalamudGrey),
                rounding
            );
            frame.DrawList.AddRectFilled(
                dlBarStart,
                dlBarEnd,
                UiSharedService.Color(0, 0, 0, 100),
                rounding
            );

            if (transfer.HasValidSize && (transfer.Metrics.TransferredBytes > 0 || transfer.IsAllComplete))
            {
                var progressEndX = dlBarStart.X + transfer.Progress * dlBarWidth;
                var progressEnd = new Vector2(progressEndX, dlBarEnd.Y);

                frame.DrawList.AddRectFilled(
                    dlBarStart,
                    progressEnd,
                    UiSharedService.Color(UIColors.Get("LightlessPurple")),
                    rounding
                );
            }

            if (!frame.TransferBarsShowText)
            {
                continue;
            }

            var downloadText = transfer.Metrics.Downloading > 0 && transfer.HasValidSize
                ? $"{transfer.StatusText} {UiSharedService.ByteToString(transfer.Metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(transfer.Metrics.TotalBytes)}"
                : transfer.StatusText;

            var actualTextSize = ImGui.CalcTextSize(downloadText);
            UiSharedService.DrawOutlinedFont(
                frame.DrawList,
                downloadText,
                screenPos with
                {
                    X = screenPos.X - actualTextSize.X / 2f - 1,
                    Y = screenPos.Y - actualTextSize.Y / 2f - 1,
                },
                UiSharedService.Color(ImGuiColors.DalamudGrey),
                UiSharedService.Color(0, 0, 0, 100),
                1
            );
        }
    }

    private void DrawDownloadSummaryBox(DownloadUiFrameContext frame, DownloadUiTransferSnapshot snapshot)
    {
        var metrics = snapshot.Metrics;
        if (!snapshot.HasEntries || metrics.TotalFiles == 0 || metrics.TotalBytes == 0)
        {
            return;
        }

        const float padding = 6f;
        const float spacingY = 2f;
        const float minBoxWidth = 320f;

        var stageText = metrics.UsesProcessingProgress
            ? $"Decompressing {metrics.ProcessedFiles}/{metrics.ProcessingTotalFiles} files"
            : $"Downloading {metrics.TransferredFiles}/{metrics.TotalFiles} files";
        var headerText = $"{stageText} {metrics.CounterText}";
        var bytesText =
            $"{UiSharedService.ByteToString(metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(metrics.TotalBytes)}";
        var speedText = snapshot.TotalSpeedBytesPerSecond > 0
            ? $"{UiSharedService.ByteToString((long)snapshot.TotalSpeedBytesPerSecond)}/s"
            : "Calculating in lightspeed...";

        var headerSize = ImGui.CalcTextSize(headerText);
        var bytesSize = ImGui.CalcTextSize(bytesText);
        var totalSpeedSize = ImGui.CalcTextSize(speedText);

        var contentWidth = Math.Max(headerSize.X, Math.Max(bytesSize.X, totalSpeedSize.X));
        DownloadUiTransferEntry[] orderedEntries = [];
        if (frame.ShowPlayerLinesTransferWindow)
        {
            orderedEntries = snapshot.Entries.ToArray();
            Array.Sort(orderedEntries, static (left, right) => right.Metrics.TotalBytes.CompareTo(left.Metrics.TotalBytes));
            foreach (var entry in orderedEntries)
            {
                var line =
                    $"{entry.Name} {entry.Metrics.CounterText} {entry.Metrics.TransferredFiles}/{entry.Metrics.TotalFiles}";
                var lineSize = ImGui.CalcTextSize(line);
                if (lineSize.X > contentWidth)
                {
                    contentWidth = lineSize.X;
                }
            }
        }

        var globalBarHeight = frame.LineHeight * 0.8f;
        var perPlayerBarHeight = frame.LineHeight * 0.4f;
        var boxWidth = Math.Max(contentWidth + padding * 2, minBoxWidth);

        var boxHeight = padding + globalBarHeight + padding;
        boxHeight += frame.LineHeight + spacingY;
        boxHeight += frame.LineHeight + spacingY;
        boxHeight += frame.LineHeight * 1.4f + spacingY;

        if (frame.ShowPlayerLinesTransferWindow)
        {
            foreach (var entry in orderedEntries)
            {
                boxHeight += frame.LineHeight + spacingY;

                var showBar = frame.ShowPlayerSpeedBarsTransferWindow && entry.Metrics.TransferredBytes > 0;
                if (showBar)
                {
                    boxHeight += perPlayerBarHeight + spacingY;
                }
            }
        }

        boxHeight += padding;

        var boxMin = frame.WindowPos;
        var boxMax = new Vector2(frame.WindowPos.X + boxWidth, frame.WindowPos.Y + boxHeight);

        frame.DrawList.AddRectFilled(boxMin, boxMax, UiSharedService.Color(0, 0, 0, _transferBoxTransparency), 5f);
        frame.DrawList.AddRect(boxMin, boxMax, UiSharedService.Color(ImGuiColors.DalamudGrey), 5f);

        var cursor = boxMin + new Vector2(padding, padding);
        var barMin = cursor;
        var barMax = new Vector2(boxMin.X + boxWidth - padding, cursor.Y + globalBarHeight);

        frame.DrawList.AddRectFilled(barMin, barMax, UiSharedService.Color(40, 40, 40, _transferBoxTransparency), 3f);
        frame.DrawList.AddRectFilled(
            barMin,
            new Vector2(barMin.X + (barMax.X - barMin.X) * metrics.Progress, barMax.Y),
            UiSharedService.Color(UIColors.Get("LightlessPurple")),
            3f
        );

        cursor.Y = barMax.Y + padding;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            headerText,
            cursor,
            UiSharedService.Color(ImGuiColors.DalamudWhite),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight + spacingY;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            bytesText,
            cursor,
            UiSharedService.Color(ImGuiColors.DalamudWhite),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight + spacingY;

        UiSharedService.DrawOutlinedFont(
            frame.DrawList,
            speedText,
            cursor,
            UiSharedService.Color(UIColors.Get("LightlessPurple")),
            UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
            1
        );
        cursor.Y += frame.LineHeight * 1.4f + spacingY;

        if (!frame.ShowPlayerLinesTransferWindow)
        {
            return;
        }

        foreach (var entry in orderedEntries)
        {
            var hasSpeed = entry.SpeedBytesPerSecond > 0;
            var playerSpeedText = hasSpeed
                ? $"{UiSharedService.ByteToString((long)entry.SpeedBytesPerSecond)}/s"
                : "-";
            var showBar = frame.ShowPlayerSpeedBarsTransferWindow && entry.Metrics.TransferredBytes > 0;
            var labelLine =
                $"{entry.Name} {entry.Metrics.CounterText} {entry.Metrics.TransferredFiles}/{entry.Metrics.TotalFiles}";

            UiSharedService.DrawOutlinedFont(
                frame.DrawList,
                labelLine,
                cursor,
                UiSharedService.Color(255, 255, 255, _transferBoxTransparency),
                UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
                1
            );
            cursor.Y += frame.LineHeight + spacingY;

            if (!showBar)
            {
                continue;
            }

            var barBgMin = new Vector2(boxMin.X + padding, cursor.Y);
            var barBgMax = new Vector2(boxMax.X - padding, cursor.Y + perPlayerBarHeight);
            frame.DrawList.AddRectFilled(
                barBgMin,
                barBgMax,
                UiSharedService.Color(40, 40, 40, _transferBoxTransparency),
                3f
            );

            var ratio = entry.Progress;
            var fillX = barBgMin.X + (barBgMax.X - barBgMin.X) * ratio;
            frame.DrawList.AddRectFilled(
                barBgMin,
                new Vector2(fillX, barBgMax.Y),
                UiSharedService.Color(UIColors.Get("LightlessPurple")),
                3f
            );

            string barText;
            if (entry.Metrics.Decompressing > 0)
            {
                barText = entry.StatusText;
            }
            else if (entry.IsAllComplete)
            {
                barText = "Completed";
            }
            else
            {
                var bytesInside =
                    $"{UiSharedService.ByteToString(entry.Metrics.TransferredBytes, addSuffix: false)}/{UiSharedService.ByteToString(entry.Metrics.TotalBytes)}";
                barText = hasSpeed
                    ? $"{bytesInside} @ {playerSpeedText}"
                    : bytesInside;
            }

            if (!string.IsNullOrEmpty(barText))
            {
                var barTextSize = ImGui.CalcTextSize(barText);
                var barTextPos = new Vector2(
                    barBgMin.X + ((barBgMax.X - barBgMin.X) - barTextSize.X) / 2f - 1,
                    barBgMin.Y + ((perPlayerBarHeight - barTextSize.Y) / 2f) - 1
                );

                UiSharedService.DrawOutlinedFont(
                    frame.DrawList,
                    barText,
                    barTextPos,
                    UiSharedService.Color(255, 255, 255, _transferBoxTransparency),
                    UiSharedService.Color(0, 0, 0, _transferBoxTransparency),
                    1
                );
            }

            cursor.Y += perPlayerBarHeight + spacingY;
        }
    }

    private void DrawUploadingLabels(DownloadUiFrameContext frame)
    {
        using var _ = _uiShared.UidFont.Push();
        const string uploadText = "Uploading";
        var textSize = ImGui.CalcTextSize(uploadText);
        var textColor = UiSharedService.Color(UIColors.Get("LightlessOrange"));
        var outlineColor = UiSharedService.Color(0, 0, 0, 100);

        foreach (var upload in _downloadUiState.EnumerateUploadingPlayers())
        {
            var handler = _downloadUiState.ResolveCurrentHandler(upload.OwnerKey, upload.Handler);
            if (handler is null)
            {
                _downloadUiState.RemoveUploadingPlayer(upload.UploadKey);
                continue;
            }

            var gameObject = handler.GetGameObject();
            if (gameObject == null)
            {
                if (string.IsNullOrWhiteSpace(upload.OwnerKey))
                    _downloadUiState.RemoveUploadingPlayer(upload.UploadKey);
                continue;
            }

            var screenPos = _dalamudUtilService.WorldToScreen(gameObject);
            if (screenPos == Vector2.Zero)
            {
                continue;
            }

            try
            {
                UiSharedService.DrawOutlinedFont(
                    frame.DrawList,
                    uploadText,
                    screenPos with { X = screenPos.X - textSize.X / 2f - 1, Y = screenPos.Y - textSize.Y / 2f - 1 },
                    textColor,
                    outlineColor,
                    2
                );
            }
            catch
            {
                _logger.LogDebug("Error drawing upload progress");
            }
        }
    }

}
