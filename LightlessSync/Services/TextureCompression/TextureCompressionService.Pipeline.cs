using LightlessSync.Interop.Ipc;
using Microsoft.Extensions.Logging;
using Penumbra.Api.Enums;

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    public async Task ConvertTexturesAsync(
        IReadOnlyList<TextureCompressionRequest> requests,
        IProgress<TextureConversionProgress>? progress,
        CancellationToken token,
        bool requestRedraw = true,
        bool includeMipMaps = true,
        bool allowGpuCompression = true,
        bool allowPenumbraMutation = false)
    {
        if (requests.Count == 0)
        {
            return;
        }

        var total = requests.Count;
        var completed = 0;

        foreach (var request in requests)
        {
            token.ThrowIfCancellationRequested();
            if (!TrySanitizeRequestForMutation(request, allowPenumbraMutation, out var sanitizedRequest))
            {
                completed++;
                continue;
            }

            if (!TextureCompressionCapabilities.TryGetPenumbraTarget(sanitizedRequest.Target, sanitizedRequest.PrimaryFilePath, out var textureType))
            {
                _logger.LogWarning("Unsupported compression target {Target} requested.", sanitizedRequest.Target);
                completed++;
                continue;
            }

            if (!requestRedraw)
            {
                if (!TryGetDxgiTarget(sanitizedRequest.Target, out var targetFormat))
                {
                    _logger.LogWarning("Unsupported compression target {Target} requested.", sanitizedRequest.Target);
                    completed++;
                    continue;
                }

                if (allowGpuCompression
                    && _performanceConfigService.Current.EnableGpuTextureCompression
                    && IsGpuCompressionFormatSupported(targetFormat)
                    && await TryRunGpuConversionAsync(
                            sanitizedRequest,
                            textureType,
                            targetFormat,
                            total,
                            completed,
                            progress,
                            token,
                            includeMipMaps,
                            allowPenumbraMutation)
                        .ConfigureAwait(false))
                {
                    completed++;
                    continue;
                }

                if (await TryRunCpuConversionAsync(
                        sanitizedRequest,
                        textureType,
                        targetFormat,
                        total,
                        completed,
                        progress,
                        token,
                        includeMipMaps,
                        allowPenumbraMutation)
                    .ConfigureAwait(false))
                {
                    completed++;
                    continue;
                }

                _logger.LogWarning("Automatic conversion failed for {Path}; skipping conversion.", sanitizedRequest.PrimaryFilePath);
                completed++;
                continue;
            }

            await RunPenumbraConversionAsync(
                    sanitizedRequest,
                    textureType,
                    total,
                    completed,
                    progress,
                    token,
                    includeMipMaps,
                    allowPenumbraMutation)
                .ConfigureAwait(false);

            completed++;
        }
    }

    private bool TrySanitizeRequestForMutation(
        TextureCompressionRequest request,
        bool allowPenumbraMutation,
        out TextureCompressionRequest sanitizedRequest)
    {
        sanitizedRequest = request;
        if (!_fileCacheManager.CanMutateManagedFilePath(request.PrimaryFilePath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing texture conversion outside allowed managed roots: {Path}", request.PrimaryFilePath);
            return false;
        }

        if (request.DuplicateFilePaths.Count == 0)
        {
            return true;
        }

        var allowedDuplicates = new List<string>(request.DuplicateFilePaths.Count);
        foreach (var duplicate in request.DuplicateFilePaths)
        {
            if (string.Equals(request.PrimaryFilePath, duplicate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!_fileCacheManager.CanMutateManagedFilePath(duplicate, allowPenumbraMutation))
            {
                _logger.LogWarning("Skipping duplicate texture target outside allowed managed roots {Duplicate} for {Path}", duplicate, request.PrimaryFilePath);
                continue;
            }

            allowedDuplicates.Add(duplicate);
        }

        sanitizedRequest = request with { DuplicateFilePaths = allowedDuplicates };
        return true;
    }

    private async Task RunPenumbraConversionAsync(
        TextureCompressionRequest request,
        TextureType targetType,
        int total,
        int completedBefore,
        IProgress<TextureConversionProgress>? progress,
        CancellationToken token,
        bool includeMipMaps,
        bool allowPenumbraMutation)
    {
        var primaryPath = request.PrimaryFilePath;
        if (!_fileCacheManager.CanMutateManagedFilePath(primaryPath, allowPenumbraMutation))
        {
            _logger.LogWarning("Refusing Penumbra texture conversion outside allowed managed roots: {Path}", primaryPath);
            return;
        }

        var telemetry = default(TextureTelemetryData);
        if (TryGetDxgiTarget(request.Target, out var requestedFormat))
        {
            telemetry.Format = requestedFormat;
        }

        var displayJob = new TextureConversionJob(
            primaryPath,
            primaryPath,
            targetType,
            IncludeMipMaps: includeMipMaps,
            request.DuplicateFilePaths);

        progress?.Report(new TextureConversionProgress(completedBefore, total, displayJob));

        var backupStart = TextureProcessingTelemetry.BeginStage();
        var backupPath = await CreateBackupCopyAsync(primaryPath, token).ConfigureAwait(false);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.CpuProcess, backupStart);
        var redrawConversionJob = displayJob with { InputFile = backupPath };

        try
        {
            await WaitForAccessAsync(primaryPath, token).ConfigureAwait(false);
            var penumbraStart = TextureProcessingTelemetry.BeginStage();
            await _ipcManager.Penumbra.ConvertTextureFiles(_logger, new[] { redrawConversionJob }, null, token, requestRedraw: true).ConfigureAwait(false);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Penumbra, penumbraStart);

            if (!IsValidConversionResult(displayJob.OutputFile))
            {
                throw new InvalidOperationException($"Penumbra conversion produced no output for {displayJob.OutputFile}.");
            }

            UpdateFileCache(displayJob, allowPenumbraMutation);

            progress?.Report(new TextureConversionProgress(completedBefore + 1, total, displayJob));
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "penumbra", "compress", telemetry, displayJob.OutputFile);
        }
        catch (Exception ex)
        {
            await RestoreFromBackupAsync(backupPath, displayJob.OutputFile, displayJob.DuplicateTargets, ex, token, allowPenumbraMutation).ConfigureAwait(false);
            throw;
        }
        finally
        {
            CleanupBackup(backupPath);
        }
    }
}
