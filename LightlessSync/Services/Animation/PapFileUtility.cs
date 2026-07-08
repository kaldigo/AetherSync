using System.Buffers;

namespace LightlessSync.Services.Animation;

public static class PapFileUtility
{
    private const int TransientReadRetryCount = 4;
    private const int TransientReadRetryDelayMs = 150;
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int LockViolationHResult = unchecked((int)0x80070021);
    private const int PapMagic = 0x20706170;
    private const int PapHeaderSize = 26;

    public static byte[]? ReadHavokBytesFromPap(string papPath)
        => TryReadHavokBytesFromPap(papPath, out var bytes, out _)
            ? bytes
            : null;

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out string failureReason)
        => TryReadHavokBytesFromPap(papPath, out havokBytes, out _, out failureReason);

    public static bool TryReadHavokBytesFromPap(string papPath, out byte[]? havokBytes, out PapFileLayout? papFileLayout, out string failureReason)
    {
        havokBytes = null;
        papFileLayout = null;
        failureReason = string.Empty;

        if (!TryOpenExistingPapReadStream(papPath, out var stream, out failureReason))
            return false;

        using (stream)
        using (var reader = new BinaryReader(stream))
        {
            if (!TryReadPapLayout(reader, stream, papPath, out var papLayout, out failureReason))
                return false;

            var sizeLong = (long)papLayout.FooterPosition - papLayout.HavokPosition;
            if (sizeLong <= 8 || sizeLong > int.MaxValue)
            {
                failureReason = $"Invalid HKX size {sizeLong}";
                return false;
            }

            stream.Position = papLayout.HavokPosition;
            var bytes = reader.ReadBytes((int)sizeLong);
            if (bytes.Length <= 8)
            {
                failureReason = "HKX payload is empty";
                return false;
            }

            havokBytes = bytes;
            papFileLayout = papLayout;
            return true;
        }
    }

    public static bool TryReadPapLayout(string papPath, out PapFileLayout papLayout, out string failureReason)
    {
        papLayout = null!;
        failureReason = string.Empty;

        if (!TryOpenExistingPapReadStream(papPath, out var stream, out failureReason))
            return false;

        using (stream)
        using (var reader = new BinaryReader(stream))
            return TryReadPapLayout(reader, stream, papPath, out papLayout, out failureReason);
    }

    private static bool TryReadPapLayout(
        BinaryReader reader,
        Stream stream,
        string papPath,
        out PapFileLayout papLayout,
        out string failureReason)
    {
        papLayout = null!;
        failureReason = string.Empty;

        if (stream.Length < PapHeaderSize)
        {
            failureReason = $"PAP header is truncated ({stream.Length} bytes)";
            return false;
        }

        stream.Position = 0;
        var magic = reader.ReadInt32();
        if (magic != PapMagic)
        {
            failureReason = $"Invalid PAP magic 0x{magic:X8}";
            return false;
        }

        _ = reader.ReadInt32(); // version
        var animCount = reader.ReadInt16();
        _ = reader.ReadInt16(); // model id
        _ = reader.ReadByte();  // skeleton type
        _ = reader.ReadByte();  // variant
        var infoOffset = reader.ReadInt32();

        var havokPosition = reader.ReadInt32();
        var footerPosition = reader.ReadInt32();

        if (havokPosition <= 0 || havokPosition >= stream.Length)
        {
            failureReason = $"Invalid HKX offset {havokPosition}";
            return false;
        }

        if (footerPosition <= havokPosition || footerPosition > stream.Length)
        {
            failureReason = $"Invalid footer offset {footerPosition}";
            return false;
        }

        // Scan PAP entry table for the highest havok_index referenced by any entry.
        // Each entry is 40 bytes (32 name + 2 type + 2 havok_index + 4 face).
        const int entrySize = 40;
        const int havokIndexOffsetInEntry = 34;
        var maxHavokBindingIndex = -1;

        if (animCount > 0)
        {
            var entryTableEnd = (long)infoOffset + (long)animCount * entrySize;
            if (entryTableEnd <= stream.Length)
            {
                for (var i = 0; i < animCount; i++)
                {
                    stream.Position = infoOffset + (long)i * entrySize + havokIndexOffsetInEntry;
                    var havokIndex = reader.ReadInt16();
                    if (havokIndex > maxHavokBindingIndex)
                        maxHavokBindingIndex = havokIndex;
                }
            }
        }

        papLayout = new PapFileLayout(papPath, havokPosition, footerPosition, maxHavokBindingIndex);
        return true;
    }

    private static bool TryOpenExistingPapReadStream(string papPath, out FileStream stream, out string failureReason)
    {
        stream = null!;
        failureReason = string.Empty;

        if (string.IsNullOrWhiteSpace(papPath))
        {
            failureReason = "PAP path was empty";
            return false;
        }

        if (!File.Exists(papPath))
        {
            failureReason = "PAP file missing on disk";
            return false;
        }

        return TryOpenReadStreamWithRetry(papPath, out stream, out failureReason);
    }

    public static bool TryRewritePapWithHavokPayload(
        PapFileLayout sourcePapLayout,
        byte[] havokBytes,
        string outputPapPath,
        out string failureReason)
    {
        failureReason = string.Empty;

        if (sourcePapLayout is null)
        {
            failureReason = "PAP source layout was missing";
            return false;
        }

        if (havokBytes is not { Length: > 8 })
        {
            failureReason = "Rebuilt PAP HKX payload was empty";
            return false;
        }

        if (string.IsNullOrWhiteSpace(sourcePapLayout.SourcePath) || !File.Exists(sourcePapLayout.SourcePath))
        {
            failureReason = "PAP source file missing on disk";
            return false;
        }

        var havokPosition = sourcePapLayout.HavokPosition;
        var footerPosition = sourcePapLayout.FooterPosition;
        var footerMod = footerPosition % 4;
        var newFooterPosition = havokPosition + havokBytes.Length;
        var padBytes = NumberToPad(newFooterPosition, 4, footerMod);
        var timelinePosition = newFooterPosition + padBytes;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(outputPapPath) ?? Path.GetTempPath());

            if (!TryOpenReadStreamWithRetry(sourcePapLayout.SourcePath, out var sourceStream, out failureReason))
                return false;

            using (sourceStream)
            {
                if (sourceStream.Length < PapHeaderSize)
                {
                    failureReason = $"PAP source file was truncated ({sourceStream.Length} bytes)";
                    return false;
                }

                Span<byte> magicBytes = stackalloc byte[sizeof(int)];
                if (sourceStream.Read(magicBytes) != sizeof(int))
                {
                    failureReason = "Could not read PAP magic";
                    return false;
                }

                var magic = BitConverter.ToInt32(magicBytes);
                if (magic != PapMagic)
                {
                    failureReason = $"Invalid PAP magic 0x{magic:X8}";
                    return false;
                }

                if (havokPosition <= 0 || footerPosition <= havokPosition || footerPosition > sourceStream.Length)
                {
                    failureReason = $"Invalid PAP offsets (hkx={havokPosition}, footer={footerPosition})";
                    return false;
                }

                sourceStream.Position = 0;

                using var outputStream = File.Open(outputPapPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                using var writer = new BinaryWriter(outputStream);

                CopyStreamRange(sourceStream, outputStream, havokPosition);
                writer.Write(havokBytes);

                for (var i = 0; i < padBytes; i++)
                    writer.Write((byte)0);

                sourceStream.Position = footerPosition;
                CopyStreamRange(sourceStream, outputStream, sourceStream.Length - footerPosition);
                writer.Flush();

                outputStream.Position = 22;
                writer.Write(timelinePosition);
                writer.Flush();
            }
        }
        catch (Exception ex)
        {
            failureReason = $"Could not write rebuilt PAP file: {ex.GetType().Name}";
            return false;
        }

        return true;
    }

    public static bool TryOpenReadStreamWithRetry(string filePath, out FileStream stream, out string failureReason)
    {
        stream = null!;
        failureReason = string.Empty;

        for (var attempt = 1; attempt <= TransientReadRetryCount; attempt++)
        {
            try
            {
                stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return true;
            }
            catch (Exception ex) when (IsTransientFileAccessException(ex))
            {
                if (attempt < TransientReadRetryCount)
                {
                    Thread.Sleep(TransientReadRetryDelayMs);
                    continue;
                }

                failureReason = $"Could not open PAP file: {ex.GetType().Name}";
                return false;
            }
            catch (Exception ex)
            {
                failureReason = $"Could not open PAP file: {ex.GetType().Name}";
                return false;
            }
        }

        failureReason = "Could not open PAP file";
        return false;
    }

    public static bool IsTransientFileAccessException(Exception exception)
    {
        if (exception is IOException ioException)
        {
            var hResult = ioException.HResult;
            return hResult is SharingViolationHResult
                or LockViolationHResult
                || ioException is FileNotFoundException
                || ioException is DirectoryNotFoundException;
        }

        if (exception is UnauthorizedAccessException)
            return true;

        return exception.InnerException != null && IsTransientFileAccessException(exception.InnerException);
    }

    private static void CopyStreamRange(Stream source, Stream destination, long bytesToCopy)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (bytesToCopy > 0)
            {
                var readLength = (int)Math.Min(buffer.Length, bytesToCopy);
                var bytesRead = source.Read(buffer, 0, readLength);
                if (bytesRead <= 0)
                    throw new EndOfStreamException("Unexpected end of PAP stream during rewrite");

                destination.Write(buffer, 0, bytesRead);
                bytesToCopy -= bytesRead;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int NumberToPad(int position, int multiple, int mod = 0)
        => position % multiple == mod ? 0 : (mod - (position % multiple) + multiple) % multiple;
}
