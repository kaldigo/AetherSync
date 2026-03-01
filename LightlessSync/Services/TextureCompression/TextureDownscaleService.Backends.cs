using System.Buffers;
using System.Runtime.InteropServices;
using Lumina.Data.Files;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using OtterTex;
using OtterImage = OtterTex.Image;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureDownscaleService
{
    private static (int width, int height) CalculateTargetSize(int width, int height, int targetMaxDimension)
    {
        var resultWidth = width;
        var resultHeight = height;

        while (Math.Max(resultWidth, resultHeight) > targetMaxDimension)
        {
            resultWidth = Math.Max(BlockMultiple, resultWidth / 2);
            resultHeight = Math.Max(BlockMultiple, resultHeight / 2);
        }

        return (resultWidth, resultHeight);
    }

    private static ScratchImage CreateScratchImage(Image<Rgba32> image, int width, int height)
    {
        const int BytesPerPixel = 4;
        var requiredLength = width * height * BytesPerPixel;

        static ScratchImage Create(ReadOnlySpan<byte> pixels, int sourceWidth, int sourceHeight)
        {
            var scratchResult = ScratchImage.FromRGBA(pixels, sourceWidth, sourceHeight, out var creationInfo);
            return scratchResult.ThrowIfError(creationInfo);
        }

        if (image.DangerousTryGetSinglePixelMemory(out var pixelMemory))
        {
            var byteSpan = MemoryMarshal.AsBytes(pixelMemory.Span);
            if (byteSpan.Length < requiredLength)
            {
                throw new InvalidOperationException($"Image buffer shorter than expected ({byteSpan.Length} < {requiredLength}).");
            }

            return Create(byteSpan.Slice(0, requiredLength), width, height);
        }

        var rented = ArrayPool<byte>.Shared.Rent(requiredLength);
        try
        {
            var rentedSpan = rented.AsSpan(0, requiredLength);
            image.CopyPixelDataTo(rentedSpan);
            return Create(rentedSpan, width, height);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private bool TryConvertForSave(
        ScratchImage source,
        DXGIFormat sourceFormat,
        out ScratchImage result,
        CancellationToken cancellationToken,
        bool allowGpuConversion)
    {
        var isCompressed = sourceFormat.IsCompressed();
        var targetFormat = ResolveDownscaleSaveTargetFormat(sourceFormat);
        _logger.LogDebug(
            "Downscale convert target {TargetFormat} (source {SourceFormat}, compressed {IsCompressed})",
            targetFormat,
            sourceFormat,
            isCompressed);

        if (allowGpuConversion
            && TryConvertForSaveWithGpu(source, targetFormat, cancellationToken, out result))
        {
            _logger.LogDebug("GPU Downscale convert target {TargetFormat} succeeded.", targetFormat);
            return true;
        }

        try
        {
            result = source.Convert(targetFormat);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to convert downscaled texture to {Format}.{Fallback}",
                targetFormat,
                isCompressed ? " Skipping downscale." : " Falling back to B8G8R8A8.");
            if (isCompressed)
            {
                result = default!;
                return false;
            }

            result = source.Convert(DXGIFormat.B8G8R8A8UNorm);
            return true;
        }
    }

    private bool TryResolveCompressionTarget(TexHeaderInfo? headerInfo, DXGIFormat sourceFormat, out TextureCompressionTarget target)
    {
        if (headerInfo is { } info && TryGetCompressionTarget(info.Format, out target))
        {
            return _textureCompressionService.IsTargetSelectable(target);
        }

        if (sourceFormat.IsCompressed() && BlockCompressedFormatMap.TryGetValue((int)sourceFormat, out target))
        {
            return _textureCompressionService.IsTargetSelectable(target);
        }

        target = default;
        return false;
    }

    private bool TryResolveInlineAutoCompressionTarget(
        string sourcePath,
        TextureMapKind mapKind,
        TexHeaderInfo? headerInfo,
        DXGIFormat sourceFormat,
        out TextureCompressionTarget target,
        out bool includeMipMaps)
    {
        target = default;
        includeMipMaps = false;

        var performanceConfig = _playerPerformanceConfigService.Current;
        if (!performanceConfig.EnableUncompressedTextureCompression)
        {
            return false;
        }

        if (!TryResolveAutoCompressionSourceFormat(headerInfo, sourceFormat, out var sourceTextureFormat))
        {
            return false;
        }

        if (IsBlockCompressedFormat(sourceTextureFormat))
        {
            return false;
        }

        if (!IsAutoCompressSourceFormat(sourceTextureFormat))
        {
            return false;
        }

        var suggestion = TextureMetadataHelper.GetSuggestedTarget(sourceTextureFormat.ToString(), mapKind, sourcePath);
        if (suggestion is null)
        {
            return false;
        }

        target = _textureCompressionService.NormalizeTarget(suggestion.Value.Target);
        if (!_textureCompressionService.IsTargetSelectable(target))
        {
            return false;
        }

        includeMipMaps = !performanceConfig.SkipUncompressedTextureCompressionMipMaps;
        return true;
    }

    private static bool TryResolveAutoCompressionSourceFormat(
        TexHeaderInfo? headerInfo,
        DXGIFormat sourceFormat,
        out TexFile.TextureFormat format)
    {
        if (headerInfo is { } info)
        {
            format = info.Format;
            return true;
        }

        format = sourceFormat switch
        {
            DXGIFormat.B8G8R8A8UNorm => TexFile.TextureFormat.B8G8R8A8,
            DXGIFormat.B8G8R8X8UNorm => TexFile.TextureFormat.B8G8R8X8,
            DXGIFormat.B4G4R4A4UNorm => TexFile.TextureFormat.B4G4R4A4,
            DXGIFormat.B5G5R5A1UNorm => TexFile.TextureFormat.B5G5R5A1,
            DXGIFormat.R8UNorm => TexFile.TextureFormat.L8,
            DXGIFormat.A8UNorm => TexFile.TextureFormat.A8,
            _ => TexFile.TextureFormat.Unknown,
        };

        return format != TexFile.TextureFormat.Unknown;
    }

    private async Task<bool> TryCompressDownscaledScratchAsync(
        string hash,
        string destination,
        ScratchImage resizedScratch,
        TextureCompressionTarget target,
        bool includeMipMaps,
        CancellationToken cancellationToken,
        bool allowGpuCompression)
    {
        try
        {
            _logger.LogDebug("Downscale inline compress target {Target} for {Hash}.", target, hash);
            var compressed = await RunWithCompressionSemaphoreAsync(
                    () => _textureCompressionService.TryCompressScratchToFileAsync(
                        resizedScratch,
                        destination,
                        target,
                        includeMipMaps,
                        allowGpuCompression,
                        cancellationToken),
                    cancellationToken)
                .ConfigureAwait(false);

            if (!compressed)
            {
                TryDelete(destination);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inline compress downscaled texture {Hash} to {Target}.", hash, target);
            TryDelete(destination);
            return false;
        }
    }

    private async Task TryAutoCompressAsync(
        string hash,
        string texturePath,
        TextureMapKind mapKind,
        TexHeaderInfo? headerInfo,
        CancellationToken cancellationToken,
        bool allowGpuCompression,
        bool preserveOriginal)
    {
        var performanceConfig = _playerPerformanceConfigService.Current;
        if (!performanceConfig.EnableUncompressedTextureCompression)
        {
            return;
        }

        var mutableTexturePath = await ManagedAssetPathUtils.ResolveMutableManagedPathAsync(
                _fileCacheManager,
                hash,
                texturePath,
                "tex",
                cancellationToken,
                attempts: 1)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(mutableTexturePath))
        {
            _logger.LogWarning(
                "Skipping auto-compress for texture {Hash}; no mutable cache path resolved from: {Path}",
                hash,
                texturePath);
            return;
        }
        texturePath = mutableTexturePath;
        var originalTexturePath = texturePath;
        var shouldPreserveOriginal = preserveOriginal || performanceConfig.KeepOriginalTextureFiles;
        var redirectedToDownscaledPath = false;

        if (shouldPreserveOriginal
            && !string.IsNullOrWhiteSpace(hash)
            && !IsManagedDownscaledPath(texturePath))
        {
            var downscaledOutputPath = Path.Combine(GetDownscaledDirectory(), $"{hash}.tex");
            if (!string.Equals(texturePath, downscaledOutputPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!_fileCacheManager.CanMutateCacheFilePath(downscaledOutputPath))
                {
                    _logger.LogWarning("Skipping auto-compress for texture {Hash}, destination path is outside managed cache roots: {Path}", hash, downscaledOutputPath);
                    return;
                }

                try
                {
                    var outputDirectory = Path.GetDirectoryName(downscaledOutputPath);
                    if (!string.IsNullOrWhiteSpace(outputDirectory))
                    {
                        Directory.CreateDirectory(outputDirectory);
                    }

                    File.Copy(texturePath, downscaledOutputPath, overwrite: true);
                    texturePath = downscaledOutputPath;
                    redirectedToDownscaledPath = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Skipping auto-compress for texture {Hash}, failed to create preserved output at: {Path}", hash, downscaledOutputPath);
                    return;
                }
            }
        }

        var info = headerInfo ?? (TryReadTexHeader(texturePath, out var header) ? header : (TexHeaderInfo?)null);
        if (!info.HasValue)
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; unable to read header.", hash);
            return;
        }

        if (IsBlockCompressedFormat(info.Value.Format))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; already block-compressed.", hash);
            return;
        }

        if (!IsAutoCompressSourceFormat(info.Value.Format))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; unsupported format {Format}.", hash, info.Value.Format);
            return;
        }

        var suggestion = TextureMetadataHelper.GetSuggestedTarget(info.Value.Format.ToString(), mapKind, texturePath);
        if (suggestion is null)
        {
            return;
        }

        var target = _textureCompressionService.NormalizeTarget(suggestion.Value.Target);
        if (!_textureCompressionService.IsTargetSelectable(target))
        {
            _logger.LogTrace("Skipping auto-compress for texture {Hash}; target {Target} not supported.", hash, target);
            return;
        }

        _logger.LogDebug(
            "Auto-compressing texture {Hash} ({Path}) format {Format} map {MapKind} -> {Target}",
            hash,
            texturePath,
            info.Value.Format,
            mapKind,
            target);

        try
        {
            await RunWithCompressionSemaphoreAsync(
                async () =>
                {
                    var includeMipMaps = !performanceConfig.SkipUncompressedTextureCompressionMipMaps;
                    var request = new TextureCompressionRequest(texturePath, Array.Empty<string>(), target);
                    await _textureCompressionService
                        .ConvertTexturesAsync(new[] { request }, null, cancellationToken, requestRedraw: false, includeMipMaps: includeMipMaps, allowGpuCompression: allowGpuCompression)
                        .ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            if (redirectedToDownscaledPath)
            {
                RegisterDownscaledTexture(hash, originalTexturePath, texturePath, preserveOriginal: true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-compress failed for texture {Hash} ({Path})", hash, texturePath);
        }
    }

    private static bool IsAutoCompressSourceFormat(TexFile.TextureFormat format)
        => format == TexFile.TextureFormat.B8G8R8A8
            || format == TexFile.TextureFormat.B8G8R8X8
            || format == TexFile.TextureFormat.B4G4R4A4
            || format == TexFile.TextureFormat.B5G5R5A1;

    private static bool IsIndexMap(TextureMapKind kind)
        => kind is TextureMapKind.Mask
            or TextureMapKind.Index;

    private Task<bool> TryDropTopMipAsync(
        string hash,
        string sourcePath,
        string destination,
        int targetMaxDimension,
        bool onlyDownscaleUncompressed,
        bool preserveOriginal,
        TexHeaderInfo? headerInfo = null,
        CancellationToken cancellationToken = default)
    {
        TexHeaderInfo? header = headerInfo;
        int dropCount = -1;
        int originalWidth = 0;
        int originalHeight = 0;
        int originalMipLevels = 0;

        try
        {
            if (!File.Exists(sourcePath))
            {
                _logger.LogWarning("Cannot trim mip levels for texture {Hash}; source path missing: {Path}", hash, sourcePath);
                return Task.FromResult(false);
            }

            if (header is null && TryReadTexHeader(sourcePath, out var discoveredHeader))
            {
                header = discoveredHeader;
            }

            if (header is TexHeaderInfo info)
            {
                if (onlyDownscaleUncompressed && IsBlockCompressedFormat(info.Format))
                {
                    _logger.LogTrace("Skipping mip trim for texture {Hash}; block compressed format {Format}.", hash, info.Format);
                    return Task.FromResult(false);
                }

                if (info.MipLevels <= 1)
                {
                    return Task.FromResult(false);
                }

                var headerDepth = info.Depth == 0 ? 1 : info.Depth;
                if (!ShouldTrimDimensions(info.Width, info.Height, headerDepth, targetMaxDimension))
                {
                    return Task.FromResult(false);
                }
            }

            using var original = TexFileHelper.Load(sourcePath);
            var meta = original.Meta;
            originalWidth = meta.Width;
            originalHeight = meta.Height;
            originalMipLevels = meta.MipLevels;
            if (meta.MipLevels <= 1)
            {
                return Task.FromResult(false);
            }

            if (!ShouldTrim(meta, targetMaxDimension))
            {
                return Task.FromResult(false);
            }

            var targetSize = CalculateTargetSize(meta.Width, meta.Height, targetMaxDimension);
            dropCount = CalculateDropCount(meta, targetSize.width, targetSize.height);
            if (dropCount <= 0)
            {
                return Task.FromResult(false);
            }

            var gpuEnabled = _playerPerformanceConfigService.Current.EnableGpuTextureCompression;
            if (gpuEnabled && TryTrimMipChainWithGpu(original, dropCount, cancellationToken, out var gpuTrimmed))
            {
                using (gpuTrimmed)
                {
                    TexFileHelper.Save(destination, gpuTrimmed);
                }

                RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
                _logger.LogDebug("GPU trimmed {DropCount} top mip level(s) for texture {Hash} -> {Path}", dropCount, hash, destination);
                return Task.FromResult(true);
            }

            var cpuTrimTelemetry = default(TextureTelemetryData);
            TextureProcessingTelemetry.SetDimensions(
                ref cpuTrimTelemetry,
                meta.Width,
                meta.Height,
                ReduceDimension(meta.Width, dropCount),
                ReduceDimension(meta.Height, dropCount),
                meta.MipLevels - dropCount,
                (DXGIFormat)(int)meta.Format);
            var trimStart = TextureProcessingTelemetry.BeginStage();
            using var trimmed = TrimMipChain(original, dropCount);
            TextureProcessingTelemetry.EndStage(ref cpuTrimTelemetry, TextureTelemetryStage.Trim, trimStart);
            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(destination, trimmed);
            TextureProcessingTelemetry.EndStage(ref cpuTrimTelemetry, TextureTelemetryStage.Save, saveStart);
            RegisterDownscaledTexture(hash, sourcePath, destination, preserveOriginal);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "mip trim", cpuTrimTelemetry, destination);
            _logger.LogDebug("CPU trimmed {DropCount} top mip level(s) for texture {Hash} -> {Path}", dropCount, hash, destination);
            return Task.FromResult(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to trim mips for texture {Hash} from {SourcePath} -> {Destination}. TargetMax={TargetMaxDimension}, OnlyUncompressed={OnlyDownscaleUncompressed}, HeaderFormat={HeaderFormat}, OriginalSize={OriginalWidth}x{OriginalHeight}, OriginalMipLevels={OriginalMipLevels}, DropAttempt={DropCount}",
                hash,
                sourcePath,
                destination,
                targetMaxDimension,
                onlyDownscaleUncompressed,
                header?.Format,
                originalWidth,
                originalHeight,
                originalMipLevels,
                dropCount);
            TryDelete(destination);
            return Task.FromResult(false);
        }
    }

    private static int CalculateDropCount(in TexMeta meta, int targetWidth, int targetHeight)
    {
        var drop = 0;
        var width = meta.Width;
        var height = meta.Height;

        while ((width > targetWidth || height > targetHeight) && drop + 1 < meta.MipLevels)
        {
            drop++;
            width = ReduceDimension(width);
            height = ReduceDimension(height);
        }

        return drop;
    }

    private static ScratchImage TrimMipChain(ScratchImage source, int dropCount)
    {
        var meta = source.Meta;
        var newMeta = meta;
        newMeta.MipLevels = meta.MipLevels - dropCount;
        newMeta.Width = ReduceDimension(meta.Width, dropCount);
        newMeta.Height = ReduceDimension(meta.Height, dropCount);
        if (meta.Dimension == TexDimension.Tex3D)
        {
            newMeta.Depth = ReduceDimension(meta.Depth, dropCount);
        }

        var result = ScratchImage.Initialize(newMeta);
        CopyMipChainData(source, result, dropCount, meta);
        return result;
    }

    private static unsafe void CopyMipChainData(ScratchImage source, ScratchImage destination, int dropCount, in TexMeta sourceMeta)
    {
        var destinationMeta = destination.Meta;
        var arraySize = Math.Max(1, sourceMeta.ArraySize);
        var isCube = sourceMeta.IsCubeMap;
        var isVolume = sourceMeta.Dimension == TexDimension.Tex3D;

        for (var item = 0; item < arraySize; item++)
        {
            for (var mip = 0; mip < destinationMeta.MipLevels; mip++)
            {
                var sourceMip = mip + dropCount;
                var sliceCount = GetSliceCount(sourceMeta, sourceMip, isCube, isVolume);

                for (var slice = 0; slice < sliceCount; slice++)
                {
                    var srcImage = source.GetImage(sourceMip, item, slice);
                    var dstImage = destination.GetImage(mip, item, slice);
                    CopyImage(srcImage, dstImage);
                }
            }
        }
    }

    private static int GetSliceCount(in TexMeta meta, int mip, bool isCube, bool isVolume)
    {
        if (isCube)
        {
            return 6;
        }

        if (isVolume)
        {
            return Math.Max(1, meta.Depth >> mip);
        }

        return 1;
    }

    private static unsafe void CopyImage(in OtterImage source, in OtterImage destination)
    {
        var srcPtr = (byte*)source.Pixels;
        var dstPtr = (byte*)destination.Pixels;
        var bytesToCopy = Math.Min(source.SlicePitch, destination.SlicePitch);
        System.Buffer.MemoryCopy(srcPtr, dstPtr, destination.SlicePitch, bytesToCopy);
    }

    private static int ReduceDimension(int value, int iterations)
    {
        var result = value;
        for (var i = 0; i < iterations; i++)
        {
            result = ReduceDimension(result);
        }

        return result;
    }

    private static int ReduceDimension(int value)
        => value <= 1 ? 1 : Math.Max(1, value / 2);

    private static bool ShouldTrim(in TexMeta meta, int targetMaxDimension)
    {
        var depth = meta.Dimension == TexDimension.Tex3D ? Math.Max(1, meta.Depth) : 1;
        return ShouldTrimDimensions(meta.Width, meta.Height, depth, targetMaxDimension);
    }

    private static bool ShouldTrimDimensions(int width, int height, int depth, int targetMaxDimension)
    {
        if (width <= targetMaxDimension && height <= targetMaxDimension && depth <= targetMaxDimension)
        {
            return false;
        }

        return true;
    }
}
