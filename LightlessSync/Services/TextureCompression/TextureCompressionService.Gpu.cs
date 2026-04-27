using LightlessSync.Interop.Ipc;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using OtterTex;
using Penumbra.Api.Enums;
using SharpDX.Direct3D11;
using DxgiFormat = SharpDX.DXGI.Format;
using OtterImage = OtterTex.Image;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    internal static bool IsGpuCompressionFormatSupported(DXGIFormat format)
        => format is DXGIFormat.BC6HUF16
            or DXGIFormat.BC6HSF16
            or DXGIFormat.BC7UNorm
            or DXGIFormat.BC7UNormSRGB;

    internal Task<GpuJobContext?> TryCreateGpuJobContextAsync(
        ILogger logger,
        CancellationToken token,
        GpuJobFlags flags)
        => GpuJobContextFactory.TryCreateAsync(_gpuProcessingService, logger, token, flags);

    internal bool TryCreateGpuJobContext(
        ILogger logger,
        CancellationToken token,
        GpuJobFlags flags,
        out GpuJobContext? jobContext)
        => GpuJobContextFactory.TryCreate(_gpuProcessingService, logger, token, flags, out jobContext);

    internal bool TryRunGpuFallback(
        Func<bool> action,
        ILogger logger,
        CancellationToken token,
        string fallbackMessage)
        => GpuFallbackPolicy.TryRun(action, _gpuProcessingService, logger, token, fallbackMessage);

    internal Task<bool> TryRunGpuFallbackAsync(
        Func<Task<bool>> action,
        ILogger logger,
        CancellationToken token,
        string fallbackMessage,
        LogLevel logLevel = LogLevel.Debug)
        => GpuFallbackPolicy.TryRunAsync(action, _gpuProcessingService, logger, token, fallbackMessage, logLevel);

    private async Task<bool> TryRunGpuCompressionForScratchAsync(
        ScratchImage source,
        string outputPath,
        string displayPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        if (!IsGpuCompressionFormatSupported(targetFormat))
        {
            return false;
        }

        return await TryRunGpuFallbackAsync(
                async () =>
                {
                    var telemetry = default(TextureTelemetryData);
                        var gpuJob = await TryCreateGpuJobContextAsync(_logger, token, GpuJobFlags.TextureProcessing).ConfigureAwait(false);
                        if (gpuJob is null)
                        {
                            throw new InvalidOperationException("GPU job context is unavailable.");
                        }

                    using (gpuJob)
                    {
                        await Task.Run(
                                () => telemetry = RunGpuTextureCompression(source, outputPath, targetFormat, gpuJob, includeMipMaps, token),
                                token)
                            .ConfigureAwait(false);
                    }

                    if (!IsValidConversionResult(outputPath))
                    {
                        throw new InvalidOperationException($"GPU scratch conversion produced no output for {outputPath}.");
                    }

                    TextureProcessingTelemetry.Log(
                        _logger,
                        LogLevel.Debug,
                        TextureGpuMessages.Backend,
                        TextureGpuMessages.OperationCompressScratch,
                        telemetry,
                        displayPath,
                        TextureGpuMessages.NoteMergedStages);
                    return true;
                },
                _logger,
                token,
                TextureGpuMessages.BuildScratchConversionFallback(displayPath),
                LogLevel.Warning)
            .ConfigureAwait(false);
    }

    private TextureTelemetryData RunGpuTextureCompression(
        string inputPath,
        string outputPath,
        DXGIFormat targetFormat,
        GpuJobContext gpuJob,
        bool includeMipMaps,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var loadStart = TextureProcessingTelemetry.BeginStage();
        using var source = TexFileHelper.Load(inputPath);
        var telemetry = RunGpuTextureCompression(source, outputPath, targetFormat, gpuJob, includeMipMaps, token);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.CpuProcess, loadStart);
        return telemetry;
    }

    private TextureTelemetryData RunGpuTextureCompression(
        ScratchImage source,
        string outputPath,
        DXGIFormat targetFormat,
        GpuJobContext gpuJob,
        bool includeMipMaps,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var telemetry = default(TextureTelemetryData);
        using var compressionInput = PrepareCompressionInput(source, ref telemetry);
        var preparedSource = compressionInput.Input;
        var sourceMeta = preparedSource.Meta;
        TextureProcessingTelemetry.SetDimensions(
            ref telemetry,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.MipLevels,
            targetFormat);

        ScratchImage? mipChain = null;
        try
        {
            var mipStart = TextureProcessingTelemetry.BeginStage();
            mipChain = CreateCompressionMipChainForGpu(preparedSource, includeMipMaps, gpuJob.Device, gpuJob.Context, token, ref telemetry);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.MipGeneration, mipStart);
            var input = mipChain ?? preparedSource;
            telemetry.MipLevels = input.Meta.MipLevels;
            var compressStart = TextureProcessingTelemetry.BeginStage();
            using var compressed = input.Compress(gpuJob.Device.NativePointer, targetFormat, CompressFlags.Parallel);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, compressStart);
            token.ThrowIfCancellationRequested();
            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(outputPath, compressed);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);
            return telemetry;
        }
        finally
        {
            mipChain?.Dispose();
        }
    }

    private ScratchImage? CreateCompressionMipChainForGpu(
        ScratchImage input,
        bool includeMipMaps,
        Device device,
        DeviceContext context,
        CancellationToken token,
        ref TextureTelemetryData telemetry)
    {
        if (!includeMipMaps)
        {
            return null;
        }

        token.ThrowIfCancellationRequested();

        var requestedMipLevels = CalculateRequestedMipLevels(input.Meta.Width, input.Meta.Height);
        if (requestedMipLevels <= 1 || input.Meta.MipLevels == requestedMipLevels)
        {
            return null;
        }

        if (!TryCreateCompressionMipChainWithGpu(input, requestedMipLevels, device, context, token, ref telemetry, out var mipChain))
        {
            return CreateCompressionMipChain(input, includeMipMaps, token);
        }

        return mipChain;
    }

    private bool TryCreateCompressionMipChainWithGpu(
        ScratchImage input,
        int requestedMipLevels,
        Device device,
        DeviceContext context,
        CancellationToken token,
        ref TextureTelemetryData telemetry,
        out ScratchImage mipChain)
    {
        mipChain = default!;

        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var sourceMeta = input.Meta;
        if (sourceMeta.Dimension != TexDimension.Tex2D
            || sourceMeta.IsCubeMap
            || sourceMeta.ArraySize != 1)
        {
            return false;
        }

        var format = (DxgiFormat)(int)sourceMeta.Format;
        if (format == DxgiFormat.Unknown)
        {
            return false;
        }

        var localTelemetry = telemetry;
        ScratchImage? localMipChain = null;
        var success = TryRunGpuFallback(
            () =>
            {
                if (!SupportsGpuAutoMipGeneration(device, format))
                {
                    return false;
                }

                var sourceDescription = new Texture2DDescription
                {
                    Width = Math.Max(1, sourceMeta.Width),
                    Height = Math.Max(1, sourceMeta.Height),
                    MipLevels = requestedMipLevels,
                    ArraySize = 1,
                    Format = format,
                    SampleDescription = new SharpDX.DXGI.SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
                    CpuAccessFlags = CpuAccessFlags.None,
                    OptionFlags = ResourceOptionFlags.GenerateMipMaps,
                };

                using var sourceTexture = new Texture2D(device, sourceDescription);
                var uploadStart = TextureProcessingTelemetry.BeginStage();
                var sourceImage = input.GetImage(0, 0, 0);
                context.UpdateSubresource(sourceTexture, 0, null, sourceImage.Pixels, sourceImage.RowPitch, sourceImage.SlicePitch);
                TextureProcessingTelemetry.EndStage(ref localTelemetry, TextureTelemetryStage.Upload, uploadStart);

                using var sourceView = new ShaderResourceView(device, sourceTexture);

                var dispatchStart = TextureProcessingTelemetry.BeginStage();
                context.GenerateMips(sourceView);
                TextureProcessingTelemetry.EndStage(ref localTelemetry, TextureTelemetryStage.Dispatch, dispatchStart);

                var readbackDescription = sourceDescription;
                readbackDescription.Usage = ResourceUsage.Staging;
                readbackDescription.BindFlags = BindFlags.None;
                readbackDescription.CpuAccessFlags = CpuAccessFlags.Read;
                readbackDescription.OptionFlags = ResourceOptionFlags.None;

                using var readbackTexture = new Texture2D(device, readbackDescription);
                context.CopyResource(sourceTexture, readbackTexture);

                var mipMeta = sourceMeta;
                mipMeta.MipLevels = requestedMipLevels;
                var readbackStart = TextureProcessingTelemetry.BeginStage();
                var generatedMipChain = ScratchImage.Initialize(mipMeta);
                try
                {
                    for (var mip = 0; mip < requestedMipLevels; mip++)
                    {
                        token.ThrowIfCancellationRequested();
                        var mapped = context.MapSubresource(readbackTexture, mip, SharpDX.Direct3D11.MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
                        try
                        {
                            var destinationImage = generatedMipChain.GetImage(mip, 0, 0);
                            CopyMappedTexture2DImage(mapped.DataPointer, mapped.RowPitch, mapped.SlicePitch, destinationImage);
                        }
                        finally
                        {
                            context.UnmapSubresource(readbackTexture, mip);
                        }
                    }
                }
                catch
                {
                    generatedMipChain.Dispose();
                    throw;
                }

                TextureProcessingTelemetry.EndStage(ref localTelemetry, TextureTelemetryStage.Readback, readbackStart);
                localMipChain = generatedMipChain;
                return true;
            },
            _logger,
            token,
            TextureGpuMessages.FallbackMipGeneration);

        telemetry = localTelemetry;
        if (!success || localMipChain is null)
        {
            return false;
        }

        mipChain = localMipChain;
        return true;
    }

    private static bool SupportsGpuAutoMipGeneration(Device device, DxgiFormat format)
    {
        var support = device.CheckFormatSupport(format);
        const FormatSupport required = FormatSupport.Texture2D
                                       | FormatSupport.ShaderSample
                                       | FormatSupport.RenderTarget
                                       | FormatSupport.MipAutogen;
        return (support & required) == required;
    }

    private static unsafe void CopyMappedTexture2DImage(
        nint sourceDataPointer,
        int sourceRowPitch,
        int sourceSlicePitch,
        in OtterImage destination)
    {
        if (sourceRowPitch <= 0
            || sourceSlicePitch <= 0
            || destination.RowPitch <= 0
            || destination.SlicePitch <= 0)
        {
            var bytesToCopy = Math.Min(sourceSlicePitch, destination.SlicePitch);
            System.Buffer.MemoryCopy((void*)sourceDataPointer, (void*)destination.Pixels, destination.SlicePitch, bytesToCopy);
            return;
        }

        var sourceRows = Math.Max(1, sourceSlicePitch / sourceRowPitch);
        var destinationRows = Math.Max(1, destination.SlicePitch / destination.RowPitch);
        var rowCount = Math.Max(1, Math.Min(sourceRows, destinationRows));
        var bytesPerRow = Math.Min(sourceRowPitch, destination.RowPitch);
        var sourceBase = (byte*)sourceDataPointer;
        var destinationBase = (byte*)destination.Pixels;
        for (var row = 0; row < rowCount; row++)
        {
            var sourceRow = sourceBase + row * sourceRowPitch;
            var destinationRow = destinationBase + row * destination.RowPitch;
            System.Buffer.MemoryCopy(sourceRow, destinationRow, destination.RowPitch, bytesPerRow);
        }
    }
}
