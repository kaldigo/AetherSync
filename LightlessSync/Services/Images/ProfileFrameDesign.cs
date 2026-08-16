using LightlessSync.API.Dto.Profile;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace LightlessSync.Services.Images;

/// <summary> stores a constrained palette based profile frame </summary>
internal sealed class ProfileFrameDesign
{
    public const int PaletteColorCount = ProfileFrameDto.PaletteColorCount;

    private readonly byte[] _borderPixels;
    private readonly uint[] _palette = CreateDefaultPalette();
    private int _paintedPixelCount;

    public ProfileFrameDesign(ProfileFrameKind kind)
    {
        Kind = kind;
        Spec = ProfileFrameSpec.Get(kind);
        _borderPixels = new byte[Spec.BorderPixelCount];
    }

    public ProfileFrameKind Kind { get; }
    public ProfileFrameSpec Spec { get; }
    public bool IsEmpty => _paintedPixelCount == 0;

    public byte GetPixel(int x, int y)
    {
        ValidateCell(x, y);
        return Spec.TryGetBorderPixelIndex(x, y, out int index) ? _borderPixels[index] : (byte)0;
    }

    public uint GetPaletteColor(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PaletteColorCount);
        return _palette[index];
    }

    public bool SetPaletteColor(int index, uint color)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PaletteColorCount);
        if (_palette[index] == color)
            return false;

        _palette[index] = color;
        return true;
    }

    public bool SetPixel(int x, int y, byte value, bool mirrorHorizontal = false, bool mirrorVertical = false)
    {
        ValidatePixelValue(value);
        bool changed = SetEditablePixel(x, y, value);
        if (mirrorHorizontal)
            changed |= SetEditablePixel(Spec.GridWidth - 1 - x, y, value);
        if (mirrorVertical)
            changed |= SetEditablePixel(x, Spec.GridHeight - 1 - y, value);
        if (mirrorHorizontal && mirrorVertical)
            changed |= SetEditablePixel(Spec.GridWidth - 1 - x, Spec.GridHeight - 1 - y, value);
        return changed;
    }

    public bool DrawLine(
        int startX,
        int startY,
        int endX,
        int endY,
        byte value,
        bool mirrorHorizontal = false,
        bool mirrorVertical = false)
    {
        ValidateCell(startX, startY);
        ValidateCell(endX, endY);
        ValidatePixelValue(value);

        int x = startX;
        int y = startY;
        int deltaX = Math.Abs(endX - startX);
        int stepX = startX < endX ? 1 : -1;
        int deltaY = -Math.Abs(endY - startY);
        int stepY = startY < endY ? 1 : -1;
        int error = deltaX + deltaY;
        bool changed = false;

        while (true)
        {
            changed |= SetPixel(x, y, value, mirrorHorizontal, mirrorVertical);
            if (x == endX && y == endY)
                return changed;

            int doubledError = error * 2;
            if (doubledError >= deltaY)
            {
                error += deltaY;
                x += stepX;
            }
            if (doubledError <= deltaX)
            {
                error += deltaX;
                y += stepY;
            }
        }
    }

    public void Clear()
    {
        Array.Clear(_borderPixels);
        _paintedPixelCount = 0;
    }

    public void Reset()
    {
        Clear();
        CreateDefaultPalette().CopyTo(_palette, 0);
    }

    public ProfileFrameSnapshot Capture()
        => new((byte[])_borderPixels.Clone(), (uint[])_palette.Clone());

    public ProfileFrameDto ToDto()
    {
        ProfileFrameSnapshot snapshot = CaptureCanonical();
        return new ProfileFrameDto(snapshot.BorderPixels, snapshot.Palette);
    }

    public void Restore(ProfileFrameDto frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.BorderPixels is null || frame.Palette is null)
            throw new ArgumentException("Profile frame data is incomplete", nameof(frame));

        Restore(new ProfileFrameSnapshot(
            (byte[])frame.BorderPixels.Clone(),
            (uint[])frame.Palette.Clone()));
    }

    public void Restore(ProfileFrameSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.BorderPixels is null
            || snapshot.Palette is null
            || snapshot.BorderPixels.Length != _borderPixels.Length
            || snapshot.Palette.Length != _palette.Length)
        {
            throw new ArgumentException("Profile frame snapshot dimensions do not match", nameof(snapshot));
        }
        if (snapshot.BorderPixels.Any(value => value > PaletteColorCount))
            throw new ArgumentException("Profile frame snapshot contains an invalid palette index", nameof(snapshot));

        snapshot.BorderPixels.CopyTo(_borderPixels, 0);
        snapshot.Palette.CopyTo(_palette, 0);
        _paintedPixelCount = _borderPixels.Count(value => value != 0);
    }

    public bool Matches(ProfileFrameSnapshot snapshot)
        => _borderPixels.AsSpan().SequenceEqual(snapshot.BorderPixels)
           && _palette.AsSpan().SequenceEqual(snapshot.Palette);

    public static uint PackColor(byte red, byte green, byte blue, byte alpha = byte.MaxValue)
        => red | ((uint)green << 8) | ((uint)blue << 16) | ((uint)alpha << 24);

    private ProfileFrameSnapshot CaptureCanonical()
    {
        byte[] borderPixels = (byte[])_borderPixels.Clone();
        uint[] palette = new uint[PaletteColorCount];
        for (int index = 0; index < borderPixels.Length; index++)
        {
            byte paletteIndex = borderPixels[index];
            if (paletteIndex == 0)
                continue;

            uint color = _palette[paletteIndex - 1];
            if ((color >> 24) == 0)
                borderPixels[index] = 0;
            else
                palette[paletteIndex - 1] = color;
        }

        return new ProfileFrameSnapshot(borderPixels, palette);
    }

    private bool SetEditablePixel(int x, int y, byte value)
    {
        if (!Spec.TryGetBorderPixelIndex(x, y, out int index))
            return false;

        byte previous = _borderPixels[index];
        if (previous == value)
            return false;

        _borderPixels[index] = value;
        if (previous == 0)
            _paintedPixelCount++;
        if (value == 0)
            _paintedPixelCount--;
        return true;
    }

    private void ValidateCell(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, Spec.GridWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, Spec.GridHeight);
    }

    private static void ValidatePixelValue(byte value)
    {
        if (value > PaletteColorCount)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    private static uint[] CreateDefaultPalette()
        =>
        [
            PackColor(255, 255, 255),
            PackColor(22, 22, 26),
            PackColor(181, 144, 255),
            PackColor(255, 168, 208),
            PackColor(132, 206, 255),
            PackColor(120, 226, 181),
            PackColor(255, 222, 120),
            PackColor(255, 142, 112),
            PackColor(225, 225, 235),
            PackColor(118, 101, 150),
            PackColor(92, 70, 122),
            PackColor(73, 58, 91),
            PackColor(52, 43, 65),
            PackColor(255, 255, 255, 192),
            PackColor(181, 144, 255, 160),
            PackColor(22, 22, 26, 160),
            PackColor(235, 84, 92),
            PackColor(242, 151, 64),
            PackColor(156, 221, 92),
            PackColor(74, 201, 192),
            PackColor(92, 220, 242),
            PackColor(92, 132, 242),
            PackColor(103, 90, 218),
            PackColor(218, 90, 199),
            PackColor(235, 103, 151),
            PackColor(145, 96, 73),
            PackColor(204, 166, 121),
            PackColor(128, 55, 66),
            PackColor(48, 105, 82),
            PackColor(47, 72, 125),
            PackColor(112, 118, 130),
            PackColor(64, 68, 78),
        ];
}

internal sealed record ProfileFrameSnapshot(byte[] BorderPixels, uint[] Palette);

/// <summary> rasterizes a profile frame design into a transparent PNG </summary>
internal static class ProfileFrameRenderer
{
    public static byte[] RenderPng(ProfileFrameDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        ProfileFrameSpec spec = design.Spec;
        using Image<Rgba32> image = new(spec.OutputWidth, spec.OutputHeight, new Rgba32(0, 0, 0, 0));
        image.ProcessPixelRows(accessor =>
        {
            for (int gridY = 0; gridY < spec.GridHeight; gridY++)
            {
                for (int gridX = 0; gridX < spec.GridWidth; gridX++)
                {
                    byte pixel = design.GetPixel(gridX, gridY);
                    if (pixel == 0)
                        continue;

                    uint packed = design.GetPaletteColor(pixel - 1);
                    Rgba32 color = new(
                        (byte)packed,
                        (byte)(packed >> 8),
                        (byte)(packed >> 16),
                        (byte)(packed >> 24));
                    int outputX = gridX * spec.RenderCellSize;
                    int outputY = gridY * spec.RenderCellSize;
                    for (int row = 0; row < spec.RenderCellSize; row++)
                    {
                        accessor.GetRowSpan(outputY + row)
                            .Slice(outputX, spec.RenderCellSize)
                            .Fill(color);
                    }
                }
            }
        });
        BleedTransparentEdgeColors(image);

        using MemoryStream stream = new();
        image.Save(stream, new PngEncoder
        {
            BitDepth = PngBitDepth.Bit8,
            ColorType = PngColorType.RgbWithAlpha,
            CompressionLevel = PngCompressionLevel.Level6,
            FilterMethod = PngFilterMethod.Adaptive,
            SkipMetadata = true
        });
        return stream.ToArray();
    }

    private static void BleedTransparentEdgeColors(Image<Rgba32> image)
    {
        Rgba32[] source = new Rgba32[image.Width * image.Height];
        image.CopyPixelDataTo(source);
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < image.Height; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < image.Width; x++)
                {
                    if (source[y * image.Width + x].A != 0)
                        continue;

                    Rgba32 edgeColor = default;
                    for (int offsetY = -1; offsetY <= 1; offsetY++)
                    {
                        int sampleY = y + offsetY;
                        if ((uint)sampleY >= image.Height)
                            continue;

                        for (int offsetX = -1; offsetX <= 1; offsetX++)
                        {
                            int sampleX = x + offsetX;
                            if ((offsetX == 0 && offsetY == 0) || (uint)sampleX >= image.Width)
                                continue;

                            Rgba32 sample = source[sampleY * image.Width + sampleX];
                            if (sample.A > edgeColor.A)
                                edgeColor = sample;
                        }
                    }

                    if (edgeColor.A != 0)
                        row[x] = new Rgba32(edgeColor.R, edgeColor.G, edgeColor.B, 0);
                }
            }
        });
    }
}
