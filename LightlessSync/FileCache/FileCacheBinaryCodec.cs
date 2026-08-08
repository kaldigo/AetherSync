using System.Buffers;
using System.Text;

namespace LightlessSync.FileCache;

internal static class FileCacheBinaryCodec
{
    public const int CurrentEntryVersion = 2;
    public const int MaxPathBytes = 1024 * 1024;
    public const int MinimumEntryBytes = 1 + 20 + 1 + (sizeof(long) * 3) + sizeof(int);

    private const int StackBufferSize = 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static void WriteEntry(BinaryWriter writer, FileCacheEntity entry)
        => WriteEntry(writer, FileCacheSnapshotEntry.From(entry), CurrentEntryVersion);

    public static void WriteEntry(BinaryWriter writer, FileCacheEntity entry, int version)
        => WriteEntry(writer, FileCacheSnapshotEntry.From(entry), version);

    public static void WriteEntry(BinaryWriter writer, FileCacheSnapshotEntry entry, int version = CurrentEntryVersion)
    {
        if (!IsSupportedEntryVersion(version))
        {
            throw new InvalidDataException($"Unsupported file cache entry version {version}.");
        }

        WriteHash(writer, entry.Hash);
        var contentHash = entry.ContentHash;
        if (string.Equals(contentHash, entry.Hash, StringComparison.OrdinalIgnoreCase))
        {
            writer.Write((byte)0);
        }
        else
        {
            WriteHash(writer, contentHash);
        }

        writer.Write(entry.LastModifiedTicks);
        writer.Write(entry.Size);
        writer.Write(entry.CompressedSize);
        WriteUtf8(writer, entry.PrefixedFilePath);
        if (version >= 2)
        {
            WriteGeneration(writer, entry.Generation);
        }
    }

    public static FileCacheEntity ReadEntry(BinaryReader reader, long endPosition, int version = CurrentEntryVersion)
    {
        if (!IsSupportedEntryVersion(version))
        {
            throw new InvalidDataException($"Unsupported file cache entry version {version}.");
        }

        var hash = ReadHash(reader, endPosition);
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        var contentHashLength = reader.ReadByte();
        var contentHash = contentHashLength == 0
            ? hash
            : ReadHash(reader, endPosition, contentHashLength);
        EnsureAvailable(reader.BaseStream, endPosition, sizeof(long) * 3);
        var ticks = reader.ReadInt64();
        var size = ReadNullableInt64(reader);
        var compressedSize = ReadNullableInt64(reader);
        var path = ReadUtf8(reader, endPosition);
        var generation = version >= 2 ? ReadGeneration(reader, endPosition) : null;
        return new FileCacheEntity(hash, path, ticks, size, compressedSize, contentHash, generation);
    }

    public static bool IsSupportedEntryVersion(int version)
        => version is >= 1 and <= CurrentEntryVersion;

    public static void WriteHash(BinaryWriter writer, string hash)
    {
        var byteLength = hash.Length switch
        {
            40 => 20,
            64 => 32,
            _ => throw new InvalidDataException($"Unsupported file cache hash length: {hash.Length}"),
        };

        Span<byte> bytes = stackalloc byte[32];
        for (var index = 0; index < byteLength; index++)
        {
            var high = ParseHexCharacter(hash[index * 2]);
            var low = ParseHexCharacter(hash[(index * 2) + 1]);
            if (high < 0 || low < 0)
            {
                throw new InvalidDataException("File cache hash contains invalid hexadecimal data.");
            }

            bytes[index] = (byte)((high << 4) | low);
        }

        writer.Write((byte)byteLength);
        writer.Write(bytes[..byteLength]);
    }

    public static string ReadHash(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        return ReadHash(reader, endPosition, reader.ReadByte());
    }

    public static void WriteUtf8(BinaryWriter writer, string value)
    {
        var byteCount = Utf8.GetByteCount(value);
        if (byteCount > MaxPathBytes)
        {
            throw new InvalidDataException($"File cache path exceeds {MaxPathBytes} UTF-8 bytes.");
        }

        writer.Write(byteCount);
        if (byteCount <= StackBufferSize)
        {
            Span<byte> buffer = stackalloc byte[byteCount];
            writer.Write(buffer[..Utf8.GetBytes(value, buffer)]);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            writer.Write(rented.AsSpan(0, Utf8.GetBytes(value, rented)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static string ReadUtf8(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, sizeof(int));
        var length = reader.ReadInt32();
        if (length is < 0 or > MaxPathBytes)
        {
            throw new InvalidDataException($"Invalid file cache path byte length: {length}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, length);
        if (length <= StackBufferSize)
        {
            Span<byte> bytes = stackalloc byte[length];
            reader.BaseStream.ReadExactly(bytes);
            return Utf8.GetString(bytes);
        }

        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            reader.BaseStream.ReadExactly(rented.AsSpan(0, length));
            return Utf8.GetString(rented, 0, length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string ReadHash(BinaryReader reader, long endPosition, int byteLength)
    {
        if (byteLength is not (20 or 32))
        {
            throw new InvalidDataException($"Unsupported file cache binary hash length: {byteLength}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, byteLength);
        Span<byte> bytes = stackalloc byte[32];
        reader.BaseStream.ReadExactly(bytes[..byteLength]);
        return Convert.ToHexString(bytes[..byteLength]);
    }

    private static long? ReadNullableInt64(BinaryReader reader)
    {
        var value = reader.ReadInt64();
        return value == long.MinValue ? null : value;
    }

    private static void WriteGeneration(BinaryWriter writer, FileGenerationIdentity? generation)
    {
        if (generation is not { IsValid: true } value)
        {
            writer.Write((byte)0);
            return;
        }

        writer.Write((byte)1);
        writer.Write(value.VolumeSerialNumber);
        writer.Write(value.FileIdLow);
        writer.Write(value.FileIdHigh);
        writer.Write(value.ChangeTime);
    }

    private static FileGenerationIdentity? ReadGeneration(BinaryReader reader, long endPosition)
    {
        EnsureAvailable(reader.BaseStream, endPosition, 1);
        var present = reader.ReadByte();
        if (present == 0)
        {
            return null;
        }

        if (present != 1)
        {
            throw new InvalidDataException($"Invalid file generation marker: {present}");
        }

        EnsureAvailable(reader.BaseStream, endPosition, sizeof(ulong) * 3 + sizeof(long));
        var generation = new FileGenerationIdentity(
            reader.ReadUInt64(),
            reader.ReadUInt64(),
            reader.ReadUInt64(),
            reader.ReadInt64());
        return generation.IsValid
            ? generation
            : throw new InvalidDataException("File cache entry contains an invalid file generation identity.");
    }

    private static int ParseHexCharacter(char character)
        => character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'A' and <= 'F' => character - 'A' + 10,
            >= 'a' and <= 'f' => character - 'a' + 10,
            _ => -1,
        };

    private static void EnsureAvailable(Stream stream, long endPosition, int length)
    {
        if (length < 0 || endPosition - stream.Position < length)
        {
            throw new InvalidDataException("File cache record ended before all fields were read.");
        }
    }
}
