using LightlessSync.WebAPI.Files.Models;

namespace LightlessSync.UI;

internal sealed class TransferUiSnapshotBuilder
{
    private readonly DownloadUiState _downloadUiState;
    private DownloadUiTransferSnapshot _snapshot = DownloadUiTransferSnapshot.Empty;
    private CachedTransfer[] _transfers = [];
    private CachedTransfer[] _transfersBySize = [];
    private long _downloadRevision = -1;

    public TransferUiSnapshotBuilder(DownloadUiState downloadUiState)
    {
        _downloadUiState = downloadUiState;
    }

    public DownloadUiTransferSnapshot Build(double now)
    {
        var revision = _downloadUiState.DownloadRevision;
        var changed = revision != _downloadRevision;
        if (changed)
        {
            _downloadRevision = revision;
            List<CachedTransfer> transfers = [];
            HashSet<string> keys = new(StringComparer.Ordinal);
            foreach (var (key, transfer) in _downloadUiState.EnumerateDownloads())
            {
                transfers.Add(new(key, transfer));
                keys.Add(key);
            }
            transfers.Sort(static (left, right) =>
            {
                var name = StringComparer.OrdinalIgnoreCase.Compare(left.Transfer.Name, right.Transfer.Name);
                return name != 0 ? name : StringComparer.Ordinal.Compare(left.Key, right.Key);
            });
            _transfers = transfers.ToArray();
            _downloadUiState.CleanupStaleSpeedTrackers(keys);
        }

        var sizeChanged = changed;
        var metrics = new DownloadProgressMetrics();
        var totalSpeed = 0d;
        var utcNow = DateTime.UtcNow;
        foreach (var cached in _transfers)
        {
            var progress = cached.Transfer.Progress.GetSnapshot();
            if (progress.StatusCount == 0)
            {
                _downloadUiState.RemoveTransferTracking(cached.Key);
                _downloadRevision = -1;
                changed |= cached.Entry is not null;
                cached.Entry = null;
                continue;
            }

            var speed = _downloadUiState.UpdateSpeed(cached.Key, now, progress.Metrics.NetworkBytes, progress.Metrics.TotalBytes);
            int? retrySeconds = progress.RetryAtUtc is { } deadline
                ? (int)Math.Ceiling(Math.Max(0d, (deadline - utcNow).TotalSeconds)) : null;
            var previous = cached.Entry;
            sizeChanged |= previous is null || previous.Metrics.TotalBytes != progress.Metrics.TotalBytes;
            if (previous is null || !previous.Metrics.Equals(progress.Metrics)
                || !previous.SpeedBytesPerSecond.Equals(speed) || previous.ServerRetrySeconds != retrySeconds)
            {
                cached.Entry = new(cached.Key, cached.Transfer.OwnerKey, cached.Transfer.Handler,
                    cached.Transfer.Name, progress.Metrics, speed, retrySeconds);
                changed = true;
            }
            metrics.Add(progress.Metrics);
            totalSpeed += speed;
        }

        if (sizeChanged)
        {
            _transfersBySize = (CachedTransfer[])_transfers.Clone();
            Array.Sort(_transfersBySize, static (left, right) =>
            {
                var size = (right.Entry?.Metrics.TotalBytes ?? 0).CompareTo(left.Entry?.Metrics.TotalBytes ?? 0);
                return size != 0 ? size : StringComparer.Ordinal.Compare(left.Key, right.Key);
            });
        }

        if (changed)
        {
            List<DownloadUiTransferEntry> entries = new(_transfers.Length);
            foreach (var cached in _transfers)
            {
                if (cached.Entry is { } entry)
                    entries.Add(entry);
            }
            List<DownloadUiTransferEntry> entriesBySize = new(entries.Count);
            foreach (var cached in _transfersBySize)
            {
                if (cached.Entry is { } entry)
                    entriesBySize.Add(entry);
            }
            _snapshot = entries.Count == 0
                ? DownloadUiTransferSnapshot.Empty : new(entries, metrics, totalSpeed, entriesBySize);
        }
        return _snapshot;
    }

    private sealed class CachedTransfer(string key, DownloadUiTrackedEntry transfer)
    {
        public readonly string Key = key;
        public readonly DownloadUiTrackedEntry Transfer = transfer;
        public DownloadUiTransferEntry? Entry;
    }
}
