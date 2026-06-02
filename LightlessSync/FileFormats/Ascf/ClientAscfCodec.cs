using ASCF;
using ASCF.Files;
using ASCF.Lz4;
using System.Buffers;

namespace LightlessSync.FileFormats.Ascf;

internal static class ClientAscfCodec
{
    private static readonly EncodedFileFormatIdentificationOptions Identification = EncodedFileFormatIdentificationOptions.Default with
    {
        AscfReader = ClientAscfOptions.Reader
    };

    public readonly record struct DecodedFile(long RawSize, string? VerifiedHash);
    public readonly record struct DecodedBytes(byte[] Raw, string? VerifiedHash);

    public static async Task<DecodedFile> DecodeDownloadToFileAsync(string encodedPath, string outputPath, string expectedHash, CancellationToken token)
    {
        var format = EncodedFileFormatIdentifier.Identify(encodedPath, Identification);
        if (format == EncodedFileFormat.Ascf)
        {
            return await DecodeAscfDownloadToFileAsync(encodedPath, outputPath, expectedHash, token).ConfigureAwait(false);
        }

        if (format == EncodedFileFormat.WrappedLz4)
        {
            var result = await WrappedLz4FileFormat
                .ExtractToRawFileWithHashAsync(
                    encodedPath,
                    outputPath,
                    ClientAscfOptions.GetRawHashAlgorithm(expectedHash),
                    ClientAscfOptions.Lz4,
                    token)
                .ConfigureAwait(false);
            return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
        }

        throw new InvalidDataException("Encoded download file is neither .ascf nor wrapped LZ4.");
    }

    public static DecodedBytes DecodeToArray(byte[] encoded, string expectedHash)
    {
        if (AscfFileReader.LooksLikeAscf(encoded, ClientAscfOptions.Reader))
        {
            if (CanUseStoredHash(expectedHash))
            {
                var storedResult = AscfFileReader.DecodeToArrayWithStoredHashes(encoded, ClientAscfOptions.Reader);
                return new DecodedBytes(storedResult.Raw, ValidateExpectedHash(storedResult.StoredHashes, expectedHash));
            }

            var result = AscfFileReader.DecodeToArrayWithHash(encoded, ClientAscfOptions.CreateHashingReader(expectedHash));
            return new DecodedBytes(result.Raw, ValidateExpectedHash(result.Hashes, expectedHash));
        }

        var wrappedResult = WrappedLz4FileFormat.DecodeToArrayWithHash(
            encoded,
            ClientAscfOptions.GetRawHashAlgorithm(expectedHash),
            ClientAscfOptions.Lz4);
        return new DecodedBytes(wrappedResult.Raw, ValidateExpectedHash(wrappedResult.Hashes, expectedHash));
    }

    public static async Task<bool> CanDecodeBlockPayloadInMemoryAsync(
        Stream encodedStream,
        long encodedLength,
        int maxRawBytes,
        AscfBufferTransform transform,
        CancellationToken token)
    {
        if (!encodedStream.CanSeek || encodedLength <= 0 || maxRawBytes < 0)
        {
            return false;
        }

        var startPosition = encodedStream.Position;
        var headerLength = checked((int)Math.Min(encodedLength, Math.Max(AscfFileFormat.HeaderSize, WrappedLz4FileFormat.HeaderSize)));
        var header = ArrayPool<byte>.Shared.Rent(headerLength);
        try
        {
            await encodedStream.ReadExactlyAsync(header.AsMemory(0, headerLength), token).ConfigureAwait(false);
            transform(header.AsSpan(0, headerLength));

            var headerBytes = header.AsSpan(0, headerLength);
            if (AscfFileReader.TryReadMetadata(headerBytes, encodedLength, ClientAscfOptions.Reader, out var ascfMetadata))
            {
                return ascfMetadata.RawSize <= maxRawBytes;
            }

            if (WrappedLz4FileFormat.TryReadHeader(encodedLength, headerBytes, ClientAscfOptions.Lz4) is { } wrappedHeader)
            {
                return wrappedHeader.OutputLength <= maxRawBytes;
            }

            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        finally
        {
            encodedStream.Position = startPosition;
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    public static async Task<DecodedFile> DecodeBlockPayloadToFileAsync(
        Stream encodedStream,
        long encodedLength,
        string outputPath,
        string expectedHash,
        AscfBufferTransform transform,
        CancellationToken token)
    {
        if (encodedLength < 0)
        {
            throw new InvalidDataException("Encoded block payload length is negative.");
        }

        var format = await EncodedFileFormatIdentifier
            .IdentifyAsync(encodedStream, encodedLength, transform, Identification, token)
            .ConfigureAwait(false);
        if (format == EncodedFileFormat.Ascf)
        {
            if (CanUseStoredHash(expectedHash))
            {
                var storedResult = await AscfFileReader
                    .DecodeStreamToFileWithStoredHashesAsync(encodedStream, encodedLength, outputPath, transform, ClientAscfOptions.Reader, token)
                    .ConfigureAwait(false);

                return new DecodedFile(storedResult.RawSize, ValidateExpectedHash(storedResult.StoredHashes, expectedHash, outputPath));
            }

            var result = await AscfFileReader
                .DecodeStreamToRawFileAsync(encodedStream, encodedLength, outputPath, transform, ClientAscfOptions.CreateHashingReader(expectedHash), token)
                .ConfigureAwait(false);

            return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
        }

        if (format == EncodedFileFormat.WrappedLz4)
        {
            var result = await WrappedLz4FileFormat
                .ExtractStreamToRawFileWithHashAsync(
                    encodedStream,
                    encodedLength,
                    outputPath,
                    ClientAscfOptions.GetRawHashAlgorithm(expectedHash),
                    transform,
                    ClientAscfOptions.Lz4,
                    token)
                .ConfigureAwait(false);
            return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
        }

        throw new InvalidDataException("Block payload is neither .ascf nor wrapped LZ4.");
    }

    private static string ValidateExpectedHash(AscfRawHashes hashes, string expectedHash)
    {
        var computedHash = ClientAscfOptions.GetExpectedRawHash(hashes, expectedHash);
        return ValidateExpectedHash(computedHash, expectedHash);
    }

    private static string ValidateExpectedHash(AscfRawHashes hashes, string expectedHash, string outputPath)
    {
        try
        {
            return ValidateExpectedHash(hashes, expectedHash);
        }
        catch
        {
            TryDeleteFile(outputPath);
            throw;
        }
    }

    private static string ValidateExpectedHash(string computedHash, string expectedHash)
    {
        if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Decoded raw hash mismatch (expected {expectedHash}, got {computedHash}).");
        }

        return computedHash;
    }

    private static async Task<DecodedFile> DecodeAscfDownloadToFileAsync(
        string encodedPath,
        string outputPath,
        string expectedHash,
        CancellationToken token)
    {
        if (CanUseStoredHash(expectedHash))
        {
            var storedResult = await AscfFileReader
                .DecodeFileToFileWithStoredHashesAsync(encodedPath, outputPath, ClientAscfOptions.Reader, token)
                .ConfigureAwait(false);

            return new DecodedFile(storedResult.RawSize, ValidateExpectedHash(storedResult.StoredHashes, expectedHash, outputPath));
        }

        var result = await AscfFileReader
            .DecodeFileToRawFileAsync(encodedPath, outputPath, ClientAscfOptions.CreateHashingReader(expectedHash), token)
            .ConfigureAwait(false);

        return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
    }

    private static bool CanUseStoredHash(string expectedHash)
        => ClientAscfOptions.GetRawHashAlgorithm(expectedHash) == AscfRawHashAlgorithms.Blake3;

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // best effort cleanup after failed validation
        }
    }
}
