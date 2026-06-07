using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.UI;

internal sealed class TransferUiSnapshotBuilder
{
    private readonly DownloadUiState _downloadUiState;
    private readonly PairManager _pairManager;

    public TransferUiSnapshotBuilder(DownloadUiState downloadUiState, PairManager pairManager)
    {
        _downloadUiState = downloadUiState;
        _pairManager = pairManager;
    }

    public DownloadUiTransferSnapshot Build(double now)
    {
        if (!_downloadUiState.HasDownloads)
        {
            _downloadUiState.CleanupStaleSpeedTrackers(new HashSet<string>(StringComparer.Ordinal));
            return DownloadUiTransferSnapshot.Empty;
        }

        var entries = new List<DownloadUiTransferEntry>();
        var activeDownloadKeys = new HashSet<string>(StringComparer.Ordinal);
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
        var totalDlServer = 0;

        foreach (var transfer in _downloadUiState.EnumerateDownloads())
        {
            var entry = BuildEntry(transfer.Key, transfer.Value, now);
            if (entry == null)
            {
                continue;
            }

            entries.Add(entry);
            activeDownloadKeys.Add(entry.DownloadKey);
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
            totalDlServer += entry.DlServer;
        }

        _downloadUiState.CleanupStaleSpeedTrackers(activeDownloadKeys);

        if (entries.Count == 0)
        {
            return DownloadUiTransferSnapshot.Empty;
        }

        entries.Sort(static (left, right) =>
        {
            var nameCompare = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
            return nameCompare != 0
                ? nameCompare
                : StringComparer.Ordinal.Compare(left.DownloadKey, right.DownloadKey);
        });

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
            totalDlComplete,
            totalDlServer
        );
    }

    private DownloadUiTransferEntry? BuildEntry(
        string downloadKey,
        DownloadUiTrackedEntry transfer,
        double now)
    {
        if (transfer.Statuses.Count == 0)
        {
            _downloadUiState.RemoveTransferTracking(downloadKey);
            return null;
        }

        var dlSlot = 0;
        var dlQueue = 0;
        var dlProg = 0;
        var dlDecomp = 0;
        var dlComplete = 0;
        var dlServer = 0;
        DateTime? minServerRetryAt = null;
        long fallbackTotalBytes = 0;
        var fallbackTotalFiles = 0;
        long transferredBytes = 0;
        var transferredFiles = 0;
        var hasStatus = false;

        foreach (var entry in transfer.Statuses)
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
                case DownloadStatus.WaitingForServer:
                    dlServer++;
                    if (fileStatus.RetryAtUtc is { } retryAt && (minServerRetryAt is null || retryAt < minServerRetryAt))
                        minServerRetryAt = retryAt;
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
            _downloadUiState.RemoveTransferTracking(downloadKey);
            return null;
        }

        var (totalFiles, totalBytes) = _downloadUiState.TryGetInitialTotals(downloadKey, out var totals)
            ? totals
            : (fallbackTotalFiles, fallbackTotalBytes);

        var speedBytesPerSecond = _downloadUiState.UpdateSpeed(downloadKey, now, transferredBytes, totalBytes);
        var handler = ResolveCurrentHandler(transfer.OwnerKey, transfer.Handler);

        int? serverRetrySeconds = minServerRetryAt is { } retryDeadline
            ? (int)Math.Ceiling(Math.Max(0d, (retryDeadline - DateTime.UtcNow).TotalSeconds))
            : null;

        return new DownloadUiTransferEntry(
            downloadKey,
            transfer.OwnerKey,
            handler,
            transfer.Name,
            totalFiles,
            transferredFiles,
            totalBytes,
            transferredBytes,
            speedBytesPerSecond,
            dlSlot,
            dlQueue,
            dlProg,
            dlDecomp,
            dlComplete,
            dlServer,
            serverRetrySeconds
        );
    }

    private GameObjectHandler? ResolveCurrentHandler(string? ownerKey, GameObjectHandler? fallback)
    {
        if (!string.IsNullOrWhiteSpace(ownerKey))
        {
            return _pairManager.GetActiveGameObjectHandler(ownerKey) ?? fallback;
        }

        return fallback;
    }
}
