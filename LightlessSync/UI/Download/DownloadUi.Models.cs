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
    int TotalFiles,
    int TransferredFiles,
    long TotalBytes,
    long TransferredBytes,
    double TotalSpeedBytesPerSecond,
    int TotalDlSlot,
    int TotalDlQueue,
    int TotalDlProg,
    int TotalDlDecomp,
    int TotalDlComplete,
    int TotalDlServer)
{
    public static readonly DownloadUiTransferSnapshot Empty = new([], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public bool HasEntries => Entries.Count > 0;
    public float Progress => TotalBytes > 0 ? Math.Clamp((float)(TransferredBytes / (double)TotalBytes), 0f, 1f) : 0f;
}

internal sealed record DownloadUiTransferEntry(
    string DownloadKey,
    string? OwnerKey,
    GameObjectHandler? Handler,
    string Name,
    int TotalFiles,
    int TransferredFiles,
    long TotalBytes,
    long TransferredBytes,
    double SpeedBytesPerSecond,
    int DlSlot,
    int DlQueue,
    int DlProg,
    int DlDecomp,
    int DlComplete,
    int DlServer = 0,
    int? ServerRetrySeconds = null)
{
    public bool HasValidSize => TotalBytes > 0;
    public bool IsAllComplete => DlComplete > 0 && DlProg == 0 && DlDecomp == 0 && DlQueue == 0 && DlSlot == 0 && DlServer == 0;
    public float Progress => IsAllComplete ? 1f : TotalBytes > 0 ? Math.Clamp((float)(TransferredBytes / (double)TotalBytes), 0f, 1f) : 0f;

    private DownloadUiTransferState State
    {
        get
        {
            if (DlProg > 0) return DownloadUiTransferState.Downloading;
            if (DlDecomp > 0) return DownloadUiTransferState.Decompressing;
            if (DlQueue > 0) return DownloadUiTransferState.WaitingForQueue;
            if (DlServer > 0) return DownloadUiTransferState.WaitingForServer;
            if (DlSlot > 0) return DownloadUiTransferState.WaitingForSlot;
            if (IsAllComplete) return DownloadUiTransferState.Completed;
            return DownloadUiTransferState.Waiting;
        }
    }

    public string StatusText => State switch
    {
        DownloadUiTransferState.Downloading => "Downloading",
        DownloadUiTransferState.Decompressing => "Decompressing",
        DownloadUiTransferState.WaitingForQueue => "Waiting for queue",
        DownloadUiTransferState.WaitingForServer => ServerRetrySeconds is { } s
            ? $"Server busy, retry in {s}s"
            : "Server busy, retrying soon",
        DownloadUiTransferState.WaitingForSlot => "Waiting for slot",
        DownloadUiTransferState.Completed => "Completed",
        _ => "Waiting",
    };

    public string NotificationStatus => State switch
    {
        DownloadUiTransferState.Downloading => "downloading",
        DownloadUiTransferState.Decompressing => "decompressing",
        DownloadUiTransferState.WaitingForQueue => "queued",
        DownloadUiTransferState.WaitingForServer => "server busy",
        DownloadUiTransferState.WaitingForSlot => "waiting",
        DownloadUiTransferState.Completed => "completed",
        _ => "completed",
    };
}

internal sealed record DownloadUiTrackedEntry(
    GameObjectHandler? Handler,
    string? OwnerKey,
    string Name,
    IReadOnlyDictionary<string, FileDownloadStatus> Statuses);

internal sealed record UploadUiTrackedEntry(
    string UploadKey,
    string? OwnerKey,
    GameObjectHandler? Handler);

internal enum DownloadUiTransferState
{
    Waiting,
    WaitingForSlot,
    WaitingForQueue,
    WaitingForServer,
    Downloading,
    Decompressing,
    Completed,
}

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

    public double Update(double now, long totalBytes)
    {
        if (_samples.Count > 0 && totalBytes < _latestSample.Bytes)
        {
            _samples.Clear();
        }

        var sample = (now, totalBytes);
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
