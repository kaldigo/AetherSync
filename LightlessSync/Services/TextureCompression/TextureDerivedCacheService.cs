using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;

namespace LightlessSync.Services.TextureCompression;

public sealed class TextureDerivedCacheService
{
    public const string XuastcFolderName = "xuastc";

    private readonly ILogger<TextureDerivedCacheService> _logger;
    private readonly LightlessConfigService _configService;
    private readonly FileCacheManager _fileCacheManager;
    private readonly XuastcTextureDecodePipeline _decodePipeline;
    private readonly TaskRegistry<string> _persistTasks = new();
    private readonly ProcessedAssetPathTracker _xuastcPaths = new(XuastcFolderName);
    private int _availabilityLogged;

    public TextureDerivedCacheService(
        ILogger<TextureDerivedCacheService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        XuastcTextureDecodePipeline decodePipeline)
    {
        _logger = logger;
        _configService = configService;
        _fileCacheManager = fileCacheManager;
        _decodePipeline = decodePipeline;
    }

    public bool ShouldRequestXuastcDownloads
    {
        get
        {
            if (!_configService.Current.PreferXuastcTextureDownloads)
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
                _logger.LogDebug("XUASTC derived texture support unavailable: {Reason}", failureReason);
            }

            return false;
        }
    }

    public string GetPreferredPath(string hash, string originalPath)
        => _configService.Current.PreferXuastcTextureDownloads
            ? _xuastcPaths.GetPreferredPath(hash, originalPath, () => TryGetExistingXuastcPath(hash, out var path) ? path : null)
            : originalPath;

    public string GetXuastcPath(string hash)
        => Path.Combine(GetXuastcDirectory(), $"{NormalizeHash(hash)}.tex");

    public bool HasUsableXuastcTexture(string hash)
        => TryGetExistingXuastcPath(hash, out _);

    public bool TryGetExistingXuastcPath(string hash, out string path)
    {
        path = string.Empty;

        var normalizedHash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
        {
            return false;
        }

        if (_xuastcPaths.TryGetLiveTrackedPath(normalizedHash, out path))
        {
            return TryUseExistingXuastcPath(normalizedHash, path, out path);
        }

        var candidate = GetXuastcPath(normalizedHash);
        return TryUseExistingXuastcPath(normalizedHash, candidate, out path);
    }

    private bool TryUseExistingXuastcPath(string hash, string candidate, out string path)
    {
        path = string.Empty;

        var info = new FileInfo(candidate);
        if (!info.Exists || info.Length <= 0)
        {
            return false;
        }

        if (!TexFileHelper.IsValidBc7TexFile(candidate))
        {
            _logger.LogWarning("Deleting invalid XUASTC derived texture for {Hash}: {Path}", hash, candidate);
            TryDelete(candidate);
            _xuastcPaths.Remove(hash);
            return false;
        }

        _xuastcPaths.Track(hash, candidate);
        path = candidate;
        return true;
    }

    public async Task<string?> TryPersistDownloadedXuastcAsync(
        string hash,
        string encodedAscfPath,
        string profile,
        CancellationToken token)
    {
        var normalizedHash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash) || !ShouldRequestXuastcDownloads)
        {
            return null;
        }

        var task = _persistTasks.GetOrStart(
            normalizedHash,
            () => PersistDownloadedXuastcAsync(normalizedHash, encodedAscfPath, profile, token));
        return await task.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<string?> PersistDownloadedXuastcAsync(
        string hash,
        string encodedAscfPath,
        string profile,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(encodedAscfPath))
        {
            return null;
        }

        var destinationPath = GetXuastcPath(hash);
        if (TryGetExistingXuastcPath(hash, out var existingPath))
        {
            _xuastcPaths.Track(hash, existingPath);
            return existingPath;
        }

        if (!_fileCacheManager.CanMutateCacheFilePath(destinationPath))
        {
            _logger.LogWarning("Skipping XUASTC derived texture for {Hash}; destination path is outside managed cache roots: {Path}", hash, destinationPath);
            return null;
        }

        var stagingId = Guid.NewGuid().ToString("N");
        var directory = Path.GetDirectoryName(destinationPath) ?? GetXuastcDirectory();
        var texStagingPath = Path.Combine(directory, $"{hash}.{stagingId}.tex.tmp");

        try
        {
            RegisterExpectedCacheWrite(texStagingPath);
            var decodeResult = await _decodePipeline
                .TryDecodeAscfToTexFileAsync(encodedAscfPath, texStagingPath, profile, token)
                .ConfigureAwait(false);

            if (!decodeResult.Succeeded)
            {
                _logger.LogInformation(
                    "XUASTC derived texture decode failed for {Hash} ({Profile}): {Reason}",
                    hash,
                    NormalizeProfile(profile),
                    decodeResult.FailureReason ?? "unknown failure");
                return null;
            }

            if (!TexFileHelper.IsValidBc7TexFile(texStagingPath))
            {
                _logger.LogWarning("Rejected invalid XUASTC derived texture for {Hash} after decode: {Path}", hash, texStagingPath);
                return null;
            }

            RegisterExpectedCacheWrite(destinationPath);
            File.Move(texStagingPath, destinationPath, overwrite: true);
            _xuastcPaths.Track(hash, destinationPath);
            _fileCacheManager.ReportCachePathAddedOrUpdated(destinationPath);
            _logger.LogDebug("Stored XUASTC derived texture {Hash} -> {Path}", hash, destinationPath);
            return destinationPath;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to persist XUASTC derived texture {Hash}; falling back to canonical download", hash);
            return null;
        }
        finally
        {
            TryDelete(texStagingPath);
        }
    }

    public bool TryClearXuastcTexture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _xuastcPaths.TryClear(hash, deleteFile, TryDelete, () => TryGetExistingXuastcPath(hash, out var path) ? path : null);
    }

    private string GetXuastcDirectory()
    {
        var directory = Path.Combine(_configService.Current.CacheFolder, XuastcFolderName);
        if (!Directory.Exists(directory))
        {
            try
            {
                Directory.CreateDirectory(directory);
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to create XUASTC derived texture directory {Directory}", directory);
            }
        }

        return directory;
    }

    private void RegisterExpectedCacheWrite(string path)
        => _fileCacheManager.RegisterExpectedCacheWatcherChange(path, WatcherChangeTypes.Created | WatcherChangeTypes.Changed);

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
            _logger.LogWarning("Refusing to delete XUASTC derived texture file outside managed cache roots: {Path}", path);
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
