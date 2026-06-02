namespace LightlessSync.LightlessConfiguration.Configurations;

public static class TextureOptimizationDefaults
{
    public const bool EnableNonIndexTextureMipTrim = false;
    public const bool EnableIndexTextureDownscale = false;
    public const int TextureDownscaleMaxDimension = 2048;
    public const bool OnlyDownscaleUncompressedTextures = true;
    public const bool EnableUncompressedTextureCompression = false;
    public const bool EnableGpuTextureProcessing = false;
    public const bool SkipUncompressedTextureCompressionMipMaps = false;
    public const bool KeepOriginalTextureFiles = false;
    public const bool SkipPreferredPairs = true;
    public const bool OptimizeTexturesBeforeApply = false;
}
