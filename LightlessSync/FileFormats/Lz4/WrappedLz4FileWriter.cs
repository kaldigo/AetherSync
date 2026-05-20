using LightlessSync.Utils;
using System.Buffers;
using System.IO.MemoryMappedFiles;
using LightlessSync.FileFormats.Shared;

namespace LightlessSync.FileFormats.Lz4;

/// <summary> writes wrapped lz4 files without large managed buffers for large sources </summary>
public sealed class WrappedLz4FileWriter
{
    private const int MemoryMappedCompressionThreshold = 8 * 1024 * 1024;

    public readonly record struct WriteResult(long OriginalSize, long CompressedSize);

    public sealed class SourceHashMismatchException : Exception
    {
        public SourceHashMismatchException(string expectedHash, string computedHash)
            : base($"Local upload source for {expectedHash} no longer matches its cache hash.")
        {
            ExpectedHash = expectedHash;
            ComputedHash = computedHash;
        }

        public string ExpectedHash { get; }
        public string ComputedHash { get; }
    }

    public async Task<WriteResult> WriteAsync(string expectedHash, string sourcePath, string outputPath, CancellationToken token)
    {
        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists)
            throw new FileNotFoundException($"No local file cache source found at {sourcePath}.", sourcePath);

        if (sourceInfo.Length > int.MaxValue)
            throw new InvalidDataException($"Wrapped LZ4 cannot encode files larger than {int.MaxValue} bytes.");

        var outputDirectory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        return sourceInfo.Length < MemoryMappedCompressionThreshold
            ? await WriteSmallFileAsync(expectedHash, sourcePath, outputPath, token).ConfigureAwait(false)
            : WriteMemoryMappedFile(expectedHash, sourcePath, outputPath, token);
    }

    private static async Task<WriteResult> WriteSmallFileAsync(string expectedHash, string sourcePath, string outputPath, CancellationToken token)
    {
        var raw = await File.ReadAllBytesAsync(sourcePath, token).ConfigureAwait(false);
        _ = ComputeAndValidateHash(expectedHash, raw);
        var maxStoredLength = raw.Length == 0 ? 0 : Math.Max(raw.Length, Lz4BlockCodec.MaxCompressedLength(raw.Length));
        var storedBuffer = maxStoredLength == 0 ? Array.Empty<byte>() : ArrayPool<byte>.Shared.Rent(maxStoredLength);
        try
        {
            var encoded = raw.Length == 0
                ? new Lz4BlockCodec.EncodedBlock(0, 0)
                : Lz4BlockCodec.Encode(raw, storedBuffer.AsSpan(0, maxStoredLength));
            var payload = encoded.StoresRaw
                ? raw.AsMemory(0, raw.Length)
                : storedBuffer.AsMemory(0, encoded.StoredLength);

            var header = new byte[WrappedLz4FileFormat.HeaderSize];
            WrappedLz4FileFormat.WriteHeader(header, raw.Length, encoded.StoredLength);

            var output = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, FileFormatStream.DefaultBufferSize, useAsync: true);
            await using (output.ConfigureAwait(false))
            {
                await output.WriteAsync(header.AsMemory(0, header.Length), token).ConfigureAwait(false);
                await output.WriteAsync(payload, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }

            return new WriteResult(raw.LongLength, WrappedLz4FileFormat.HeaderSize + encoded.StoredLength);
        }
        finally
        {
            if (storedBuffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(storedBuffer);
            }
        }
    }

    private static unsafe WriteResult WriteMemoryMappedFile(string expectedHash, string sourcePath, string outputPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileFormatStream.DefaultBufferSize, FileOptions.SequentialScan);
        if (sourceStream.Length > int.MaxValue)
            throw new InvalidDataException($"Wrapped LZ4 cannot encode files larger than {int.MaxValue} bytes.");

        var rawLength = checked((int)sourceStream.Length);
        var storedLength = rawLength;

        using var sourceMap = MemoryMappedFile.CreateFromFile(sourceStream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        using var sourceView = sourceMap.CreateViewAccessor(0, rawLength, MemoryMappedFileAccess.Read);

        byte* sourcePointer = null;
        try
        {
            sourceView.SafeMemoryMappedViewHandle.AcquirePointer(ref sourcePointer);
            var sourceData = sourcePointer + sourceView.PointerOffset;
            _ = ComputeAndValidateHash(expectedHash, new ReadOnlySpan<byte>(sourceData, rawLength));

            token.ThrowIfCancellationRequested();

            using var outputStream = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileFormatStream.DefaultBufferSize, FileOptions.SequentialScan);
            outputStream.SetLength((long)WrappedLz4FileFormat.HeaderSize + rawLength);

            using (var outputMap = MemoryMappedFile.CreateFromFile(outputStream, null, (long)WrappedLz4FileFormat.HeaderSize + rawLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true))
            using (var outputView = outputMap.CreateViewAccessor(WrappedLz4FileFormat.HeaderSize, rawLength, MemoryMappedFileAccess.ReadWrite))
            {
                byte* outputPointer = null;
                try
                {
                    outputView.SafeMemoryMappedViewHandle.AcquirePointer(ref outputPointer);
                    var outputData = outputPointer + outputView.PointerOffset;

                    storedLength = Lz4BlockCodec.EncodeOrCopyRaw(sourceData, rawLength, outputData, rawLength).StoredLength;
                    outputView.Flush();
                }
                finally
                {
                    if (outputPointer != null)
                    {
                        outputView.SafeMemoryMappedViewHandle.ReleasePointer();
                    }
                }
            }

            token.ThrowIfCancellationRequested();

            WriteHeader(outputStream, rawLength, storedLength);
        }
        finally
        {
            if (sourcePointer != null)
            {
                sourceView.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        return new WriteResult(rawLength, (long)WrappedLz4FileFormat.HeaderSize + storedLength);
    }

    private static void WriteHeader(FileStream outputStream, int rawLength, int storedLength)
    {
        Span<byte> header = stackalloc byte[WrappedLz4FileFormat.HeaderSize];
        WrappedLz4FileFormat.WriteHeader(header, rawLength, storedLength);
        outputStream.Position = 0;
        outputStream.Write(header);
        outputStream.SetLength((long)WrappedLz4FileFormat.HeaderSize + storedLength);
        outputStream.Flush(flushToDisk: false);
    }

    private static string ComputeAndValidateHash(string expectedHash, ReadOnlySpan<byte> raw)
    {
        var algo = Crypto.DetectAlgo(expectedHash);
        var computedHash = FileContentHash.ComputeBufferHash(raw, algo);
        if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceHashMismatchException(expectedHash, computedHash);
        }

        return computedHash;
    }
}
