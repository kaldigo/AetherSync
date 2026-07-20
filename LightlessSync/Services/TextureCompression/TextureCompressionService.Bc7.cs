using Microsoft.Extensions.Logging;
using OtterTex;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    /// <summary> encodes CPU BC7 output for runtime texture compression </summary>
    private interface IBc7CpuEncoderBackend
    {
        /// <summary> backend display name for logs </summary>
        string Name { get; }

        /// <summary> whether this backend can currently be used </summary>
        bool IsAvailable { get; }

        /// <summary> encodes the input texture into a BC7 scratch image or returns null to fall back </summary>
        ScratchImage? TryEncode(ScratchImage input, CancellationToken token);
    }

    private IBc7CpuEncoderBackend[] CreateBc7CpuEncoderBackends()
        => [new Bc7FCpuEncoderBackend(_logger), new DirectXTexBc7CpuEncoderBackend()];

    private bool TryEncodeBc7WithPreferredBackend(
        ScratchImage input,
        string outputPath,
        CancellationToken token,
        ref TextureTelemetryData telemetry)
    {
        foreach (var backend in _bc7CpuEncoderBackends)
        {
            if (!backend.IsAvailable)
            {
                continue;
            }

            var compressStart = TextureProcessingTelemetry.BeginStage();
            using var compressed = backend.TryEncode(input, token);
            if (compressed is null)
            {
                continue;
            }

            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, compressStart);

            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(outputPath, compressed);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);

            if (!string.Equals(backend.Name, "directxtex", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("CPU BC7 compression for {Path} used {Backend}.", outputPath, backend.Name);
            }

            return true;
        }

        return false;
    }
    private sealed class DirectXTexBc7CpuEncoderBackend : IBc7CpuEncoderBackend
    {
        public string Name => "directxtex";

        public bool IsAvailable => true;

        public ScratchImage? TryEncode(ScratchImage input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return input.Compress(DXGIFormat.BC7UNorm, CompressFlags.BC7Quick | CompressFlags.Parallel);
        }
    }
}
