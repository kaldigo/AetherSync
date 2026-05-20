using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Legacy;
using LightlessSync.Utils;
using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;

namespace LightlessSync.FileCache;

/// <summary> writes wrapped lz4 files without large managed buffers for large sources </summary>
public sealed class WrappedLz4FileWriter
{
    private const int WrappedLz4HeaderSize = 8;
    private const int MemoryMappedCompressionThreshold = 8 * 1024 * 1024;
    private const int FileBufferSize = 81920;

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
            throw new InvalidDataException($"Legacy wrapped LZ4 cannot encode files larger than {int.MaxValue} bytes.");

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
        var wrapped = LZ4Wrapper.WrapHC(raw, 0, raw.Length);

        await File.WriteAllBytesAsync(outputPath, wrapped, token).ConfigureAwait(false);
        return new WriteResult(raw.LongLength, wrapped.LongLength);
    }

    private static unsafe WriteResult WriteMemoryMappedFile(string expectedHash, string sourcePath, string outputPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileBufferSize, FileOptions.SequentialScan);
        if (sourceStream.Length > int.MaxValue)
            throw new InvalidDataException($"Legacy wrapped LZ4 cannot encode files larger than {int.MaxValue} bytes.");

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

            using var outputStream = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, FileBufferSize, FileOptions.SequentialScan);
            outputStream.SetLength((long)WrappedLz4HeaderSize + rawLength);

            using (var outputMap = MemoryMappedFile.CreateFromFile(outputStream, null, (long)WrappedLz4HeaderSize + rawLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true))
            using (var outputView = outputMap.CreateViewAccessor(WrappedLz4HeaderSize, rawLength, MemoryMappedFileAccess.ReadWrite))
            {
                byte* outputPointer = null;
                try
                {
                    outputView.SafeMemoryMappedViewHandle.AcquirePointer(ref outputPointer);
                    var outputData = outputPointer + outputView.PointerOffset;

                    var encodedLength = LZ4Codec.Encode(sourceData, rawLength, outputData, rawLength, LZ4Level.L09_HC);
                    if (encodedLength > 0 && encodedLength < rawLength)
                    {
                        storedLength = encodedLength;
                    }
                    else
                    {
                        Buffer.MemoryCopy(sourceData, outputData, rawLength, rawLength);
                    }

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

            Span<byte> header = stackalloc byte[WrappedLz4HeaderSize];
            BinaryPrimitives.WriteInt32LittleEndian(header[..4], rawLength);
            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), storedLength);
            outputStream.Position = 0;
            outputStream.Write(header);
            outputStream.SetLength((long)WrappedLz4HeaderSize + storedLength);
            outputStream.Flush(flushToDisk: false);
        }
        finally
        {
            if (sourcePointer != null)
            {
                sourceView.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        return new WriteResult(rawLength, (long)WrappedLz4HeaderSize + storedLength);
    }

    private static string ComputeAndValidateHash(string expectedHash, ReadOnlySpan<byte> raw)
    {
        var algo = Crypto.DetectAlgo(expectedHash);
        var computedHash = FileCacheHashService.ComputeRawBufferHash(raw, algo);
        if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceHashMismatchException(expectedHash, computedHash);
        }

        return computedHash;
    }
}
