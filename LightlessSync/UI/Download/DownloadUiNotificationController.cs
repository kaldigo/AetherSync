using LightlessSync.Services.Mediator;
using LightlessSync.Services.PairProcessing;

namespace LightlessSync.UI;

internal sealed class DownloadUiNotificationController
{
    private const string NotificationId = "pair_download_progress";

    private readonly LightlessMediator _mediator;
    private readonly Lock _stateLock = new();
    private int _lastDownloadStateHash;
    private bool _notificationDismissed = true;

    public DownloadUiNotificationController(LightlessMediator mediator)
    {
        _mediator = mediator;
    }

    public void MarkPending()
    {
        lock (_stateLock)
        {
            _notificationDismissed = false;
        }
    }

    public void UpdateIfChanged(DownloadUiTransferSnapshot snapshot, PairProcessingLimiterSnapshot limiterSnapshot)
    {
        var downloadStatus = new List<(string playerName, float progress, string status)>(snapshot.Entries.Count);
        var hashCode = new HashCode();

        foreach (var entry in snapshot.Entries)
        {
            downloadStatus.Add((entry.Name, entry.Progress, entry.NotificationStatus));
            hashCode.Add(entry.Name);
            hashCode.Add(entry.DownloadKey);
            hashCode.Add(entry.Metrics.TransferredBytes);
            hashCode.Add(entry.Metrics.TotalBytes);
            hashCode.Add(entry.Metrics.ProcessedFiles);
            hashCode.Add(entry.NotificationStatus);
        }

        var queueWaiting = limiterSnapshot.IsEnabled ? limiterSnapshot.Waiting : 0;
        hashCode.Add(queueWaiting);
        var currentHash = hashCode.ToHashCode();

        lock (_stateLock)
        {
            if (currentHash == _lastDownloadStateHash)
            {
                return;
            }

            _lastDownloadStateHash = currentHash;
        }

        if (downloadStatus.Count > 0 || queueWaiting > 0)
        {
            _mediator.Publish(new PairDownloadStatusMessage(downloadStatus, queueWaiting));
        }
    }

    public void DismissIfNeeded()
    {
        var shouldDismiss = false;

        lock (_stateLock)
        {
            if (_notificationDismissed)
            {
                return;
            }

            _notificationDismissed = true;
            _lastDownloadStateHash = 0;
            shouldDismiss = true;
        }

        if (shouldDismiss)
        {
            _mediator.Publish(new LightlessNotificationDismissMessage(NotificationId));
        }
    }
}
