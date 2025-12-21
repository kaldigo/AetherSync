
namespace LightlessSync.Services.TextureCompression;

public sealed record TextureCompressionRequest(
    string PrimaryFilePath,
    IReadOnlyList<string> DuplicateFilePaths,
    TextureCompressionTarget Target);
