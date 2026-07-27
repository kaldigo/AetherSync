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
    DownloadUiTransferMetrics Metrics,
    double TotalSpeedBytesPerSecond)
{
    public static readonly DownloadUiTransferSnapshot Empty = new([], default, 0);

    public bool HasEntries => Entries.Count > 0;
}

internal sealed record DownloadUiTransferEntry(
    string DownloadKey,
    string? OwnerKey,
    GameObjectHandler? Handler,
    string Name,
    DownloadUiTransferMetrics Metrics,
    double SpeedBytesPerSecond,
    int? ServerRetrySeconds = null)
{
    public bool HasValidSize => Metrics.TotalBytes > 0;
    public bool IsAllComplete => Metrics.IsAllComplete;
    public float Progress => Metrics.Progress;

    public string StatusText => Metrics.State switch
    {
        DownloadUiTransferState.Downloading => "Downloading",
        DownloadUiTransferState.Decompressing => Metrics.ProcessingTotalFiles > 1
            ? $"Decompressing {Metrics.ProcessedFiles}/{Metrics.ProcessingTotalFiles}"
            : "Decompressing",
        DownloadUiTransferState.WaitingForQueue => "Waiting for queue",
        DownloadUiTransferState.WaitingForServer => ServerRetrySeconds is { } s
            ? $"Server busy, retry in {s}s"
            : "Server busy, retrying soon",
        DownloadUiTransferState.WaitingForSlot => "Waiting for slot",
        DownloadUiTransferState.Failed => "Failed",
        DownloadUiTransferState.Cancelled => "Cancelled",
        DownloadUiTransferState.Completed => "Completed",
        _ => "Waiting",
    };

    public string NotificationStatus => Metrics.State switch
    {
        DownloadUiTransferState.Downloading => "downloading",
        DownloadUiTransferState.Decompressing => "decompressing",
        DownloadUiTransferState.WaitingForQueue => "queued",
        DownloadUiTransferState.WaitingForServer => "server busy",
        DownloadUiTransferState.WaitingForSlot => "waiting",
        DownloadUiTransferState.Failed => "failed",
        DownloadUiTransferState.Cancelled => "cancelled",
        DownloadUiTransferState.Completed => "completed",
        _ => "completed",
    };
}

internal struct DownloadUiTransferMetrics
{
    public int TotalFiles { get; private set; }
    public int TransferredFiles { get; private set; }
    public long TotalBytes { get; private set; }
    public long TransferredBytes { get; private set; }
    public long NetworkBytes { get; private set; }
    public int WaitingForSlot { get; private set; }
    public int WaitingForQueue { get; private set; }
    public int Downloading { get; private set; }
    public int Decompressing { get; private set; }
    public int Completed { get; private set; }
    public int WaitingForServer { get; private set; }
    public int ProcessedFiles { get; private set; }
    public int ProcessingTotalFiles { get; private set; }
    public bool HasFailures { get; private set; }
    public bool WasCancelled { get; private set; }

    public readonly bool IsAllComplete
        => Completed > 0 && !HasFailures && !WasCancelled && !HasActiveWork;

    public readonly bool UsesProcessingProgress
        => Downloading == 0 && Decompressing > 0 && ProcessingTotalFiles > 1;

    public readonly float Progress => UsesProcessingProgress
        ? Math.Clamp(ProcessedFiles / (float)ProcessingTotalFiles, 0f, 1f)
        : IsAllComplete
            ? 1f
            : TotalBytes > 0
                ? Math.Clamp((float)(TransferredBytes / (double)TotalBytes), 0f, 1f)
                : 0f;

    public readonly DownloadUiTransferState State
    {
        get
        {
            if (Downloading > 0) return DownloadUiTransferState.Downloading;
            if (Decompressing > 0) return DownloadUiTransferState.Decompressing;
            if (WaitingForServer > 0) return DownloadUiTransferState.WaitingForServer;
            if (WaitingForQueue > 0) return DownloadUiTransferState.WaitingForQueue;
            if (WaitingForSlot > 0) return DownloadUiTransferState.WaitingForSlot;
            if (HasFailures) return DownloadUiTransferState.Failed;
            if (WasCancelled) return DownloadUiTransferState.Cancelled;
            if (IsAllComplete) return DownloadUiTransferState.Completed;
            return DownloadUiTransferState.Waiting;
        }
    }

    public readonly string CounterText
        => $"[W:{WaitingForSlot}/B:{WaitingForServer}/Q:{WaitingForQueue}/P:{Downloading}/D:{Decompressing}/C:{Completed}]";

    public void Add(FileDownloadStatus status)
    {
        TotalFiles += status.TotalFiles;
        TransferredFiles += status.TransferredFiles;
        TotalBytes += status.TotalBytes;
        TransferredBytes += status.TransferredBytes;
        NetworkBytes += status.NetworkBytes;

        switch (status.DownloadStatus)
        {
            case DownloadStatus.Initializing:
            case DownloadStatus.WaitingForQueue:
                WaitingForQueue++;
                break;
            case DownloadStatus.WaitingForSlot:
                WaitingForSlot++;
                break;
            case DownloadStatus.WaitingForServer:
                WaitingForServer++;
                break;
            case DownloadStatus.Downloading:
                Downloading++;
                break;
            case DownloadStatus.Decompressing:
                Decompressing++;
                ProcessedFiles += status.ProcessedFiles;
                ProcessingTotalFiles += status.TotalFiles;
                break;
            case DownloadStatus.Completed:
                Completed++;
                break;
            case DownloadStatus.Failed:
                HasFailures = true;
                break;
            case DownloadStatus.Cancelled:
                WasCancelled = true;
                break;
        }
    }

    public void Add(in DownloadUiTransferMetrics metrics)
    {
        TotalFiles += metrics.TotalFiles;
        TransferredFiles += metrics.TransferredFiles;
        TotalBytes += metrics.TotalBytes;
        TransferredBytes += metrics.TransferredBytes;
        NetworkBytes += metrics.NetworkBytes;
        WaitingForSlot += metrics.WaitingForSlot;
        WaitingForQueue += metrics.WaitingForQueue;
        Downloading += metrics.Downloading;
        Decompressing += metrics.Decompressing;
        Completed += metrics.Completed;
        WaitingForServer += metrics.WaitingForServer;
        ProcessedFiles += metrics.ProcessedFiles;
        ProcessingTotalFiles += metrics.ProcessingTotalFiles;
        HasFailures |= metrics.HasFailures;
        WasCancelled |= metrics.WasCancelled;
    }

    private readonly bool HasActiveWork
        => Downloading > 0 || Decompressing > 0 || WaitingForQueue > 0 || WaitingForSlot > 0 || WaitingForServer > 0;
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
    Failed,
    Cancelled,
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

    public double Update(double now, long networkBytes)
    {
        if (_samples.Count > 0 && networkBytes < _latestSample.Bytes)
        {
            _samples.Clear();
        }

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