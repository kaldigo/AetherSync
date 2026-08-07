namespace LightlessSync.WebAPI.Files.Models;

using TransferStatus = LightlessSync.WebAPI.Files.Models.DownloadStatus;

public sealed class FileDownloadStatus
{
    private int _downloadStatus;
    private long _totalBytes;
    private int _totalFiles;
    private long _transferredBytes;
    private long _networkBytes;
    private int _transferredFiles;
    private int _processedFiles;
    private int _processingStarted;
    private long _retryAtUtcTicks;

    public TransferStatus DownloadStatus
    {
        get => (TransferStatus)Volatile.Read(ref _downloadStatus);
        set => Volatile.Write(ref _downloadStatus, (int)value);
    }

    /// <summary>
    /// When status == WaitingForServer, tracks the next download attempt time.
    /// Read by UI thread, take care.
    /// </summary>
    public DateTime? RetryAtUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _retryAtUtcTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
        set => Interlocked.Exchange(ref _retryAtUtcTicks, value?.Ticks ?? 0);
    }

    public long TotalBytes
    {
        get => Interlocked.Read(ref _totalBytes);
        set => Interlocked.Exchange(ref _totalBytes, value);
    }

    public int TotalFiles
    {
        get => Volatile.Read(ref _totalFiles);
        set => Volatile.Write(ref _totalFiles, value);
    }

    public long TransferredBytes
    {
        get => Interlocked.Read(ref _transferredBytes);
        set => Interlocked.Exchange(ref _transferredBytes, value);
    }

    public long NetworkBytes => Interlocked.Read(ref _networkBytes);

    public int TransferredFiles
    {
        get => Volatile.Read(ref _transferredFiles);
        set => Volatile.Write(ref _transferredFiles, value);
    }

    public int ProcessedFiles => Volatile.Read(ref _processedFiles);

    public bool IsProcessing => Volatile.Read(ref _processingStarted) != 0;

    public void BeginTransfer(long transferredBytes, long? totalBytes = null)
    {
        if (totalBytes is > 0)
            TotalBytes = totalBytes.Value;

        Volatile.Write(ref _processedFiles, 0);
        Volatile.Write(ref _processingStarted, 0);
        TransferredBytes = Math.Max(0, transferredBytes);
    }

    public void AddTransferredBytes(long delta)
    {
        if (delta <= 0)
            return;

        Interlocked.Add(ref _transferredBytes, delta);
        Interlocked.Add(ref _networkBytes, delta);
    }

    public void CompleteTransfer(long totalBytes)
    {
        var completedBytes = Math.Max(0, totalBytes);
        TotalBytes = completedBytes;
        TransferredBytes = completedBytes;
    }

    public void BeginProcessing()
    {
        Volatile.Write(ref _processedFiles, 0);
        Volatile.Write(ref _processingStarted, 1);
        DownloadStatus = TransferStatus.Decompressing;
    }

    public void MarkFileProcessed() => Interlocked.Increment(ref _processedFiles);
}