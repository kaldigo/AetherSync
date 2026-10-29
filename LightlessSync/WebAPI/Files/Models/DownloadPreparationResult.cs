using LightlessSync.Services.TextureCompression;

namespace LightlessSync.WebAPI.Files.Models;

internal enum DownloadPreparationDisposition
{
    ExecuteTransfers,
    ResolvePending,
    WaitForStateChange,
}

internal enum DownloadPreparationWaitReason
{
    None,
    DownloadInProgress,
    MetadataUnavailable,
}

internal readonly record struct DownloadPreparationResult(
    DownloadPreparationDisposition Disposition,
    DownloadPreparationWaitReason WaitReason,
    IReadOnlyList<DownloadFileTransfer> Transfers,
    IReadOnlyList<DownloadFileTransfer> DiscoveredTransfers,
    long ObservedStateVersion,
    FileTransferConnection? Connection)
{
    public IReadOnlyDictionary<string, Xubc7TextureOutputPolicy>? Xubc7OutputPolicies { get; init; }
    public IReadOnlySet<string>? OriginalTextureHashes { get; init; }
}
