using LightlessSync.Interop.Ipc;
using LightlessSync.Services.GpuProcessing;
using Microsoft.Extensions.Logging;
using OtterTex;
using Penumbra.Api.Enums;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    private readonly record struct TextureWriteResult(
        TextureTelemetryData Telemetry,
        string Backend,
        string Operation,
        string? Note = null);

    private async Task<bool> TryRunDirectConversionAsync(
        TextureCompressionRequest request,
        TextureType targetType,
        DXGIFormat targetFormat,
        int total,
        int completedBefore,
        IProgress<TextureConversionProgress>? progress,
        CancellationToken token,
        bool includeMipMaps,
        bool allowGpuCompression,
        bool allowPenumbraMutation)
    {
        var primaryPath = request.PrimaryFilePath;
        if (!string.Equals(Path.GetExtension(primaryPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var displayJob = new TextureConversionJob(
            primaryPath,
            primaryPath,
            targetType,
            IncludeMipMaps: includeMipMaps,
            request.DuplicateFilePaths);

        progress?.Report(new TextureConversionProgress(completedBefore, total, displayJob));

        if (!await TryCompressTextureFileToFileAsync(
                primaryPath,
                displayJob.OutputFile,
                targetFormat,
                includeMipMaps,
                allowGpuCompression,
                token,
                allowPenumbraMutation).ConfigureAwait(false))
        {
            return false;
        }

        CopyDuplicateTargets(displayJob.OutputFile, displayJob.DuplicateTargets, allowPenumbraMutation);
        UpdateFileCache(displayJob, allowPenumbraMutation);
        progress?.Report(new TextureConversionProgress(completedBefore + 1, total, displayJob));
        return true;
    }

    internal async Task<bool> TryCompressTextureFileToFileAsync(
        string inputPath,
        string outputPath,
        TextureCompressionTarget target,
        bool includeMipMaps,
        bool allowGpuCompression,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        if (!TryGetDxgiTarget(target, out var targetFormat))
        {
            return false;
        }

        return await TryCompressTextureFileToFileAsync(
                inputPath,
                outputPath,
                targetFormat,
                includeMipMaps,
                allowGpuCompression,
                token,
                allowPenumbraMutation)
            .ConfigureAwait(false);
    }

    internal async Task<bool> TryCompressTextureFileToFileAsync(
        string inputPath,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        bool allowGpuCompression,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);

        if (!_fileCacheManager.CanMutateManagedFilePath(outputPath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing direct texture compression outside allowed managed roots: {Path}", outputPath);
            return false;
        }

        if (!string.Equals(Path.GetExtension(inputPath), ".tex", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetExtension(outputPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "compress");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);

        try
        {
            var writeResult = await TryWriteCompressedTextureFileAsync(
                    inputPath,
                    stagingPath,
                    targetFormat,
                    includeMipMaps,
                    allowGpuCompression,
                    token)
                .ConfigureAwait(false);
            if (writeResult is null)
            {
                return false;
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            LogTextureWrite(writeResult.Value, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Direct texture conversion failed for {InputPath} -> {OutputPath}.", inputPath, outputPath);
            return false;
        }
        finally
        {
            CleanupBackup(stagingPath);
        }
    }

    internal async Task<bool> TrySaveScratchToFileAsync(
        ScratchImage source,
        string outputPath,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        token.ThrowIfCancellationRequested();
        await EnsureRuntimeTextureBackendsReadyAsync(token).ConfigureAwait(false);

        if (!_fileCacheManager.CanMutateManagedFilePath(outputPath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing scratch save outside allowed managed roots: {Path}", outputPath);
            return false;
        }

        if (!string.Equals(Path.GetExtension(outputPath), ".tex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stagingPath = CreateSiblingStagingPath(outputPath, "save");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(stagingPath);
        using var outputWrite = _fileCacheManager.BeginManagedCacheWrite(outputPath);

        try
        {
            var telemetry = default(TextureTelemetryData);
            TextureProcessingTelemetry.SetDimensions(
                ref telemetry,
                source.Meta.Width,
                source.Meta.Height,
                source.Meta.Width,
                source.Meta.Height,
                source.Meta.MipLevels,
                source.Meta.Format);

            var saveStart = TextureProcessingTelemetry.BeginStage();
            TexFileHelper.Save(stagingPath, source);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Save, saveStart);

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"Scratch save produced no output for {stagingPath}.");
            }

            await CommitStagedOutputAsync(stagingPath, outputPath, token).ConfigureAwait(false);
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "save scratch", telemetry, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save scratch texture to {Path}.", outputPath);
            return false;
        }
        finally
        {
            CleanupBackup(stagingPath);
        }
    }

    private async Task<TextureWriteResult?> TryWriteCompressedTextureFileAsync(
        string inputPath,
        string stagingPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        bool allowGpuCompression,
        CancellationToken token)
    {
        if (allowGpuCompression
            && _performanceConfigService.Current.EnableGpuTextureProcessing
            && IsGpuCompressionFormatSupported(targetFormat))
        {
            var gpuResult = await TryWriteCompressedTextureFileWithGpuAsync(
                    inputPath,
                    stagingPath,
                    targetFormat,
                    includeMipMaps,
                    token)
                .ConfigureAwait(false);
            if (gpuResult is not null)
            {
                return gpuResult;
            }
        }

        return await TryWriteCompressedTextureFileWithCpuAsync(
                inputPath,
                stagingPath,
                targetFormat,
                includeMipMaps,
                token)
            .ConfigureAwait(false);
    }

    private async Task<TextureWriteResult?> TryWriteCompressedTextureFileWithCpuAsync(
        string inputPath,
        string stagingPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        try
        {
            var telemetry = default(TextureTelemetryData);
            await Task.Run(
                    () => telemetry = RunCpuTextureCompression(inputPath, stagingPath, targetFormat, includeMipMaps, token),
                    token)
                .ConfigureAwait(false);

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"CPU conversion produced no output for {stagingPath}.");
            }

            return new TextureWriteResult(telemetry, "cpu", "compress");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CPU texture conversion failed for {Path}.", inputPath);
            return null;
        }
    }

    private async Task<TextureWriteResult?> TryWriteCompressedTextureFileWithGpuAsync(
        string inputPath,
        string stagingPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        var telemetry = default(TextureTelemetryData);
        var succeeded = await TryRunGpuFallbackAsync(
                async () =>
                {
                    var gpuJob = await TryCreateGpuJobContextAsync(_logger, token, GpuJobFlags.TextureProcessing).ConfigureAwait(false);
                    if (gpuJob is null)
                    {
                        throw new InvalidOperationException("GPU job context is unavailable.");
                    }

                    using (gpuJob)
                    {
                        await Task.Run(
                                () => telemetry = RunGpuTextureCompression(inputPath, stagingPath, targetFormat, gpuJob, includeMipMaps, token),
                                token)
                            .ConfigureAwait(false);
                    }

                    if (!IsValidConversionResult(stagingPath))
                    {
                        throw new InvalidOperationException($"GPU conversion produced no output for {stagingPath}.");
                    }

                    return true;
                },
                _logger,
                token,
                TextureGpuMessages.BuildTextureConversionFallback(inputPath),
                LogLevel.Warning)
            .ConfigureAwait(false);

        if (!succeeded)
        {
            return null;
        }

        return new TextureWriteResult(
            telemetry,
            TextureGpuMessages.Backend,
            TextureGpuMessages.OperationCompress,
            TextureGpuMessages.NoteMergedStages);
    }

    private void LogTextureWrite(in TextureWriteResult result, string outputPath)
        => TextureProcessingTelemetry.Log(
            _logger,
            LogLevel.Debug,
            result.Backend,
            result.Operation,
            result.Telemetry,
            outputPath,
            result.Note);

    private static string CreateSiblingStagingPath(string filePath, string label)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".tmp";
        }

        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
        return Path.Combine(directory ?? string.Empty, $"{fileNameWithoutExtension}.{label}.{Guid.NewGuid():N}{extension}");
    }

    private static async Task CommitStagedOutputAsync(string stagingPath, string destinationPath, CancellationToken token)
    {
        if (!File.Exists(stagingPath))
        {
            throw new FileNotFoundException($"Cannot commit missing staged texture {stagingPath}.", stagingPath);
        }

        await WaitForAccessAsync(destinationPath, token).ConfigureAwait(false);

        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        File.Move(stagingPath, destinationPath, overwrite: true);
    }
}
