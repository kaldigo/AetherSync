using System.Runtime.InteropServices;
using OtterTex;
using SixLabors.ImageSharp.PixelFormats;

// 
// Index upscaler code (converted/reversed for downscaling purposes) provided by Ny
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

internal static unsafe class IndexDownscaler
{
    public static ScratchImage DownscaleToScratch(
        ReadOnlySpan<byte> sourcePixels,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int blockMultiple)
    {
        const int bytesPerPixel = 4;
        var requiredLength = checked(sourceWidth * sourceHeight * bytesPerPixel);
        if (sourcePixels.Length < requiredLength)
        {
            throw new InvalidOperationException($"Index texture buffer shorter than expected ({sourcePixels.Length} < {requiredLength}).");
        }

        fixed (byte* source = sourcePixels)
        {
            return DownscaleToScratch(
                new PixelSource(source, sourceWidth * bytesPerPixel, sourceWidth, sourceHeight, TextureDirectColorLayout.Rgba32),
                targetWidth,
                targetHeight,
                blockMultiple);
        }
    }

    public static ScratchImage DownscaleToScratch(
        nint sourcePixels,
        int sourceRowPitch,
        DXGIFormat sourceFormat,
        int sourceWidth,
        int sourceHeight,
        int targetWidth,
        int targetHeight,
        int blockMultiple)
    {
        const int bytesPerPixel = 4;
        if (sourcePixels == nint.Zero
            || sourceWidth <= 0
            || sourceHeight <= 0
            || sourceRowPitch < checked(sourceWidth * bytesPerPixel)
            || !TextureDirectColorHelper.TryGetDirect32BitLayout(sourceFormat, out var layout))
        {
            throw new InvalidOperationException($"Cannot read direct 32 bit index source format {sourceFormat}.");
        }

        return DownscaleToScratch(
            new PixelSource((byte*)sourcePixels, sourceRowPitch, sourceWidth, sourceHeight, layout),
            targetWidth,
            targetHeight,
            blockMultiple);
    }

    private static ScratchImage DownscaleToScratch(
        PixelSource source,
        int targetWidth,
        int targetHeight,
        int blockMultiple)
    {
        Rgba32* currentOwner = null;
        ScratchImage? output = null;
        var current = source;

        try
        {
            while (current.Width > targetWidth || current.Height > targetHeight)
            {
                var nextWidth = Math.Max(targetWidth, Math.Max(blockMultiple, current.Width / 2));
                var nextHeight = Math.Max(targetHeight, Math.Max(blockMultiple, current.Height / 2));
                var nextPixelCount = checked(nextWidth * nextHeight);
                if (nextWidth == current.Width / 2
                    && nextHeight == current.Height / 2
                    && nextWidth == (long)targetWidth * 2
                    && nextHeight == (long)targetHeight * 2
                    && targetWidth >= blockMultiple
                    && targetHeight >= blockMultiple)
                {
                    output = ScratchImage.Initialize2D(DXGIFormat.R8G8B8A8UNorm, targetWidth, targetHeight, 1, 1);
                    var image = output.GetImage(0, 0, 0);
                    DownscaleFinalTwoPasses(current, (byte*)image.Pixels, image.RowPitch, targetWidth, targetHeight);
                    return output;
                }

                if (nextWidth == targetWidth && nextHeight == targetHeight)
                {
                    output = ScratchImage.Initialize2D(DXGIFormat.R8G8B8A8UNorm, nextWidth, nextHeight, 1, 1);
                    var image = output.GetImage(0, 0, 0);
                    DownscalePixels(current, (byte*)image.Pixels, image.RowPitch, nextWidth, nextHeight);
                    return output;
                }

                var nextOwner = (Rgba32*)NativeMemory.Alloc((nuint)nextPixelCount, (nuint)sizeof(Rgba32));
                try
                {
                    DownscalePixels(current, (byte*)nextOwner, nextWidth * sizeof(Rgba32), nextWidth, nextHeight);

                    NativeMemory.Free(currentOwner);
                    currentOwner = nextOwner;
                    nextOwner = null;
                    current = new PixelSource((byte*)currentOwner, nextWidth * sizeof(Rgba32), nextWidth, nextHeight, TextureDirectColorLayout.Rgba32);
                }
                finally
                {
                    NativeMemory.Free(nextOwner);
                }
            }

            if (current.IsContiguousRgba)
            {
                return CreateScratchImage(current.AsSpan(), current.Width, current.Height);
            }

            _ = checked(current.Width * current.Height);
            output = ScratchImage.Initialize2D(DXGIFormat.R8G8B8A8UNorm, current.Width, current.Height, 1, 1);
            var outputImage = output.GetImage(0, 0, 0);
            current.CopyTo((byte*)outputImage.Pixels, outputImage.RowPitch);
            return output;
        }
        catch
        {
            output?.Dispose();
            throw;
        }
        finally
        {
            NativeMemory.Free(currentOwner);
        }
    }

    private static void DownscalePixels(PixelSource source, byte* destination, int rowPitch, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            var srcY = Math.Min(source.Height - 1, y * 2);
            var row = new Span<Rgba32>(destination + (y * rowPitch), width);
            for (var x = 0; x < width; x++)
            {
                var srcX = Math.Min(source.Width - 1, x * 2);
                var rightX = Math.Min(source.Width - 1, srcX + 1);
                var bottomY = Math.Min(source.Height - 1, srcY + 1);
                row[x] = DownscaleIndexBlock(
                    source.GetPixel(srcX, srcY),
                    source.GetPixel(rightX, srcY),
                    source.GetPixel(srcX, bottomY),
                    source.GetPixel(rightX, bottomY));
            }
        }
    }

    private static void DownscaleFinalTwoPasses(PixelSource source, byte* destination, int rowPitch, int width, int height)
    {
        for (var y = 0; y < height; y++)
        {
            var srcY = y * 4;
            var row = new Span<Rgba32>(destination + (y * rowPitch), width);
            for (var x = 0; x < width; x++)
            {
                var srcX = x * 4;
                Rgba32 topLeft = DownscaleIndexBlock(
                    source.GetPixel(srcX, srcY),
                    source.GetPixel(srcX + 1, srcY),
                    source.GetPixel(srcX, srcY + 1),
                    source.GetPixel(srcX + 1, srcY + 1));
                Rgba32 topRight = DownscaleIndexBlock(
                    source.GetPixel(srcX + 2, srcY),
                    source.GetPixel(srcX + 3, srcY),
                    source.GetPixel(srcX + 2, srcY + 1),
                    source.GetPixel(srcX + 3, srcY + 1));
                Rgba32 bottomLeft = DownscaleIndexBlock(
                    source.GetPixel(srcX, srcY + 2),
                    source.GetPixel(srcX + 1, srcY + 2),
                    source.GetPixel(srcX, srcY + 3),
                    source.GetPixel(srcX + 1, srcY + 3));
                Rgba32 bottomRight = DownscaleIndexBlock(
                    source.GetPixel(srcX + 2, srcY + 2),
                    source.GetPixel(srcX + 3, srcY + 2),
                    source.GetPixel(srcX + 2, srcY + 3),
                    source.GetPixel(srcX + 3, srcY + 3));
                row[x] = DownscaleIndexBlock(topLeft, topRight, bottomLeft, bottomRight);
            }
        }
    }

    private static ScratchImage CreateScratchImage(ReadOnlySpan<Rgba32> pixels, int width, int height)
    {
        var scratch = ScratchImage.FromRGBA(MemoryMarshal.AsBytes(pixels), width, height, out var creationInfo);
        return scratch.ThrowIfError(creationInfo);
    }

    internal static Rgba32 DownscaleIndexBlock(in Rgba32 topLeft, in Rgba32 topRight, in Rgba32 bottomLeft, in Rgba32 bottomRight)
    {
        int left = (bottomLeft.R + 8) >> 4;
        int right = (bottomRight.R + 8) >> 4;
        int upperRight = (topRight.R + 8) >> 4;
        int upperLeft = (topLeft.R + 8) >> 4;

        return right == upperLeft && left != upperRight ? bottomRight : bottomLeft;
    }

    private readonly ref struct PixelSource
    {
        private readonly byte* _pixels;
        private readonly int _rowPitch;
        private readonly TextureDirectColorLayout _layout;

        public PixelSource(byte* pixels, int rowPitch, int width, int height, TextureDirectColorLayout layout)
        {
            _pixels = pixels;
            _rowPitch = rowPitch;
            _layout = layout;
            Width = width;
            Height = height;
        }

        public int Width { get; }
        public int Height { get; }
        public bool IsContiguousRgba
            => _layout == TextureDirectColorLayout.Rgba32 && _rowPitch == Width * sizeof(Rgba32);

        public Rgba32 GetPixel(int x, int y)
        {
            var pixel = _pixels + (y * _rowPitch) + (x * sizeof(Rgba32));
            return _layout switch
            {
                TextureDirectColorLayout.Rgba32 => *(Rgba32*)pixel,
                TextureDirectColorLayout.Bgra32 => new Rgba32(pixel[2], pixel[1], pixel[0], pixel[3]),
                TextureDirectColorLayout.Bgrx32 => new Rgba32(pixel[2], pixel[1], pixel[0], byte.MaxValue),
                _ => default,
            };
        }

        public ReadOnlySpan<Rgba32> AsSpan()
            => new(_pixels, checked(Width * Height));

        public void CopyTo(byte* destination, int rowPitch)
        {
            for (var y = 0; y < Height; y++)
            {
                var row = new Span<Rgba32>(destination + (y * rowPitch), Width);
                for (var x = 0; x < Width; x++)
                {
                    row[x] = GetPixel(x, y);
                }
            }
        }
    }
}
