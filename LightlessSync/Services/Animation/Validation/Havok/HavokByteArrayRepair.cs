namespace LightlessSync.Services.Animation;

internal static class HavokByteArrayRepair
{
    internal readonly record struct Edit(int CountOffset, int DataOffset, int Count, int Padding);

    internal static AnimationRejection? Apply(ReadOnlySpan<byte> source, IReadOnlyList<Edit> edits, out byte[]? result)
    {
        result = null;
        int end = 0;
        long length = source.Length;
        Span<byte> encoded = stackalloc byte[5];
        foreach (Edit edit in edits)
        {
            if (edit.CountOffset < end || edit.DataOffset <= edit.CountOffset || edit.DataOffset > source.Length
                || edit.DataOffset - edit.CountOffset > 5 || edit.Count < 0 || edit.Count > source.Length - edit.DataOffset
                || edit.Padding is < 1 or > 3)
                throw new InvalidDataException("Invalid serialized byte-array repair span");
            int width = EncodeCount(checked(edit.Count + edit.Padding), encoded);
            length += width - (edit.DataOffset - edit.CountOffset) + edit.Padding;
            end = edit.DataOffset + edit.Count;
        }
        if (length is < 0 or > AnimationGuardPolicy.MaximumPapBytes)
            return new(AnimationRejectionKind.LimitExceeded, "Repaired tagfile exceeds the byte budget");

        result = new byte[(int)length];
        int read = 0, write = 0;
        foreach (Edit edit in edits)
        {
            int prefix = edit.CountOffset - read;
            source.Slice(read, prefix).CopyTo(result.AsSpan(write));
            write += prefix;
            int width = EncodeCount(edit.Count + edit.Padding, encoded);
            encoded[..width].CopyTo(result.AsSpan(write));
            write += width;
            source.Slice(edit.DataOffset, edit.Count).CopyTo(result.AsSpan(write));
            write += edit.Count + edit.Padding;
            read = edit.DataOffset + edit.Count;
        }
        source[read..].CopyTo(result.AsSpan(write));
        return null;
    }

    private static int EncodeCount(int count, Span<byte> output)
    {
        uint remaining = (uint)count;
        output[0] = (byte)((remaining & 63) << 1);
        remaining >>= 6;
        int at = 1;
        while (remaining != 0)
        {
            output[at - 1] |= 128;
            output[at++] = (byte)(remaining & 127);
            remaining >>= 7;
        }
        return at;
    }

}

