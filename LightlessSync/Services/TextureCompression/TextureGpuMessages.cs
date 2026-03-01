namespace LightlessSync.Services.TextureCompression;

internal static class TextureGpuMessages
{
    public const string Backend = "gpu";
    public const string NoteMergedStages = "upload/dispatch/readback are merged inside GPU compress";

    public const string OperationCompress = "compress";
    public const string OperationCompressScratch = "compress scratch";
    public const string OperationIndexDownscale = "index downscale";
    public const string OperationMipTrim = "mip trim";
    public const string OperationChannelSwizzle = "channel swizzle";
    public const string OperationSaveConvertCompress = "save convert compress";

    public const string FallbackIndexDownscale = "GPU index downscale failed, using CPU fallback.";
    public const string FallbackMipTrim = "GPU mip trim failed, using CPU fallback.";
    public const string FallbackFormatConvert = "GPU format conversion failed, using CPU convert.";
    public const string FallbackSaveConvert = "GPU convert for downscale save failed, using CPU convert.";
    public const string FallbackMipGeneration = "GPU mip generation failed, using CPU fallback.";

    public static string BuildTextureConversionFallback(string outputPath)
        => $"GPU texture conversion failed for {outputPath}, trying CPU conversion.";

    public static string BuildScratchConversionFallback(string outputPath)
        => $"GPU scratch texture conversion failed for {outputPath}.";
}
