using System.Numerics;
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
        var current = source;

        try
        {
            while (current.Width > targetWidth || current.Height > targetHeight)
            {
                var nextWidth = Math.Max(targetWidth, Math.Max(blockMultiple, current.Width / 2));
                var nextHeight = Math.Max(targetHeight, Math.Max(blockMultiple, current.Height / 2));
                var nextPixelCount = checked(nextWidth * nextHeight);
                var nextOwner = (Rgba32*)NativeMemory.Alloc((nuint)nextPixelCount, (nuint)sizeof(Rgba32));
                try
                {
                    var next = new Span<Rgba32>(nextOwner, nextPixelCount);
                    for (var y = 0; y < nextHeight; y++)
                    {
                        var srcY = Math.Min(current.Height - 1, y * 2);
                        var nextRow = next.Slice(y * nextWidth, nextWidth);
                        for (var x = 0; x < nextWidth; x++)
                        {
                            var srcX = Math.Min(current.Width - 1, x * 2);
                            var rightX = Math.Min(current.Width - 1, srcX + 1);
                            var bottomY = Math.Min(current.Height - 1, srcY + 1);
                            nextRow[x] = DownscaleIndexBlock(
                                current.GetPixel(srcX, srcY),
                                current.GetPixel(rightX, srcY),
                                current.GetPixel(srcX, bottomY),
                                current.GetPixel(rightX, bottomY));
                        }
                    }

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

            var pixelCount = checked(current.Width * current.Height);
            currentOwner = (Rgba32*)NativeMemory.Alloc((nuint)pixelCount, (nuint)sizeof(Rgba32));
            var pixels = new Span<Rgba32>(currentOwner, pixelCount);
            current.CopyTo(pixels);
            return CreateScratchImage(pixels, current.Width, current.Height);
        }
        finally
        {
            NativeMemory.Free(currentOwner);
        }
    }

    private static ScratchImage CreateScratchImage(ReadOnlySpan<Rgba32> pixels, int width, int height)
    {
        var scratch = ScratchImage.FromRGBA(MemoryMarshal.AsBytes(pixels), width, height, out var creationInfo);
        return scratch.ThrowIfError(creationInfo);
    }

    private static Rgba32 DownscaleIndexBlock(in Rgba32 topLeft, in Rgba32 topRight, in Rgba32 bottomLeft, in Rgba32 bottomRight)
    {
        Span<Rgba32> ordered = stackalloc Rgba32[4]
        {
            bottomLeft,
            bottomRight,
            topRight,
            topLeft
        };

        Span<float> weights = stackalloc float[4];
        var symbols = QuantizeSymbols(ordered);
        AccumulateSampleWeights(
            new Vector4(symbols.Z, symbols.W, symbols.X, symbols.Y), weights, 2, 3, 0, 1);
        AccumulateSampleWeights(
            new Vector4(symbols.W, symbols.Z, symbols.Y, symbols.X), weights, 3, 2, 1, 0);
        AccumulateSampleWeights(
            new Vector4(symbols.Y, symbols.X, symbols.W, symbols.Z), weights, 1, 0, 3, 2);
        AccumulateSampleWeights(symbols, weights, 0, 1, 2, 3);
        return ordered[IndexOfMax(weights)];
    }

    private static void AccumulateSampleWeights(
        in Vector4 symbols,
        Span<float> weights,
        int order0,
        int order1,
        int order2,
        int order3)
    {
        var equality = BuildEquality(symbols, symbols.W);
        var selector = BuildSelector(equality, symbols);

        const uint lut = 0x00000C07u;

        if (((lut >> (int)selector) & 1u) != 0u)
        {
            weights[order3] += 1f;
            return;
        }

        if (selector == 3u)
        {
            equality = BuildEquality(symbols, symbols.Z);
        }

        var weight = ComputeWeight(equality);
        var factor = 1f / weight;

        var wW = equality.W * 0.5625f * factor;
        var wX = equality.X * 0.1875f * factor;
        var wZ = equality.Z * 0.1875f * factor;
        var wY = equality.Y * 0.0625f * factor;

        if (wW > 0f)
        {
            weights[order3] += wW;
        }

        if (wX > 0f)
        {
            weights[order0] += wX;
        }

        if (wZ > 0f)
        {
            weights[order2] += wZ;
        }

        if (wY > 0f)
        {
            weights[order1] += wY;
        }
    }

    private static Vector4 QuantizeSymbols(ReadOnlySpan<Rgba32> colors)
        => new(
            Quantize(colors[0].R / 255f),
            Quantize(colors[1].R / 255f),
            Quantize(colors[2].R / 255f),
            Quantize(colors[3].R / 255f));

    private static float Quantize(float value)
    {
        var clamped = Math.Clamp(value, 0f, 1f);
        return (MathF.Round(clamped * 16f) + 0.5f) / 16f;
    }

    private static Vector4 BuildEquality(in Vector4 symbols, float reference)
        => new(
            AreEqual(symbols.X, reference) ? 1f : 0f,
            AreEqual(symbols.Y, reference) ? 1f : 0f,
            AreEqual(symbols.Z, reference) ? 1f : 0f,
            AreEqual(symbols.W, reference) ? 1f : 0f);

    private static uint BuildSelector(in Vector4 equality, in Vector4 symbols)
    {
        uint selector = 1;
        if (equality.X > 0.5f) selector |= 4u;
        if (equality.Y > 0.5f) selector |= 8u;
        if (equality.Z > 0.5f) selector |= 16u;
        if (AreEqual(symbols.X, symbols.Z)) selector |= 2u;

        return selector;
    }

    private static float ComputeWeight(in Vector4 equality)
        => (equality.W * 0.5625f)
         + (equality.X * 0.1875f)
         + (equality.Z * 0.1875f)
         + (equality.Y * 0.0625f);

    private static int IndexOfMax(ReadOnlySpan<float> values)
    {
        var bestIndex = -1;
        var bestValue = 0f;

        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] > bestValue)
            {
                bestValue = values[i];
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    private static bool AreEqual(float a, float b) => MathF.Abs(a - b) <= 1e-5f;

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

        public void CopyTo(Span<Rgba32> destination)
        {
            for (var y = 0; y < Height; y++)
            {
                var row = destination.Slice(y * Width, Width);
                for (var x = 0; x < Width; x++)
                {
                    row[x] = GetPixel(x, y);
                }
            }
        }
    }
}
