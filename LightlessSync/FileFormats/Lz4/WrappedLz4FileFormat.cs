using System.Buffers.Binary;

namespace LightlessSync.FileFormats.Lz4;

internal static class WrappedLz4FileFormat
{
    public const int HeaderSize = 8;

    public readonly record struct Header(int OutputLength, int InputLength);

    public static Header ReadHeader(long fileLength, ReadOnlySpan<byte> header)
    {
        if (fileLength < HeaderSize || header.Length < HeaderSize)
        {
            throw new InvalidDataException("LZ4 data is shorter than the wrapped header.");
        }

        var outputLength = BinaryPrimitives.ReadInt32LittleEndian(header[..4]);
        var inputLength = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
        if (outputLength < 0 || inputLength < 0)
        {
            throw new InvalidDataException("LZ4 header contained a negative length.");
        }

        var remainingLength = fileLength - HeaderSize;
        if (inputLength != remainingLength)
        {
            throw new InvalidDataException("LZ4 header length does not match file size.");
        }

        if ((outputLength == 0 && inputLength != 0) || inputLength > outputLength)
        {
            throw new InvalidDataException("LZ4 header is invalid.");
        }

        return new Header(outputLength, inputLength);
    }

    public static void WriteHeader(Span<byte> header, int outputLength, int inputLength)
    {
        if (header.Length < HeaderSize)
        {
            throw new ArgumentException("Wrapped LZ4 header buffer is too small.", nameof(header));
        }

        BinaryPrimitives.WriteInt32LittleEndian(header[..4], outputLength);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), inputLength);
    }
}
