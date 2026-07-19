using ASCF;
using LightlessSync.FileFormats.Ascf;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

public sealed class Xubc7TextureDecodePipeline
{
    private static ReadOnlySpan<byte> Ktx2Magic =>
    [
        0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A
    ];

    private readonly ILogger<Xubc7TextureDecodePipeline> _logger;

    public Xubc7TextureDecodePipeline(ILogger<Xubc7TextureDecodePipeline> logger)
    {
        _logger = logger;
    }

    public bool IsAvailable(out string? failureReason)
        => Xubc7NativeModule.TryGetBindings(out _, out failureReason);

    public async Task<Xubc7TextureDecodeResult> TryDecodeAscfToTexFileAsync(
        string encodedAscfPath,
        string outputTexPath,
        string profile,
        CancellationToken token)
    {
        byte[] ktx2;
        try
        {
            ktx2 = await AscfFileReader
                .DecodeFileToArrayAsync(encodedAscfPath, ClientAscfOptions.Reader, token)
                .ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogDebug(ex, "Rejected XUBC7 derived texture payload because the ASCF file is invalid");
            return Xubc7TextureDecodeResult.Failed("invalid ASCF payload");
        }

        if (!LooksLikeKtx2(ktx2))
        {
            return Xubc7TextureDecodeResult.Failed("decoded payload is not KTX2");
        }

        if (!Xubc7NativeModule.TryTranscodeKtx2ToBc7Scratch(ktx2, out var texture, out var failureReason)
            || texture is null)
        {
            return Xubc7TextureDecodeResult.Failed(failureReason ?? "native transcode failed");
        }

        using (texture)
        {
            TexFileHelper.Save(outputTexPath, texture);
        }

        _logger.LogTrace(
            "Decoded XUBC7 derived texture payload ({Profile}, {Bytes} bytes) to {Path}",
            string.IsNullOrWhiteSpace(profile) ? "default" : profile,
            ktx2.Length,
            outputTexPath);
        return Xubc7TextureDecodeResult.Success(ktx2.Length);
    }

    private static bool LooksLikeKtx2(ReadOnlySpan<byte> bytes)
        => bytes.StartsWith(Ktx2Magic);
}

public readonly record struct Xubc7TextureDecodeResult(bool Succeeded, int Ktx2Bytes, string? FailureReason)
{
    public static Xubc7TextureDecodeResult Success(int ktx2Bytes)
        => new(true, ktx2Bytes, null);

    public static Xubc7TextureDecodeResult Failed(string failureReason)
        => new(false, 0, failureReason);
}
