using LightlessSync.FileCache;
using LightlessSync.Interop.GameModel;
using LightlessSync.LightlessConfiguration;
using LightlessSync.PlayerData.Factories;
using LightlessSync.Utils;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace LightlessSync.Services;

public sealed partial class XivDataAnalyzer : IDisposable
{
    private readonly ILogger<XivDataAnalyzer> _logger;
    private readonly FileCacheManager _fileCacheManager;
    private readonly XivDataStorageService _configService;

    private readonly List<string> _failedCalculatedTris = [];
    private readonly List<string> _failedCalculatedEffectiveTris = [];
    private readonly TaskRegistry<string> _triangleParseDeduplicator = new();
    private readonly TaskRegistry<string> _effectiveTriangleParseDeduplicator = new();
    private const int TransientReadRetryCount = 4;
    private const int TransientReadRetryDelayMs = 150;
    private const int SharingViolationHResult = unchecked((int)0x80070020);
    private const int LockViolationHResult = unchecked((int)0x80070021);

    public XivDataAnalyzer(
        ILogger<XivDataAnalyzer> logger,
        FileCacheManager fileCacheManager,
        XivDataStorageService configService)
    {
        _logger = logger;
        _fileCacheManager = fileCacheManager;
        _configService = configService;
    }

    public void Dispose() { }

    public async Task<long> GetTrianglesByHash(string hash)
    {
        if (_configService.Current.TriangleDictionary.TryGetValue(hash, out var cachedTris) && cachedTris > 0)
            return cachedTris;

        if (_failedCalculatedTris.Contains(hash, StringComparer.Ordinal))
            return 0;

        var path = _fileCacheManager.GetFileCacheByHash(hash);
        if (path == null || !path.ResolvedFilepath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            return 0;

        return await GetOrCreateTriangleComputationAsync(
            _triangleParseDeduplicator,
            hash,
            () => CalculateTrianglesFromPath(hash, path.ResolvedFilepath, _configService.Current.TriangleDictionary, _failedCalculatedTris))
            .ConfigureAwait(false);
    }

    public long RefreshTrianglesForPath(string hash, string filePath)
    {
        if (string.IsNullOrEmpty(filePath)
            || !filePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(filePath))
        {
            return 0;
        }

        _failedCalculatedTris.RemoveAll(entry => entry.Equals(hash, StringComparison.Ordinal));
        _configService.Current.TriangleDictionary.TryRemove(hash, out _);
        return CalculateTrianglesFromPath(hash, filePath, _configService.Current.TriangleDictionary, _failedCalculatedTris);
    }

    public async Task<long> GetEffectiveTrianglesByHash(string hash, string filePath)
    {
        if (string.IsNullOrEmpty(filePath)
            || !filePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(filePath))
        {
            return 0;
        }

        var effectiveKey = BuildEffectiveTrianglesCacheKey(hash, filePath);
        if (_configService.Current.EffectiveTriangleDictionary.TryGetValue(effectiveKey, out var cachedTris) && cachedTris > 0)
            return cachedTris;

        if (!string.Equals(effectiveKey, hash, StringComparison.OrdinalIgnoreCase)
            && _configService.Current.EffectiveTriangleDictionary.ContainsKey(hash))
        {
            _configService.Current.EffectiveTriangleDictionary.TryRemove(hash, out _);
        }

        if (_failedCalculatedEffectiveTris.Contains(effectiveKey, StringComparer.Ordinal))
            return 0;

        return await GetOrCreateTriangleComputationAsync(
            _effectiveTriangleParseDeduplicator,
            effectiveKey,
            () => CalculateTrianglesFromPath(effectiveKey, filePath, _configService.Current.EffectiveTriangleDictionary, _failedCalculatedEffectiveTris))
            .ConfigureAwait(false);
    }

    private string BuildEffectiveTrianglesCacheKey(string hash, string filePath)
    {
        hash = (hash ?? string.Empty).ToUpperInvariant();
        if (string.IsNullOrEmpty(filePath))
        {
            return hash;
        }

        var cacheEntry = _fileCacheManager.GetFileCacheByHash(hash);
        if (cacheEntry != null
            && string.Equals(cacheEntry.ResolvedFilepath, filePath, StringComparison.OrdinalIgnoreCase))
        {
            var contentHash = string.IsNullOrWhiteSpace(cacheEntry.ContentHash)
                ? cacheEntry.Hash
                : cacheEntry.ContentHash;
            if (!string.IsNullOrWhiteSpace(contentHash))
            {
                return hash + "|" + contentHash.ToUpperInvariant();
            }
        }

        try
        {
            var info = new FileInfo(filePath);
            if (info.Exists)
            {
                var fullPath = Path.GetFullPath(filePath).Replace('\\', '/');
                return hash + "|P|" + fullPath.ToUpperInvariant() + "|" + info.Length.ToString() + "|" + info.LastWriteTimeUtc.Ticks.ToString();
            }
        }
        catch
        {
            // fallback to hash key
        }

        return hash;
    }

    private static Task<long> GetOrCreateTriangleComputationAsync(
        TaskRegistry<string> deduplicator,
        string hash,
        Func<long> compute)
    {
        if (string.IsNullOrEmpty(hash))
        {
            return Task.FromResult(compute());
        }

        hash = hash.ToUpperInvariant();
        return deduplicator.GetOrStart(hash, () => Task.Run(compute));
    }

    private long CalculateTrianglesFromPath(
        string hash,
        string filePath,
        ConcurrentDictionary<string, long> cache,
        List<string> failedList)
    {
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
        {
            _logger.LogTrace("Skipping triangle calculation for missing model file {file}", filePath);
            return 0;
        }

        _logger.LogDebug("Detected Model File {path}, calculating Tris", filePath);

        for (var attempt = 1; attempt <= TransientReadRetryCount; attempt++)
        {
            try
            {
                var file = new MdlFile(filePath);
                if (file.LodCount <= 0)
                {
                    if (!failedList.Any(entry => entry.Equals(hash, StringComparison.Ordinal)))
                    {
                        failedList.Add(hash);
                    }

                    cache[hash] = 0;
                    _configService.Save();
                    return 0;
                }

                long tris = 0;
                foreach (var lod in file.Lods)
                {
                    try
                    {
                        var meshIdx = lod.MeshIndex;
                        var meshCnt = lod.MeshCount;

                        tris = file.Meshes.Skip(meshIdx).Take(meshCnt).Sum(p => p.IndexCount) / 3;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Could not load lod mesh {mesh} from path {path}", lod.MeshIndex, filePath);
                        continue;
                    }

                    if (tris > 0)
                    {
                        _logger.LogDebug("TriAnalysis: {filePath} => {tris} triangles", filePath, tris);
                        cache[hash] = tris;
                        _configService.Save();
                        break;
                    }
                }

                return tris;
            }
            catch (Exception ex) when (IsTransientFileAccessException(ex))
            {
                if (attempt < TransientReadRetryCount)
                {
                    _logger.LogTrace(ex, "Transient model file access issue for {file}, retrying ({attempt}/{max})",
                        filePath, attempt, TransientReadRetryCount);
                    Thread.Sleep(TransientReadRetryDelayMs);
                    continue;
                }

                _logger.LogDebug(ex, "Transient model file access issue for {file}; skipping cache failure and retrying later", filePath);
                return 0;
            }
            catch (Exception ex)
            {
                if (!failedList.Any(entry => entry.Equals(hash, StringComparison.Ordinal)))
                {
                    failedList.Add(hash);
                }

                cache[hash] = 0;
                _configService.Save();
                _logger.LogWarning(ex, "Could not parse file {file}", filePath);
                return 0;
            }
        }

        return 0;
    }

    private static bool IsTransientFileAccessException(Exception exception)
    {
        if (exception is IOException ioException)
        {
            return ioException.HResult is SharingViolationHResult
                or LockViolationHResult
                || ioException is FileNotFoundException
                || ioException is DirectoryNotFoundException;
        }

        if (exception is UnauthorizedAccessException)
        {
            return true;
        }

        if (exception.InnerException != null)
        {
            return IsTransientFileAccessException(exception.InnerException);
        }

        return false;
    }

}
