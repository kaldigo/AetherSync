using K4os.Compression.LZ4.Legacy;
using LightlessSync.Services.CharaData.Models;
using LightlessSync.Utils;
using System.Buffers;
using System.Security.Cryptography;

namespace LightlessSync.Services.CharaData;

internal readonly record struct McdfSourceFile(string Path, string ContentHash);

internal static class McdfFileWriter
{
    private const int CopyBufferSize = 81920;
    private static readonly Lock PublishLock = new();

    public static async Task WriteAsync(string filePath, LightlessCharaFileHeader header,
        IReadOnlyDictionary<string, McdfSourceFile> sourceFiles, Action<long, long> reportProgress)
    {
        filePath = Path.GetFullPath(filePath);
        var tempFilePath = Path.Combine(Path.GetDirectoryName(filePath)!, $".lightless-{Guid.NewGuid():N}.tmp");
        var ownsTemporaryFile = false;
        try
        {
            await using (var output = new FileStream(tempFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             CopyBufferSize, useAsync: true))
            {
                ownsTemporaryFile = true;
                using var compressed = new LZ4Stream(output, LZ4StreamMode.Compress, LZ4StreamFlags.HighCompression);
                using var writer = new BinaryWriter(compressed);
                header.WriteToStream(writer);
                writer.Flush();
                long totalBytes = header.CharaFileData.Files.Sum(static file => (long)file.Length);
                long writtenBytes = 0;
                foreach (var file in header.CharaFileData.Files)
                {
                    if (!sourceFiles.TryGetValue(file.Hash, out var sourceFile))
                        throw new FileNotFoundException($"Character file {file.Hash} was not found in the local cache.");
                    await CopyFileAsync(sourceFile, compressed, file.Length).ConfigureAwait(false);
                    writtenBytes += file.Length;
                    reportProgress(writtenBytes, totalBytes);
                }
            }

            lock (PublishLock)
            {
                File.Move(tempFilePath, filePath, overwrite: true);
                ownsTemporaryFile = false;
            }
        }
        catch (Exception writeException)
        {
            if (ownsTemporaryFile)
            {
                try
                {
                    File.Delete(tempFilePath);
                }
                catch (Exception cleanupException)
                {
                    throw new AggregateException("Failed to save the character file and remove its temporary file.",
                        writeException, cleanupException);
                }
            }

            throw;
        }
    }

    private static async Task CopyFileAsync(McdfSourceFile file, Stream destination, int expectedLength)
    {
        await using var source = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            CopyBufferSize, useAsync: true);
        if (expectedLength < 0 || source.Length != expectedLength)
            throw new InvalidDataException($"Cached file {file.Path} has length {source.Length}, expected {expectedLength}.");

        using var sha1 = Crypto.DetectAlgo(file.ContentHash) == Crypto.HashAlgo.Sha1
            ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
        using var blake3 = sha1 == null ? Crypto.CreateBlake3Hasher() : (Blake3.Hasher?)null;
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            var remaining = expectedLength;
            while (remaining > 0)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining))).ConfigureAwait(false);
                if (read == 0)
                    throw new EndOfStreamException($"Unexpected EOF while saving MCDF file data. Missing {remaining} bytes.");

                sha1?.AppendData(buffer, 0, read);
                blake3?.Update(buffer.AsSpan(0, read));

                await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                remaining -= read;
            }

            var actualHash = sha1 != null ? Convert.ToHexString(sha1.GetHashAndReset()) : blake3?.Finalize().ToString();
            if (!string.Equals(actualHash, file.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Character file {file.Path} changed before it could be saved.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
