using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private sealed class CompressionInputLease : IDisposable
    {
        private readonly ScratchImage? _ownedInput;

        public CompressionInputLease(ScratchImage input, ScratchImage? ownedInput)
        {
            Input = input;
            _ownedInput = ownedInput;
        }

        public ScratchImage Input { get; }

        public void Dispose()
            => _ownedInput?.Dispose();
    }

    private static CompressionInputLease PrepareCompressionInput(
        ScratchImage source,
        ref TextureTelemetryData telemetry)
    {
        if (TextureDirectColorHelper.IsDirect32BitFormat(source.Meta.Format))
        {
            return new CompressionInputLease(source, null);
        }

        var convertStart = TextureProcessingTelemetry.BeginStage();
        var converted = source.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Convert, convertStart);
        return new CompressionInputLease(converted, converted);
    }

    private static bool CanUseCompressionInputDirectly(DXGIFormat format)
        => format is DXGIFormat.R8G8B8A8UNorm
            or DXGIFormat.B8G8R8A8UNorm
            or DXGIFormat.B8G8R8X8UNorm;
}
