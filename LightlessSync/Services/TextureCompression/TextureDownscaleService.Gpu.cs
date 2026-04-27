using System.Buffers.Binary;
using System.Runtime.InteropServices;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using OtterTex;
using SharpDX.Direct3D11;
using D3D11Buffer = SharpDX.Direct3D11.Buffer;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private static readonly Lazy<byte[]> GpuIndexDownscaleShaderBytecode = new(CreateGpuIndexDownscaleShaderBytecode);
    private const string GpuIndexDownscaleShaderResourceName = "LightlessSync.Services.TextureCompression.Shaders.IndexDownscale.hlsl";

    private static byte[] CreateGpuIndexDownscaleShaderBytecode()
        => CreateGpuComputeShaderBytecode(GpuIndexDownscaleShaderResourceName, "GPU index downscale shader");

    private ScratchImage? TryCreateGpuDownscaledScratch(
        ScratchImage source,
        int targetWidth,
        int targetHeight,
        DXGIFormat outputFormat,
        GpuJobContext gpuJob,
        CancellationToken cancellationToken,
        out bool usedDirectSource)
    {
        usedDirectSource = false;

        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!TryCreateGpuDownscaleSourcePixels(source, out var sourcePixels, out var sourceWidth, out var sourceHeight, out usedDirectSource))
        {
            return null;
        }

        if (sourceWidth <= 0 || sourceHeight <= 0 || targetWidth <= 0 || targetHeight <= 0)
        {
            return null;
        }

        if (!TryResolveDownscaleOutputMode(outputFormat, out var outputMode))
        {
            return null;
        }
        ScratchImage? gpuScratch = null;
        var success = _textureCompressionService.TryRunGpuFallback(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var executionContext = new TextureGpuExecutionContext(gpuJob.Device, gpuJob.Context, gpuJob.ResourcePool);
                var downscaleShader = executionContext.GetIndexDownscaleShader();
                var postProcessShader = outputMode.RequiresPostProcess
                    ? executionContext.GetBgraConvertShader()
                    : null;
                var pipelineState = new TextureGpuDownscalePipelineState(
                    sourceWidth,
                    sourceHeight,
                    targetWidth,
                    targetHeight,
                    outputMode);
                var telemetry = default(TextureTelemetryData);
                TextureProcessingTelemetry.SetDimensions(
                    ref telemetry,
                    sourceWidth,
                    sourceHeight,
                    targetWidth,
                    targetHeight,
                    mipLevels: 1,
                    outputMode.OutputFormat);
                var finalPixels = RunGpuDownscalePipeline(
                    executionContext,
                    downscaleShader,
                    postProcessShader,
                    sourcePixels,
                    pipelineState,
                    ref telemetry,
                    cancellationToken);
                gpuScratch = outputMode.UsesPacked16Output
                    ? CreateSingleMipScratchFromPacked16Pixels(finalPixels, targetWidth, targetHeight, outputMode.OutputFormat)
                    : outputMode.UsesPacked8Output
                        ? CreateSingleMipScratchFromPacked8Pixels(finalPixels, targetWidth, targetHeight, outputMode.OutputFormat)
                        : CreateSingleMipScratchFromPackedPixels(finalPixels, targetWidth, targetHeight, outputMode.OutputFormat);
                TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, TextureGpuMessages.Backend, TextureGpuMessages.OperationIndexDownscale, telemetry);
                return true;
            },
            _logger,
            cancellationToken,
            TextureGpuMessages.FallbackIndexDownscale);

        return success ? gpuScratch : null;
    }

    private static bool TryCreateGpuDownscaleSourcePixels(
        ScratchImage source,
        out uint[] sourcePixels,
        out int sourceWidth,
        out int sourceHeight,
        out bool usedDirectSource)
    {
        const int bytesPerPixel = 4;

        var sourceMeta = source.Meta;
        sourceWidth = sourceMeta.Width;
        sourceHeight = sourceMeta.Height;
        usedDirectSource = false;

        if (TextureDirectColorHelper.IsDirect32BitFormat(sourceMeta.Format))
        {
            var expectedLength = checked(sourceWidth * sourceHeight * bytesPerPixel);
            if (source.Pixels.Length < expectedLength)
            {
                sourcePixels = Array.Empty<uint>();
                return false;
            }

            sourcePixels = TextureDirectColorHelper.PackToRgbaWords(source.Pixels.Slice(0, expectedLength), sourceMeta.Format);
            usedDirectSource = true;
            return true;
        }

        using var rgbaScratch = source.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);
        var rgbaMeta = rgbaInfo.Meta;
        sourceWidth = rgbaMeta.Width;
        sourceHeight = rgbaMeta.Height;
        var rgbaLength = checked(sourceWidth * sourceHeight * bytesPerPixel);
        if (rgbaScratch.Pixels.Length < rgbaLength)
        {
            sourcePixels = Array.Empty<uint>();
            return false;
        }

        sourcePixels = ConvertToPackedRgba(rgbaScratch.Pixels.Slice(0, rgbaLength));
        return true;
    }

    private static bool TryResolveDownscaleOutputMode(
        DXGIFormat outputFormat,
        out TextureGpuOutputMode outputMode)
    {
        var swizzleNone = new TextureGpuSwizzleOptions(0u, forceAlpha: false, alphaValue: 0);
        var swizzleBgra = new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToBgra, forceAlpha: false, alphaValue: 0);

        switch (outputFormat)
        {
            case DXGIFormat.R8G8B8A8UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: false,
                    swizzleNone,
                    usesPacked16Output: false,
                    usesPacked8Output: false);
                return true;
            case DXGIFormat.B8G8R8A8UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    swizzleBgra,
                    usesPacked16Output: false,
                    usesPacked8Output: false);
                return true;
            case DXGIFormat.B8G8R8X8UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToBgra, forceAlpha: true, alphaValue: byte.MaxValue),
                    usesPacked16Output: false,
                    usesPacked8Output: false);
                return true;
            case DXGIFormat.B4G4R4A4UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToB4G4R4A4, forceAlpha: false, alphaValue: 0),
                    usesPacked16Output: true,
                    usesPacked8Output: false);
                return true;
            case DXGIFormat.B5G5R5A1UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToB5G5R5A1, forceAlpha: false, alphaValue: 0),
                    usesPacked16Output: true,
                    usesPacked8Output: false);
                return true;
            case DXGIFormat.R8UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToR8, forceAlpha: false, alphaValue: 0),
                    usesPacked16Output: false,
                    usesPacked8Output: true);
                return true;
            case DXGIFormat.A8UNorm:
                outputMode = new TextureGpuOutputMode(
                    outputFormat,
                    requiresPostProcess: true,
                    new TextureGpuSwizzleOptions(GpuSwizzleModeRgbaToA8, forceAlpha: false, alphaValue: 0),
                    usesPacked16Output: false,
                    usesPacked8Output: true);
                return true;
            default:
                outputMode = default;
                return false;
        }
    }

    private static uint[] ConvertToPackedRgba(ReadOnlySpan<byte> rgbaPixels)
    {
        const int BytesPerPixel = 4;
        if (rgbaPixels.Length % BytesPerPixel != 0)
        {
            throw new InvalidOperationException("RGBA buffer length must be divisible by 4.");
        }

        var pixelCount = rgbaPixels.Length / BytesPerPixel;
        var packed = new uint[pixelCount];
        for (var i = 0; i < pixelCount; i++)
        {
            packed[i] = BinaryPrimitives.ReadUInt32LittleEndian(rgbaPixels.Slice(i * BytesPerPixel, BytesPerPixel));
        }

        return packed;
    }

    private static uint[] RunGpuDownscalePipeline(
        TextureGpuExecutionContext executionContext,
        ComputeShader downscaleShader,
        ComputeShader? postProcessShader,
        uint[] sourcePixels,
        in TextureGpuDownscalePipelineState pipelineState,
        ref TextureTelemetryData telemetry,
        CancellationToken cancellationToken)
    {
        var sourceWidth = pipelineState.SourceWidth;
        var sourceHeight = pipelineState.SourceHeight;
        var targetWidth = pipelineState.TargetWidth;
        var targetHeight = pipelineState.TargetHeight;
        var outputMode = pipelineState.OutputMode;
        var sourcePixelCount = checked(sourceWidth * sourceHeight);
        if (sourcePixels.Length != sourcePixelCount)
        {
            throw new InvalidOperationException($"GPU downscale source length mismatch ({sourcePixels.Length} != {sourcePixelCount}).");
        }

        D3D11Buffer? currentBuffer = null;
        ShaderResourceView? currentView = null;
        PooledStructuredBuffer? currentPooledBuffer = null;
        var sourceHandle = default(GCHandle);
        var sourceHandlePinned = false;
        try
        {
            var uploadStart = TextureProcessingTelemetry.BeginStage();
            currentBuffer = CreateStructuredReadBuffer(executionContext.Device, sourcePixels, out sourceHandle);
            sourceHandlePinned = true;
            currentView = new ShaderResourceView(executionContext.Device, currentBuffer);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Upload, uploadStart);

            var currentWidth = sourceWidth;
            var currentHeight = sourceHeight;
            while (currentWidth > targetWidth || currentHeight > targetHeight)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var nextWidth = Math.Max(targetWidth, Math.Max(BlockMultiple, currentWidth / 2));
                var nextHeight = Math.Max(targetHeight, Math.Max(BlockMultiple, currentHeight / 2));
                var nextPixelCount = checked(nextWidth * nextHeight);
                PooledStructuredBuffer? nextBuffer = null;
                try
                {
                    nextBuffer = RentPooledStructuredBuffer(
                        executionContext.ResourcePool,
                        executionContext.Device,
                        nextPixelCount,
                        BindFlags.ShaderResource | BindFlags.UnorderedAccess);
                    var nextView = nextBuffer.ShaderResourceView
                        ?? throw new InvalidOperationException("Pooled GPU buffer is missing shader resource view.");
                    var nextUav = nextBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU buffer is missing unordered access view.");

                    var dispatchStart = TextureProcessingTelemetry.BeginStage();
                    DispatchGpuBufferPass(
                        executionContext.Device,
                        executionContext.Context,
                        downscaleShader,
                        currentView,
                        nextUav,
                        currentWidth,
                        currentHeight,
                        nextWidth,
                        nextHeight);
                    TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Dispatch, dispatchStart);

                    ReleaseStructuredBuffer(executionContext.ResourcePool, currentBuffer, currentView, currentPooledBuffer);
                    currentBuffer = nextBuffer.Buffer;
                    currentView = nextView;
                    currentPooledBuffer = nextBuffer;
                    nextBuffer = null;
                }
                catch
                {
                    ReturnPooledStructuredBuffer(executionContext.ResourcePool, nextBuffer);
                    throw;
                }
                currentWidth = nextWidth;
                currentHeight = nextHeight;
            }

            if (currentWidth != targetWidth || currentHeight != targetHeight)
            {
                throw new InvalidOperationException($"GPU downscale produced unexpected dimensions {currentWidth}x{currentHeight} (expected {targetWidth}x{targetHeight}).");
            }

            if (outputMode.RequiresPostProcess)
            {
                if (postProcessShader is null)
                {
                    throw new InvalidOperationException("GPU conversion shader is required for post-process conversion.");
                }

                var targetPixelCount = checked(targetWidth * targetHeight);
                var targetWordCount = GetGpuOutputWordCount(targetPixelCount, outputMode);
                PooledStructuredBuffer? convertedBuffer = null;
                try
                {
                    convertedBuffer = RentPooledStructuredBuffer(
                        executionContext.ResourcePool,
                        executionContext.Device,
                        targetWordCount,
                        BindFlags.UnorderedAccess);
                    var convertedUav = convertedBuffer.UnorderedAccessView
                        ?? throw new InvalidOperationException("Pooled GPU buffer is missing unordered access view.");

                    var dispatchStart = TextureProcessingTelemetry.BeginStage();
                    DispatchGpuConvertPass(
                        executionContext.Device,
                        executionContext.Context,
                        postProcessShader,
                        currentView,
                        convertedUav,
                        targetWidth,
                        targetHeight,
                        outputMode.Swizzle.Mode,
                        BuildGpuSwizzleAlphaOptions(
                            outputMode.Swizzle.ForceAlpha,
                            outputMode.Swizzle.AlphaValue,
                            GetGpuOutputPackingMode(outputMode)),
                        targetWordCount);
                    TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Dispatch, dispatchStart);

                    ReleaseStructuredBuffer(executionContext.ResourcePool, currentBuffer, currentView, currentPooledBuffer);
                    currentBuffer = convertedBuffer.Buffer;
                    currentView = convertedBuffer.ShaderResourceView;
                    currentPooledBuffer = convertedBuffer;
                    convertedBuffer = null;
                }
                catch
                {
                    ReturnPooledStructuredBuffer(executionContext.ResourcePool, convertedBuffer);
                    throw;
                }
            }

            var finalPixelCount = checked(targetWidth * targetHeight);
            var finalWordCount = GetGpuOutputWordCount(finalPixelCount, outputMode);
            var readbackStart = TextureProcessingTelemetry.BeginStage();
            var readbackPixels = ReadBackGpuPixelBuffer(
                executionContext.Device,
                executionContext.Context,
                currentBuffer,
                finalWordCount,
                executionContext.ResourcePool);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Readback, readbackStart);
            return readbackPixels;
        }
        finally
        {
            ReleaseStructuredBuffer(executionContext.ResourcePool, currentBuffer, currentView, currentPooledBuffer);
            if (sourceHandlePinned)
            {
                sourceHandle.Free();
            }
        }
    }

    private static ScratchImage CreateSingleMipScratchFromPackedPixels(uint[] packedPixels, int width, int height, DXGIFormat format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Invalid texture dimensions {width}x{height}.");
        }

        var expectedPixelCount = checked(width * height);
        if (packedPixels.Length != expectedPixelCount)
        {
            throw new InvalidOperationException($"GPU output size mismatch ({packedPixels.Length} != {expectedPixelCount}).");
        }

        var pixelBytes = new byte[checked(packedPixels.Length * sizeof(uint))];
        System.Buffer.BlockCopy(packedPixels, 0, pixelBytes, 0, pixelBytes.Length);

        if (format == DXGIFormat.R8G8B8A8UNorm)
        {
            var scratchResult = ScratchImage.FromRGBA(pixelBytes, width, height, out var creationInfo);
            return scratchResult.ThrowIfError(creationInfo);
        }

        if (format != DXGIFormat.B8G8R8A8UNorm
            && format != DXGIFormat.B8G8R8X8UNorm)
        {
            throw new InvalidOperationException($"Unsupported GPU output format {format}.");
        }

        return CreateSingleMipScratchFromPixelBytes(pixelBytes, width, height, format, checked(width * sizeof(uint)));
    }

    private static ScratchImage CreateSingleMipScratchFromPacked16Pixels(uint[] packedPixels, int width, int height, DXGIFormat format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Invalid texture dimensions {width}x{height}.");
        }

        if (format != DXGIFormat.B4G4R4A4UNorm
            && format != DXGIFormat.B5G5R5A1UNorm)
        {
            throw new InvalidOperationException($"Unsupported GPU packed 16-bit output format {format}.");
        }

        var expectedPixelCount = checked(width * height);
        var expectedWordCount = checked((expectedPixelCount + 1) / 2);
        byte[] pixelBytes;
        if (packedPixels.Length == expectedWordCount)
        {
            pixelBytes = new byte[checked(expectedPixelCount * sizeof(ushort))];
            System.Buffer.BlockCopy(packedPixels, 0, pixelBytes, 0, pixelBytes.Length);
        }
        else if (packedPixels.Length == expectedPixelCount)
        {
            pixelBytes = new byte[checked(expectedPixelCount * sizeof(ushort))];
            for (var i = 0; i < packedPixels.Length; i++)
            {
                var byteOffset = i * sizeof(ushort);
                var packed = (ushort)(packedPixels[i] & 0xFFFFu);
                pixelBytes[byteOffset] = (byte)(packed & 0xFF);
                pixelBytes[byteOffset + 1] = (byte)(packed >> 8);
            }
        }
        else
        {
            throw new InvalidOperationException($"GPU output size mismatch ({packedPixels.Length} != {expectedWordCount}/{expectedPixelCount}).");
        }

        return CreateSingleMipScratchFromPixelBytes(pixelBytes, width, height, format, checked(width * sizeof(ushort)));
    }

    private static ScratchImage CreateSingleMipScratchFromPacked8Pixels(uint[] packedPixels, int width, int height, DXGIFormat format)
    {
        if (width <= 0 || height <= 0)
        {
            throw new InvalidOperationException($"Invalid texture dimensions {width}x{height}.");
        }

        if (format != DXGIFormat.R8UNorm
            && format != DXGIFormat.A8UNorm)
        {
            throw new InvalidOperationException($"Unsupported GPU packed 8-bit output format {format}.");
        }

        var expectedPixelCount = checked(width * height);
        var expectedWordCount = checked((expectedPixelCount + 3) / 4);
        byte[] pixelBytes;
        if (packedPixels.Length == expectedWordCount)
        {
            pixelBytes = new byte[expectedPixelCount];
            System.Buffer.BlockCopy(packedPixels, 0, pixelBytes, 0, pixelBytes.Length);
        }
        else if (packedPixels.Length == expectedPixelCount)
        {
            pixelBytes = new byte[packedPixels.Length];
            for (var i = 0; i < packedPixels.Length; i++)
            {
                pixelBytes[i] = (byte)(packedPixels[i] & 0xFFu);
            }
        }
        else
        {
            throw new InvalidOperationException($"GPU output size mismatch ({packedPixels.Length} != {expectedWordCount}/{expectedPixelCount}).");
        }

        return CreateSingleMipScratchFromPixelBytes(pixelBytes, width, height, format, width);
    }

    private static ScratchImage CreateSingleMipScratchFromPixelBytes(byte[] pixelBytes, int width, int height, DXGIFormat format, int sourceRowPitch)
    {
        var meta = new TexMeta
        {
            Width = width,
            Height = height,
            Depth = 1,
            ArraySize = 1,
            MipLevels = 1,
            Format = format,
            Dimension = TexDimension.Tex2D,
            MiscFlags = 0,
            MiscFlags2 = 0,
        };

        var scratch = ScratchImage.Initialize(meta);
        var bytesHandle = GCHandle.Alloc(pixelBytes, GCHandleType.Pinned);
        try
        {
            var destinationImage = scratch.GetImage(0, 0, 0);
            CopyMappedImage(bytesHandle.AddrOfPinnedObject(), sourceRowPitch, pixelBytes.Length, destinationImage);
            return scratch;
        }
        catch
        {
            scratch.Dispose();
            throw;
        }
        finally
        {
            bytesHandle.Free();
        }
    }

    private async Task<ScratchImage?> TryTrimMipChainWithGpuAsync(
        ScratchImage source,
        int dropCount,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows() || dropCount <= 0)
        {
            return null;
        }

        var sourceMeta = source.Meta;
        if (sourceMeta.Dimension != TexDimension.Tex2D)
        {
            return null;
        }

        if (sourceMeta.MipLevels <= dropCount)
        {
            return null;
        }

        var dxgiFormat = (SharpDX.DXGI.Format)(int)sourceMeta.Format;
        if (dxgiFormat == SharpDX.DXGI.Format.Unknown)
        {
            return null;
        }

        ScratchImage? trimmedScratchResult = null;
        var success = await _textureCompressionService.TryRunGpuFallbackAsync(
                async () =>
                {
                    var gpuJob = await _textureCompressionService
                        .TryCreateGpuJobContextAsync(_logger, cancellationToken, GpuJobFlags.TextureProcessing)
                        .ConfigureAwait(false);
                    if (gpuJob is null)
                    {
                        return false;
                    }

                    using (gpuJob)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var telemetry = default(TextureTelemetryData);

                        var trimmedMeta = sourceMeta;
                        trimmedMeta.MipLevels = sourceMeta.MipLevels - dropCount;
                        trimmedMeta.Width = ReduceDimension(sourceMeta.Width, dropCount);
                        trimmedMeta.Height = ReduceDimension(sourceMeta.Height, dropCount);
                        TextureProcessingTelemetry.SetDimensions(
                            ref telemetry,
                            sourceMeta.Width,
                            sourceMeta.Height,
                            trimmedMeta.Width,
                            trimmedMeta.Height,
                            trimmedMeta.MipLevels,
                            (DXGIFormat)(int)trimmedMeta.Format);

                        var sourceDescription = CreateGpuTexture2DDescription(sourceMeta, dxgiFormat, isStaging: false);
                        var sourceTexture = RentPooledTexture2D(gpuJob.ResourcePool, gpuJob.Device, sourceDescription);
                        var uploadStart = TextureProcessingTelemetry.BeginStage();
                        UploadGpuTexture2DSubresources(gpuJob.Context, sourceTexture.Texture, source, sourceMeta, cancellationToken);
                        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Upload, uploadStart);

                        var trimmedDescription = CreateGpuTexture2DDescription(trimmedMeta, dxgiFormat, isStaging: false);
                        var trimmedTexture = RentPooledTexture2D(gpuJob.ResourcePool, gpuJob.Device, trimmedDescription);

                        var dispatchStart = TextureProcessingTelemetry.BeginStage();
                        var itemCount = Math.Max(1, sourceMeta.ArraySize);
                        var faceCount = GetTexture2DFaceCount(sourceMeta);
                        var readbackDescription = CreateGpuTexture2DDescription(trimmedMeta, dxgiFormat, isStaging: true);
                        var readbackTexture = RentPooledTexture2D(gpuJob.ResourcePool, gpuJob.Device, readbackDescription);
                        try
                        {
                            for (var item = 0; item < itemCount; item++)
                            {
                                for (var face = 0; face < faceCount; face++)
                                {
                                    var arraySlice = item * faceCount + face;
                                    for (var mip = 0; mip < trimmedMeta.MipLevels; mip++)
                                    {
                                        cancellationToken.ThrowIfCancellationRequested();

                                        var sourceMip = mip + dropCount;
                                        var sourceSubresource = Resource.CalculateSubResourceIndex(sourceMip, arraySlice, sourceMeta.MipLevels);
                                        var destinationSubresource = Resource.CalculateSubResourceIndex(mip, arraySlice, trimmedMeta.MipLevels);
                                        gpuJob.Context.CopySubresourceRegion(sourceTexture.Texture, sourceSubresource, null, trimmedTexture.Texture, destinationSubresource, 0, 0, 0);
                                    }
                                }
                            }

                            gpuJob.Context.CopyResource(trimmedTexture.Texture, readbackTexture.Texture);
                            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Dispatch, dispatchStart);

                            var trimmedScratch = ScratchImage.Initialize(trimmedMeta);
                            try
                            {
                                var readbackStart = TextureProcessingTelemetry.BeginStage();
                                ReadGpuTexture2DToScratch(gpuJob.Context, readbackTexture.Texture, trimmedScratch, trimmedMeta, cancellationToken);
                                TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Readback, readbackStart);
                                trimmedScratchResult = trimmedScratch;
                                TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, TextureGpuMessages.Backend, TextureGpuMessages.OperationMipTrim, telemetry);
                                return true;
                            }
                            catch
                            {
                                trimmedScratch.Dispose();
                                throw;
                            }
                        }
                        finally
                        {
                            ReturnPooledTexture2D(gpuJob.ResourcePool, readbackTexture);
                            ReturnPooledTexture2D(gpuJob.ResourcePool, trimmedTexture);
                            ReturnPooledTexture2D(gpuJob.ResourcePool, sourceTexture);
                        }
                    }
                },
                _logger,
                cancellationToken,
                TextureGpuMessages.FallbackMipTrim)
            .ConfigureAwait(false);

        return success ? trimmedScratchResult : null;
    }
}
