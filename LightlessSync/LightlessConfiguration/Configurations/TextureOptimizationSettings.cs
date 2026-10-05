namespace LightlessSync.LightlessConfiguration.Configurations;

public static class TextureOptimizationDefaults
{
    public const bool EnableTextureDownscale = false;
    public const int TextureDownscaleMaxDimension = 2048;
    public const int MinTextureDimension = 4;
    public const int MaxTextureDimension = 8192;
    public const bool OnlyDownscaleUncompressedTextures = true;
    public const bool EnableUncompressedTextureCompression = false;
    public const bool SkipUncompressedTextureCompressionMipMaps = false;
    public const bool KeepOriginalTextureFiles = false;
    public const bool SkipPreferredPairs = true;
    public const bool OptimizeTexturesBeforeApply = false;

    public static int ResolveMaxDimension(int configuredDimension)
    {
        return configuredDimension <= 0
            ? TextureDownscaleMaxDimension
            : Math.Clamp(configuredDimension, MinTextureDimension, MaxTextureDimension);
    }
}
