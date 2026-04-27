using System.Runtime.InteropServices;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using OtterTex;
using SharpDX.Direct3D11;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private const int GpuConvertThreadGroupSize = 64;
    private const uint GpuSwizzleModeRgbaToBgra = 0u;
    private const uint GpuSwizzleModeRgbaToB4G4R4A4 = 1u;
    private const uint GpuSwizzleModeRgbaToB5G5R5A1 = 2u;
    private const uint GpuSwizzleModeRgbaToR8 = 3u;
    private const uint GpuSwizzleModeRgbaToA8 = 4u;
    private const uint GpuSwizzleForceAlphaFlag = 1u << 8;
    private const int GpuSwizzleOutputPackingShift = 9;
    private const uint GpuSwizzleOutputPackingMask = 0x3u;
    private const uint GpuSwizzleOutputPackingNone = 0u;
    private const uint GpuSwizzleOutputPacking16x2 = 1u;
    private const uint GpuSwizzleOutputPacking8x4 = 2u;
    private static readonly Lazy<byte[]> GpuBgraConvertShaderBytecode = new(CreateGpuBgraConvertShaderBytecode);
    private const string GpuBgraConvertShaderResourceName = "LightlessSync.Services.TextureCompression.Shaders.BgraConvert.hlsl";

    private static byte[] CreateGpuBgraConvertShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuBgraConvertShaderResourceName, "GPU BGRA convert shader");

    private static uint BuildGpuSwizzleAlphaOptions(bool forceAlpha, byte alphaValue, uint outputPackingMode = GpuSwizzleOutputPackingNone)
    {
        var alphaOptions = forceAlpha
            ? GpuSwizzleForceAlphaFlag | alphaValue
            : 0u;
        var packedOutputOptions = (outputPackingMode & GpuSwizzleOutputPackingMask) << GpuSwizzleOutputPackingShift;
        return alphaOptions | packedOutputOptions;
    }

    private static uint GetGpuOutputPackingMode(in TextureGpuOutputMode outputMode)
    {
        if (outputMode.UsesPacked16Output)
        {
            return GpuSwizzleOutputPacking16x2;
        }

        if (outputMode.UsesPacked8Output)
        {
            return GpuSwizzleOutputPacking8x4;
        }

        return GpuSwizzleOutputPackingNone;
    }

    private static int GetGpuOutputWordCount(int pixelCount, in TextureGpuOutputMode outputMode)
    {
        if (outputMode.UsesPacked16Output)
        {
            return checked((pixelCount + 1) / 2);
        }

        if (outputMode.UsesPacked8Output)
        {
            return checked((pixelCount + 3) / 4);
        }

        return pixelCount;
    }

    private static readonly IReadOnlyDictionary<DXGIFormat, TextureGpuOutputMode> GpuSaveConvertModes =
        new Dictionary<DXGIFormat, TextureGpuOutputMode>
        {
            [DXGIFormat.B8G8R8A8UNorm] = CreateGpuSaveConvertMode(DXGIFormat.B8G8R8A8UNorm, GpuSwizzleModeRgbaToBgra),
            [DXGIFormat.B8G8R8X8UNorm] = CreateGpuSaveConvertMode(DXGIFormat.B8G8R8X8UNorm, GpuSwizzleModeRgbaToBgra, forceAlpha: true, alphaValue: byte.MaxValue),
            [DXGIFormat.B4G4R4A4UNorm] = CreateGpuSaveConvertMode(DXGIFormat.B4G4R4A4UNorm, GpuSwizzleModeRgbaToB4G4R4A4, usesPacked16Output: true),
            [DXGIFormat.B5G5R5A1UNorm] = CreateGpuSaveConvertMode(DXGIFormat.B5G5R5A1UNorm, GpuSwizzleModeRgbaToB5G5R5A1, usesPacked16Output: true),
            [DXGIFormat.R8UNorm] = CreateGpuSaveConvertMode(DXGIFormat.R8UNorm, GpuSwizzleModeRgbaToR8, usesPacked8Output: true),
            [DXGIFormat.A8UNorm] = CreateGpuSaveConvertMode(DXGIFormat.A8UNorm, GpuSwizzleModeRgbaToA8, usesPacked8Output: true),
        };

    private static bool TryResolveGpuSaveConvertMode(DXGIFormat targetFormat, out TextureGpuOutputMode outputMode)
        => GpuSaveConvertModes.TryGetValue(targetFormat, out outputMode);

    private static TextureGpuOutputMode CreateGpuSaveConvertMode(
        DXGIFormat outputFormat,
        uint swizzleMode,
        bool forceAlpha = false,
        byte alphaValue = 0,
        bool usesPacked16Output = false,
        bool usesPacked8Output = false)
        => new TextureGpuOutputMode(
            outputFormat,
            requiresPostProcess: true,
            new TextureGpuSwizzleOptions(swizzleMode, forceAlpha, alphaValue),
            usesPacked16Output,
            usesPacked8Output);

    private static bool TryCreateGpuConvertedScratch(
        ScratchImage source,
        TextureGpuExecutionContext executionContext,
        ComputeShader computeShader,
        in TextureGpuOutputMode outputMode,
        ref TextureTelemetryData telemetry,
        out ScratchImage scratch)
    {
        scratch = default!;
        var sourceMeta = source.Meta;
        if (sourceMeta.Dimension != TexDimension.Tex2D
            || sourceMeta.IsCubeMap
            || sourceMeta.ArraySize != 1
            || sourceMeta.MipLevels != 1
            || sourceMeta.Width <= 0
            || sourceMeta.Height <= 0)
        {
            return false;
        }

        const int BytesPerPixel = 4;
        var pixelCount = checked(sourceMeta.Width * sourceMeta.Height);
        var requiredLength = checked(pixelCount * BytesPerPixel);
        if (source.Pixels.Length < requiredLength)
        {
            return false;
        }

        TextureProcessingTelemetry.SetDimensions(
            ref telemetry,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.Width,
            sourceMeta.Height,
            sourceMeta.MipLevels,
            outputMode.OutputFormat);

        var sourcePixels = ConvertToPackedRgba(source.Pixels.Slice(0, requiredLength));
        var convertedPixels = RunGpuChannelSwizzlePass(
            executionContext,
            computeShader,
            sourcePixels,
            sourceMeta.Width,
            sourceMeta.Height,
            outputMode.Swizzle,
            outputMode,
            ref telemetry);

        if (outputMode.UsesPacked16Output)
        {
            scratch = CreateSingleMipScratchFromPacked16Pixels(convertedPixels, sourceMeta.Width, sourceMeta.Height, outputMode.OutputFormat);
            return true;
        }

        if (outputMode.UsesPacked8Output)
        {
            scratch = CreateSingleMipScratchFromPacked8Pixels(convertedPixels, sourceMeta.Width, sourceMeta.Height, outputMode.OutputFormat);
            return true;
        }

        scratch = CreateSingleMipScratchFromPackedPixels(convertedPixels, sourceMeta.Width, sourceMeta.Height, outputMode.OutputFormat);
        return true;
    }

    private static uint[] RunGpuChannelSwizzlePass(
        TextureGpuExecutionContext executionContext,
        ComputeShader computeShader,
        uint[] sourcePixels,
        int width,
        int height,
        in TextureGpuSwizzleOptions swizzleOptions,
        in TextureGpuOutputMode outputMode,
        ref TextureTelemetryData telemetry)
    {
        var pixelCount = checked(width * height);
        if (sourcePixels.Length != pixelCount)
        {
            throw new InvalidOperationException($"GPU channel swizzle source length mismatch ({sourcePixels.Length} != {pixelCount}).");
        }
        var outputWordCount = GetGpuOutputWordCount(pixelCount, outputMode);

        var sourceHandle = default(GCHandle);
        var sourceHandlePinned = false;
        PooledStructuredBuffer? targetBuffer = null;
        try
        {
            var uploadStart = TextureProcessingTelemetry.BeginStage();
            using var sourceBuffer = CreateStructuredReadBuffer(executionContext.Device, sourcePixels, out sourceHandle);
            sourceHandlePinned = true;
            using var sourceView = new ShaderResourceView(executionContext.Device, sourceBuffer);
            targetBuffer = RentPooledStructuredBuffer(
                executionContext.ResourcePool,
                executionContext.Device,
                outputWordCount,
                BindFlags.UnorderedAccess);
            var targetView = targetBuffer.UnorderedAccessView
                ?? throw new InvalidOperationException("Pooled GPU buffer is missing unordered access view.");
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Upload, uploadStart);

            var dispatchStart = TextureProcessingTelemetry.BeginStage();
            DispatchGpuConvertPass(
                executionContext.Device,
                executionContext.Context,
                computeShader,
                sourceView,
                targetView,
                width,
                height,
                swizzleOptions.Mode,
                BuildGpuSwizzleAlphaOptions(swizzleOptions.ForceAlpha, swizzleOptions.AlphaValue, GetGpuOutputPackingMode(outputMode)),
                outputWordCount);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Dispatch, dispatchStart);

            var readbackStart = TextureProcessingTelemetry.BeginStage();
            var readbackPixels = ReadBackGpuPixelBuffer(
                executionContext.Device,
                executionContext.Context,
                targetBuffer.Buffer,
                outputWordCount,
                executionContext.ResourcePool);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Readback, readbackStart);
            return readbackPixels;
        }
        finally
        {
            ReturnPooledStructuredBuffer(executionContext.ResourcePool, targetBuffer);
            if (sourceHandlePinned)
            {
                sourceHandle.Free();
            }
        }
    }

    private static void DispatchGpuConvertPass(
        Device device,
        DeviceContext context,
        ComputeShader shader,
        ShaderResourceView sourceView,
        UnorderedAccessView destinationView,
        int sourceWidth,
        int sourceHeight,
        uint swizzleMode,
        uint alphaOptions,
        int outputWordCount)
    {
        var constants = new uint[4]
        {
            (uint)sourceWidth,
            (uint)sourceHeight,
            swizzleMode,
            alphaOptions,
        };

        GCHandle constantsHandle = default;
        var constantsPinned = false;
        try
        {
            using var constantsBuffer = GpuComputeBufferUtils.CreateConstantBuffer(device, constants, out constantsHandle);
            constantsPinned = true;
            using var dispatch = new GpuDispatchBindingScope(context, shader);
            dispatch.SetConstantBuffer(0, constantsBuffer);
            dispatch.SetShaderResource(0, sourceView);
            dispatch.SetUnorderedAccessView(0, destinationView);

            var groupsX = (outputWordCount + GpuConvertThreadGroupSize - 1) / GpuConvertThreadGroupSize;
            dispatch.Dispatch(groupsX, 1, 1);
        }
        finally
        {
            if (constantsPinned)
            {
                constantsHandle.Free();
            }
        }
    }

    private async Task<ScratchImage?> TryConvertForSaveWithGpuAsync(
        ScratchImage source,
        DXGIFormat targetFormat,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (targetFormat.IsCompressed()
            && !TextureCompressionService.IsGpuCompressionFormatSupported(targetFormat))
        {
            return null;
        }

        ScratchImage? localResult = null;
        var success = await _textureCompressionService.TryRunGpuFallbackAsync(
                async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var gpuJob = await _textureCompressionService
                        .TryCreateGpuJobContextAsync(_logger, cancellationToken, GpuJobFlags.TextureProcessing)
                        .ConfigureAwait(false);
                    if (gpuJob is null)
                    {
                        return false;
                    }

                    using (gpuJob)
                    {
                        var d3d11Device = gpuJob.Device.NativePointer;
                        using var executionContext = new TextureGpuExecutionContext(gpuJob.Device, gpuJob.Context, gpuJob.ResourcePool);

                        if (targetFormat.IsCompressed()
                            && TextureCompressionService.IsGpuCompressionFormatSupported(targetFormat))
                        {
                            var telemetry = default(TextureTelemetryData);
                            TextureProcessingTelemetry.SetDimensions(
                                ref telemetry,
                                source.Meta.Width,
                                source.Meta.Height,
                                source.Meta.Width,
                                source.Meta.Height,
                                source.Meta.MipLevels,
                                targetFormat);
                            var compressStart = TextureProcessingTelemetry.BeginStage();
                            localResult = source.Compress(d3d11Device, targetFormat, CompressFlags.Parallel);
                            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Compress, compressStart);
                            TextureProcessingTelemetry.Log(
                                _logger,
                                LogLevel.Debug,
                                TextureGpuMessages.Backend,
                                TextureGpuMessages.OperationSaveConvertCompress,
                                telemetry,
                                note: TextureGpuMessages.NoteMergedStages);
                            return true;
                        }

                        if (!TryResolveGpuSaveConvertMode(targetFormat, out var outputMode))
                        {
                            return false;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        var swizzleTelemetry = default(TextureTelemetryData);
                        var computeShader = executionContext.GetBgraConvertShader();
                        if (!TryCreateGpuConvertedScratch(
                                source,
                                executionContext,
                                computeShader,
                                outputMode,
                                ref swizzleTelemetry,
                                out var convertedScratch))
                        {
                            return false;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        localResult = convertedScratch;
                        TextureProcessingTelemetry.Log(
                            _logger,
                            LogLevel.Debug,
                            TextureGpuMessages.Backend,
                            TextureGpuMessages.OperationChannelSwizzle,
                            swizzleTelemetry,
                            note: TextureGpuMessages.NoteMergedStages);
                        return true;
                    }
                },
                _logger,
                cancellationToken,
                TextureGpuMessages.FallbackSaveConvert)
            .ConfigureAwait(false);

        return success ? localResult : null;
    }
}
