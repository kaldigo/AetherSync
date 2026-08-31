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
        FileDownloadManager downloads) : IPulsarFileTransfer
    {
        private const int BufferSize = 128 * 1024;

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

            if (ResolveDownload(normalized) is { } immediate)
            {
                return immediate;
            }

            var result = await downloads.DownloadFiles(null, [
                    new FileReplacementData { Hash = normalized, GamePaths = ["pulsar-file.bin"] }
                ], token, true, true, ownerUid, priority)
                .ConfigureAwait(false);
            if (result.FailureKind == DownloadExecutionFailureKind.StorageUnavailable)
            {
                return FileTransferStatus.Failed;
            }

            return ResolveDownload(normalized) ?? FileTransferStatus.Missing;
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

            if (!File.Exists(source.Path))
            {
                return FileTransferStatus.Missing;
            }

            var destination = cache.GetCacheFilePath(blake3, "bin");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var temporary = destination + $".ingest-{Guid.NewGuid():N}.bin";
            try
            {
                await using (var input = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                 BufferSize, true))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                                 BufferSize, true))
                {
                    await input.CopyToAsync(output, BufferSize, token).ConfigureAwait(false);
                }

                if (ResolveManagedPath(blake3) is { } existingPath)
                {
                    destination = existingPath;
                }
                else
                {
                    File.Move(temporary, destination, true);
                }
            }
            finally
            {
                TryDelete(temporary);
            }

            if (cache.CreateCacheEntryWithKnownHash(destination, blake3, blake3) is null)
            {
                throw new InvalidOperationException("The managed cache copy could not be registered.");
            }

            return FileTransferStatus.Ready;
        }

        private FileTransferStatus? ResolveDownload(string hash)
        {
            return ResolveManagedPath(hash) is not null ? FileTransferStatus.Ready :
                downloads.IsForbiddenHash(hash) ? FileTransferStatus.Forbidden : null;
        }

        private static string? Normalize(string hash)
        {
            return hash.Length == 64 && hash.All(char.IsAsciiHexDigit) ? hash.ToUpperInvariant() : null;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup of a private incomplete copy.
            }
        }
    }
}