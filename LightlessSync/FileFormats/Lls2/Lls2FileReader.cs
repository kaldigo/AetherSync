using System.Buffers;
using System.Buffers.Binary;
using LightlessSync.FileFormats.Lz4;
using LightlessSync.FileFormats.Shared;

namespace LightlessSync.FileFormats.Lls2;

internal static class Lls2FileReader
{
    public static bool LooksLikeLls2(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length < Lls2FileFormat.HeaderSize)
        {
            return false;
        }

        var magic = BinaryPrimitives.ReadInt32LittleEndian(buffer[..4]);
        var version = BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(4, 4));
        var rawSize = BinaryPrimitives.ReadInt64LittleEndian(buffer.Slice(8, 8));
        return magic == Lls2FileFormat.Magic
            && version == Lls2FileFormat.Version
            && rawSize >= 0
            && rawSize <= Lls2FileFormat.MaxRawFileBytes;
    }

    public static async Task<bool> FileLooksLikeLls2Async(string path, CancellationToken token)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: Lls2FileFormat.HeaderSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (stream.Length < Lls2FileFormat.HeaderSize)
        {
            return false;
        }

        var header = new byte[Lls2FileFormat.HeaderSize];
        await FileFormatStream.ReadExactlyAsync(stream, header.AsMemory(0, header.Length), token).ConfigureAwait(false);
        return LooksLikeLls2(header);
    }

    public static async Task<long> DecodeFileToFileAsync(string inputPath, string outputPath, CancellationToken token)
    {
        await using var input = new FileStream(
            inputPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: FileFormatStream.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        await using var output = new FileStream(
            outputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: FileFormatStream.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await DecodeStreamToStreamAsync(input, output, token).ConfigureAwait(false);
    }

    public static byte[] DecodeToArray(ReadOnlySpan<byte> encoded)
        => DecodeToArray(encoded.ToArray());

    public static byte[] DecodeToArray(byte[] encoded)
    {
        if (!LooksLikeLls2(encoded))
        {
            throw new InvalidDataException("LLS2 header is invalid.");
        }

        var declaredRawSize = BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(8, 8));
        if (declaredRawSize > int.MaxValue)
        {
            throw new InvalidDataException($"LLS2 raw size is too large for an in-memory decode ({declaredRawSize} bytes).");
        }

        using var input = new MemoryStream(encoded, writable: false);
        using var output = new MemoryStream(checked((int)declaredRawSize));
        DecodeStreamToStream(input, output);
        return output.ToArray();
    }

    private static async Task<long> DecodeStreamToStreamAsync(Stream input, Stream output, CancellationToken token)
    {
        var header = new byte[Lls2FileFormat.HeaderSize];
        await FileFormatStream.ReadExactlyAsync(input, header.AsMemory(0, header.Length), token).ConfigureAwait(false);
        var declaredRawSize = ValidateHeader(header);

        var chunkHeader = new byte[Lls2FileFormat.ChunkHeaderSize];
        var maxCompressedSize = Lz4BlockCodec.MaxCompressedLength(Lls2FileFormat.MaxRawChunkBytes);
        var compressedBuffer = ArrayPool<byte>.Shared.Rent(maxCompressedSize);
        var rawBuffer = ArrayPool<byte>.Shared.Rent(Lls2FileFormat.MaxRawChunkBytes);
        try
        {
            long rawSize = 0;
            while (rawSize < declaredRawSize)
            {
                await FileFormatStream.ReadExactlyAsync(input, chunkHeader.AsMemory(0, chunkHeader.Length), token).ConfigureAwait(false);
                var rawLength = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(0, 4));
                var compressedLength = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(4, 4));
                ValidateChunkHeader(rawLength, compressedLength, declaredRawSize - rawSize, maxCompressedSize);

                await FileFormatStream.ReadExactlyAsync(input, compressedBuffer.AsMemory(0, compressedLength), token).ConfigureAwait(false);
                if (Lz4BlockCodec.IsStoredRaw(rawLength, compressedLength))
                {
                    await output.WriteAsync(compressedBuffer.AsMemory(0, rawLength), token).ConfigureAwait(false);
                }
                else
                {
                    Lz4BlockCodec.Decode(compressedBuffer.AsSpan(0, compressedLength), rawBuffer.AsSpan(0, rawLength), rawLength);
                    await output.WriteAsync(rawBuffer.AsMemory(0, rawLength), token).ConfigureAwait(false);
                }

                rawSize += rawLength;
            }

            if (await FileFormatStream.HasTrailingByteAsync(input, token).ConfigureAwait(false))
            {
                throw new InvalidDataException("LLS2 stream contained trailing bytes.");
            }

            return rawSize;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuffer);
            ArrayPool<byte>.Shared.Return(compressedBuffer);
        }
    }

    private static long DecodeStreamToStream(Stream input, Stream output)
    {
        var header = new byte[Lls2FileFormat.HeaderSize];
        FileFormatStream.ReadExactly(input, header);
        var declaredRawSize = ValidateHeader(header);

        var chunkHeader = new byte[Lls2FileFormat.ChunkHeaderSize];
        var maxCompressedSize = Lz4BlockCodec.MaxCompressedLength(Lls2FileFormat.MaxRawChunkBytes);
        var compressedBuffer = ArrayPool<byte>.Shared.Rent(maxCompressedSize);
        var rawBuffer = ArrayPool<byte>.Shared.Rent(Lls2FileFormat.MaxRawChunkBytes);
        try
        {
            long rawSize = 0;
            while (rawSize < declaredRawSize)
            {
                FileFormatStream.ReadExactly(input, chunkHeader);
                var rawLength = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(0, 4));
                var compressedLength = BinaryPrimitives.ReadInt32LittleEndian(chunkHeader.AsSpan(4, 4));
                ValidateChunkHeader(rawLength, compressedLength, declaredRawSize - rawSize, maxCompressedSize);

                FileFormatStream.ReadExactly(input, compressedBuffer.AsSpan(0, compressedLength));
                if (Lz4BlockCodec.IsStoredRaw(rawLength, compressedLength))
                {
                    output.Write(compressedBuffer.AsSpan(0, rawLength));
                }
                else
                {
                    Lz4BlockCodec.Decode(compressedBuffer.AsSpan(0, compressedLength), rawBuffer.AsSpan(0, rawLength), rawLength);
                    output.Write(rawBuffer.AsSpan(0, rawLength));
                }

                rawSize += rawLength;
            }

            if (input.Position != input.Length)
            {
                throw new InvalidDataException("LLS2 stream contained trailing bytes.");
            }

            return rawSize;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rawBuffer);
            ArrayPool<byte>.Shared.Return(compressedBuffer);
        }
    }

    private static long ValidateHeader(ReadOnlySpan<byte> header)
    {
        if (!LooksLikeLls2(header))
        {
            throw new InvalidDataException("LLS2 header is invalid.");
        }

        return BinaryPrimitives.ReadInt64LittleEndian(header.Slice(8, 8));
    }

    private static void ValidateChunkHeader(int rawLength, int compressedLength, long remainingRawBytes, int maxCompressedSize)
    {
        if (rawLength <= 0 || rawLength > Lls2FileFormat.MaxRawChunkBytes)
        {
            throw new InvalidDataException($"Invalid LLS2 raw chunk length {rawLength}.");
        }

        if (rawLength > remainingRawBytes)
        {
            throw new InvalidDataException("LLS2 raw chunk exceeds declared file size.");
        }

        if (compressedLength <= 0 || compressedLength > maxCompressedSize)
        {
            throw new InvalidDataException($"Invalid LLS2 compressed chunk length {compressedLength}.");
        }

        if (compressedLength > rawLength)
        {
            throw new InvalidDataException("LLS2 compressed chunk is larger than the raw chunk.");
        }
    }

}
