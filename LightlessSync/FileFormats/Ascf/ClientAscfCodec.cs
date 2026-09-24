using ASCF;
using ASCF.Files;
using ASCF.Lz4;

namespace LightlessSync.FileFormats.Ascf;

internal static class ClientAscfCodec
{
    private static readonly EncodedFileFormatIdentificationOptions Identification = EncodedFileFormatIdentificationOptions.Default with
    {
        AscfReader = ClientAscfOptions.Reader
    };

    public readonly record struct DecodedFile(long RawSize, string? VerifiedHash);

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

    public static async Task<DecodedFile> DecodeAscfDownloadStreamToFileAsync(
        Stream encodedStream,
        string outputPath,
        string expectedHash,
        IAscfStreamDecodeScheduler scheduler,
        CancellationToken token)
    {
        var result = await AscfFileReader
            .DecodeReadyStreamToRawFilePreferStoredHashesAsync(
                encodedStream,
                encodedLength: null,
                outputPath,
                transform: null,
                ClientAscfOptions.CreateHashingReader(expectedHash),
                scheduler,
                token)
            .ConfigureAwait(false);

        return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
    }

    public static async Task<DecodedFile> DecodeBlockPayloadToFileAsync(
        Stream encodedStream,
        long encodedLength,
        string outputPath,
        string expectedHash,
        AscfBufferTransform transform,
        EncodedFileFormat format,
        IAscfStreamDecodeScheduler scheduler,
        CancellationToken token)
    {
        if (encodedLength < 0)
        {
            throw new InvalidDataException("Encoded block payload length is negative.");
        }

        if (format == EncodedFileFormat.Ascf)
        {
            var result = await AscfFileReader
                .DecodeReadyStreamToRawFilePreferStoredHashesAsync(
                    encodedStream,
                    encodedLength,
                    outputPath,
                    transform,
                    ClientAscfOptions.CreateHashingReader(expectedHash),
                    scheduler,
                    token)
                .ConfigureAwait(false);

            return new DecodedFile(result.RawSize, ValidateExpectedHash(result.Hashes, expectedHash, outputPath));
        }

        if (format == EncodedFileFormat.WrappedLz4)
        {
            await scheduler.WaitForBytesAsync(encodedLength, token).ConfigureAwait(false);
            await using var lease = await scheduler.AcquireAsync(token).ConfigureAwait(false);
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
        var metadata = await AscfFileReader
            .ReadMetadataAsync(encodedPath, ClientAscfOptions.Reader, token)
            .ConfigureAwait(false);
        if (CanUseStoredHash(expectedHash, metadata.StoredHashes))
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

    private static bool CanUseStoredHash(string expectedHash, AscfRawHashes storedHashes)
        => storedHashes.HasHash(ClientAscfOptions.GetRawHashAlgorithm(expectedHash));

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
