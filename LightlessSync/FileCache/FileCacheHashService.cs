using Blake3;
using LightlessSync.Utils;
using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Lz4Codec = K4os.Compression.LZ4.LZ4Codec;

namespace LightlessSync.FileCache;

/// <summary> computes and validates hashes for cached file content </summary>
public sealed class FileCacheHashService
{
    private const int WrappedLz4HeaderSize = 8;
    private const int ValidationReadBufferSize = 81920;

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
            ValidationReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var header = new byte[WrappedLz4HeaderSize];
        await ReadExactlyAsync(stream, header.AsMemory(0, header.Length), token).ConfigureAwait(false);

        var outputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var inputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (outputLength < 0 || inputLength < 0)
        {
            throw new InvalidDataException("LZ4 header contained a negative length.");
        }

        var remainingLength = stream.Length - WrappedLz4HeaderSize;
        if (inputLength != remainingLength)
        {
            throw new InvalidDataException("LZ4 header length does not match file size.");
        }

        if (outputLength == 0)
        {
            if (inputLength != 0)
            {
                throw new InvalidDataException("LZ4 header contained data for an empty output.");
            }

            return ComputeHashFromBuffer(ReadOnlySpan<byte>.Empty, algo);
        }

        if (inputLength == 0)
        {
            throw new InvalidDataException("LZ4 header contained a zero compressed length for non-empty data.");
        }

        if (inputLength > outputLength)
        {
            throw new InvalidDataException("LZ4 header raw length exceeds output length.");
        }

        if (inputLength == outputLength)
        {
            return await ComputeHashFromStreamAsync(stream, outputLength, algo, token).ConfigureAwait(false);
        }

        var compressedBuffer = ArrayPool<byte>.Shared.Rent(inputLength);
        var decodedBuffer = ArrayPool<byte>.Shared.Rent(outputLength);
        try
        {
            await ReadExactlyAsync(stream, compressedBuffer.AsMemory(0, inputLength), token).ConfigureAwait(false);
            var decodedLength = DecodeLz4Block(compressedBuffer, inputLength, decodedBuffer, outputLength);
            if (decodedLength != outputLength)
            {
                throw new InvalidDataException($"LZ4 decode length mismatch (expected {outputLength}, got {decodedLength}).");
            }

            return ComputeHashFromBuffer(decodedBuffer.AsSpan(0, outputLength), algo);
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
        if (compressed.Length < WrappedLz4HeaderSize)
            throw new InvalidDataException("LZ4 data is shorter than the wrapped header.");

        var outputLength = BinaryPrimitives.ReadInt32LittleEndian(compressed[..4]);
        var inputLength = BinaryPrimitives.ReadInt32LittleEndian(compressed.Slice(4, 4));
        if (outputLength < 0 || inputLength < 0)
            throw new InvalidDataException("LZ4 header contained a negative length.");

        var remainingLength = compressed.Length - WrappedLz4HeaderSize;
        if (inputLength != remainingLength)
            throw new InvalidDataException("LZ4 header length does not match file size.");

        if (outputLength == 0)
        {
            if (inputLength != 0)
                throw new InvalidDataException("LZ4 header contained data for an empty output.");

            return ComputeHashFromBuffer(ReadOnlySpan<byte>.Empty, algo);
        }

        if (inputLength == 0)
            throw new InvalidDataException("LZ4 header contained a zero compressed length for non-empty data.");

        var input = compressed.Slice(WrappedLz4HeaderSize, inputLength);
        if (inputLength > outputLength)
            throw new InvalidDataException("LZ4 header raw length exceeds output length.");

        if (inputLength == outputLength)
            return ComputeHashFromBuffer(input[..outputLength], algo);

        var decodedBuffer = ArrayPool<byte>.Shared.Rent(outputLength);
        try
        {
            var decodedLength = DecodeLz4Block(input, decodedBuffer.AsSpan(0, outputLength));
            if (decodedLength != outputLength)
                throw new InvalidDataException($"LZ4 decode length mismatch (expected {outputLength}, got {decodedLength}).");

            return ComputeHashFromBuffer(decodedBuffer.AsSpan(0, outputLength), algo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decodedBuffer);
        }
    }

    /// <summary> compute the hash for raw file content bytes </summary>
    public static string ComputeRawBufferHash(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
        => ComputeHashFromBuffer(data, algo);

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.Slice(offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }
    }

    private static async Task<string> ComputeHashFromStreamAsync(Stream stream, long bytesToRead, Crypto.HashAlgo algo, CancellationToken token)
    {
        if (bytesToRead <= 0)
        {
            return ComputeHashFromBuffer(ReadOnlySpan<byte>.Empty, algo);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ValidationReadBufferSize);
        try
        {
            var remaining = bytesToRead;
            return algo switch
            {
                Crypto.HashAlgo.Blake3 => await ComputeBlake3FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
                Crypto.HashAlgo.Sha1 => await ComputeSha1FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ComputeBlake3FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var hasher = Hasher.New();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            hasher.Update(buffer.AsSpan(0, read));
            remaining -= read;
        }

        return hasher.Finalize().ToString();
    }

    private static async Task<string> ComputeSha1FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var sha1 = SHA1.Create();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            sha1.TransformBlock(buffer, 0, read, outputBuffer: null, 0);
            remaining -= read;
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha1.Hash!);
    }

    private static string ComputeHashFromBuffer(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
    {
        switch (algo)
        {
            case Crypto.HashAlgo.Blake3:
                using (var hasher = Hasher.New())
                {
                    hasher.Update(data);
                    return hasher.Finalize().ToString();
                }
            case Crypto.HashAlgo.Sha1:
                return Convert.ToHexString(SHA1.HashData(data));
            default:
                throw new ArgumentOutOfRangeException(nameof(algo), algo, null);
        }
    }

    private static unsafe int DecodeLz4Block(byte[] compressedBuffer, int compressedLength, byte[] decodedBuffer, int decodedLength)
    {
        fixed (byte* inputPtr = compressedBuffer)
        fixed (byte* outputPtr = decodedBuffer)
        {
            return Lz4Codec.Decode(inputPtr, compressedLength, outputPtr, decodedLength);
        }
    }

    private static unsafe int DecodeLz4Block(ReadOnlySpan<byte> compressedBuffer, Span<byte> decodedBuffer)
    {
        fixed (byte* inputPtr = compressedBuffer)
        fixed (byte* outputPtr = decodedBuffer)
        {
            return Lz4Codec.Decode(inputPtr, compressedBuffer.Length, outputPtr, decodedBuffer.Length);
        }
    }
}
