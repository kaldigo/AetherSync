using LightlessSync.API.Data;
using LightlessSync.API.Dto.User;
using LightlessSync.FileCache;
using LightlessSync.WebAPI.Files.Models;
using Pulsar.Api;

namespace LightlessSync.WebAPI.Files
{
    internal interface IPulsarFileTransfer
    {
        Task<FileTransferStatus> IngestAsync(PulsarSyncFile source, CancellationToken token);

        Task<FileTransferStatus> EnsureUploadedAsync(string hash, IReadOnlyList<UserData> recipients,
            CancellationToken token);

        Task<FileTransferStatus> DownloadAsync(string hash, string? ownerUid, DownloadPriority priority,
            CancellationToken token);

        string? ResolveManagedPath(string hash);
    }

    internal sealed class PulsarFileTransferService(
        FileCacheManager cache,
        FileUploadManager uploads,
        FileCacheIngestionService ingestion,
        FileResourceMaterializer materializer) : IPulsarFileTransfer
    {
        public async Task<FileTransferStatus> EnsureUploadedAsync(string hash, IReadOnlyList<UserData> recipients,
            CancellationToken token)
        {
            var normalized = Normalize(hash);
            if (normalized is null)
            {
                return FileTransferStatus.Invalid;
            }

            var results = await uploads.EnsureHashesUploadedAsync([normalized], recipients, token).ConfigureAwait(false);
            return results.TryGetValue(normalized, out var result) ? result : FileTransferStatus.Failed;
        }

        public async Task<FileTransferStatus> DownloadAsync(string hash, string? ownerUid, DownloadPriority priority,
            CancellationToken token)
        {
            var normalized = Normalize(hash);
            if (normalized is null)
            {
                return FileTransferStatus.Invalid;
            }

            if (ResolveManagedPath(normalized) is not null)
            {
                return FileTransferStatus.Ready;
            }

            await using var result = await materializer
                .MaterializeAsync([normalized], ownerUid, priority, token)
                .ConfigureAwait(false);
            if (result.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
            {
                return FileTransferStatus.Failed;
            }

            if (!result.StatusByHash.TryGetValue(normalized, out var status))
            {
                return FileTransferStatus.Missing;
            }

            return status switch
            {
                FileResourceMaterializationStatus.Ready => FileTransferStatus.Ready,
                FileResourceMaterializationStatus.Forbidden => FileTransferStatus.Forbidden,
                _ => FileTransferStatus.Missing,
            };
        }

        public string? ResolveManagedPath(string hash)
        {
            return Normalize(hash) is { } normalized ? cache.ResolveUsableManagedCachePathByHash(normalized) : null;
        }

        public async Task<FileTransferStatus> IngestAsync(PulsarSyncFile source, CancellationToken token)
        {
            var blake3 = Normalize(source.Blake3Hash);
            if (blake3 is null)
            {
                return FileTransferStatus.Invalid;
            }

            if (ResolveManagedPath(blake3) is not null)
            {
                return FileTransferStatus.Ready;
            }

            try
            {
                _ = await ingestion
                    .IngestVerifiedAsync(source.Path, blake3, "bin", token)
                    .ConfigureAwait(false);
                return FileTransferStatus.Ready;
            }
            catch (FileCacheIngestionException ex)
            {
                return ex.Reason switch
                {
                    FileCacheIngestionFailureReason.SourceMissing => FileTransferStatus.Missing,
                    FileCacheIngestionFailureReason.HashMismatch => FileTransferStatus.Invalid,
                    _ => FileTransferStatus.Failed,
                };
            }
            catch (ArgumentException)
            {
                return FileTransferStatus.Invalid;
            }
        }

        private static string? Normalize(string hash)
        {
            return hash.Length == 64 && hash.All(char.IsAsciiHexDigit) ? hash.ToUpperInvariant() : null;
        }
    }
}
