using ASCF;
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
    private readonly Xubc7TextureDecodePipeline _decodePipeline;
    private readonly TaskRegistry<string> _persistTasks = new();
    private readonly ProcessedAssetPathTracker _xubc7Paths = new(Xubc7FolderName);
    private int _availabilityLogged;

    public TextureDerivedCacheService(
        ILogger<TextureDerivedCacheService> logger,
        LightlessConfigService configService,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor,
        Xubc7TextureDecodePipeline decodePipeline)
    {
        _logger = logger;
        _configService = configService;
        _fileCacheManager = fileCacheManager;
        _fileCompactor = fileCompactor;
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
        => GetPreferredPathCore(hash, originalPath, Xubc7TextureOutputPolicy.Full, null);

    public string GetPreferredPath(string hash, string originalPath, Xubc7TextureOutputPolicy policy)
        => GetPreferredPathCore(hash, originalPath, policy, null);

    internal string GetPreferredPath(string hash, string originalPath, Func<string, bool> pathExists)
        => GetPreferredPathCore(hash, originalPath, Xubc7TextureOutputPolicy.Full, pathExists);

    private string GetPreferredPathCore(
        string hash, string originalPath, Xubc7TextureOutputPolicy policy, Func<string, bool>? pathExists)
        => _configService.Current.PreferXubc7TextureDownloads
            ? _xubc7Paths.GetPreferredPath(
                policy.GetCacheKey(hash),
                originalPath,
                () => TryGetExistingXubc7Path(hash, policy, out var path) ? path : null,
                pathExists)
            : originalPath;

    public string GetXubc7Path(string hash)
        => GetXubc7Path(hash, Xubc7TextureOutputPolicy.Full);

    public string GetXubc7Path(string hash, Xubc7TextureOutputPolicy policy)
        => Path.Combine(GetXubc7Directory(), $"{policy.GetCacheKey(hash)}.tex");

    public bool HasUsableXubc7Texture(string hash)
        => TryGetExistingXubc7Path(hash, out _);

    public bool HasUsableXubc7Texture(string hash, Xubc7TextureOutputPolicy policy)
        => TryGetExistingXubc7Path(hash, policy, out _);

    public bool TryGetExistingXubc7Path(string hash, out string path)
        => TryGetExistingXubc7Path(hash, Xubc7TextureOutputPolicy.Full, out path);

    public bool TryGetExistingXubc7Path(string hash, Xubc7TextureOutputPolicy policy, out string path)
    {
        path = string.Empty;

        var normalizedHash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
        {
            return false;
        }

        var key = policy.GetCacheKey(normalizedHash);
        if (_xubc7Paths.TryGetLiveTrackedPath(key, out path)
            && TryUseExistingXubc7Path(key, path, out path))
        {
            return true;
        }

        var candidate = GetXubc7Path(normalizedHash, policy);
        return TryUseExistingXubc7Path(key, candidate, out path)
            || (!policy.IsFull && TryGetExistingXubc7Path(normalizedHash, Xubc7TextureOutputPolicy.Full, out path));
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

    public Task<string?> TryPersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
        => TryPersistDownloadedXubc7Async(
            hash, encodedAscf, profile, Xubc7TextureOutputPolicy.Full, token, scheduler, encodedLength);

    public async Task<string?> TryPersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        Xubc7TextureOutputPolicy policy,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler = null,
        long? encodedLength = null)
    {
        var normalizedHash = FileCacheKey.NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash) || !ShouldRequestXubc7Downloads)
        {
            return null;
        }

        var task = _persistTasks.GetOrStart(
            policy.GetCacheKey(normalizedHash),
            () => PersistDownloadedXubc7Async(normalizedHash, encodedAscf, profile, policy, token, scheduler, encodedLength));
        
        return await task.ConfigureAwait(false);
    }

    private async Task<string?> PersistDownloadedXubc7Async(
        string hash,
        Stream encodedAscf,
        string profile,
        Xubc7TextureOutputPolicy policy,
        CancellationToken token,
        IAscfStreamDecodeScheduler? scheduler,
        long? encodedLength)
    {
        var destinationPath = GetXubc7Path(hash, policy);
        if (TryGetExistingXubc7Path(hash, policy, out var existingPath))
        {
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
        var ktx2StagingPath = Path.Combine(directory, $"{hash}.{stagingId}.ktx2.tmp");
        using var stagingWrite = _fileCacheManager.BeginManagedCacheWrite(texStagingPath);
        using var ktx2Write = _fileCacheManager.BeginManagedCacheWrite(ktx2StagingPath);
        using var destinationWrite = _fileCacheManager.BeginManagedCacheWrite(destinationPath);

        try
        {
            Xubc7TextureDecodeResult decodeResult = await _decodePipeline
                .TryDecodeAscfToTexFileAsync(
                    encodedAscf, ktx2StagingPath, texStagingPath, profile, policy.MaxDimension, token, scheduler, encodedLength)
                .ConfigureAwait(false);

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
            token.ThrowIfCancellationRequested();
            File.Move(texStagingPath, destinationPath, overwrite: true);
            _xubc7Paths.Track(policy.GetCacheKey(hash), destinationPath);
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
            TryDelete(ktx2StagingPath);
        }
    }

    public bool TryClearXubc7Texture(string hash, bool deleteFile = true)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        var normalizedHash = FileCacheKey.NormalizeHash(hash);
        var cleared = _xubc7Paths.TryClear(normalizedHash, deleteFile, TryDelete,
            () => TryGetExistingXubc7Path(normalizedHash, out var path) ? path : null);
        _xubc7Paths.Remove(normalizedHash);
        cleared |= _xubc7Paths.RemoveByKeyPrefix(Xubc7TextureOutputPolicy.GetVariantPrefix(normalizedHash));

        if (deleteFile)
        {
            try
            {
                foreach (var path in EnumerateXubc7CachePaths(_configService.Current.CacheFolder, normalizedHash).ToArray())
                {
                    cleared |= File.Exists(path);
                    TryDelete(path);
                }
            }
            catch (Exception ex)
            {
                _logger.LogTrace(ex, "Failed to enumerate XUBC7 derived textures for {Hash}", normalizedHash);
                _fileCacheManager.ReportCacheInventoryDirty();
            }
        }

        return cleared;
    }

    internal static IEnumerable<string> EnumerateXubc7CachePaths(string cacheFolder, string hash)
    {
        string normalizedHash = FileCacheKey.NormalizeHash(hash);
        return ManagedAssetPathUtils.EnumerateTextureCachePaths(Path.Combine(cacheFolder, Xubc7FolderName),
            normalizedHash, Xubc7TextureOutputPolicy.GetVariantPrefix(normalizedHash));
    }

    internal static bool IsCompatibleXubc7Path(string hash, string path, Xubc7TextureOutputPolicy policy)
    {
        if (!IsXubc7Path(path))
            return true;

        return Xubc7TextureCacheKey.TryParseConvertedFileName(hash, Path.GetFileName(path), out Xubc7TextureOutputPolicy sourcePolicy)
            && (sourcePolicy.IsFull || sourcePolicy == policy);
    }

    internal static bool IsXubc7Path(string path)
        => IsManagedOutputFolder(path, Xubc7FolderName);

    internal static bool TryGetOutputPolicy(string hash, string path, out Xubc7TextureOutputPolicy policy)
    {
        policy = Xubc7TextureOutputPolicy.Full;
        if (!IsXubc7Path(path))
            return false;

        return Xubc7TextureCacheKey.TryParseConvertedFileName(hash, Path.GetFileName(path), out policy);
    }

    internal bool IsCompatibleSourcePath(string hash, string path, Xubc7TextureOutputPolicy policy)
        => IsCompatibleXubc7Path(hash, path, policy)
            && (!_configService.Current.PreferXubc7TextureDownloads || !IsManagedOutputFolder(path, "downscaled"));

    private static bool IsManagedOutputFolder(string path, string folder)
    {
        var directory = Path.GetDirectoryName(path)?.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return string.Equals(Path.GetFileName(directory), folder, StringComparison.OrdinalIgnoreCase);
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
