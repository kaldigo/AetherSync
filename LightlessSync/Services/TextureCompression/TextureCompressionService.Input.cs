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

    private CompressionInputLease PrepareCompressionInput(
        ScratchImage source,
        ref TextureTelemetryData telemetry,
        int? restoredMipLevels,
        CancellationToken token)
    {
        if (TextureDirectColorHelper.IsDirect32BitFormat(source.Meta.Format))
        {
            return new CompressionInputLease(source, null);
        }

        ScratchImage? restoredChain = null;
        ScratchImage? converted = null;
        try
        {
            if (restoredMipLevels is > 1)
            {
                var mipStart = TextureProcessingTelemetry.BeginStage();
                restoredChain = CreateCompressionMipChain(source, restoredMipLevels.Value,
                    forceNonWic: true, token);
                TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.MipGeneration, mipStart);
            }

            token.ThrowIfCancellationRequested();
            var convertStart = TextureProcessingTelemetry.BeginStage();
            (restoredChain ?? source).GetRGBA(out converted).ThrowIfError();
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Convert, convertStart);
            token.ThrowIfCancellationRequested();
            return new CompressionInputLease(converted, converted);
        }
        catch
        {
            converted?.Dispose();
            throw;
        }
        finally
        {
            restoredChain?.Dispose();
        }
    }
}
