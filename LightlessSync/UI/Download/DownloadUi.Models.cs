using Dalamud.Bindings.ImGui;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.WebAPI.Files.Models;
using System.Numerics;

namespace LightlessSync.UI;

internal sealed record DownloadUiFrameContext(
    double Now,
    ImDrawListPtr DrawList,
    Vector2 WindowPos,
    float LineHeight,
    bool DrawTransferWindow,
    bool DrawTransferBars,
    bool TransferBarsShowText,
    int TransferBarsHeight,
    int TransferBarsWidth,
    bool DrawUploading,
    bool UseNotifications,
    bool ShowPlayerLinesTransferWindow,
    bool ShowPlayerSpeedBarsTransferWindow);

internal sealed record DownloadUiTransferSnapshot(
    IReadOnlyList<DownloadUiTransferEntry> Entries,
    DownloadProgressMetrics Metrics,
    double TotalSpeedBytesPerSecond,
    IReadOnlyList<DownloadUiTransferEntry> EntriesBySize)
{
    public static readonly DownloadUiTransferSnapshot Empty = new([], default, 0, []);

    public bool HasEntries => Entries.Count > 0;
}

internal sealed record DownloadUiTransferEntry(
    string DownloadKey,
    string? OwnerKey,
    GameObjectHandler? Handler,
    string Name,
    DownloadProgressMetrics Metrics,
    double SpeedBytesPerSecond,
    int? ServerRetrySeconds = null)
{
    public bool HasValidSize => Metrics.TotalBytes > 0;
    public bool IsAllComplete => Metrics.IsAllComplete;
    public float Progress => Metrics.Progress;

    public string StatusText => Metrics.State switch
    {
        DownloadProgressState.Downloading => "Downloading",
        DownloadProgressState.Decompressing => "Preparing",
        DownloadProgressState.WaitingForQueue => "Waiting for queue",
        DownloadProgressState.WaitingForServer => ServerRetrySeconds is { } s
            ? $"Server busy, retry in {s}s"
            : "Server busy, retrying soon",
        DownloadProgressState.WaitingForSlot => "Waiting for slot",
        DownloadProgressState.Failed => "Failed",
        DownloadProgressState.Cancelled => "Cancelled",
        DownloadProgressState.Completed => "Completed",
        _ => "Waiting",
    };

    public string DetailText => Metrics.State is DownloadProgressState.Downloading or DownloadProgressState.Decompressing
        ? $"{Metrics.ProcessedFiles}/{Metrics.ProcessingTotalFiles} ready"
        : StatusText;

    public string NotificationStatus => Metrics.State switch
    {
        DownloadProgressState.Downloading => DetailText,
        DownloadProgressState.Decompressing => DetailText,
        DownloadProgressState.WaitingForQueue => "queued",
        DownloadProgressState.WaitingForServer => "server busy",
        DownloadProgressState.WaitingForSlot => "waiting",
        DownloadProgressState.Failed => "failed",
        DownloadProgressState.Cancelled => "cancelled",
        DownloadProgressState.Completed => "completed",
        _ => "completed",
    };
}

internal sealed record DownloadUiTrackedEntry(
    GameObjectHandler? Handler,
    string? OwnerKey,
    string Name,
    IReadOnlyDictionary<string, FileDownloadStatus> Statuses,
    DownloadProgressTotals Progress);

internal sealed record UploadUiTrackedEntry(
    string UploadKey,
    string? OwnerKey,
    GameObjectHandler? Handler);

internal sealed class DownloadSpeedTracker
{
    private readonly Queue<(double Time, long Bytes)> _samples = new();
    private readonly double _windowSeconds;
    private (double Time, long Bytes) _latestSample;

    public double SpeedBytesPerSecond { get; private set; }

    public DownloadSpeedTracker(double windowSeconds = 3.0)
    {
        _windowSeconds = windowSeconds;
    }

    public double Update(double now, long networkBytes)
    {
        if (_samples.Count > 0 && (networkBytes < _latestSample.Bytes || now < _latestSample.Time))
        {
            _samples.Clear();
        }

        if (_samples.Count > 0 && now - _latestSample.Time < 0.05)
            return SpeedBytesPerSecond;

        var sample = (now, networkBytes);
        _samples.Enqueue(sample);
        _latestSample = sample;

        while (_samples.Count > 0 && now - _samples.Peek().Time > _windowSeconds)
        {
            _samples.Dequeue();
        }

        if (_samples.Count < 2)
        {
            SpeedBytesPerSecond = 0;
            return SpeedBytesPerSecond;
        }

        var oldest = _samples.Peek();
        var newest = _latestSample;
        var dt = newest.Time - oldest.Time;
        if (dt <= 0.0001)
        {
            SpeedBytesPerSecond = 0;
            return SpeedBytesPerSecond;
        }

        var dBytes = newest.Bytes - oldest.Bytes;
        if (dBytes <= 0)
        {
            SpeedBytesPerSecond = 0;
            return SpeedBytesPerSecond;
        }

        const long minBytesForSpeed = 32 * 1024;
        if (dBytes < minBytesForSpeed)
        {
            return SpeedBytesPerSecond;
        }

        var avg = dBytes / dt;
        const double alpha = 0.3;
        SpeedBytesPerSecond = SpeedBytesPerSecond <= 0
            ? avg
            : SpeedBytesPerSecond * (1 - alpha) + avg * alpha;

        return SpeedBytesPerSecond;
    }
}