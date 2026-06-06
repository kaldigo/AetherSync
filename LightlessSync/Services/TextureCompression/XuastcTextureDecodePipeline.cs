using ASCF;
using LightlessSync.FileFormats.Ascf;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

public sealed class XuastcTextureDecodePipeline
{
    private static ReadOnlySpan<byte> Ktx2Magic =>
    [
        0xAB, 0x4B, 0x54, 0x58, 0x20, 0x32, 0x30, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A
    ];

    private readonly ILogger<XuastcTextureDecodePipeline> _logger;

    public XuastcTextureDecodePipeline(ILogger<XuastcTextureDecodePipeline> logger)
    {
        _logger = logger;
    }

    public bool IsAvailable(out string? failureReason)
        => XuastcNativeModule.TryGetBindings(out _, out failureReason);

    public async Task<XuastcTextureDecodeResult> TryDecodeAscfToTexFileAsync(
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
            _logger.LogDebug(ex, "Rejected XUASTC derived texture payload because the ASCF file is invalid");
            return XuastcTextureDecodeResult.Failed("invalid ASCF payload");
        }

        if (!LooksLikeKtx2(ktx2))
        {
            return XuastcTextureDecodeResult.Failed("decoded payload is not KTX2");
        }

        if (!XuastcNativeModule.TryTranscodeKtx2ToBc7Scratch(ktx2, out var texture, out var failureReason)
            || texture is null)
        {
            return XuastcTextureDecodeResult.Failed(failureReason ?? "native transcode failed");
        }

        using (texture)
        {
            TexFileHelper.Save(outputTexPath, texture);
        }

        _logger.LogTrace(
            "Decoded XUASTC derived texture payload ({Profile}, {Bytes} bytes) to {Path}",
            string.IsNullOrWhiteSpace(profile) ? "default" : profile,
            ktx2.Length,
            outputTexPath);
        return XuastcTextureDecodeResult.Success(ktx2.Length);
    }

    private static bool LooksLikeKtx2(ReadOnlySpan<byte> bytes)
        => bytes.StartsWith(Ktx2Magic);
}

public readonly record struct XuastcTextureDecodeResult(bool Succeeded, int Ktx2Bytes, string? FailureReason)
{
    public static XuastcTextureDecodeResult Success(int ktx2Bytes)
        => new(true, ktx2Bytes, null);

    public static XuastcTextureDecodeResult Failed(string failureReason)
        => new(false, 0, failureReason);
}
