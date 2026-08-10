using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace LightlessSync.Services.Images;

internal enum ProfileImageKind
{
    Avatar,
    Banner
}

internal sealed record ProfileImageSource(byte[] OriginalBytes, byte[] PreviewBytes, int Width, int Height);

/// <summary> creates canonical profile images from an oriented source and normalized crop </summary>
internal static class ProfileImageProcessor
{
    public const int OutputMaxBytes = 2000 * 1024;

    public static Size GetTargetSize(ProfileImageKind kind)
        => kind switch
        {
            ProfileImageKind.Avatar => new Size(512, 512),
            ProfileImageKind.Banner => new Size(840, 260),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

    public static Task<byte[]> RenderAsync(
        ProfileImageSource source,
        ProfileImageCrop crop,
        ProfileImageKind kind,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Task.Run(() => Render(source, crop, kind, cancellationToken), cancellationToken);
    }

    internal static ProfileImageSource CreateSource(byte[] originalBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            DecoderOptions options = new() { MaxFrames = 1 };
            using Image<Rgba32> image = Image.Load<Rgba32>(options, originalBytes);
            image.Mutate(context => context.AutoOrient());
            int sourceWidth = image.Width;
            int sourceHeight = image.Height;
            if (sourceWidth > ProfileImageInput.PreviewMaxDimension
                || sourceHeight > ProfileImageInput.PreviewMaxDimension)
            {
                image.Mutate(context => context.Resize(new ResizeOptions
                {
                    Mode = ResizeMode.Max,
                    Size = new Size(ProfileImageInput.PreviewMaxDimension, ProfileImageInput.PreviewMaxDimension),
                    Sampler = KnownResamplers.Lanczos3,
                    PremultiplyAlpha = true
                }));
            }

            cancellationToken.ThrowIfCancellationRequested();
            byte[] previewBytes = EncodePng(image, cancellationToken);
            return new ProfileImageSource(originalBytes, previewBytes, sourceWidth, sourceHeight);
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
        {
            throw new InvalidDataException("Image data could not be decoded", ex);
        }
    }

    private static byte[] Render(
        ProfileImageSource source,
        ProfileImageCrop crop,
        ProfileImageKind kind,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DecoderOptions options = new() { MaxFrames = 1 };
        try
        {
            using Image<Rgba32> image = Image.Load<Rgba32>(options, source.OriginalBytes);
            image.Mutate(context => context.AutoOrient());

            Size target = GetTargetSize(kind);
            Rectangle sourceRectangle = crop.GetSourceRectangle(
                image.Width,
                image.Height,
                target.Width,
                target.Height);
            image.Mutate(context => context
                .Crop(sourceRectangle)
                .Resize(new ResizeOptions
                {
                    Mode = ResizeMode.Stretch,
                    Size = target,
                    Sampler = KnownResamplers.Lanczos3,
                    PremultiplyAlpha = true
                }));

            cancellationToken.ThrowIfCancellationRequested();
            byte[] output = EncodePng(image, cancellationToken);
            if (output.Length > OutputMaxBytes)
                throw new InvalidDataException($"Processed profile image exceeds {OutputMaxBytes} bytes");

            (int width, int height) = ImageAssetLoader.Validate(
                output,
                new ImageAssetLimits(OutputMaxBytes, target.Width, target.Height));
            if (width != target.Width || height != target.Height)
                throw new InvalidDataException("Processed profile image has unexpected dimensions");

            return output;
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
        {
            throw new InvalidDataException("Image data could not be processed", ex);
        }
    }

    private static byte[] EncodePng(Image<Rgba32> image, CancellationToken cancellationToken)
    {
        using MemoryStream stream = new();
        PngEncoder encoder = new()
        {
            BitDepth = PngBitDepth.Bit8,
            ColorType = PngColorType.RgbWithAlpha,
            CompressionLevel = PngCompressionLevel.Level6,
            FilterMethod = PngFilterMethod.Adaptive,
            SkipMetadata = true
        };
        image.Save(stream, encoder);
        cancellationToken.ThrowIfCancellationRequested();
        return stream.ToArray();
    }
}
