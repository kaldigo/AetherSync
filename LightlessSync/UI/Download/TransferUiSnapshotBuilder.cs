using LightlessSync.PlayerData.Handlers;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.UI;

internal sealed class TransferUiSnapshotBuilder
{
    private readonly DownloadUiState _downloadUiState;

    public TransferUiSnapshotBuilder(DownloadUiState downloadUiState)
    {
        _downloadUiState = downloadUiState;
    }

    public DownloadUiTransferSnapshot Build(double now)
    {
        if (!_downloadUiState.HasDownloads)
        {
            _downloadUiState.CleanupStaleSpeedTrackers([]);
            return DownloadUiTransferSnapshot.Empty;
        }

        var entries = new List<DownloadUiTransferEntry>();
        var activeHandlers = new HashSet<GameObjectHandler>();
        var totalFiles = 0;
        var transferredFiles = 0;
        long totalBytes = 0;
        long transferredBytes = 0;
        var totalSpeedBytesPerSecond = 0d;
        var totalDlSlot = 0;
        var totalDlQueue = 0;
        var totalDlProg = 0;
        var totalDlDecomp = 0;
        var totalDlComplete = 0;

        foreach (var transfer in _downloadUiState.EnumerateDownloads())
        {
            var entry = BuildEntry(transfer.Key, transfer.Value, now);
            if (entry == null)
            {
                continue;
            }

            entries.Add(entry);
            activeHandlers.Add(entry.Handler);
            totalFiles += entry.TotalFiles;
            transferredFiles += entry.TransferredFiles;
            totalBytes += entry.TotalBytes;
            transferredBytes += entry.TransferredBytes;
            totalSpeedBytesPerSecond += entry.SpeedBytesPerSecond;
            totalDlSlot += entry.DlSlot;
            totalDlQueue += entry.DlQueue;
            totalDlProg += entry.DlProg;
            totalDlDecomp += entry.DlDecomp;
            totalDlComplete += entry.DlComplete;
        }

        _downloadUiState.CleanupStaleSpeedTrackers(activeHandlers);

        if (entries.Count == 0)
        {
            return DownloadUiTransferSnapshot.Empty;
        }

        return new DownloadUiTransferSnapshot(
            entries,
            totalFiles,
            transferredFiles,
            totalBytes,
            transferredBytes,
            totalSpeedBytesPerSecond,
            totalDlSlot,
            totalDlQueue,
            totalDlProg,
            totalDlDecomp,
            totalDlComplete
        );
    }

    private DownloadUiTransferEntry? BuildEntry(
        GameObjectHandler handler,
        IReadOnlyDictionary<string, FileDownloadStatus> statusMap,
        double now)
    {
        if (!IsValidHandler(handler))
        {
            _downloadUiState.RemoveTransferTracking(handler);
            return null;
        }

        if (statusMap.Count == 0)
        {
            _downloadUiState.RemoveTransferTracking(handler);
            return null;
        }

        var dlSlot = 0;
        var dlQueue = 0;
        var dlProg = 0;
        var dlDecomp = 0;
        var dlComplete = 0;
        long fallbackTotalBytes = 0;
        var fallbackTotalFiles = 0;
        long transferredBytes = 0;
        var transferredFiles = 0;
        var hasStatus = false;

        foreach (var entry in statusMap)
        {
            var fileStatus = entry.Value;
            if (fileStatus == null)
            {
                continue;
            }

            hasStatus = true;

            switch (fileStatus.DownloadStatus)
            {
                case DownloadStatus.Initializing:
                case DownloadStatus.WaitingForQueue:
                    dlQueue++;
                    break;
                case DownloadStatus.WaitingForSlot:
                    dlSlot++;
                    break;
                case DownloadStatus.Downloading:
                    dlProg++;
                    break;
                case DownloadStatus.Decompressing:
                    dlDecomp++;
                    break;
                case DownloadStatus.Completed:
                    dlComplete++;
                    break;
            }

            fallbackTotalBytes += fileStatus.TotalBytes;
            fallbackTotalFiles += fileStatus.TotalFiles;
            transferredBytes += fileStatus.TransferredBytes;
            if (fileStatus.DownloadStatus == DownloadStatus.Decompressing || fileStatus.TransferredBytes >= fileStatus.TotalBytes)
            {
                transferredFiles++;
            }
        }

        if (!hasStatus)
        {
            _downloadUiState.RemoveTransferTracking(handler);
            return null;
        }

        var (totalFiles, totalBytes) = _downloadUiState.TryGetInitialTotals(handler, out var totals)
            ? totals
            : (fallbackTotalFiles, fallbackTotalBytes);

        var speedBytesPerSecond = _downloadUiState.UpdateSpeed(handler, now, transferredBytes, totalBytes);

        return new DownloadUiTransferEntry(
            handler,
            handler.Name,
            totalFiles,
            transferredFiles,
            totalBytes,
            transferredBytes,
            speedBytesPerSecond,
            dlSlot,
            dlQueue,
            dlProg,
            dlDecomp,
            dlComplete
        );
    }

    private static bool IsValidHandler(GameObjectHandler handler)
        => handler.Address != IntPtr.Zero && handler.GetGameObject() != null;
}
