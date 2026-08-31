using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureDerivedCacheService
{
    public const string Xubc7FolderName = "xubc7";

    private readonly ILogger<TextureDerivedCacheService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly FileCompactor _fileCompactor;
    private readonly DownloadDecodeLimiter _downloadDecodeLimiter;
    private readonly Xubc7TextureDecodePipeline _decodePipeline;
    private readonly TaskRegistry<string> _persistTasks = new();
    private readonly ProcessedAssetPathTracker _xubc7Paths = new(Xubc7FolderName);
    private int _availabilityLogged;

    public TextureDerivedCacheService(
        ILogger<TextureDerivedCacheService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor,
        DownloadDecodeLimiter downloadDecodeLimiter,
        Xubc7TextureDecodePipeline decodePipeline)
    {
        _logger = logger;
        _configService = configService;
        _fileCacheManager = fileCacheManager;
        _fileCompactor = fileCompactor;
        _downloadDecodeLimiter = downloadDecodeLimiter;
        _decodePipeline = decodePipeline;
    }

    public bool ShouldRequestXubc7Downloads
    {
        get
        {
            if (!_configService.Current.PreferXubc7TextureDownloads)
            {
                return false;
            }

            if (_decodePipeline.IsAvailable(out var failureReason))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(failureReason)
                && Interlocked.Exchange(ref _availabilityLogged, 1) == 0)
            {
                _logger.LogDebug("XUBC7 derived texture support unavailable: {Reason}", failureReason);
            }

            return false;
        }
    }

    public string GetPreferredPath(string hash, string originalPath)
        => GetPreferredPathCore(hash, originalPath, null);

    internal string GetPreferredPath(string hash, string originalPath, Func<string, bool> pathExists)
        => GetPreferredPathCore(hash, originalPath, pathExists);

    private string GetPreferredPathCore(string hash, string originalPath, Func<string, bool>? pathExists)
        => _configService.Current.PreferXubc7TextureDownloads
            ? _xubc7Paths.GetPreferredPath(
                hash,
                originalPath,
                () => TryGetExistingXubc7Path(hash, out var path) ? path : null,
                pathExists)
            : originalPath;

    public string GetXubc7Path(string hash)
        => Path.Combine(GetXubc7Directory(), $"{NormalizeHash(hash)}.tex");

    public bool HasUsableXubc7Texture(string hash)
        => TryGetExistingXubc7Path(hash, out _);

    public bool TryGetExistingXubc7Path(string hash, out string path)
    {
        path = string.Empty;

        var normalizedHash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
        {
            return false;
        }

        if (_xubc7Paths.TryGetLiveTrackedPath(normalizedHash, out path))
        {
            return TryUseExistingXubc7Path(normalizedHash, path, out path);
        }

        var candidate = GetXubc7Path(normalizedHash);
        return TryUseExistingXubc7Path(normalizedHash, candidate, out path);
    }

    private bool TryUseExistingXubc7Path(string hash, string candidate, out string path)
    {
        path = string.Empty;

        var info = new FileInfo(candidate);
        if (!info.Exists || info.Length <= 0)
        {
            return false;
        }

        if (!TexFileHelper.IsValidBc7TexFile(candidate))
        {
            _logger.LogWarning("Deleting invalid XUBC7 derived texture for {Hash}: {Path}", hash, candidate);
            TryDelete(candidate);
            _xubc7Paths.Remove(hash);
            return false;
        }

        _xubc7Paths.Track(hash, candidate);
        path = candidate;
        return true;
    }

    public async Task<string?> TryPersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        CancellationToken token)
    {
        var normalizedHash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash) || !ShouldRequestXubc7Downloads)
        {
            return null;
        }

        var task = _persistTasks.GetOrStart(
            normalizedHash,
            () => PersistDownloadedXubc7Async(normalizedHash, encodedAscf, profile, token));
        return await task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<string?> PersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        CancellationToken token)
    {
        var destinationPath = GetXubc7Path(hash);
        if (TryGetExistingXubc7Path(hash, out var existingPath))
        {
            _xubc7Paths.Track(hash, existingPath);
            return existingPath;
        }

        if (!_fileCacheManager.CanMutateCacheFilePath(destinationPath))
        {
            _logger.LogWarning("Skipping XUBC7 derived texture for {Hash}; destination path is outside managed cache roots: {Path}", hash, destinationPath);
            return null;
        }

        var stagingId = Guid.NewGuid().ToString("N");
        var directory = Path.GetDirectoryName(destinationPath) ?? GetXubc7Directory();
        var texStagingPath = Path.Combine(directory, $"{hash}.{stagingId}.tex.tmp");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(texStagingPath);
        using var destinationWrite = _fileCacheManager.BeginManagedCacheWrite(destinationPath);

        try
        {
            Xubc7TextureDecodeResult decodeResult;
            await using (await _downloadDecodeLimiter.AcquireAsync(token).ConfigureAwait(false))
            {
                decodeResult = await _decodePipeline
                    .TryDecodeAscfToTexFileAsync(encodedAscf, texStagingPath, profile, token)
                    .ConfigureAwait(false);
            }

            if (!decodeResult.Succeeded)
            {
                _logger.LogInformation(
                    "XUBC7 derived texture decode failed for {Hash} ({Profile}): {Reason}",
                    hash,
                    NormalizeProfile(profile),
                    decodeResult.FailureReason ?? "unknown failure");
                return null;
            }

            if (!TexFileHelper.IsValidBc7TexFile(texStagingPath))
            {
                _logger.LogWarning("Rejected invalid XUBC7 derived texture for {Hash} after decode: {Path}", hash, texStagingPath);
                return null;
            }

            await _fileCompactor
                .CompactWrittenFileAsync(texStagingPath, token)
                .ConfigureAwait(false);
            File.Move(texStagingPath, destinationPath, overwrite: true);
            _xubc7Paths.Track(hash, destinationPath);
            _fileCacheManager.ReportCachePathAddedOrUpdated(destinationPath);
            _logger.LogDebug("Stored XUBC7 derived texture {Hash} -> {Path}", hash, destinationPath);
            return destinationPath;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist XUBC7 derived texture {Hash}; falling back to canonical download", hash);
            return null;
        }
        finally
        {
            TryDelete(texStagingPath);
        }
    }

    public bool TryClearXubc7Texture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _xubc7Paths.TryClear(hash, deleteFile, TryDelete, () => TryGetExistingXubc7Path(hash, out var path) ? path : null);
    }

    private string GetXubc7Directory()
    {
        var directory = Path.Combine(_configService.Current.CacheFolder, Xubc7FolderName);
        if (!Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to create XUBC7 derived texture directory {Directory}", directory);
            }
        }

        return directory;
    }

    private static string NormalizeHash(string hash)
        => string.IsNullOrWhiteSpace(hash) ? string.Empty : hash.Trim().ToUpperInvariant();

    private static string NormalizeProfile(string profile)
        => string.IsNullOrWhiteSpace(profile) ? "default" : profile;

    private void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!_fileCacheManager.CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete XUBC7 derived texture file outside managed cache roots: {Path}", path);
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                _fileCacheManager.ReportCachePathRemoved(path);
            }
        }
        catch
        {
            _fileCacheManager.ReportCacheInventoryDirty();
        }
    }
}
