using System.Buffers;
using Microsoft.Extensions.Logging;
using OtterTex;
using LightlessSync.Services.GpuProcessing;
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
        string? gamePath,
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
        await using var downscaleLease = await _downscaleLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _textureCompressionService.EnsureRuntimeTextureBackendsReadyAsync(cancellationToken).ConfigureAwait(false);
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
            var allowGpuCompression = performanceConfig.EnableGpuTextureProcessing;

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
                        gamePath,
                        preserveOriginal,
                        registerDownscaledPath: true,
                        cancellationToken,
                        allowGpuCompression)
                    .ConfigureAwait(false);
                return;
            }

            if (mapKind == TextureMapKind.Unknown)
            {
                _logger.LogTrace("Skipping downscale for texture {Hash}; texture map kind is unknown.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var indexTexture = IsIndexMap(mapKind);
            isIndexTexture = indexTexture;
            if (!indexTexture)
            {
                if (performanceConfig.EnableNonIndexTextureMipTrim)
                {
                    var trimmedScratch = await TryCreateTrimmedScratchAsync(
                            hash,
                            sourcePath,
                            targetMaxDimension,
                            onlyDownscaleUncompressed,
                            headerInfo,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (trimmedScratch != null)
                    {
                        using (trimmedScratch)
                        {
                            if (await TryFinalizeDownscaledScratchAsync(
                                    hash,
                                    sourcePath,
                                    destination,
                                    mapKind,
                                    gamePath,
                                    preserveOriginal,
                                    headerInfo,
                                    trimmedScratch.Meta.Format,
                                    trimmedScratch,
                                    cancellationToken,
                                    allowGpuCompression).ConfigureAwait(false))
                            {
                                return;
                            }
                        }

                        await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                        return;
                    }
                }

                if (!performanceConfig.EnableNonIndexTextureMipTrim)
                {
                    _logger.LogTrace("Skipping mip trim for non-index texture {Hash}; feature disabled.", hash);
                }

                _logger.LogTrace("Skipping downscale for non-index texture {Hash}; no mip reduction required.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (!performanceConfig.EnableIndexTextureDownscale)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; feature disabled.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (headerInfo is { } headerValue &&
                headerValue.Width <= targetMaxDimension &&
                headerValue.Height <= targetMaxDimension)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; header dimensions {Width}x{Height} within target.", hash, headerValue.Width, headerValue.Height);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            if (onlyDownscaleUncompressed && headerInfo.HasValue && IsBlockCompressedFormat(headerInfo.Value.Format))
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; block compressed format {Format}.", hash, headerInfo.Value.Format);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var usedTopMipOnlySource = TexFileHelper.TryLoadTopMip(sourcePath, out var topMipScratch);
            using var sourceScratch = usedTopMipOnlySource
                ? topMipScratch!
                : TexFileHelper.Load(sourcePath);
            var sourceFormat = sourceScratch.Meta.Format;
            var width = sourceScratch.Meta.Width;
            var height = sourceScratch.Meta.Height;
            var targetSize = CalculateTargetSize(width, height, targetMaxDimension);
            if (targetSize.width == width && targetSize.height == height)
            {
                _logger.LogTrace("Skipping downscale for index texture {Hash}; already within bounds.", hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
                return;
            }

            var hasReencodeTarget = TryResolveCompressionTarget(headerInfo, sourceFormat, out var reencodeTarget);
            var hasInlineAutoCompressionTarget = TryResolveInlineAutoCompressionTarget(
                sourcePath,
                gamePath,
                mapKind,
                headerInfo,
                sourceFormat,
                out _,
                out _);
            var saveTargetFormat = ResolveDownscaleSaveTargetFormat(sourceFormat);
            var gpuEnabled = allowGpuCompression;
            var hasInlineCompressionTarget = hasReencodeTarget || hasInlineAutoCompressionTarget;
            var gpuDownscaleOutputFormat = ResolveGpuDownscaleOutputFormat(saveTargetFormat, hasInlineCompressionTarget);
            ScratchImage resizedScratch;

            GpuJobContext? downscaleGpuJob = null;
            if (gpuEnabled)
            {
                downscaleGpuJob = await _textureCompressionService
                    .TryCreateGpuJobContextAsync(_logger, cancellationToken, GpuJobFlags.TextureProcessing)
                    .ConfigureAwait(false);
            }

            {
                ScratchImage? gpuScratch = null;
                if (downscaleGpuJob != null)
                {
                    using (downscaleGpuJob)
                    {
                        gpuScratch = TryCreateGpuDownscaledScratch(
                            sourceScratch,
                            targetSize.width,
                            targetSize.height,
                            gpuDownscaleOutputFormat,
                            downscaleGpuJob,
                            cancellationToken,
                            out var usedDirectSource);
                        if (gpuScratch != null && usedDirectSource)
                        {
                            _logger.LogDebug(
                                "GPU index downscale for {Hash} used direct 32 bit source format {SourceFormat}.",
                                hash,
                                sourceFormat);
                        }
                    }
                }

                if (gpuScratch != null)
                {
                    if (usedTopMipOnlySource)
                    {
                        _logger.LogDebug(
                            "Index downscale for {Hash} loaded only mip 0 before the GPU path.",
                            hash);
                    }

                    resizedScratch = gpuScratch;
                    _logger.LogDebug(
                        "GPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} to {TargetWidth}x{TargetHeight}{Suffix}",
                        hash,
                        width,
                        height,
                        targetSize.width,
                        targetSize.height,
                        gpuDownscaleOutputFormat == saveTargetFormat ? " and prepared save format." : ".");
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
                    var usedDirectCpuSource = false;
                    if (TextureDirectColorHelper.IsDirect32BitFormat(sourceFormat))
                    {
                        const int bytesPerPixel = 4;
                        var requiredLength = checked(width * height * bytesPerPixel);
                        var directOwner = ArrayPool<byte>.Shared.Rent(requiredLength);
                        try
                        {
                            var directBuffer = directOwner.AsSpan(0, requiredLength);
                            var sourceImage = sourceScratch.GetImage(0, 0, 0);
                            if (!TextureDirectColorHelper.TryCopyToContiguousRgbaBytes(
                                    sourceImage.Pixels,
                                    sourceImage.RowPitch,
                                    width,
                                    height,
                                    sourceFormat,
                                    directBuffer))
                            {
                                throw new InvalidOperationException($"Failed to read direct 32 bit index source format {sourceFormat}.");
                            }

                            resizedScratch = IndexDownscaler.DownscaleToScratch(
                                directBuffer,
                                width,
                                height,
                                targetSize.width,
                                targetSize.height,
                                BlockMultiple);
                            usedDirectCpuSource = true;
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(directOwner);
                        }
                    }
                    else
                    {
                        using var rgbaScratch = sourceScratch.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);
                        var bytesPerPixel = rgbaInfo.Meta.Format.BitsPerPixel() / 8;
                        var requiredLength = checked(width * height * bytesPerPixel);
                        var rgbaPixels = rgbaScratch.Pixels.Slice(0, requiredLength);
                        resizedScratch = IndexDownscaler.DownscaleToScratch(
                            rgbaPixels,
                            width,
                            height,
                            targetSize.width,
                            targetSize.height,
                            BlockMultiple);
                    }

                    TextureProcessingTelemetry.EndStage(ref cpuDownscaleTelemetry, TextureTelemetryStage.Downscale, downscaleStart);
                    TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "index downscale", cpuDownscaleTelemetry, sourcePath);
                    if (usedDirectCpuSource)
                    {
                        _logger.LogDebug(
                            "CPU index downscale for {Hash} used direct 32 bit source format {SourceFormat}.",
                            hash,
                            sourceFormat);
                    }
                    if (usedTopMipOnlySource)
                    {
                        _logger.LogDebug(
                            "Index downscale for {Hash} loaded only mip 0 before the CPU path.",
                            hash);
                    }
                    _logger.LogDebug(
                        "CPU downscaled index texture {Hash} from {SourceWidth}x{SourceHeight} to {TargetWidth}x{TargetHeight}.",
                        hash,
                        width,
                        height,
                        targetSize.width,
                        targetSize.height);
                }
            }

            using (resizedScratch)
            {
                if (await TryFinalizeDownscaledScratchAsync(
                        hash,
                        sourcePath,
                        destination,
                        mapKind,
                        gamePath,
                        preserveOriginal,
                        headerInfo,
                        sourceFormat,
                        resizedScratch,
                        cancellationToken,
                        allowGpuCompression,
                        hasReencodeTarget ? reencodeTarget : null,
                        preferredCompressionIncludeMipMaps: true).ConfigureAwait(false))
                {
                    return;
                }

                _logger.LogTrace(
                    "Skipping downscale for index texture {Hash}; failed to finalize output.",
                    hash);
                await TryAutoCompressAsync(hash, sourcePath, gamePath, mapKind, headerInfo, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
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
    }

    private async Task FinalizeDownscaledDestinationAsync(
        string hash,
        string sourcePath,
        string destination,
        TextureMapKind mapKind,
        string? gamePath,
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

        await TryAutoCompressAsync(hash, destination, gamePath, mapKind, null, cancellationToken, allowGpuCompression, preserveOriginal).ConfigureAwait(false);
    }

    private async Task<T> RunWithCompressionSemaphoreAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await using var compressionLease = await _compressionLimiter.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await action().ConfigureAwait(false);
    }
}
