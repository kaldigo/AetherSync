using System.Runtime.InteropServices;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

internal enum TextureDirectColorLayout
{
    Rgba32,
    Bgra32,
    Bgrx32,
}

internal static class TextureDirectColorHelper
{
    public static bool IsDirect32BitFormat(DXGIFormat format)
        => TryGetDirect32BitLayout(format, out _);

    public static bool TryGetDirect32BitLayout(DXGIFormat format, out TextureDirectColorLayout layout)
    {
        switch (format)
        {
            case DXGIFormat.R8G8B8A8UNorm:
                layout = TextureDirectColorLayout.Rgba32;
                return true;
            case DXGIFormat.B8G8R8A8UNorm:
                layout = TextureDirectColorLayout.Bgra32;
                return true;
            case DXGIFormat.B8G8R8X8UNorm:
                layout = TextureDirectColorLayout.Bgrx32;
                return true;
            default:
                layout = default;
                return false;
        }
    }

    public static uint[] PackToRgbaWords(ReadOnlySpan<byte> sourcePixels, DXGIFormat format)
    {
        if (!TryGetDirect32BitLayout(format, out var layout))
        {
            throw new InvalidOperationException($"Direct 32-bit texture format {format} is not supported.");
        }

        return PackToRgbaWords(sourcePixels, layout);
    }

    public static unsafe bool TryCopyToContiguousRgbaBytes(
        nint sourcePixels,
        int sourceRowPitch,
        int width,
        int height,
        DXGIFormat format,
        Span<byte> destination)
    {
        if (!TryGetDirect32BitLayout(format, out var layout))
        {
            return false;
        }

        const int bytesPerPixel = 4;
        if (sourcePixels == nint.Zero
            || sourceRowPitch < width * bytesPerPixel
            || width <= 0
            || height <= 0)
        {
            return false;
        }

        var requiredLength = checked(width * height * bytesPerPixel);
        if (destination.Length < requiredLength)
        {
            return false;
        }

        var sourceBase = (byte*)sourcePixels;
        for (var y = 0; y < height; y++)
        {
            var sourceRow = new ReadOnlySpan<byte>(sourceBase + (y * sourceRowPitch), width * bytesPerPixel);
            var destinationRow = destination.Slice(y * width * bytesPerPixel, width * bytesPerPixel);

            if (layout == TextureDirectColorLayout.Rgba32)
            {
                sourceRow.CopyTo(destinationRow);
                continue;
            }

            for (var x = 0; x < width; x++)
            {
                var sourceOffset = x * bytesPerPixel;
                var destinationOffset = sourceOffset;
                destinationRow[destinationOffset] = sourceRow[sourceOffset + 2];
                destinationRow[destinationOffset + 1] = sourceRow[sourceOffset + 1];
                destinationRow[destinationOffset + 2] = sourceRow[sourceOffset];
                destinationRow[destinationOffset + 3] = layout == TextureDirectColorLayout.Bgrx32
                    ? byte.MaxValue
                    : sourceRow[sourceOffset + 3];
            }
        }

        return true;
    }

    private static uint[] PackToRgbaWords(ReadOnlySpan<byte> sourcePixels, TextureDirectColorLayout layout)
    {
        const int bytesPerPixel = 4;
        if (sourcePixels.Length % bytesPerPixel != 0)
        {
            throw new InvalidOperationException("Direct color buffer length must be divisible by 4.");
        }

        var pixelCount = sourcePixels.Length / bytesPerPixel;
        var packed = new uint[pixelCount];

        if (layout == TextureDirectColorLayout.Rgba32)
        {
            sourcePixels.CopyTo(MemoryMarshal.AsBytes(packed.AsSpan()));
            return packed;
        }

        for (var i = 0; i < pixelCount; i++)
        {
            var byteOffset = i * bytesPerPixel;
            var blue = sourcePixels[byteOffset];
            var green = sourcePixels[byteOffset + 1];
            var red = sourcePixels[byteOffset + 2];
            var alpha = layout == TextureDirectColorLayout.Bgrx32
                ? byte.MaxValue
                : sourcePixels[byteOffset + 3];
            packed[i] = red
                | ((uint)green << 8)
                | ((uint)blue << 16)
                | ((uint)alpha << 24);
        }

        return packed;
    }
}
