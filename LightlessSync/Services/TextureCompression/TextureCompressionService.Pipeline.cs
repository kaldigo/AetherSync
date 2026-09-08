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
        bool allowPenumbraMutation = false)
    {
        if (requests.Count == 0)
        {
            return;
        }

        var total = requests.Count;
        var completed = 0;
        var convertedAny = false;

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

            if (!TryGetDxgiTarget(sanitizedRequest.Target, out var targetFormat))
            {
                _logger.LogWarning("Unsupported compression target {Target} requested.", sanitizedRequest.Target);
                completed++;
                continue;
            }

            if (await TryRunDirectConversionAsync(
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
                convertedAny = true;
                completed++;
                continue;
            }

            _logger.LogWarning("Automatic conversion failed for {Path}; skipping conversion.", sanitizedRequest.PrimaryFilePath);
            completed++;
        }

        if (requestRedraw && convertedAny)
        {
            await _ipcManager.Penumbra.TryRequestImmediateRedrawAsync(0, RedrawType.Redraw, token).ConfigureAwait(false);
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

}
