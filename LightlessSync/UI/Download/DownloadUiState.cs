using LightlessSync.PlayerData.Handlers;
using LightlessSync.PlayerData.Pairs;
using LightlessSync.Services.Mediator;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed class DownloadUiState : DisposableMediatorSubscriberBase
{
    private readonly ConcurrentDictionary<string, DownloadUiTrackedEntry> _currentDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DownloadSpeedTracker> _downloadSpeeds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Vector2> _smoothed = new(StringComparer.Ordinal);
    private readonly DownloadUiNotificationController _notificationController;
    private readonly PairManager _pairManager;
    private readonly ConcurrentDictionary<string, UploadUiTrackedEntry> _uploadingPlayers = new(StringComparer.Ordinal);
    private long _downloadRevision;

    public DownloadUiState(
        ILogger<DownloadUiState> logger,
        LightlessMediator mediator,
        PairManager pairManager,
        DownloadUiNotificationController notificationController)
        : base(logger, mediator)
    {
        _pairManager = pairManager;
        _notificationController = notificationController;

        Mediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        Mediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        Mediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
        Mediator.Subscribe<PlayerUploadingMessage>(this, OnPlayerUploading);
    }

    public bool HasDownloads => !_currentDownloads.IsEmpty;
    public long DownloadRevision => Interlocked.Read(ref _downloadRevision);
    public bool HasTrackedUploads => !_uploadingPlayers.IsEmpty;

    public IEnumerable<KeyValuePair<string, DownloadUiTrackedEntry>> EnumerateDownloads()
        => _currentDownloads;

    public IEnumerable<UploadUiTrackedEntry> EnumerateUploadingPlayers()
        => _uploadingPlayers.Values;

    public void PruneInvalidTrackedActors()
    {
        PruneInvalidDownloads();
        PruneInvalidUploads();
    }

    public double UpdateSpeed(string downloadKey, double now, long networkBytes, long totalBytes)
    {
        if (totalBytes <= 0)
        {
            return 0;
        }

        if (!_downloadSpeeds.TryGetValue(downloadKey, out var tracker))
        {
            tracker = new DownloadSpeedTracker(windowSeconds: 3.0);
            _downloadSpeeds[downloadKey] = tracker;
        }

        return tracker.Update(now, networkBytes);
    }

    public void CleanupStaleSpeedTrackers(HashSet<string> activeDownloadKeys)
    {
        if (_downloadSpeeds.IsEmpty)
        {
            return;
        }

        foreach (var downloadKey in _downloadSpeeds.Keys)
        {
            if (activeDownloadKeys.Contains(downloadKey))
            {
                continue;
            }

            _downloadSpeeds.TryRemove(downloadKey, out _);
        }
    }

    public void RemoveTransferTracking(string downloadKey)
    {
        if (_currentDownloads.TryRemove(downloadKey, out _))
            Interlocked.Increment(ref _downloadRevision);
        _downloadSpeeds.TryRemove(downloadKey, out _);
        _smoothed.TryRemove(downloadKey, out _);
    }

    public void RemoveUploadingPlayer(string uploadKey)
        => _uploadingPlayers.TryRemove(uploadKey, out _);

    public bool TryGetSmoothedPosition(string downloadKey, out Vector2 position)
        => _smoothed.TryGetValue(downloadKey, out position);

    public void SetSmoothedPosition(string downloadKey, Vector2 position)
        => _smoothed[downloadKey] = position;

    public void ClearSmoothedPosition(string downloadKey)
        => _smoothed.TryRemove(downloadKey, out _);

    public GameObjectHandler? ResolveCurrentHandler(string? ownerKey, GameObjectHandler? fallback)
        => !string.IsNullOrWhiteSpace(ownerKey)
            ? _pairManager.GetActiveGameObjectHandler(ownerKey) ?? fallback
            : fallback;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _currentDownloads.Clear();
            Interlocked.Increment(ref _downloadRevision);
            _downloadSpeeds.Clear();
            _smoothed.Clear();
            _uploadingPlayers.Clear();
        }

        base.Dispose(disposing);
    }

    private void OnDownloadStarted(DownloadStartedMessage msg)
    {
        _downloadSpeeds.TryRemove(msg.DownloadKey, out _);
        _currentDownloads[msg.DownloadKey] = new DownloadUiTrackedEntry(msg.Handler, msg.OwnerKey, msg.DisplayName, msg.DownloadStatus, msg.Progress);
        Interlocked.Increment(ref _downloadRevision);
        _notificationController.MarkPending();
    }

    private void OnDownloadFinished(DownloadFinishedMessage msg)
    {
        RemoveTransferTracking(msg.DownloadKey);

        if (_currentDownloads.IsEmpty)
        {
            _notificationController.DismissIfNeeded();
        }
    }

    private void OnDownloadCleared(DownloadClearedMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.DownloadKey))
        {
            _currentDownloads.Clear();
            Interlocked.Increment(ref _downloadRevision);
            _downloadSpeeds.Clear();
            _smoothed.Clear();
            _notificationController.DismissIfNeeded();
            return;
        }

        RemoveTransferTracking(message.DownloadKey);
        if (_currentDownloads.IsEmpty)
        {
            _notificationController.DismissIfNeeded();
        }
    }

    private void OnPlayerUploading(PlayerUploadingMessage msg)
    {
        if (msg.IsUploading)
        {
            _uploadingPlayers[msg.UploadKey] = new UploadUiTrackedEntry(msg.UploadKey, msg.OwnerKey, msg.Handler);
        }
        else
        {
            _uploadingPlayers.TryRemove(msg.UploadKey, out _);
        }
    }

    private void PruneInvalidDownloads()
    {
        if (_currentDownloads.IsEmpty)
        {
            return;
        }

        foreach (var (downloadKey, entry) in _currentDownloads)
        {
            if (entry.Progress.GetSnapshot().StatusCount > 0)
            {
                continue;
            }

            RemoveTransferTracking(downloadKey);
        }
    }

    private void PruneInvalidUploads()
    {
        if (_uploadingPlayers.IsEmpty)
        {
            return;
        }

        foreach (var upload in _uploadingPlayers.Values)
        {
            if (!string.IsNullOrWhiteSpace(upload.OwnerKey))
            {
                if (_pairManager.GetActiveGameObjectHandler(upload.OwnerKey) is not null)
                {
                    continue;
                }

                _uploadingPlayers.TryRemove(upload.UploadKey, out _);
                continue;
            }

            if (IsValidHandler(upload.Handler))
            {
                continue;
            }

            _uploadingPlayers.TryRemove(upload.UploadKey, out _);
        }
    }

    private static bool IsValidHandler(GameObjectHandler? handler)
        => handler is not null && handler.Address != IntPtr.Zero && handler.GetGameObject() != null;
}
