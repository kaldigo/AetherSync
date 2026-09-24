namespace LightlessSync.WebAPI.Files.Models;

public record struct DownloadProgressMetrics
{
    private int _failed;
    private int _cancelled;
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
    public readonly bool HasFailures => _failed > 0;
    public readonly bool WasCancelled => _cancelled > 0;
    public readonly bool IsAllComplete => Completed > 0 && !HasFailures && !WasCancelled && !HasActiveWork;
    public readonly float DownloadProgress => TotalBytes > 0
        ? Math.Clamp((float)(TransferredBytes / (double)TotalBytes), 0f, 1f) : 0f;
    public readonly float ProcessingProgress => ProcessingTotalFiles > 0
        ? Math.Clamp(ProcessedFiles / (float)ProcessingTotalFiles, 0f, 1f) : 0f;
    public readonly float Progress => IsAllComplete ? 1f : (DownloadProgress + ProcessingProgress) * 0.5f;

    public readonly DownloadProgressState State
    {
        get
        {
            if (Decompressing > 0) return DownloadProgressState.Decompressing;
            if (Downloading > 0) return DownloadProgressState.Downloading;
            if (WaitingForServer > 0) return DownloadProgressState.WaitingForServer;
            if (WaitingForQueue > 0) return DownloadProgressState.WaitingForQueue;
            if (WaitingForSlot > 0) return DownloadProgressState.WaitingForSlot;
            if (HasFailures) return DownloadProgressState.Failed;
            if (WasCancelled) return DownloadProgressState.Cancelled;
            if (IsAllComplete) return DownloadProgressState.Completed;
            return DownloadProgressState.Waiting;
        }
    }

    internal void AddTransferredBytes(long delta, bool completedNetwork)
    {
        TransferredBytes += delta;
        NetworkBytes += delta;
        if (completedNetwork)
            Downloading--;
    }

    internal void Add(in FileDownloadSnapshot status, int direction)
    {
        TotalFiles += direction * status.TotalFiles;
        TransferredFiles += direction * status.TransferredFiles;
        TotalBytes += direction * status.TotalBytes;
        TransferredBytes += direction * status.TransferredBytes;
        NetworkBytes += direction * status.NetworkBytes;
        ProcessingTotalFiles += direction * status.TotalFiles;
        ProcessedFiles += direction * (status.DownloadStatus == DownloadStatus.Completed
            ? status.TotalFiles : Math.Min(status.ProcessedFiles, status.TotalFiles));

        if (status.IsProcessing && status.DownloadStatus is not (DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Cancelled))
            Decompressing += direction;

        switch (status.DownloadStatus)
        {
            case DownloadStatus.Initializing:
            case DownloadStatus.WaitingForQueue:
                WaitingForQueue += direction;
                break;
            case DownloadStatus.WaitingForSlot:
                WaitingForSlot += direction;
                break;
            case DownloadStatus.WaitingForServer:
                WaitingForServer += direction;
                break;
            case DownloadStatus.Downloading:
                Downloading += direction;
                break;
            case DownloadStatus.Decompressing:
                if (status.TotalBytes <= 0 || status.TransferredBytes < status.TotalBytes)
                    Downloading += direction;
                break;
            case DownloadStatus.Completed:
                Completed += direction;
                break;
            case DownloadStatus.Failed:
                _failed += direction;
                break;
            case DownloadStatus.Cancelled:
                _cancelled += direction;
                break;
        }
    }

    public void Add(in DownloadProgressMetrics metrics)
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
        _failed += metrics._failed;
        _cancelled += metrics._cancelled;
    }

    private readonly bool HasActiveWork
        => Downloading > 0 || Decompressing > 0 || WaitingForQueue > 0 || WaitingForSlot > 0 || WaitingForServer > 0;
}

public enum DownloadProgressState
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
