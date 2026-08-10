namespace LightlessSync.Services.Images;

/// <summary> reads and prepares bounded local input for the profile image editor </summary>
internal static class ProfileImageInput
{
    public const int PreviewMaxDimension = 2048;
    private const int MaxSourceBytes = 16 * 1024 * 1024;
    private const int MaxSourceDimension = 4096;
    private const long MaxSourcePixels = 4096L * 4096L;

    public static ImageAssetLimits PreviewLimits { get; } = new(20 * 1024 * 1024, PreviewMaxDimension, PreviewMaxDimension);

    public static async Task<ProfileImageSource> ReadAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();

        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxSourceBytes)
            throw new InvalidDataException($"Image input exceeds {MaxSourceBytes} bytes");

        byte[] bytes = await ImageAssetLoader.ReadBoundedAsync(
            stream,
            MaxSourceBytes,
            cancellationToken).ConfigureAwait(false);
        (int width, int height) = ImageAssetLoader.Validate(
            bytes,
            new ImageAssetLimits(MaxSourceBytes, MaxSourceDimension, MaxSourceDimension));
        if ((long)width * height > MaxSourcePixels)
            throw new InvalidDataException($"Image dimensions {width}x{height} exceed the decoded pixel limit");

        return await Task.Run(
            () => ProfileImageProcessor.CreateSource(bytes, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }
}
