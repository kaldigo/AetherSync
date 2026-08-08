using ASCF.Lz4;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.FileFormats.Shared;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Utils;

namespace LightlessSync.FileCache;

/// <summary> computes and validates hashes for cached file content </summary>
public sealed class FileCacheHashService
{
    internal static int MaximumRawFileHashConcurrency { get; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    private static readonly SemaphoreSlim _rawFileHashSlots = new(MaximumRawFileHashConcurrency);

    public readonly record struct HashValidationResult(bool IsValid, string ComputedHash, Exception? Error);
    internal readonly record struct RawFileHashSnapshot(
        string Hash,
        long LastModifiedTicks,
        long Length,
        FileGenerationIdentity? Generation = null);
    internal readonly record struct RawFileHashesSnapshot(
        Crypto.FileHashes Hashes,
        long LastModifiedTicks,
        long Length,
        FileGenerationIdentity? Generation = null);

    internal static bool TryComputeStableRawFileHash(
        string filePath,
        Crypto.HashAlgo algorithm,
        out RawFileHashSnapshot snapshot)
    {
        if (TryComputeStableFile(filePath, stream => Crypto.ComputeStreamHash(stream, algorithm), out var hash, out var file))
        {
            snapshot = new(hash, file.LastModifiedTicks, file.Length, GetValidGeneration(file));
            return true;
        }

        snapshot = default;
        return false;
    }

    internal static bool TryValidateStableRawFileHash(
        string filePath,
        string expectedHash,
        out RawFileHashSnapshot snapshot,
        out bool matches)
    {
        if (!TryComputeStableRawFileHash(filePath, Crypto.DetectAlgo(expectedHash), out snapshot))
        {
            matches = false;
            return false;
        }

        matches = string.Equals(snapshot.Hash, expectedHash, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    internal static bool TryComputeStableRawFileHash(
        string filePath,
        Func<string, string> computeHash,
        out RawFileHashSnapshot snapshot)
    {
        if (TryComputeStablePathFile(filePath, computeHash, out var hash, out var stamp))
        {
            snapshot = new(hash, stamp.LastModifiedTicks, stamp.Length);
            return true;
        }

        snapshot = default;
        return false;
    }

    internal static bool TryComputeStableRawFileHashes(string filePath, out RawFileHashesSnapshot snapshot)
    {
        if (TryComputeStableFile(filePath, Crypto.ComputeStreamHashes, out var hashes, out var file))
        {
            snapshot = new(hashes, file.LastModifiedTicks, file.Length, GetValidGeneration(file));
            return true;
        }

        snapshot = default;
        return false;
    }

    internal static bool TryReadFileGeneration(string filePath, out FileGenerationSnapshot snapshot)
        => FileGenerationIdentityReader.TryRead(filePath, out snapshot);

    private static bool TryComputeStableFile<T>(
        string filePath,
        Func<Stream, T> compute,
        out T result,
        out FileGenerationSnapshot snapshot)
    {
        _rawFileHashSlots.Wait();
        try
        {
            using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheContentHashing);
            const int attempts = 2;

            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var beforeStamp = ReadFileStamp(filePath);
                using var stream = OpenFileForHashing(filePath);
                var hasGeneration = FileGenerationIdentityReader.TryRead(stream.SafeFileHandle, out var beforeGeneration);
                result = compute(stream);

                if (hasGeneration)
                {
                    if (FileGenerationIdentityReader.TryRead(stream.SafeFileHandle, out var afterGeneration)
                        && beforeGeneration == afterGeneration
                        && FileGenerationIdentityReader.TryRead(filePath, out var currentGeneration)
                        && afterGeneration == currentGeneration)
                    {
                        snapshot = currentGeneration;
                        return true;
                    }

                    continue;
                }

                var afterStamp = ReadFileStamp(filePath);
                if (beforeStamp == afterStamp)
                {
                    snapshot = new(default, afterStamp.LastModifiedTicks, afterStamp.Length);
                    return true;
                }
            }

            result = default!;
            snapshot = default;
            return false;
        }
        finally
        {
            _rawFileHashSlots.Release();
        }
    }

    private static bool TryComputeStablePathFile<T>(
        string filePath,
        Func<string, T> compute,
        out T result,
        out (long LastModifiedTicks, long Length) stamp)
    {
        _rawFileHashSlots.Wait();
        try
        {
            using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheContentHashing);
            const int attempts = 2;

            for (var attempt = 0; attempt < attempts; attempt++)
            {
                var before = ReadFileStamp(filePath);
                result = compute(filePath);
                var after = ReadFileStamp(filePath);
                if (before == after)
                {
                    stamp = after;
                    return true;
                }
            }

            result = default!;
            stamp = default;
            return false;
        }
        finally
        {
            _rawFileHashSlots.Release();
        }
    }

    /// <summary> validate wrapped lz4 upload bytes against the expected content hash </summary>
    public bool TryValidateWrappedLz4Bytes(string expectedHash, byte[] compressed, out string computedHash, out Exception? error)
    {
        computedHash = string.Empty;
        error = null;

        try
        {
            var algo = Crypto.DetectAlgo(expectedHash);
            computedHash = ComputeWrappedLz4BufferHash(compressed, algo);
            return string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    /// <summary> validate a wrapped lz4 upload file against the expected content hash </summary>
    public async Task<HashValidationResult> TryValidateWrappedLz4FileAsync(string expectedHash, string compressedFilePath, CancellationToken token)
    {
        try
        {
            var algo = Crypto.DetectAlgo(expectedHash);
            var computedHash = await ComputeWrappedLz4FileHashAsync(compressedFilePath, algo, token).ConfigureAwait(false);
            return new HashValidationResult(
                string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase),
                computedHash,
                null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HashValidationResult(false, string.Empty, ex);
        }
    }

    /// <summary> compute the raw content hash from a wrapped lz4 file </summary>
    public static async Task<string> ComputeWrappedLz4FileHashAsync(string compressedFilePath, Crypto.HashAlgo algo, CancellationToken token)
    {
        var info = new FileInfo(compressedFilePath);
        var header = await WrappedLz4FileFormat
            .TryReadHeaderAsync(compressedFilePath, info.Length, ClientAscfOptions.Lz4.BufferSize, ClientAscfOptions.Lz4, token)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("Wrapped LZ4 header is invalid.");
        var algorithm = ClientAscfOptions.GetRawHashAlgorithm(algo);
        var result = await WrappedLz4FileFormat
            .ComputeRawHashesAsync(
                compressedFilePath,
                header,
                algorithm,
                ClientAscfOptions.Lz4.BufferSize,
                ClientAscfOptions.Lz4.CopyBufferSize,
                token)
            .ConfigureAwait(false);

        return result.Hashes.RequireHash(algorithm);
    }

    /// <summary> compute the raw content hash from wrapped lz4 bytes </summary>
    public static string ComputeWrappedLz4BufferHash(ReadOnlySpan<byte> compressed, Crypto.HashAlgo algo)
    {
        var algorithm = ClientAscfOptions.GetRawHashAlgorithm(algo);
        var result = WrappedLz4FileFormat.ComputeRawHashes(compressed, algorithm, ClientAscfOptions.Lz4);
        return result.Hashes.RequireHash(algorithm);
    }

    /// <summary> compute the hash for raw file content bytes </summary>
    public static string ComputeRawBufferHash(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
        => FileContentHash.ComputeBufferHash(data, algo);

    private static (long LastModifiedTicks, long Length) ReadFileStamp(string filePath)
    {
        var fileInfo = new FileInfo(filePath);
        fileInfo.Refresh();
        if (!fileInfo.Exists)
        {
            throw new FileNotFoundException("File was removed while computing its hash.", filePath);
        }

        return (fileInfo.LastWriteTimeUtc.Ticks, fileInfo.Length);
    }

    private static FileStream OpenFileForHashing(string filePath)
        => new(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);

    private static FileGenerationIdentity? GetValidGeneration(FileGenerationSnapshot snapshot)
        => snapshot.Identity is { IsValid: true } ? snapshot.Identity : null;
}