using LightlessSync.API.Dto.Profile;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;

namespace LightlessSync.Services.Images;

/// <summary> stores a constrained palette based portrait frame </summary>
internal sealed class PortraitFrameDesign
{
    public const int GridWidth = ProfilePortraitFrameDto.GridWidth;
    public const int GridHeight = ProfilePortraitFrameDto.GridHeight;
    public const int BorderDepth = ProfilePortraitFrameDto.BorderDepth;
    public const int PaletteColorCount = ProfilePortraitFrameDto.PaletteColorCount;

    private readonly byte[] _pixels = new byte[GridWidth * GridHeight];
    private readonly uint[] _palette = CreateDefaultPalette();
    private int _paintedPixelCount;

    public bool IsEmpty => _paintedPixelCount == 0;

    public byte GetPixel(int x, int y)
    {
        ValidateCell(x, y);
        return _pixels[GetIndex(x, y)];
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
            changed |= SetEditablePixel(GridWidth - 1 - x, y, value);
        if (mirrorVertical)
            changed |= SetEditablePixel(x, GridHeight - 1 - y, value);
        if (mirrorHorizontal && mirrorVertical)
            changed |= SetEditablePixel(GridWidth - 1 - x, GridHeight - 1 - y, value);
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
        Array.Clear(_pixels);
        _paintedPixelCount = 0;
    }

    public void Reset()
    {
        Clear();
        CreateDefaultPalette().CopyTo(_palette, 0);
    }

    public PortraitFrameSnapshot Capture()
        => new((byte[])_pixels.Clone(), (uint[])_palette.Clone());

    public ProfilePortraitFrameDto ToDto()
    {
        PortraitFrameSnapshot snapshot = Capture();
        return new ProfilePortraitFrameDto(snapshot.Pixels, snapshot.Palette);
    }

    public void Restore(ProfilePortraitFrameDto frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Pixels is null || frame.Palette is null)
            throw new ArgumentException("Portrait frame data is incomplete", nameof(frame));

        Restore(new PortraitFrameSnapshot(
            (byte[])frame.Pixels.Clone(),
            (uint[])frame.Palette.Clone()));
    }

    public void Restore(PortraitFrameSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Pixels is null
            || snapshot.Palette is null
            || snapshot.Pixels.Length != _pixels.Length
            || snapshot.Palette.Length != _palette.Length)
        {
            throw new ArgumentException("Portrait frame snapshot dimensions do not match", nameof(snapshot));
        }
        if (snapshot.Pixels.Any(value => value > PaletteColorCount))
            throw new ArgumentException("Portrait frame snapshot contains an invalid palette index", nameof(snapshot));
        for (int index = 0; index < snapshot.Pixels.Length; index++)
        {
            if (snapshot.Pixels[index] != 0
                && !IsEditableCell(index % GridWidth, index / GridWidth))
            {
                throw new ArgumentException("Portrait frame snapshot paints outside the editable border", nameof(snapshot));
            }
        }

        snapshot.Pixels.CopyTo(_pixels, 0);
        snapshot.Palette.CopyTo(_palette, 0);
        _paintedPixelCount = _pixels.Count(value => value != 0);
    }

    public bool Matches(PortraitFrameSnapshot snapshot)
        => _pixels.AsSpan().SequenceEqual(snapshot.Pixels)
           && _palette.AsSpan().SequenceEqual(snapshot.Palette);

    public static bool IsEditableCell(int x, int y)
        => x >= 0
           && x < GridWidth
           && y >= 0
           && y < GridHeight
           && (x < BorderDepth
               || x >= GridWidth - BorderDepth
               || y < BorderDepth
               || y >= GridHeight - BorderDepth);

    public static uint PackColor(byte red, byte green, byte blue, byte alpha = byte.MaxValue)
        => red | ((uint)green << 8) | ((uint)blue << 16) | ((uint)alpha << 24);

    private bool SetEditablePixel(int x, int y, byte value)
    {
        if (!IsEditableCell(x, y))
            return false;

        int index = GetIndex(x, y);
        byte previous = _pixels[index];
        if (previous == value)
            return false;

        _pixels[index] = value;
        if (previous == 0)
            _paintedPixelCount++;
        if (value == 0)
            _paintedPixelCount--;
        return true;
    }

    private static int GetIndex(int x, int y)
        => y * GridWidth + x;

    private static void ValidateCell(int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(x);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, GridWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(y);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(y, GridHeight);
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
        ];
}

internal sealed record PortraitFrameSnapshot(byte[] Pixels, uint[] Palette);

/// <summary> rasterizes a portrait frame design into a canonical transparent PNG </summary>
internal static class PortraitFrameRenderer
{
    public const int OutputWidth = 512;
    public const int OutputHeight = 768;
    private const int CellSize = OutputWidth / PortraitFrameDesign.GridWidth;

    public static byte[] RenderPng(PortraitFrameDesign design)
    {
        ArgumentNullException.ThrowIfNull(design);
        using Image<Rgba32> image = new(OutputWidth, OutputHeight, new Rgba32(0, 0, 0, 0));
        image.ProcessPixelRows(accessor =>
        {
            for (int gridY = 0; gridY < PortraitFrameDesign.GridHeight; gridY++)
            {
                for (int gridX = 0; gridX < PortraitFrameDesign.GridWidth; gridX++)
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
                    int outputX = gridX * CellSize;
                    int outputY = gridY * CellSize;
                    for (int row = 0; row < CellSize; row++)
                        accessor.GetRowSpan(outputY + row).Slice(outputX, CellSize).Fill(color);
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
        Rgba32[] source = new Rgba32[OutputWidth * OutputHeight];
        image.CopyPixelDataTo(source);
        image.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < OutputHeight; y++)
            {
                Span<Rgba32> row = accessor.GetRowSpan(y);
                for (int x = 0; x < OutputWidth; x++)
                {
                    if (source[y * OutputWidth + x].A != 0)
                        continue;

                    Rgba32 edgeColor = default;
                    for (int offsetY = -1; offsetY <= 1; offsetY++)
                    {
                        int sampleY = y + offsetY;
                        if ((uint)sampleY >= OutputHeight)
                            continue;

                        for (int offsetX = -1; offsetX <= 1; offsetX++)
                        {
                            int sampleX = x + offsetX;
                            if ((offsetX == 0 && offsetY == 0) || (uint)sampleX >= OutputWidth)
                                continue;

                            Rgba32 sample = source[sampleY * OutputWidth + sampleX];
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
