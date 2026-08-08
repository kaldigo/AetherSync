using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Diagnostics.Profiling;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Hashing;
using System.Text;

namespace LightlessSync.FileCache;

internal enum FileCacheMutationType : byte
{
    Upsert = 1,
    Delete = 2,
}

internal readonly record struct FileCacheMutationOperation(
    FileCacheMutationType Type,
    FileCacheEntity? Entity,
    string Hash,
    string PrefixedFilePath);

public sealed class FileCacheMutationService : IDisposable
{
    private const int HeaderLength = 12;
    private const int LegacyJournalVersion = 1;
    private const int MaxRecordLength = FileCacheBinaryCodec.MaxPathBytes + 256;
    private const int JournalVersion = FileCacheBinaryCodec.CurrentEntryVersion;
    private const string LegacyJournalVersionHeader = "#lightless-file-cache-mutation-version:";

    private static ReadOnlySpan<byte> Magic => "LLJOURN1"u8;

    private readonly Lock _ioLock = new();
    private readonly string _journalPath;
    private readonly string _legacyJournalPath;
    private readonly ILogger<FileCacheMutationService> _logger;
    private readonly MemoryStream _recordBuffer = new(1024);
    private readonly BinaryWriter _recordWriter;
    private FileStream? _appendStream;
    private int _appendVersion = JournalVersion;
    private bool _disposed;

    public FileCacheMutationService(
        ILogger<FileCacheMutationService> logger,
        LightlessConfigService configService)
        : this(logger, configService.ConfigurationDirectory)
    {
    }

    internal FileCacheMutationService(
        ILogger<FileCacheMutationService> logger,
        string configurationDirectory)
    {
        _logger = logger;
        _journalPath = Path.Combine(configurationDirectory, "FileCache.journal");
        _legacyJournalPath = Path.Combine(configurationDirectory, "FileCache.mutations");
        _recordWriter = new BinaryWriter(_recordBuffer, Encoding.UTF8, leaveOpen: true);
    }

    internal bool AppendUpsert(FileCacheEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        lock (_ioLock)
        {
            try
            {
                var stream = GetAppendStream();
                BeginRecord(FileCacheMutationType.Upsert);
                FileCacheBinaryCodec.WriteEntry(_recordWriter, entity, _appendVersion);
                AppendRecord(stream);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to append file cache mutation entry");
                return false;
            }
        }
    }

    internal bool AppendDelete(string hash, string prefixedFilePath)
    {
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(prefixedFilePath))
        {
            return false;
        }

        lock (_ioLock)
        {
            try
            {
                var stream = GetAppendStream();
                BeginRecord(FileCacheMutationType.Delete);
                FileCacheBinaryCodec.WriteHash(_recordWriter, FileCacheKey.NormalizeHash(hash));
                FileCacheBinaryCodec.WriteUtf8(_recordWriter, prefixedFilePath);
                AppendRecord(stream);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to append file cache mutation entry");
                return false;
            }
        }
    }

    internal List<FileCacheMutationOperation> ReadAll()
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheJournalRead);
        lock (_ioLock)
        {
            CloseAppendStream();
            var operations = ReadLegacyJournal();
            if (!File.Exists(_journalPath))
            {
                return operations;
            }

            try
            {
                ReadJournal(operations);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read file cache journal");
                TryBackupUnreadableJournal();
            }

            return operations;
        }
    }

    internal void Clear()
    {
        lock (_ioLock)
        {
            CloseAppendStream();
            TryDelete(_journalPath);
            TryDelete(_legacyJournalPath);
        }
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseAppendStream();
            _recordWriter.Dispose();
            _recordBuffer.Dispose();
        }
    }

    private void BeginRecord(FileCacheMutationType type)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _recordBuffer.SetLength(0);
        _recordBuffer.Position = 0;
        _recordWriter.Write((byte)type);
    }

    private void AppendRecord(FileStream stream)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.FileCacheJournalAppend);
        _recordWriter.Flush();
        if (_recordBuffer.Length is <= 0 or > MaxRecordLength)
        {
            throw new InvalidDataException($"Invalid file cache journal record length: {_recordBuffer.Length}");
        }

        var recordStart = stream.Position;
        try
        {
            var payload = _recordBuffer.GetBuffer().AsSpan(0, (int)_recordBuffer.Length);
            Span<byte> header = stackalloc byte[sizeof(int) + sizeof(uint)];
            BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header[sizeof(int)..], Crc32.HashToUInt32(payload));
            stream.Write(header);
            stream.Write(payload);
            stream.Flush(flushToDisk: false);
        }
        catch
        {
            try
            {
                stream.SetLength(recordStart);
            }
            catch
            {
                // the next startup will discard the incomplete tail
            }

            CloseAppendStream();
            throw;
        }
    }

    private FileStream GetAppendStream()
    {
        if (_appendStream is not null)
        {
            return _appendStream;
        }

        var directory = Path.GetDirectoryName(_journalPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        while (true)
        {
            var stream = new FileStream(
                _journalPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.Read,
                4096,
                FileOptions.SequentialScan);
            try
            {
                if (stream.Length == 0)
                {
                    WriteHeader(stream);
                    _appendVersion = JournalVersion;
                }
                else
                {
                    using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                    if (!ReadHeader(stream, reader, out _appendVersion))
                    {
                        throw new InvalidDataException("The file cache journal header is invalid.");
                    }
                }

                stream.Position = stream.Length;
                _appendStream = stream;
                return stream;
            }
            catch (InvalidDataException)
            {
                stream.Dispose();
                if (!TryBackupUnreadableJournal())
                {
                    throw;
                }
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }

    private void ReadJournal(List<FileCacheMutationOperation> operations)
    {
        using var stream = new FileStream(
            _journalPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.Read,
            64 * 1024,
            FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!ReadHeader(stream, reader, out var version))
        {
            throw new InvalidDataException("The file cache journal header is invalid.");
        }

        while (stream.Position < stream.Length)
        {
            var recordStart = stream.Position;
            if (TryReadRecord(stream, reader, version, out var operation))
            {
                operations.Add(operation);
                continue;
            }

            stream.SetLength(recordStart);
            stream.Flush(flushToDisk: true);
            _logger.LogWarning("Discarded an incomplete or invalid file cache journal tail at offset {Offset}", recordStart);
            break;
        }
    }

    private List<FileCacheMutationOperation> ReadLegacyJournal()
    {
        if (!File.Exists(_legacyJournalPath))
        {
            return [];
        }

        List<FileCacheMutationOperation> operations = [];
        try
        {
            using var stream = new FileStream(
                _legacyJournalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            var lineNumber = 0;
            while (reader.ReadLine() is { } line)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (line.StartsWith(LegacyJournalVersionHeader, StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(
                            line.AsSpan(LegacyJournalVersionHeader.Length),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var version)
                        || version != LegacyJournalVersion)
                    {
                        _logger.LogWarning("Unsupported legacy file cache mutation version in {Path}", _legacyJournalPath);
                        return [];
                    }

                    continue;
                }

                if (TryParseLegacyOperation(line, out var operation))
                {
                    operations.Add(operation);
                }
                else
                {
                    _logger.LogWarning("Skipping invalid legacy file cache mutation line {Line}", lineNumber);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read legacy file cache mutation log {Path}", _legacyJournalPath);
        }

        return operations;
    }

    private static bool TryParseLegacyOperation(string line, out FileCacheMutationOperation operation)
    {
        operation = default;
        if (line.Length < 3 || line[1] != FileCacheCsv.Delimiter)
        {
            return false;
        }

        var payload = line.AsSpan(2);
        if (char.ToUpperInvariant(line[0]) == 'U'
            && FileCacheCsv.TryParseEntry(payload, out var parsed, out _))
        {
            var entity = parsed.Entity;
            operation = new FileCacheMutationOperation(
                FileCacheMutationType.Upsert,
                entity,
                entity.Hash,
                entity.PrefixedFilePath);
            return true;
        }

        if (char.ToUpperInvariant(line[0]) != 'D')
        {
            return false;
        }

        var separator = payload.IndexOf(FileCacheCsv.Delimiter);
        if (separator < 0
            || !FileCacheKey.TryNormalizeHash(payload[..separator], out var hash))
        {
            return false;
        }

        var path = FileCacheKey.NormalizePath(payload[(separator + 1)..].ToString());
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        operation = new FileCacheMutationOperation(FileCacheMutationType.Delete, null, hash, path);
        return true;
    }

    private static void WriteHeader(FileStream stream)
    {
        stream.Position = 0;
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(JournalVersion);
        writer.Flush();
    }

    private static bool ReadHeader(FileStream stream, BinaryReader reader, out int version)
    {
        version = 0;
        if (stream.Length < HeaderLength)
        {
            return false;
        }

        stream.Position = 0;
        Span<byte> magic = stackalloc byte[8];
        stream.ReadExactly(magic);
        version = reader.ReadInt32();
        return magic.SequenceEqual(Magic) && FileCacheBinaryCodec.IsSupportedEntryVersion(version);
    }

    private static bool TryReadRecord(
        FileStream stream,
        BinaryReader reader,
        int version,
        out FileCacheMutationOperation operation)
    {
        operation = default;
        if (stream.Length - stream.Position < sizeof(int) + sizeof(uint))
        {
            return false;
        }

        var length = reader.ReadInt32();
        var expectedChecksum = reader.ReadUInt32();
        if (length is <= 0 or > MaxRecordLength || stream.Length - stream.Position < length)
        {
            return false;
        }

        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            var payload = rented.AsSpan(0, length);
            stream.ReadExactly(payload);
            if (Crc32.HashToUInt32(payload) != expectedChecksum)
            {
                return false;
            }

            using var payloadStream = new MemoryStream(rented, 0, length, writable: false, publiclyVisible: true);
            using var payloadReader = new BinaryReader(payloadStream, Encoding.UTF8, leaveOpen: true);
            var type = (FileCacheMutationType)payloadReader.ReadByte();
            operation = type switch
            {
                FileCacheMutationType.Upsert => CreateUpsertOperation(payloadReader, length, version),
                FileCacheMutationType.Delete => CreateDeleteOperation(payloadReader, length),
                _ => default,
            };

            return type is FileCacheMutationType.Upsert or FileCacheMutationType.Delete
                && payloadStream.Position == length;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or DecoderFallbackException)
        {
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static FileCacheMutationOperation CreateUpsertOperation(BinaryReader reader, long endPosition, int version)
    {
        var entity = FileCacheBinaryCodec.ReadEntry(reader, endPosition, version);
        return new FileCacheMutationOperation(
            FileCacheMutationType.Upsert,
            entity,
            entity.Hash,
            entity.PrefixedFilePath);
    }

    private static FileCacheMutationOperation CreateDeleteOperation(BinaryReader reader, long endPosition)
    {
        var hash = FileCacheBinaryCodec.ReadHash(reader, endPosition);
        var path = FileCacheBinaryCodec.ReadUtf8(reader, endPosition);
        return new FileCacheMutationOperation(FileCacheMutationType.Delete, null, hash, path);
    }

    private void CloseAppendStream()
    {
        _appendStream?.Dispose();
        _appendStream = null;
        _appendVersion = JournalVersion;
    }

    private bool TryBackupUnreadableJournal()
    {
        if (!File.Exists(_journalPath))
        {
            return true;
        }

        var backupPath = _journalPath + $".corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Move(_journalPath, backupPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to preserve unreadable file cache journal {Path}", _journalPath);
            return false;
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete file cache journal {Path}", path);
        }
    }
}
