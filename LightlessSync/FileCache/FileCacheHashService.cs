using LightlessSync.FileFormats.Lz4;
using LightlessSync.FileFormats.Shared;
using LightlessSync.Utils;
using System.Buffers;

namespace LightlessSync.FileCache;

/// <summary> computes and validates hashes for cached file content </summary>
public sealed class FileCacheHashService
{
    public readonly record struct HashValidationResult(bool IsValid, string ComputedHash, Exception? Error);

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
        await using var stream = new FileStream(
            compressedFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileFormatStream.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var headerBuffer = new byte[WrappedLz4FileFormat.HeaderSize];
        await FileFormatStream.ReadExactlyAsync(stream, headerBuffer.AsMemory(0, headerBuffer.Length), token).ConfigureAwait(false);
        var header = WrappedLz4FileFormat.ReadHeader(stream.Length, headerBuffer);

        if (header.OutputLength == 0)
        {
            return FileContentHash.ComputeBufferHash(ReadOnlySpan<byte>.Empty, algo);
        }

        if (header.InputLength == 0)
        {
            throw new InvalidDataException("LZ4 header contained a zero compressed length for non-empty data.");
        }

        if (Lz4BlockCodec.IsStoredRaw(header.OutputLength, header.InputLength))
        {
            return await ComputeHashFromStreamAsync(stream, header.OutputLength, algo, token).ConfigureAwait(false);
        }

        var compressedBuffer = ArrayPool<byte>.Shared.Rent(header.InputLength);
        var decodedBuffer = ArrayPool<byte>.Shared.Rent(header.OutputLength);
        try
        {
            await FileFormatStream.ReadExactlyAsync(stream, compressedBuffer.AsMemory(0, header.InputLength), token).ConfigureAwait(false);
            Lz4BlockCodec.Decode(compressedBuffer.AsSpan(0, header.InputLength), decodedBuffer.AsSpan(0, header.OutputLength), header.OutputLength);
            return FileContentHash.ComputeBufferHash(decodedBuffer.AsSpan(0, header.OutputLength), algo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decodedBuffer);
            ArrayPool<byte>.Shared.Return(compressedBuffer);
        }
    }

    /// <summary> compute the raw content hash from wrapped lz4 bytes </summary>
    public static string ComputeWrappedLz4BufferHash(ReadOnlySpan<byte> compressed, Crypto.HashAlgo algo)
    {
        var header = WrappedLz4FileFormat.ReadHeader(compressed.Length, compressed);

        if (header.OutputLength == 0)
        {
            return FileContentHash.ComputeBufferHash(ReadOnlySpan<byte>.Empty, algo);
        }

        if (header.InputLength == 0)
            throw new InvalidDataException("LZ4 header contained a zero compressed length for non-empty data.");

        var input = compressed.Slice(WrappedLz4FileFormat.HeaderSize, header.InputLength);

        if (Lz4BlockCodec.IsStoredRaw(header.OutputLength, header.InputLength))
            return FileContentHash.ComputeBufferHash(input[..header.OutputLength], algo);

        var decodedBuffer = ArrayPool<byte>.Shared.Rent(header.OutputLength);
        try
        {
            Lz4BlockCodec.Decode(input, decodedBuffer.AsSpan(0, header.OutputLength), header.OutputLength);
            return FileContentHash.ComputeBufferHash(decodedBuffer.AsSpan(0, header.OutputLength), algo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decodedBuffer);
        }
    }

    /// <summary> compute the hash for raw file content bytes </summary>
    public static string ComputeRawBufferHash(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
        => FileContentHash.ComputeBufferHash(data, algo);

    private static async Task<string> ComputeHashFromStreamAsync(Stream stream, long bytesToRead, Crypto.HashAlgo algo, CancellationToken token)
    {
        if (bytesToRead <= 0)
        {
            return FileContentHash.ComputeBufferHash(ReadOnlySpan<byte>.Empty, algo);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(FileFormatStream.DefaultBufferSize);
        try
        {
            var remaining = bytesToRead;
            return await FileContentHash.ComputeStreamHashAsync(stream, buffer, remaining, algo, token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
