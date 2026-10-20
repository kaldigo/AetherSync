using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace LightlessSync.FileCache;

/// <summary> Persists advisory use times under their cache root, independently of the content index. </summary>
/// <remarks> IO is serialized here!! inventory locks are held only while capturing or merging records as well </remarks>
internal sealed class CacheUsageStore
{
    private const int Version = 1;
    private const int MaxRecordBytes = FileCacheBinaryCodec.MaxPathBytes + 24;
    private static ReadOnlySpan<byte> Magic => "LLUSE001"u8;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly Lock _io = new();
    private readonly record struct Header(long RecordsStart, long SnapshotLength);
    private readonly record struct RecordScan(long End, bool HasObsoleteEntries);

    internal static string GetPath(string root) => Path.Combine(root, ".lightless", "usage.bin");

    /// <summary> Checkpoints the inventory only if it still belongs to the validated root. </summary>
    internal void Write(CacheInventory inventory, string root, CancellationToken token) => WriteCore(inventory, root, token, false);

    /// <summary> Flushes pending uses even when shutdown precedes the first physical audit. </summary>
    internal void Finish(CacheInventory inventory, string root, CancellationToken token) => WriteCore(inventory, root, token, true);

    private void WriteCore(CacheInventory inventory, string root, CancellationToken token, bool shutdown)
    {
        lock (_io)
        {
            token.ThrowIfCancellationRequested();
            CacheInventory.UsageBatch? batch = shutdown ? inventory.CaptureShutdownUsage() : inventory.CaptureUsage();
            if (batch is null && shutdown && root.Length != 0 && !File.Exists(GetPath(root)))
                batch = inventory.CaptureUsageSnapshot();
            if (batch is null || !string.Equals(batch.Root, root, StringComparison.OrdinalIgnoreCase)) return;
            string path = GetPath(batch.Root);
            string temporary = path + ".tmp";
            try
            {
                if (!batch.Full && !File.Exists(path))
                {
                    inventory.InvalidateUsage();
                    CacheInventory.UsageBatch? replacement = inventory.CaptureUsageSnapshot();
                    if (replacement is null || replacement.Epoch != batch.Epoch) return;
                    batch = replacement;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using MemoryStream record = new(1024);
                using BinaryWriter recordWriter = new(record, Utf8, true);
                int prefixLength = batch.Root.Length + (Path.EndsInDirectorySeparator(batch.Root) ? 0 : 1);
                int bufferSize = GetWriteBufferSize(batch, prefixLength);
                using (FileStream file = new(batch.Full ? temporary : path,
                    batch.Full ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize))
                using (BinaryWriter writer = new(file, Utf8, true))
                {
                    if (batch.Full)
                        WriteHeader(writer, recordWriter, batch.Root, 0);
                    else
                    {
                        Header header = ReadHeader(file, batch.Root);
                        if (shutdown)
                        {
                            long validEnd;
                            using (MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
                                MemoryMappedFileAccess.Read, HandleInheritability.None, true))
                            using (MappedWindow window = new(mapping, file.Length))
                                validEnd = ReadRecords(window, header, inventory, inventory.BeginRestore(), false, token).End;
                            file.SetLength(validEnd);
                        }
                        if (!shutdown && NeedsCompaction(file.Length, header))
                        {
                            inventory.InvalidateUsage();
                            return;
                        }
                        file.Position = file.Length;
                    }
                    foreach (CacheInventory.Use use in batch.Uses)
                    {
                        token.ThrowIfCancellationRequested();
                        record.SetLength(0);
                        record.Position = 0;
                        recordWriter.Write(use.Ticks);
                        FileCacheBinaryCodec.WriteUtf8(recordWriter, use.Path.AsSpan(prefixLength));
                        WriteRecord(writer, record);
                    }
                    if (batch.Full)
                    {
                        long end = file.Position;
                        file.Position = 0;
                        WriteHeader(writer, recordWriter, batch.Root, end);
                    }
                    writer.Flush();
                    file.Flush(true);
                }
                if (batch.Full) File.Move(temporary, path, true);
                inventory.Acknowledge(batch);
            }
            catch
            {
                inventory.InvalidateUsage();
                throw;
            }
            finally
            {
                if (batch.Full && File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private static int GetWriteBufferSize(CacheInventory.UsageBatch batch, int prefixLength)
    {
        const int maximum = 64 * 1024;
        const int recordPrefix = 3 * sizeof(int) + sizeof(long);
        if (batch.Uses.Length >= maximum / recordPrefix) return maximum;
        int headerLength = 4 * sizeof(int) + sizeof(long) + Magic.Length + Utf8.GetByteCount(batch.Root);
        int length = batch.Full ? headerLength : 0;
        foreach (CacheInventory.Use use in batch.Uses)
        {
            length += recordPrefix + Utf8.GetByteCount(use.Path.AsSpan(prefixLength));
            if (length >= maximum) return maximum;
        }
        return Math.Min(maximum, Math.Max(headerLength, length));
    }

    /// <summary> Restores valid history after a physical audit and returns true if damaged metadata was quarantined. </summary>
    internal bool Restore(CacheInventory inventory, string root, CancellationToken token)
    {
        lock (_io)
        {
            token.ThrowIfCancellationRequested();
            CacheInventory.Restore restore = inventory.BeginRestore();
            if (!restore.Ready || !string.Equals(restore.Root, root, StringComparison.OrdinalIgnoreCase)) return false;
            string path = GetPath(restore.Root);
            bool recovered = false;
            bool rewrite = true;
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                Header header = ReadHeader(file, restore.Root);
                using MemoryMappedFile mapping = MemoryMappedFile.CreateFromFile(file, null, 0,
                    MemoryMappedFileAccess.Read, HandleInheritability.None, true);
                using MappedWindow window = new(mapping, file.Length);
                long validEnd = ReadRecords(window, header, inventory, restore, false, token).End;
                RecordScan applied = ReadRecords(window, header with { SnapshotLength = validEnd }, inventory, restore, true, token);
                rewrite = validEnd != file.Length || applied.HasObsoleteEntries || NeedsCompaction(file.Length, header);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                File.Move(path, path + ".corrupt", true);
                recovered = true;
            }
            inventory.CompleteRestore(restore, rewrite);
            return recovered;
        }
    }

    private static void WriteHeader(BinaryWriter writer, BinaryWriter recordWriter, string root, long snapshotLength)
    {
        MemoryStream record = (MemoryStream)recordWriter.BaseStream;
        record.Position = 0;
        record.SetLength(0);
        recordWriter.Write(Magic);
        recordWriter.Write(Version);
        recordWriter.Write(snapshotLength);
        FileCacheBinaryCodec.WriteUtf8(recordWriter, root);
        WriteRecord(writer, record);
    }

    private static void WriteRecord(BinaryWriter writer, MemoryStream record)
    {
        ReadOnlySpan<byte> bytes = record.GetBuffer().AsSpan(0, checked((int)record.Length));
        writer.Write(bytes.Length);
        writer.Write(Crc32.HashToUInt32(bytes));
        writer.Write(bytes);
    }

    private static Header ReadHeader(FileStream file, string root)
    {
        Span<byte> prefix = stackalloc byte[8];
        if (file.Length < prefix.Length) throw new InvalidDataException("Truncated cache usage header.");
        file.Position = 0;
        file.ReadExactly(prefix);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(prefix[4..]);
        if (length < 24 || length > MaxRecordBytes || file.Length - 8 < length)
            throw new InvalidDataException("Invalid cache usage header length.");
        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            Span<byte> header = rented.AsSpan(0, length);
            file.ReadExactly(header);
            if (Crc32.HashToUInt32(header) != checksum || !header[..8].SequenceEqual(Magic)
                || BinaryPrimitives.ReadInt32LittleEndian(header[8..]) != Version)
                throw new InvalidDataException("Invalid cache usage header.");
            long snapshotLength = BinaryPrimitives.ReadInt64LittleEndian(header[12..]);
            int rootBytes = BinaryPrimitives.ReadInt32LittleEndian(header[20..]);
            if (rootBytes != length - 24 || snapshotLength < file.Position || snapshotLength > file.Length
                || !string.Equals(Utf8.GetString(header[24..]), root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Cache usage root or snapshot length differs.");
            return new(file.Position, snapshotLength);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private static bool NeedsCompaction(long length, Header header)
        => length > Math.Max(4L * 1024 * 1024, header.SnapshotLength * 2);

    private static RecordScan ReadRecords(MappedWindow window, Header header, CacheInventory inventory,
        CacheInventory.Restore restore, bool apply, CancellationToken token)
    {
        long position = header.RecordsStart;
        bool snapshotComplete = position == header.SnapshotLength;
        bool obsolete = false;
        int prefixLength = restore.Root.Length + (Path.EndsInDirectorySeparator(restore.Root) ? 0 : 1);
        Span<char> pathBuffer = stackalloc char[1024];
        if (prefixLength <= pathBuffer.Length)
        {
            restore.Root.CopyTo(pathBuffer);
            if (prefixLength > restore.Root.Length) pathBuffer[restore.Root.Length] = Path.DirectorySeparatorChar;
        }
        while (position < window.Length)
        {
            token.ThrowIfCancellationRequested();
            if (window.Length - position < 8) break;
            ReadOnlySpan<byte> prefix = window.Read(position, 8);
            int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            uint checksum = BinaryPrimitives.ReadUInt32LittleEndian(prefix[4..]);
            if (length < 13 || length > MaxRecordBytes || window.Length - position - 8 < length) break;
            ReadOnlySpan<byte> record = window.Read(position + 8, length);
            if (Crc32.HashToUInt32(record) != checksum) break;
            long ticks = BinaryPrimitives.ReadInt64LittleEndian(record);
            int pathBytes = BinaryPrimitives.ReadInt32LittleEndian(record[8..]);
            if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || pathBytes != length - 12)
                throw new InvalidDataException("Invalid cache usage record.");
            ReadOnlySpan<byte> encodedPath = record[12..];
            if (apply)
            {
                int chars = checked(prefixLength + encodedPath.Length);
                if (chars > pathBuffer.Length) chars = checked(prefixLength + Utf8.GetCharCount(encodedPath));
                char[]? rented = chars > pathBuffer.Length ? ArrayPool<char>.Shared.Rent(chars) : null;
                try
                {
                    Span<char> path = rented is null ? pathBuffer[..chars] : rented.AsSpan(0, chars);
                    if (rented is not null)
                    {
                        restore.Root.CopyTo(path);
                        if (prefixLength > restore.Root.Length) path[restore.Root.Length] = Path.DirectorySeparatorChar;
                    }
                    int written = Utf8.GetChars(encodedPath, path[prefixLength..]);
                    obsolete |= !inventory.RestoreUse(path[..(prefixLength + written)], ticks, restore);
                }
                finally { if (rented is not null) ArrayPool<char>.Shared.Return(rented); }
            }
            else
            {
                if (!System.Text.Unicode.Utf8.IsValid(encodedPath) || !IsRelativePath(encodedPath))
                    throw new InvalidDataException("Invalid relative cache usage path.");
            }
            position += length + 8;
            if (position == header.SnapshotLength) snapshotComplete = true;
            else if (position > header.SnapshotLength && !snapshotComplete)
                throw new InvalidDataException("Invalid cache usage snapshot boundary.");
        }
        if (position < header.SnapshotLength)
            throw new InvalidDataException("Damaged cache usage snapshot.");
        return new(position, obsolete);
    }

    private static bool IsRelativePath(ReadOnlySpan<byte> path)
    {
        if (path.IsEmpty || path[0] is (byte)'/' or (byte)'\\' || path.Contains((byte)':') || path.Contains((byte)'/')) return false;
        foreach (Range segment in path.Split((byte)'\\'))
            if (path[segment].IsEmpty || path[segment].SequenceEqual("."u8) || path[segment].SequenceEqual(".."u8)) return false;
        return true;
    }

    private sealed unsafe class MappedWindow(MemoryMappedFile mapping, long length) : IDisposable
    {
        private const int WindowSize = 64 * 1024 * 1024;
        private MemoryMappedViewAccessor? _view;
        private byte* _pointer;
        private bool _acquired;
        private long _offset;
        internal long Length => length;

        internal ReadOnlySpan<byte> Read(long offset, int count)
        {
            if (_view is null || offset < _offset || offset - _offset > _view.Capacity - count)
            {
                Dispose();
                _offset = offset;
                _view = mapping.CreateViewAccessor(offset, Math.Min(WindowSize, length - offset), MemoryMappedFileAccess.Read);
                _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _pointer);
                _acquired = true;
            }
            return new(_pointer + _view.PointerOffset + offset - _offset, count);
        }

        public void Dispose()
        {
            if (_view is null) return;
            if (_acquired) _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _view = null;
            _pointer = null;
            _acquired = false;
        }
    }
}
