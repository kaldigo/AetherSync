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
            _downloadUiState.CleanupStaleSpeedTrackers(new HashSet<string>(StringComparer.Ordinal));
            return DownloadUiTransferSnapshot.Empty;
        }

        var entries = new List<DownloadUiTransferEntry>();
        var activeDownloadKeys = new HashSet<string>(StringComparer.Ordinal);
        var metrics = new DownloadUiTransferMetrics();
        var totalSpeedBytesPerSecond = 0d;

        foreach (var transfer in _downloadUiState.EnumerateDownloads())
        {
            var entry = BuildEntry(transfer.Key, transfer.Value, now);
            if (entry == null)
            {
                continue;
            }

            entries.Add(entry);
            activeDownloadKeys.Add(entry.DownloadKey);
            metrics.Add(entry.Metrics);
            totalSpeedBytesPerSecond += entry.SpeedBytesPerSecond;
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

        return new DownloadUiTransferSnapshot(entries, metrics, totalSpeedBytesPerSecond);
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

        var metrics = new DownloadUiTransferMetrics();
        DateTime? minServerRetryAt = null;
        var hasStatus = false;

        foreach (var entry in transfer.Statuses)
        {
            var fileStatus = entry.Value;
            if (fileStatus == null)
            {
                continue;
            }

            hasStatus = true;
            metrics.Add(fileStatus);
            if (fileStatus.DownloadStatus == DownloadStatus.WaitingForServer
                && fileStatus.RetryAtUtc is { } retryAt
                && (minServerRetryAt is null || retryAt < minServerRetryAt))
            {
                minServerRetryAt = retryAt;
            }
        }

        if (!hasStatus)
        {
            _downloadUiState.RemoveTransferTracking(downloadKey);
            return null;
        }

        var speedBytesPerSecond = _downloadUiState.UpdateSpeed(downloadKey, now, metrics.NetworkBytes, metrics.TotalBytes);
        var handler = _downloadUiState.ResolveCurrentHandler(transfer.OwnerKey, transfer.Handler);

        int? serverRetrySeconds = minServerRetryAt is { } retryDeadline
            ? (int)Math.Ceiling(Math.Max(0d, (retryDeadline - DateTime.UtcNow).TotalSeconds))
            : null;

        return new DownloadUiTransferEntry(
            downloadKey,
            transfer.OwnerKey,
            handler,
            transfer.Name,
            metrics,
            speedBytesPerSecond,
            serverRetrySeconds
        );
    }
}
