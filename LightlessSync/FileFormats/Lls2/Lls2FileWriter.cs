using System.Buffers;
using System.Buffers.Binary;
using LightlessSync.FileFormats.Lz4;
using LightlessSync.FileFormats.Shared;

namespace LightlessSync.FileFormats.Lls2;

internal static class Lls2FileWriter
{
    public delegate void BufferTransform(Span<byte> buffer);

    public static async Task WriteFileAsync(
        string sourcePath,
        Stream destination,
        Func<int, CancellationToken, ValueTask>? waitForBytes,
        IProgress<long>? progress,
        BufferTransform? transform,
        CancellationToken token)
    {
        var sourceInfo = new FileInfo(sourcePath);
        ValidateRawSize(sourceInfo.Length);

        await using var source = new FileStream(
            sourcePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: FileFormatStream.DefaultBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var fileHeader = new byte[Lls2FileFormat.HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(0, 4), Lls2FileFormat.Magic);
        BinaryPrimitives.WriteInt32LittleEndian(fileHeader.AsSpan(4, 4), Lls2FileFormat.Version);
        BinaryPrimitives.WriteInt64LittleEndian(fileHeader.AsSpan(8, 8), sourceInfo.Length);
        await WriteWireBytesAsync(destination, fileHeader.AsMemory(0, fileHeader.Length), waitForBytes, transform, token).ConfigureAwait(false);

        var maxCompressedSize = Lz4BlockCodec.MaxCompressedLength(Lls2FileFormat.MaxRawChunkBytes);
        var pendingChunks = new Queue<Task<Lls2ChunkCompressor.EncodedChunk>>(Lls2ChunkCompressor.MaxInFlightChunks);
        var chunkHeader = new byte[Lls2FileFormat.ChunkHeaderSize];
        long readRawBytes = 0;
        long uploadedRawBytes = 0;

        try
        {
            while (true)
            {
                var rawBuffer = ArrayPool<byte>.Shared.Rent(Lls2FileFormat.MaxRawChunkBytes);
                var queued = false;
                try
                {
                    var read = await FileFormatStream
                        .ReadUpToAsync(source, rawBuffer.AsMemory(0, Lls2FileFormat.MaxRawChunkBytes), token)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    readRawBytes += read;
                    ValidateRawSize(readRawBytes);

                    pendingChunks.Enqueue(await Lls2ChunkCompressor
                        .StartAsync(rawBuffer, read, maxCompressedSize, token)
                        .ConfigureAwait(false));
                    queued = true;
                }
                finally
                {
                    if (!queued)
                    {
                        ArrayPool<byte>.Shared.Return(rawBuffer);
                    }
                }

                if (pendingChunks.Count >= Lls2ChunkCompressor.MaxInFlightChunks)
                {
                    uploadedRawBytes += await WriteNextChunkAsync(destination, chunkHeader, pendingChunks, waitForBytes, transform, token).ConfigureAwait(false);
                    progress?.Report(uploadedRawBytes);
                }
            }

            while (pendingChunks.Count > 0)
            {
                uploadedRawBytes += await WriteNextChunkAsync(destination, chunkHeader, pendingChunks, waitForBytes, transform, token).ConfigureAwait(false);
                progress?.Report(uploadedRawBytes);
            }

            if (readRawBytes != sourceInfo.Length)
            {
                throw new InvalidDataException($"LLS2 source size changed while writing (expected {sourceInfo.Length}, got {readRawBytes}).");
            }
        }
        catch
        {
            await ReturnPendingChunksAsync(pendingChunks).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<int> WriteNextChunkAsync(
        Stream destination,
        byte[] chunkHeader,
        Queue<Task<Lls2ChunkCompressor.EncodedChunk>> pendingChunks,
        Func<int, CancellationToken, ValueTask>? waitForBytes,
        BufferTransform? transform,
        CancellationToken token)
    {
        using var chunk = await pendingChunks.Dequeue().ConfigureAwait(false);

        BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(0, 4), chunk.RawLength);
        BinaryPrimitives.WriteInt32LittleEndian(chunkHeader.AsSpan(4, 4), chunk.StoredLength);
        await WriteWireBytesAsync(destination, chunkHeader.AsMemory(0, chunkHeader.Length), waitForBytes, transform, token).ConfigureAwait(false);
        await WriteWireBytesAsync(destination, chunk.Payload, waitForBytes, transform, token).ConfigureAwait(false);
        return chunk.RawLength;
    }

    private static async Task ReturnPendingChunksAsync(Queue<Task<Lls2ChunkCompressor.EncodedChunk>> pendingChunks)
    {
        while (pendingChunks.Count > 0)
        {
            try
            {
                using var chunk = await pendingChunks.Dequeue().ConfigureAwait(false);
            }
            catch
            {
                // best effort cleanup after a failed upload
            }
        }
    }

    private static async ValueTask WriteWireBytesAsync(
        Stream destination,
        Memory<byte> buffer,
        Func<int, CancellationToken, ValueTask>? waitForBytes,
        BufferTransform? transform,
        CancellationToken token)
    {
        if (buffer.Length == 0)
        {
            return;
        }

        if (waitForBytes != null)
        {
            await waitForBytes(buffer.Length, token).ConfigureAwait(false);
        }

        transform?.Invoke(buffer.Span);

        await destination.WriteAsync(buffer, token).ConfigureAwait(false);
    }

    private static void ValidateRawSize(long rawSize)
    {
        if (rawSize < 0 || rawSize > Lls2FileFormat.MaxRawFileBytes)
        {
            throw new InvalidDataException($"LLS2 raw size too large ({rawSize} bytes).");
        }
    }
}
