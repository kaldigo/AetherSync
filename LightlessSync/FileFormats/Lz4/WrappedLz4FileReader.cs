using System.IO.MemoryMappedFiles;
using LightlessSync.FileFormats.Shared;

namespace LightlessSync.FileFormats.Lz4;

internal static class WrappedLz4FileReader
{
    public static byte[] DecodeToArray(byte[] wrapped)
    {
        var header = WrappedLz4FileFormat.ReadHeader(wrapped.LongLength, wrapped);
        if (header.OutputLength == 0)
        {
            return [];
        }

        var payload = wrapped.AsSpan(WrappedLz4FileFormat.HeaderSize, header.InputLength);
        if (Lz4BlockCodec.IsStoredRaw(header.OutputLength, header.InputLength))
        {
            return payload.ToArray();
        }

        var raw = new byte[header.OutputLength];
        Lz4BlockCodec.Decode(payload, raw, header.OutputLength);
        return raw;
    }

    public static async Task<long> DecodeFileToFileAsync(string inputPath, string outputPath, CancellationToken token)
    {
        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, FileFormatStream.DefaultBufferSize, useAsync: true);
        var headerBuffer = new byte[WrappedLz4FileFormat.HeaderSize];
        await FileFormatStream.ReadExactlyAsync(input, headerBuffer.AsMemory(0, headerBuffer.Length), token).ConfigureAwait(false);
        var header = WrappedLz4FileFormat.ReadHeader(input.Length, headerBuffer);

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (header.OutputLength == 0)
        {
            await using var emptyStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await emptyStream.FlushAsync(token).ConfigureAwait(false);
            return 0;
        }

        if (Lz4BlockCodec.IsStoredRaw(header.OutputLength, header.InputLength))
        {
            await using var outputStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, FileFormatStream.DefaultBufferSize, useAsync: true);
            await FileFormatStream.CopyExactlyAsync(input, outputStream, header.InputLength, token).ConfigureAwait(false);
            await outputStream.FlushAsync(token).ConfigureAwait(false);
            return header.OutputLength;
        }

        DecodeMappedFile(inputPath, outputPath, header, token);
        return header.OutputLength;
    }

    private static void DecodeMappedFile(string inputPath, string outputPath, WrappedLz4FileFormat.Header header, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        using var outputStream = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.SequentialScan);
        outputStream.SetLength(header.OutputLength);

        using var inputMap = MemoryMappedFile.CreateFromFile(inputPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using var inputView = inputMap.CreateViewAccessor(WrappedLz4FileFormat.HeaderSize, header.InputLength, MemoryMappedFileAccess.Read);
        using var outputMap = MemoryMappedFile.CreateFromFile(outputStream, null, header.OutputLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        using var outputView = outputMap.CreateViewAccessor(0, header.OutputLength, MemoryMappedFileAccess.Write);

        unsafe
        {
            byte* inputPtr = null;
            byte* outputPtr = null;
            try
            {
                inputView.SafeMemoryMappedViewHandle.AcquirePointer(ref inputPtr);
                outputView.SafeMemoryMappedViewHandle.AcquirePointer(ref outputPtr);

                inputPtr += inputView.PointerOffset;
                outputPtr += outputView.PointerOffset;

                Lz4BlockCodec.Decode(inputPtr, header.InputLength, outputPtr, header.OutputLength);
            }
            finally
            {
                if (inputPtr != null)
                {
                    inputView.SafeMemoryMappedViewHandle.ReleasePointer();
                }

                if (outputPtr != null)
                {
                    outputView.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
        }

        outputView.Flush();
    }
}
