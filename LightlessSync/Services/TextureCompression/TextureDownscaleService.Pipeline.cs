using Microsoft.Extensions.Logging;
using OtterTex;
using SixLabors.ImageSharp.PixelFormats;
using LightlessSync.Utils;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private async Task DownscaleInternalAsync(
        string hash,
        string sourcePath,
        TextureMapKind mapKind,
        bool preserveOriginal,
        CancellationToken cancellationToken)
    {
        var queuedSourcePath = sourcePath;
        TexHeaderInfo? headerInfo = null;
        string? destination = null;
        int targetMaxDimension = 0;
        bool onlyDownscaleUncompressed = false;
        bool? isIndexTexture = null;
        var downscaleSemaphoreHeld = false;

        var readinessResult = await _assetReadinessService.WaitForReadyAsync(hash, "tex", cancellationToken).ConfigureAwait(false);
        if (!readinessResult)
        {
            _logger.LogDebug("Downscale readiness completed with failed ownership for texture {Hash}; continuing with current file state.", hash);
        }

        await _downscaleSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        downscaleSemaphoreHeld = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var mutationLease = await _assetReadinessService
                .AcquireMutationLeaseAsync(hash, "tex", cancellationToken)
                .ConfigureAwait(false);

            if (!TryResolveLiveSourcePath(hash, sourcePath, out sourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; source path missing and no live replacement path was found: {Path}",
                    hash,
                    queuedSourcePath);
                return;
            }

            if (!string.Equals(queuedSourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogTrace(
                    "Resolved downscale source for texture {Hash}: {QueuedPath} -> {ResolvedPath}",
                    hash,
                    queuedSourcePath,
                    sourcePath);
            }

            var mutableSourcePath = await ManagedAssetPathUtils.ResolveMutableManagedPathAsync(
                    _fileCacheManager,
                    hash,
                    sourcePath,
                    "tex",
                    cancellationToken,
                    attempts: 1)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(mutableSourcePath))
            {
                _logger.LogDebug(
                    "Skipping downscale for texture {Hash}; no mutable cache path resolved from: {Path}",
                    hash,
                    sourcePath);
                return;
            }

            sourcePath = mutableSourcePath;

            headerInfo = TryReadTexHeader(sourcePath, out var header)
                ? header
                : (TexHeaderInfo?)null;
            var performanceConfig = _playerPerformanceConfigService.Current;
            targetMaxDimension = ResolveTargetMaxDimension();
            onlyDownscaleUncompressed = performanceConfig.OnlyDownscaleUncompressedTextures;
            var allowGpuCompression = performanceConfig.EnableGpuTextureCompression;

            if (onlyDownscaleUncompressed && !headerInfo.HasValue)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; format unknown and only-uncompressed enabled.", hash);
                return;
            }

            destination = Path.Combine(GetDownscaledDirectory(), $"{hash}.tex");
            if (File.Exists(destination))
            {
                await FinalizeDownscaledDestinationAsync(
                        hash,
                        sourcePath,
                        destination,
                        mapKind,
                        preserveOriginal,
                        registerDownscaledPath: true,
                        cancellationToken,
                        allowGpuCompression)
                    .ConfigureAwait(false);
                return;
            }

            var indexTexture = IsIndexMap(mapKind);
            isIndexTexture = indexTexture;
            if (!indexTexture)
            {
                if (performanceConfig.EnableNonIndexTextureMipTrim
                    && await TryDropTopMipAsync(
                            hash,
                            sourcePath,
                            destination,
                            targetMaxDimension,
                            onlyDownscaleUncompressed,
                            preserveOriginal,
                            headerInfo,
                            cancellationToken).ConfigureAwait(false))
                {
                    await FinalizeDownscaledDestinationAsync(
                            hash,
                            sourcePath,
                            destination,
                            mapKind,
                            preserveOriginal,
                            registerDownscaledPath: false,
                            cancellationToken,
                            allowGpuCompression)
                        .ConfigureAwait(false);
                    return;
                }

                if (!performanceConfig.EnableNonIndexTextureMipTrim)
                {
                    _logger.LogTrace("Skipping mip trim for non-index texture {Hash}; feature disabled.", hash);
                }

                _logger.LogTrace("Skipping downscale for non-index texture {Hash}; no mip reduction required.", hash);
                await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (!performanceConfig.EnableIndexTextureDownscale)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; feature disabled.", hash);
                await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (headerInfo is { } headerValue &&
                headerValue.Width <= targetMaxDimension &&
                headerValue.Height <= targetMaxDimension)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; header dimensions {Width}x{Height} within target.", hash, headerValue.Width, headerValue.Height);
                await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (onlyDownscaleUncompressed && headerInfo.HasValue && IsBlockCompressedFormat(headerInfo.Value.Format))
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; block compressed format {Format}.", hash, headerInfo.Value.Format);
                await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            using var sourceScratch = TexFileHelper.Load(sourcePath);
            var sourceFormat = sourceScratch.Meta.Format;
            using var rgbaScratch = sourceScratch.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);

            var bytesPerPixel = rgbaInfo.Meta.Format.BitsPerPixel() / 8;
            var width = rgbaInfo.Meta.Width;
            var height = rgbaInfo.Meta.Height;
            var requiredLength = width * height * bytesPerPixel;

            var rgbaPixels = rgbaScratch.Pixels.Slice(0, requiredLength);
            var targetSize = CalculateTargetSize(width, height, targetMaxDimension);
            if (targetSize.width == width && targetSize.height == height)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; already within bounds.", hash);
                await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var hasReencodeTarget = TryResolveCompressionTarget(headerInfo, sourceFormat, out var reencodeTarget);
            var hasInlineAutoCompressionTarget = TryResolveInlineAutoCompressionTarget(
                sourcePath,
                mapKind,
                headerInfo,
                sourceFormat,
                out var inlineAutoCompressionTarget,
                out var inlineAutoCompressMipMaps);
            var saveTargetFormat = ResolveDownscaleSaveTargetFormat(sourceFormat);
            var gpuEnabled = allowGpuCompression;
            var hasInlineCompressionTarget = hasReencodeTarget || hasInlineAutoCompressionTarget;
            var gpuDownscaleOutputFormat = ResolveGpuDownscaleOutputFormat(saveTargetFormat, hasInlineCompressionTarget);
            var resizedScratchReadyForSave = false;
            ScratchImage resizedScratch;
            if (gpuEnabled
                && TryCreateGpuDownscaledScratch(
                    rgbaPixels,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height,
                    gpuDownscaleOutputFormat,
                    cancellationToken,
                    out var gpuScratch))
            {
                resizedScratch = gpuScratch;
                resizedScratchReadyForSave = gpuDownscaleOutputFormat == saveTargetFormat;
                _logger.LogDebug(
                    "GPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} to {TargetWidth}x{TargetHeight}{Suffix}",
                    hash,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height,
                    resizedScratchReadyForSave ? " and prepared save format." : ".");
            }
            else
            {
                var cpuDownscaleTelemetry = default(TextureTelemetryData);
                TextureProcessingTelemetry.SetDimensions(
                    ref cpuDownscaleTelemetry,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height,
                    mipLevels: 1,
                    DXGIFormat.R8G8B8A8UNorm);
                var downscaleStart = TextureProcessingTelemetry.BeginStage();
                using var originalImage = SixLabors.ImageSharp.Image.LoadPixelData<Rgba32>(rgbaPixels, width, height);
                using var resized = IndexDownscaler.Downscale(originalImage, targetSize.width, targetSize.height, BlockMultiple);
                resizedScratch = CreateScratchImage(resized, targetSize.width, targetSize.height);
                TextureProcessingTelemetry.EndStage(ref cpuDownscaleTelemetry, TextureTelemetryStage.Downscale, downscaleStart);
                TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "index downscale", cpuDownscaleTelemetry, sourcePath);
                _logger.LogDebug(
                    "CPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} to {TargetWidth}x{TargetHeight}.",
                    hash,
                    width,
                    height,
                    targetSize.width,
                    targetSize.height);
            }

            using (resizedScratch)
            {
                if (hasReencodeTarget
                    && await TryCompressDownscaledScratchAsync(
                            hash,
                            destination,
                            resizedScratch,
                            reencodeTarget,
                            includeMipMaps: true,
                            cancellationToken,
                            allowGpuCompression).ConfigureAwait(false))
                {
                    await FinalizeDownscaledDestinationAsync(
                            hash,
                            sourcePath,
                            destination,
                            mapKind,
                            preserveOriginal,
                            registerDownscaledPath: true,
                            cancellationToken,
                            allowGpuCompression,
                            runAutoCompress: false)
                        .ConfigureAwait(false);
                    return;
                }

                if (hasInlineAutoCompressionTarget
                    && await TryCompressDownscaledScratchAsync(
                            hash,
                            destination,
                            resizedScratch,
                            inlineAutoCompressionTarget,
                            inlineAutoCompressMipMaps,
                            cancellationToken,
                            allowGpuCompression).ConfigureAwait(false))
                {
                    await FinalizeDownscaledDestinationAsync(
                            hash,
                            sourcePath,
                            destination,
                            mapKind,
                            preserveOriginal,
                            registerDownscaledPath: true,
                            cancellationToken,
                            allowGpuCompression,
                            runAutoCompress: false)
                        .ConfigureAwait(false);
                    return;
                }

                if (resizedScratchReadyForSave)
                {
                    TexFileHelper.Save(destination, resizedScratch);
                    await FinalizeDownscaledDestinationAsync(
                            hash,
                            sourcePath,
                            destination,
                            mapKind,
                            preserveOriginal,
                            registerDownscaledPath: true,
                            cancellationToken,
                            allowGpuCompression)
                        .ConfigureAwait(false);
                    return;
                }

                if (!TryConvertForSave(
                        resizedScratch,
                        sourceFormat,
                        out var finalScratch,
                        cancellationToken,
                        gpuEnabled))
                {
                    _logger.LogTrace(
                        "Skipping downscale for index texture {Hash}; failed to re-encode to {Format}.",
                        hash,
                        sourceFormat);
                    await TryAutoCompressAsync(hash, sourcePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                    return;
                }

                using (finalScratch)
                {
                    TexFileHelper.Save(destination, finalScratch);
                }

                await FinalizeDownscaledDestinationAsync(
                        hash,
                        sourcePath,
                        destination,
                        mapKind,
                        preserveOriginal,
                        registerDownscaledPath: true,
                        cancellationToken,
                        allowGpuCompression)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            TryDelete(destination);
            _logger.LogWarning(
                ex,
                "Texture downscale failed for {Hash} ({MapKind}) from {SourcePath} -> {Destination}. TargetMax={TargetMaxDimension}, OnlyUncompressed={OnlyDownscaleUncompressed}, IsIndex={IsIndexTexture}, HeaderFormat={HeaderFormat}",
                hash,
                mapKind,
                sourcePath,
                destination ?? "<unresolved>",
                targetMaxDimension,
                onlyDownscaleUncompressed,
                isIndexTexture,
                headerInfo?.Format);
        }
        finally
        {
            if (downscaleSemaphoreHeld)
            {
                _downscaleSemaphore.Release();
            }
        }
    }

    private async Task FinalizeDownscaledDestinationAsync(
        string hash,
        string sourcePath,
        string destination,
        TextureMapKind mapKind,
        bool preserveOriginal,
        bool registerDownscaledPath,
        CancellationToken cancellationToken,
        bool allowGpuCompression,
        bool runAutoCompress = true)
    {
        if (registerDownscaledPath)
        {
            RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
        }

        if (!runAutoCompress)
        {
            return;
        }

        await TryAutoCompressAsync(hash, destination, mapKind, null, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
    }

    private async Task RunWithCompressionSemaphoreAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        await _compressionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _compressionSemaphore.Release();
        }
    }

    private async Task<T> RunWithCompressionSemaphoreAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _compressionSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _compressionSemaphore.Release();
        }
    }
}
