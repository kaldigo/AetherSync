using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed class DownloadUiState : DisposableMediatorSubscriberBase
{
    private readonly ConcurrentDictionary<GameObjectHandler, IReadOnlyDictionary<string, FileDownloadStatus>> _currentDownloads = new();
    private readonly ConcurrentDictionary<GameObjectHandler, (int TotalFiles, long TotalBytes)> _downloadInitialTotals = new();
    private readonly ConcurrentDictionary<GameObjectHandler, DownloadSpeedTracker> _downloadSpeeds = new();
    private readonly ConcurrentDictionary<GameObjectHandler, Vector2> _smoothed = new();
    private readonly DownloadUiNotificationController _notificationController;
    private readonly ConcurrentDictionary<GameObjectHandler, bool> _uploadingPlayers = new();

    public DownloadUiState(
        ILogger<DownloadUiState> logger,
        LightlessMediator mediator,
        DownloadUiNotificationController notificationController)
        : base(logger, mediator)
    {
        _notificationController = notificationController;

        Mediator.Subscribe<DownloadStartedMessage>(this, OnDownloadStarted);
        Mediator.Subscribe<DownloadFinishedMessage>(this, OnDownloadFinished);
        Mediator.Subscribe<DownloadClearedMessage>(this, OnDownloadCleared);
        Mediator.Subscribe<PlayerUploadingMessage>(this, OnPlayerUploading);
    }

    public bool HasDownloads => !_currentDownloads.IsEmpty;
    public bool HasTrackedUploads => !_uploadingPlayers.IsEmpty;

    public IEnumerable<KeyValuePair<GameObjectHandler, IReadOnlyDictionary<string, FileDownloadStatus>>> EnumerateDownloads()
        => _currentDownloads;

    public IEnumerable<GameObjectHandler> EnumerateUploadingPlayers()
        => _uploadingPlayers.Keys;

    public void PruneInvalidTrackedActors()
    {
        PruneInvalidDownloads();
        PruneInvalidUploads();
    }

    public bool TryGetInitialTotals(GameObjectHandler handler, out (int TotalFiles, long TotalBytes) totals)
        => _downloadInitialTotals.TryGetValue(handler, out totals);

    public double UpdateSpeed(GameObjectHandler handler, double now, long transferredBytes, long totalBytes)
    {
        if (totalBytes <= 0)
        {
            return 0;
        }

        if (!_downloadSpeeds.TryGetValue(handler, out var tracker))
        {
            tracker = new DownloadSpeedTracker(windowSeconds: 3.0);
            _downloadSpeeds[handler] = tracker;
        }

        return tracker.Update(now, transferredBytes);
    }

    public void CleanupStaleSpeedTrackers(HashSet<GameObjectHandler> activeHandlers)
    {
        if (_downloadSpeeds.IsEmpty)
        {
            return;
        }

        foreach (var handler in _downloadSpeeds.Keys)
        {
            if (activeHandlers.Contains(handler))
            {
                continue;
            }

            _downloadSpeeds.TryRemove(handler, out _);
        }
    }

    public void RemoveTransferTracking(GameObjectHandler handler)
    {
        _currentDownloads.TryRemove(handler, out _);
        _downloadInitialTotals.TryRemove(handler, out _);
        _downloadSpeeds.TryRemove(handler, out _);
        _smoothed.TryRemove(handler, out _);
    }

    public void RemoveUploadingPlayer(GameObjectHandler handler)
        => _uploadingPlayers.TryRemove(handler, out _);

    public bool TryGetSmoothedPosition(GameObjectHandler handler, out Vector2 position)
        => _smoothed.TryGetValue(handler, out position);

    public void SetSmoothedPosition(GameObjectHandler handler, Vector2 position)
        => _smoothed[handler] = position;

    public void ClearSmoothedPosition(GameObjectHandler handler)
        => _smoothed.TryRemove(handler, out _);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _currentDownloads.Clear();
            _downloadInitialTotals.Clear();
            _downloadSpeeds.Clear();
            _smoothed.Clear();
            _uploadingPlayers.Clear();
        }

        base.Dispose(disposing);
    }

    private void OnDownloadStarted(DownloadStartedMessage msg)
    {
        _currentDownloads[msg.DownloadId] = msg.DownloadStatus;

        var totalFiles = 0;
        long totalBytes = 0;
        foreach (var entry in msg.DownloadStatus)
        {
            var fileStatus = entry.Value;
            if (fileStatus == null)
            {
                continue;
            }

            totalFiles += fileStatus.TotalFiles;
            totalBytes += fileStatus.TotalBytes;
        }

        _downloadInitialTotals[msg.DownloadId] = (totalFiles, totalBytes);
        _notificationController.MarkPending();
    }

    private void OnDownloadFinished(DownloadFinishedMessage msg)
    {
        RemoveTransferTracking(msg.DownloadId);

        if (_currentDownloads.IsEmpty)
        {
            _notificationController.DismissIfNeeded();
        }
    }

    private void OnDownloadCleared(DownloadClearedMessage _)
    {
        _currentDownloads.Clear();
        _downloadInitialTotals.Clear();
        _downloadSpeeds.Clear();
        _smoothed.Clear();
        _notificationController.DismissIfNeeded();
    }

    private void OnPlayerUploading(PlayerUploadingMessage msg)
    {
        if (msg.IsUploading)
        {
            _uploadingPlayers[msg.Handler] = true;
        }
        else
        {
            _uploadingPlayers.TryRemove(msg.Handler, out _);
        }
    }

    private void PruneInvalidDownloads()
    {
        if (_currentDownloads.IsEmpty)
        {
            return;
        }

        foreach (var handler in _currentDownloads.Keys)
        {
            if (IsValidHandler(handler))
            {
                continue;
            }

            RemoveTransferTracking(handler);
        }
    }

    private void PruneInvalidUploads()
    {
        if (_uploadingPlayers.IsEmpty)
        {
            return;
        }

        foreach (var handler in _uploadingPlayers.Keys)
        {
            if (IsValidHandler(handler))
            {
                continue;
            }

            _uploadingPlayers.TryRemove(handler, out _);
        }
    }

    private static bool IsValidHandler(GameObjectHandler handler)
        => handler.Address != IntPtr.Zero && handler.GetGameObject() != null;
}
