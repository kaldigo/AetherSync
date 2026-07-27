namespace LightlessSync.WebAPI.Files.Models;

public enum DownloadStatus
{
    Initializing,
    WaitingForSlot,
    WaitingForQueue,
    WaitingForServer, // server returned 429, we're waiting to retry
    Downloading,
    Decompressing,
    Completed,
    Failed,
    Cancelled
}