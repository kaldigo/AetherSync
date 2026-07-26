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

    /// <summary> encodes a generated mip chain without retaining its uncompressed levels </summary>
    private interface IStreamingBc7CpuEncoderBackend : IBc7CpuEncoderBackend
    {
        /// <summary> generates and encodes the requested mip chain or returns null to use the regular path </summary>
        Bc7StreamingEncodeResult? TryEncodeMipChain(
            ScratchImage input,
            int mipLevels,
            FilterFlags mipFilter,
            CancellationToken token);
    }

    private readonly record struct Bc7StreamingEncodeResult(
        ScratchImage Image,
        long MipGenerationTicks,
        long CompressionTicks);

    private IBc7CpuEncoderBackend[] CreateBc7CpuEncoderBackends()
        => [new Bc7FCpuEncoderBackend(_logger), new DirectXTexBc7CpuEncoderBackend()];

    private bool TryEncodeBc7MipChainStreaming(
        ScratchImage input,
        int mipLevels,
        FilterFlags mipFilter,
        string outputPath,
        CancellationToken token,
        ref TextureTelemetryData telemetry)
    {
        foreach (var backend in _bc7CpuEncoderBackends)
        {
            if (backend is not IStreamingBc7CpuEncoderBackend streamingBackend || !backend.IsAvailable)
            {
                continue;
            }

            var result = streamingBackend.TryEncodeMipChain(input, mipLevels, mipFilter, token);
            if (result is null)
            {
                continue;
            }

            using var compressed = result.Value.Image;
            TextureProcessingTelemetry.AddTicks(
                ref telemetry,
                TextureTelemetryStage.MipGeneration,
                result.Value.MipGenerationTicks);
            TextureProcessingTelemetry.AddTicks(
                ref telemetry,
                TextureTelemetryStage.Compress,
                result.Value.CompressionTicks);
            SaveBc7Output(compressed, outputPath, backend.Name, ref telemetry);
            return true;
        }

        return false;
    }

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
            SaveBc7Output(compressed, outputPath, backend.Name, ref telemetry);
            return true;
        }

        return false;
    }

    private void SaveBc7Output(
        ScratchImage compressed,
        string outputPath,
        string backend,
        ref TextureTelemetryData telemetry)
    {
        var saveStart = TextureProcessingTelemetry.BeginStage();
        TexFileHelper.Save(outputPath, compressed);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);

        if (!string.Equals(backend, "directxtex", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("CPU BC7 compression for {Path} used {Backend}.", outputPath, backend);
        }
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
