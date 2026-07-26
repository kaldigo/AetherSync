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
