namespace LightlessSync.WebAPI.Files.Models;

public class FileDownloadStatus
{
    private int _downloadStatus;
    private long _totalBytes;
    private int _totalFiles;
    private long _transferredBytes;
    private int _transferredFiles;
    private long _retryAtUtcTicks;

    public DownloadStatus DownloadStatus
    {
        get => (DownloadStatus)Volatile.Read(ref _downloadStatus);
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

    public int TransferredFiles
    {
        get => Volatile.Read(ref _transferredFiles);
        set => Volatile.Write(ref _transferredFiles, value);
    }

    public void AddTransferredBytes(long delta) => Interlocked.Add(ref _transferredBytes, delta);

    public void SetTransferredFiles(int files) => Volatile.Write(ref _transferredFiles, files);
}
