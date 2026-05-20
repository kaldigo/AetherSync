namespace LightlessSync.FileFormats.Lls2;

internal static class Lls2FileFormat
{
    public const int Magic = 0x32534C4C; // LLS2
    public const int Version = 1;
    public const int HeaderSize = 16;
    public const int ChunkHeaderSize = 8;
    public const int MaxRawChunkBytes = 1024 * 1024;
    public const int MaxRawFileBytes = 512 * 1024 * 1024;
}
