using System.Globalization;
using System.Numerics;
using Dalamud.Utility;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using OtterTex;
using Penumbra.Api.Enums;

// 
// OtterTex made by Ottermandias
// thank you!!
//

namespace LightlessSync.Services.TextureCompression;

public sealed partial class TextureCompressionService
{
    internal async Task<bool> TryCompressScratchToFileAsync(
        ScratchImage source,
        string outputPath,
        TextureCompressionTarget target,
        bool includeMipMaps,
        bool allowGpuCompression,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_fileCacheManager.CanMutateCacheFilePath(outputPath))
        {
            _logger.LogWarning("Refusing scratch texture compression outside managed cache roots: {Path}", outputPath);
            return false;
        }

        if (!TryGetDxgiTarget(target, out var targetFormat))
        {
            return false;
        }

        if (allowGpuCompression
            && _performanceConfigService.Current.EnableGpuTextureCompression
            && IsGpuCompressionFormatSupported(targetFormat)
            && await TryRunGpuCompressionForScratchAsync(source, outputPath, targetFormat, includeMipMaps, token).ConfigureAwait(false))
        {
            return true;
        }

        try
        {
            var telemetry = default(TextureTelemetryData);
            await Task.Run(
                    () => telemetry = RunCpuTextureCompression(source, outputPath, targetFormat, includeMipMaps, token),
                    token)
                .ConfigureAwait(false);

            if (!IsValidConversionResult(outputPath))
            {
                throw new InvalidOperationException($"CPU scratch conversion produced no output for {outputPath}.");
            }

            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "compress scratch", telemetry, outputPath);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CPU scratch texture conversion failed for {Path}.", outputPath);
            return false;
        }
    }

    private async Task<bool> TryRunCpuConversionAsync(
        TextureCompressionRequest request,
        TextureType targetType,
        DXGIFormat targetFormat,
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
            _logger.LogWarning("Refusing CPU texture conversion outside allowed managed roots: {Path}", primaryPath);
            return false;
        }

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

        var stagingPath = CreateWorkingOutputPath(primaryPath, "cpu");
        progress?.Report(new TextureConversionProgress(completedBefore, total, displayJob));

        try
        {
            var telemetry = default(TextureTelemetryData);
            await Task.Run(
                () => telemetry = RunCpuTextureCompression(primaryPath, stagingPath, targetFormat, includeMipMaps, token),
                token).ConfigureAwait(false);

            if (!IsValidConversionResult(stagingPath))
            {
                throw new InvalidOperationException($"CPU conversion produced no output for {stagingPath}.");
            }

            await TryReplaceFileAsync(stagingPath, displayJob.OutputFile, token).ConfigureAwait(false);
            CopyDuplicateTargets(displayJob.OutputFile, displayJob.DuplicateTargets, allowPenumbraMutation);
            UpdateFileCache(displayJob, allowPenumbraMutation);
            progress?.Report(new TextureConversionProgress(completedBefore + 1, total, displayJob));
            TextureProcessingTelemetry.Log(_logger, LogLevel.Debug, "cpu", "compress", telemetry, displayJob.OutputFile);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "CPU texture conversion failed for {Path}.", displayJob.OutputFile);
            return false;
        }
        finally
        {
            CleanupBackup(stagingPath);
        }
    }

    private static TextureTelemetryData RunCpuTextureCompression(
        string inputPath,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var loadStart = TextureProcessingTelemetry.BeginStage();
        using var source = TexFileHelper.Load(inputPath);
        var telemetry = RunCpuTextureCompression(source, outputPath, targetFormat, includeMipMaps, token);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.CpuProcess, loadStart);
        return telemetry;
    }

    private static TextureTelemetryData RunCpuTextureCompression(
        ScratchImage source,
        string outputPath,
        DXGIFormat targetFormat,
        bool includeMipMaps,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var telemetry = default(TextureTelemetryData);
        var convertStart = TextureProcessingTelemetry.BeginStage();
        using var rgba = source.GetRGBA(out var rgbaInfo).ThrowIfError(rgbaInfo);
        TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.Convert, convertStart);
        var sourceMeta = rgba.Meta;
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
            mipChain = CreateCompressionMipChain(rgba, includeMipMaps, token);
            TextureProcessingTelemetry.EndStage(ref telemetry, TextureTelemetryStage.MipGeneration, mipStart);
            var input = mipChain ?? rgba;
            telemetry.MipLevels = input.Meta.MipLevels;
            var compressFlags = targetFormat is DXGIFormat.BC7UNorm
                ? CompressFlags.BC7Quick | CompressFlags.Parallel
                : CompressFlags.Parallel;
            var compressStart = TextureProcessingTelemetry.BeginStage();
            using var compressed = input.Compress(targetFormat, compressFlags);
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

    private static ScratchImage? CreateCompressionMipChain(
        ScratchImage input,
        bool includeMipMaps,
        CancellationToken token)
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

        var flags = (Util.IsWine() ? FilterFlags.ForceNonWIC : 0) | FilterFlags.SeparateAlpha;
        var ec = input.GenerateMipMaps(out var mipChain, requestedMipLevels, flags);
        if (ec != ErrorCode.Ok)
        {
            throw new InvalidOperationException(
                $"Could not create {requestedMipLevels} mip maps from {input.Meta.MipLevels} with flags [{flags}]: {ec}");
        }

        return mipChain;
    }

    private static int CalculateRequestedMipLevels(int width, int height)
    {
        var maxDimension = Math.Max(1, Math.Max(width, height));
        return Math.Min(MaxTexMipLevels, 1 + BitOperations.Log2((uint)maxDimension));
    }

    private void CopyDuplicateTargets(string sourcePath, IReadOnlyList<string>? duplicateTargets, bool allowPenumbraMutation = false)
    {
        if (duplicateTargets is not { Count: > 0 })
        {
            return;
        }

        foreach (var duplicate in duplicateTargets)
        {
            if (string.Equals(sourcePath, duplicate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!_fileCacheManager.CanMutateManagedFilePath(duplicate, allowPenumbraMutation))
            {
                _logger.LogWarning("Skipping duplicate texture target outside allowed managed roots {Duplicate} for {Path}", duplicate, sourcePath);
                continue;
            }

            try
            {
                var duplicateDirectory = Path.GetDirectoryName(duplicate);
                if (!string.IsNullOrEmpty(duplicateDirectory))
                {
                    Directory.CreateDirectory(duplicateDirectory);
                }

                File.Copy(sourcePath, duplicate, overwrite: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to copy duplicate {Duplicate}", duplicate);
            }
        }
    }

    private static bool TryGetDxgiTarget(TextureCompressionTarget target, out DXGIFormat format)
    {
        format = target switch
        {
            TextureCompressionTarget.BC1 => DXGIFormat.BC1UNorm,
            TextureCompressionTarget.BC3 => DXGIFormat.BC3UNorm,
            TextureCompressionTarget.BC4 => DXGIFormat.BC4UNorm,
            TextureCompressionTarget.BC5 => DXGIFormat.BC5UNorm,
            TextureCompressionTarget.BC7 => DXGIFormat.BC7UNorm,
            _ => DXGIFormat.Unknown,
        };

        return format != DXGIFormat.Unknown;
    }

    private void UpdateFileCache(TextureConversionJob job, bool allowPenumbraMutation = false)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            job.OutputFile
        };

        if (job.DuplicateTargets is { Count: > 0 })
        {
            foreach (var duplicate in job.DuplicateTargets)
            {
                paths.Add(duplicate);
            }
        }

        if (paths.Count == 0)
        {
            return;
        }

        var cacheEntries = _fileCacheManager.GetFileCachesByPaths(paths.ToArray());
        foreach (var path in paths)
        {
            if (!_fileCacheManager.CanMutateManagedFilePath(path, allowPenumbraMutation))
            {
                _logger.LogWarning("Skipping cache refresh for texture path outside allowed managed roots {Path}", path);
                continue;
            }

            var hasExpectedHash = TryGetExpectedHashFromPath(path, out var expectedHash);
            if (!cacheEntries.TryGetValue(path, out var entry) || entry is null)
            {
                if (hasExpectedHash)
                {
                    entry = TryCreateCacheEntryWithExpectedHash(path, expectedHash);
                }

                entry ??= _fileCacheManager.CreateFileEntry(path);
                if (entry is null)
                {
                    _logger.LogWarning("Unable to locate cache entry for {Path}; skipping hash refresh", path);
                    continue;
                }
            }
            else if (hasExpectedHash && entry.IsCacheEntry && !string.Equals(entry.Hash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug("Fixing cache hash mismatch for {Path}: {Current} -> {Expected}", path, entry.Hash, expectedHash);
                _fileCacheManager.RemoveHashedFile(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false);
                var corrected = TryCreateCacheEntryWithExpectedHash(path, expectedHash);
                if (corrected is not null)
                {
                    entry = corrected;
                }
            }

            try
            {
                if (!File.Exists(path))
                {
                    _logger.LogDebug("Skipping cache refresh for missing file {Path}", path);
                    _fileCacheManager.RemoveHashedFile(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false);
                    continue;
                }

                if (entry.IsCacheEntry)
                {
                    var info = new FileInfo(path);
                    entry.Size = info.Length;
                    entry.CompressedSize = null;
                    var hashForAlgo = string.IsNullOrWhiteSpace(entry.ContentHash) ? entry.Hash : entry.ContentHash;
                    entry.ContentHash = Crypto.ComputeFileHash(path, Crypto.DetectAlgo(hashForAlgo));
                    entry.LastModifiedDateTicks = info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
                    _fileCacheManager.UpdateHashedFile(entry, computeProperties: false);
                }
                else
                {
                    _fileCacheManager.UpdateHashedFile(entry);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to refresh file cache entry for {Path}", path);
            }
        }
    }

    private FileCacheEntity? TryCreateCacheEntryWithExpectedHash(string path, string expectedHash)
    {
        try
        {
            var contentHash = Crypto.ComputeFileHash(path, Crypto.DetectAlgo(expectedHash));
            return _fileCacheManager.CreateCacheEntryWithKnownHash(path, expectedHash, contentHash);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Falling back to expected-hash cache entry for {Path}", path);
            return _fileCacheManager.CreateCacheEntryWithKnownHash(path, expectedHash, expectedHash);
        }
    }

    private static bool TryGetExpectedHashFromPath(string path, out string hash)
    {
        hash = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (hash.Length is not (40 or 64))
        {
            return false;
        }

        for (var i = 0; i < hash.Length; i++)
        {
            var c = hash[i];
            var isHex = (c >= '0' && c <= '9')
                || (c >= 'a' && c <= 'f')
                || (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        hash = hash.ToUpperInvariant();
        return true;
    }

    private static readonly string WorkingDirectory =
        Path.Combine(Path.GetTempPath(), "LightlessSync.TextureCompression");

    private static string CreateWorkingOutputPath(string filePath, string label)
    {
        Directory.CreateDirectory(WorkingDirectory);

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".tmp";
        }

        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
        return Path.Combine(WorkingDirectory, $"{fileNameWithoutExtension}.{label}.{Guid.NewGuid():N}{extension}");
    }

    private static async Task<string> CreateBackupCopyAsync(string filePath, CancellationToken token)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Cannot back up missing texture file {filePath}.", filePath);
        }

        Directory.CreateDirectory(WorkingDirectory);

        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension))
        {
            extension = ".tmp";
        }

        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
        var backupName = $"{fileNameWithoutExtension}.backup.{Guid.NewGuid():N}{extension}";
        var backupPath = Path.Combine(WorkingDirectory, backupName);

        await WaitForAccessAsync(filePath, token).ConfigureAwait(false);

        File.Copy(filePath, backupPath, overwrite: false);

        return backupPath;
    }

    private const int MaxAccessRetries = 10;
    private static readonly TimeSpan AccessRetryDelay = TimeSpan.FromMilliseconds(200);

    private static async Task WaitForAccessAsync(string filePath, CancellationToken token)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            File.SetAttributes(filePath, FileAttributes.Normal);
        }
        catch
        {
            // ignore attribute changes here
        }

        Exception? lastException = null;
        for (var attempt = 0; attempt < MaxAccessRetries; attempt++)
        {
            try
            {
                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.None);
                return;
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                lastException = ex;
            }

            if (attempt >= MaxAccessRetries - 1)
            {
                continue;
            }

            await Task.Delay(AccessRetryDelay, token).ConfigureAwait(false);
        }

        if (lastException != null)
        {
            throw lastException;
        }
    }

    private static bool IsSharingViolation(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020);

    private async Task RestoreFromBackupAsync(
        string backupPath,
        string destinationPath,
        IReadOnlyList<string>? duplicateTargets,
        Exception reason,
        CancellationToken token,
        bool allowPenumbraMutation = false)
    {
        if (string.IsNullOrEmpty(backupPath))
        {
            _logger.LogWarning(reason, "Conversion failed for {File}, but no backup was available to restore.", destinationPath);
            return;
        }

        if (!File.Exists(backupPath))
        {
            _logger.LogWarning(reason, "Conversion failed for {File}, but backup path {Backup} no longer exists.", destinationPath, backupPath);
            return;
        }

        if (!_fileCacheManager.CanMutateManagedFilePath(destinationPath, allowPenumbraMutation))
        {
            _logger.LogError(reason, "Refusing to restore unmanaged texture path {File} from backup.", destinationPath);
            return;
        }

        try
        {
            await TryReplaceFileAsync(backupPath, destinationPath, token).ConfigureAwait(false);
        }
        catch (Exception restoreEx)
        {
            _logger.LogError(restoreEx, "Failed to restore texture {File} after conversion failure.", destinationPath);
            return;
        }

        if (duplicateTargets is { Count: > 0 })
        {
            foreach (var duplicate in duplicateTargets)
            {
                if (string.Equals(destinationPath, duplicate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!_fileCacheManager.CanMutateManagedFilePath(duplicate, allowPenumbraMutation))
                {
                    _logger.LogWarning("Skipping duplicate restore target outside allowed managed roots {Duplicate} for {Path}", duplicate, destinationPath);
                    continue;
                }

                try
                {
                    File.Copy(destinationPath, duplicate, overwrite: true);
                }
                catch (Exception duplicateEx)
                {
                    _logger.LogDebug(duplicateEx, "Failed to restore duplicate {Duplicate} after conversion failure.", duplicate);
                }
            }
        }

        _logger.LogWarning(reason, "Restored original texture {File} after conversion failure.", destinationPath);
    }

    private static async Task TryReplaceFileAsync(string sourcePath, string destinationPath, CancellationToken token)
    {
        await WaitForAccessAsync(destinationPath, token).ConfigureAwait(false);

        var destinationDirectory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        File.Copy(sourcePath, destinationPath, overwrite: true);
    }

    private static void CleanupBackup(string backupPath)
    {
        if (string.IsNullOrEmpty(backupPath))
        {
            return;
        }

        try
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }
        }
        catch
        {
            // avoid killing successful conversions on cleanup failure
        }
    }

    private static bool IsValidConversionResult(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            return fileInfo.Exists && fileInfo.Length > 0;
        }
        catch
        {
            return false;
        }
    }
}
