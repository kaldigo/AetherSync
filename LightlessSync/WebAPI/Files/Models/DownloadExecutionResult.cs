namespace LightlessSync.WebAPI.Files.Models;

public enum DownloadExecutionFailureKind
{
    None,
    Transfer,
    StorageUnavailable
}

public readonly record struct DownloadExecutionResult(DownloadExecutionFailureKind FailureKind)
{
    public static DownloadExecutionResult Completed { get; } = new(DownloadExecutionFailureKind.None);
    public static DownloadExecutionResult TransferFailed { get; } = new(DownloadExecutionFailureKind.Transfer);
    public static DownloadExecutionResult StorageUnavailable { get; } = new(DownloadExecutionFailureKind.StorageUnavailable);

    public bool NoFailureRecorded => FailureKind == DownloadExecutionFailureKind.None;
}
