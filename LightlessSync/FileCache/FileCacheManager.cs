using K4os.Compression.LZ4.Legacy;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LightlessSync.FileCache;

public sealed class FileCacheManager : IHostedService
{
    public const string CachePrefix = "{cache}";
    public const string CsvSplit = "|";
    public const string PenumbraPrefix = "{penumbra}";
    private const int FileCacheVersion = 1;
    private const string FileCacheVersionHeaderPrefix = "#lightless-file-cache-version:";
    private readonly SemaphoreSlim _fileWriteSemaphore = new(1, 1);
    private readonly LightlessConfigService _configService;
    private readonly LightlessMediator _lightlessMediator;
    private readonly string _csvPath;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, FileCacheEntity>> _fileCaches = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FileCacheEntity> _fileCachesByPrefixedPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _getCachesByPathsSemaphore = new(1, 1);
    private readonly SemaphoreSlim _evictSemaphore = new(1, 1);
    private readonly Lock _fileWriteLock = new();
    private readonly IpcManager _ipcManager;
    private readonly ILogger<FileCacheManager> _logger;
    private bool _csvHeaderEnsured;
    
    private readonly ConcurrentQueue<string> _pendingCsvEntries = new();
    private readonly Timer _flushTimer;
    private const int FlushIntervalMs = 2000;
    private volatile bool _flushInProgress;
    
    public string CacheFolder => _configService.Current.CacheFolder;

    private const string _compressedCacheExtension = ".llz4";
    private static bool IsCompressedCacheEntry(FileCacheEntity entity)
        => entity.ResolvedFilepath?.EndsWith(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase) ?? false;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _compressLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SizeInfo> _sizeCache =
        new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct SizeInfo(long Original, long Compressed);

    public readonly record struct ValidationFailure(FileCacheEntity Entity, ValidationFailure.Reason FailureReason) {
        public enum Reason { Missing, HashMismatch, Error }
    }

    public FileCacheManager(ILogger<FileCacheManager> logger, IpcManager ipcManager, LightlessConfigService configService, LightlessMediator lightlessMediator)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _configService = configService;
        _lightlessMediator = lightlessMediator;
        _csvPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.csv");
        _flushTimer = new Timer(FlushTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }
    
    private void FlushTimerCallback(object? state)
    {
        try
        {
            FlushPendingCsvEntries();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error during periodic CSV flush");
        }
    }
    
    private void FlushPendingCsvEntries()
    {
        if (_pendingCsvEntries.IsEmpty || _flushInProgress)
            return;
            
        _flushInProgress = true;
        try
        {
            var entries = new List<string>();
            while (_pendingCsvEntries.TryDequeue(out var entry))
            {
                entries.Add(entry);
            }
            
            if (entries.Count == 0)
                return;
                
            lock (_fileWriteLock)
            {
                if (!File.Exists(_csvPath))
                {
                    entries.Insert(0, BuildVersionHeader());
                    File.WriteAllLines(_csvPath, entries);
                    _csvHeaderEnsured = true;
                }
                else
                {
                    EnsureCsvHeaderLockedCached();
                    File.AppendAllLines(_csvPath, entries);
                }
            }
            
            _logger.LogDebug("Flushed {count} CSV entries to disk", entries.Count);
        }
        finally
        {
            _flushInProgress = false;
        }
    }
    
    private void QueueCsvEntry(string csvEntry)
    {
        _pendingCsvEntries.Enqueue(csvEntry);
    }

    private string CsvBakPath => _csvPath + ".bak";

    private static string NormalizeSeparators(string path) => path.Replace("/", "\\", StringComparison.Ordinal)
            .Replace("\\\\", "\\", StringComparison.Ordinal);

    private SemaphoreSlim GetCompressLock(string hash)
    => _compressLocks.GetOrAdd(hash, _ => new SemaphoreSlim(1, 1));

    public void SetSizeInfo(string hash, long original, long compressed)
        => _sizeCache[hash] = new SizeInfo(original, compressed);

    public bool TryGetSizeInfo(string hash, out SizeInfo info)
        => _sizeCache.TryGetValue(hash, out info);

    private string GetCompressedCachePath(string hash)
    => Path.Combine(CacheFolder, hash + _compressedCacheExtension);

    private static string NormalizePrefixedPathKey(string prefixedPath)
    {
        if (string.IsNullOrEmpty(prefixedPath))
        {
            return string.Empty;
        }

        return NormalizeSeparators(prefixedPath).ToLowerInvariant();
    }

    private static bool TryBuildPrefixedPath(string path, string? baseDirectory, string prefix, out string prefixedPath, out int matchedLength)
    {
        prefixedPath = string.Empty;
        matchedLength = 0;

        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(baseDirectory))
        {
            return false;
        }

        var normalizedPath = NormalizeSeparators(path).ToLowerInvariant();
        var normalizedBase = NormalizeSeparators(baseDirectory).TrimEnd('\\').ToLowerInvariant();

        if (!normalizedPath.StartsWith(normalizedBase, StringComparison.Ordinal))
        {
            return false;
        }

        if (normalizedPath.Length > normalizedBase.Length)
        {
            if (normalizedPath[normalizedBase.Length] != '\\')
            {
                return false;
            }

            prefixedPath = prefix + normalizedPath.Substring(normalizedBase.Length);
        }
        else
        {
            prefixedPath = prefix;
        }

        prefixedPath = prefixedPath.Replace("\\\\", "\\", StringComparison.Ordinal);
        matchedLength = normalizedBase.Length;
        return true;
    }

    private static bool TryGetHashFromFileName(FileInfo fileInfo, out string hash)
    {
        hash = Path.GetFileNameWithoutExtension(fileInfo.Name);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!IsSupportedHashLength(hash))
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

        hash = NormalizeHash(hash);
        return true;
    }

    private static bool IsSupportedHashLength(string hash)
        => hash.Length is 40 or 64;

    private static string NormalizeHash(string hash)
        => string.IsNullOrWhiteSpace(hash) ? string.Empty : hash.Trim().ToUpperInvariant();

    private static bool IsDerivedCachePath(string prefixedPath)
    {
        if (string.IsNullOrWhiteSpace(prefixedPath))
        {
            return false;
        }

        var normalized = NormalizeSeparators(prefixedPath);
        if (!normalized.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return normalized.Contains("\\downscaled\\", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("\\decimated\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildVersionHeader() => $"{FileCacheVersionHeaderPrefix}{FileCacheVersion}";

    private static bool TryParseVersionHeader(string? line, out int version)
    {
        version = 0;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        if (!line.StartsWith(FileCacheVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var versionSpan = line.AsSpan(FileCacheVersionHeaderPrefix.Length);
        return int.TryParse(versionSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out version);
    }

    public void UpdateSizeInfo(string hash, long? original = null, long? compressed = null)
    {
        _sizeCache.AddOrUpdate(
            hash,
            _ => new SizeInfo(original ?? 0, compressed ?? 0),
            (_, old) => new SizeInfo(original ?? old.Original, compressed ?? old.Compressed));
    }

    private void UpdateEntitiesSizes(string hash, long original, long compressed)
    {
        hash = NormalizeHash(hash);
        if (_fileCaches.TryGetValue(hash, out var dict))
        {
            foreach (var e in dict.Values)
            {
                e.Size = original;
                e.CompressedSize = compressed;
            }
        }
    }

    public static void ApplySizesToEntries(IEnumerable<FileCacheEntity?> entries, long original, long compressed)
    {
        foreach (var e in entries)
        {
            if (e == null) continue;
            e.Size = original;
            e.CompressedSize = compressed > 0 ? compressed : null;
        }
    }

    public async Task<long> GetCompressedSizeAsync(string hash, CancellationToken token)
    {
        hash = NormalizeHash(hash);

        if (_sizeCache.TryGetValue(hash, out var info) && info.Compressed > 0)
            return info.Compressed;

        if (_fileCaches.TryGetValue(hash, out var dict))
        {
            var any = dict.Values.FirstOrDefault();
            if (any != null && any.CompressedSize > 0)
            {
                UpdateSizeInfo(hash, original: any.Size > 0 ? any.Size : null, compressed: any.CompressedSize);
                return (long)any.CompressedSize;
            }
        }

        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var path = GetCompressedCachePath(hash);
            if (File.Exists(path))
            {
                var len = new FileInfo(path).Length;
                UpdateSizeInfo(hash, compressed: len);
                return len;
            }

            var bytes = await EnsureCompressedCacheBytesAsync(hash, token).ConfigureAwait(false);
            return bytes.LongLength;
        }

        var fallback = await GetCompressedFileData(hash, token).ConfigureAwait(false);
        return fallback.Item2.LongLength;
    }

    private async Task<byte[]> EnsureCompressedCacheBytesAsync(string hash, CancellationToken token)
    {
        hash = NormalizeHash(hash);

        if (string.IsNullOrWhiteSpace(CacheFolder))
            throw new InvalidOperationException("CacheFolder is not set; cannot persist compressed cache.");

        Directory.CreateDirectory(CacheFolder);

        var compressedPath = GetCompressedCachePath(hash);

        if (File.Exists(compressedPath))
            return await File.ReadAllBytesAsync(compressedPath, token).ConfigureAwait(false);

        var sem = GetCompressLock(hash);
        await sem.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (File.Exists(compressedPath))
                return await File.ReadAllBytesAsync(compressedPath, token).ConfigureAwait(false);

            var entity = GetFileCacheByHash(hash);
            if (entity == null || string.IsNullOrWhiteSpace(entity.ResolvedFilepath))
                throw new InvalidOperationException($"No local file cache found for hash {hash}.");

            var sourcePath = entity.ResolvedFilepath;
            var originalSize = new FileInfo(sourcePath).Length;

            var raw = await File.ReadAllBytesAsync(sourcePath, token).ConfigureAwait(false);
            var compressed = LZ4Wrapper.WrapHC(raw, 0, raw.Length);

            var tmpPath = compressedPath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(tmpPath, compressed, token).ConfigureAwait(false);
                File.Move(tmpPath, compressedPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { /* ignore */ }
            }

            var compressedSize = new FileInfo(compressedPath).Length;
            SetSizeInfo(hash, originalSize, compressedSize);
            UpdateEntitiesSizes(hash, originalSize, compressedSize);

            var maxBytes = GiBToBytes(_configService.Current.MaxLocalCacheInGiB);
            await EnforceCacheLimitAsync(maxBytes, token).ConfigureAwait(false);

            return compressed;
        }
        finally
        {
            sem.Release();
        }
    }

    private string NormalizeToPrefixedPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;

        var normalized = NormalizeSeparators(path);

        if (normalized.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizePrefixedPathKey(normalized);
        }

        string? chosenPrefixed = null;
        var chosenLength = -1;

        if (TryBuildPrefixedPath(normalized, _ipcManager.Penumbra.ModDirectory, PenumbraPrefix, out var penumbraPrefixed, out var penumbraMatch))
        {
            chosenPrefixed = penumbraPrefixed;
            chosenLength = penumbraMatch;
        }

        if (TryBuildPrefixedPath(normalized, _configService.Current.CacheFolder, CachePrefix, out var cachePrefixed, out var cacheMatch) && cacheMatch > chosenLength)
        {
            chosenPrefixed = cachePrefixed;
        }

        return NormalizePrefixedPathKey(chosenPrefixed ?? normalized);
    }

    public FileCacheEntity? CreateCacheEntry(string path)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        _logger.LogTrace("Creating cache entry for {path}", path);
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;

        if (!TryBuildPrefixedPath(fi.FullName, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        if (TryGetHashFromFileName(fi, out var sourceHash))
        {
            if (IsDerivedCachePath(prefixedPath))
            {
                var contentAlgo = Crypto.DetectAlgo(sourceHash);
                var contentHash = NormalizeHash(Crypto.ComputeFileHash(fi.FullName, contentAlgo));
                return CreateFileCacheEntity(fi, prefixedPath, sourceHash, contentHash);
            }

            if (fi.Extension.Equals(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase))
            {
                return CreateFileCacheEntity(fi, prefixedPath, sourceHash, sourceHash);
            }
        }

        return CreateFileCacheEntity(fi, prefixedPath);
    }

    public FileCacheEntity? CreateCacheEntryWithKnownHash(string path, string hash, string? contentHash = null)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return CreateCacheEntry(path);
        }

        hash = NormalizeHash(hash);
        if (!IsSupportedHashLength(hash))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(contentHash))
        {
            return CreateCacheEntry(path);
        }

        contentHash = NormalizeHash(contentHash);
        if (!IsSupportedHashLength(contentHash))
        {
            return null;
        }

        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        _logger.LogTrace("Creating cache entry for {path} using provided hash", path);
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrEmpty(cacheFolder)) return null;
        if (!TryBuildPrefixedPath(fi.FullName, cacheFolder, CachePrefix, out var prefixedPath, out _))
        {
            return null;
        }

        return CreateFileCacheEntity(fi, prefixedPath, hash, contentHash);
    }

    public FileCacheEntity? CreateFileEntry(string path)
    {
        FileInfo fi = new(path);
        if (!fi.Exists) return null;
        _logger.LogTrace("Creating file entry for {path}", path);
        var modDirectory = _ipcManager.Penumbra.ModDirectory;
        if (string.IsNullOrEmpty(modDirectory)) return null;
        return CreateFileEntity(modDirectory, PenumbraPrefix, fi);
    }

    private FileCacheEntity? CreateFileEntity(string directory, string prefix, FileInfo fi)
    {
        if (!TryBuildPrefixedPath(fi.FullName, directory, prefix, out var prefixedPath, out _))
        {
            return null;
        }

        return CreateFileCacheEntity(fi, prefixedPath);
    }

    public List<FileCacheEntity> GetAllFileCaches() => [.. _fileCaches.Values.SelectMany(v => v.Values.Where(e => e != null))];

    public List<FileCacheEntity> GetAllFileCachesByHash(string hash, bool ignoreCacheEntries = false, bool validate = true)
    {
        hash = NormalizeHash(hash);
        var output = new List<FileCacheEntity>();

        if (string.IsNullOrWhiteSpace(hash))
            return output;

        if (!_fileCaches.TryGetValue(hash, out var fileCacheEntities))
            return output;

        foreach (var fileCache in fileCacheEntities.Values
                     .Where(c => !ignoreCacheEntries || !c.IsCacheEntry))
        {
            if (!validate)
            {
                output.Add(fileCache);
                continue;
            }

            var validated = GetValidatedFileCache(fileCache);
            if (validated != null)
                output.Add(validated);
        }

        return output;
    }

    public async Task<List<FileCacheEntity>> GetAllFileCachesByHashAsync(string hash, bool ignoreCacheEntries = false, bool validate = true,CancellationToken token = default)
    {
        hash = NormalizeHash(hash);
        var output = new List<FileCacheEntity>();

        if (string.IsNullOrWhiteSpace(hash))
            return output;

        if (!_fileCaches.TryGetValue(hash, out var fileCacheEntities))
            return output;

        foreach (var fileCache in fileCacheEntities.Values.Where(c => !ignoreCacheEntries || !c.IsCacheEntry))
        {
            token.ThrowIfCancellationRequested();

            if (!validate)
            {
                output.Add(fileCache);
            }
            else
            {
                var validated = await GetValidatedFileCacheAsync(fileCache, token).ConfigureAwait(false);

                if (validated != null)
                    output.Add(validated);
            }
        }

        return output;
    }

    public async Task<List<ValidationFailure>> ValidateLocalIntegrity(IProgress<(int completed, int total, FileCacheEntity current)> progress, CancellationToken cancellationToken)
    {
        _lightlessMediator.Publish(new HaltScanMessage(nameof(ValidateLocalIntegrity)));
        _logger.LogInformation("Validating local storage");

        var cacheEntries = _fileCaches.Values
            .SelectMany(v => v.Values)
            .Where(v => v.IsCacheEntry)
            .ToList();

        int total = cacheEntries.Count;
        int processed = 0;
        var failures = new ConcurrentBag<ValidationFailure>();

        _logger.LogInformation("Checking {count} cache entries...", total);

        // used to block the number of parallel decompressions we're doing,
        // to avoid loading a ton of data into memory all at the same time.
        // note: most cache entries are not compressed (with lz4).
        var decompressionSem = new SemaphoreSlim(1);

        await Parallel.ForEachAsync(cacheEntries, new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = cancellationToken
        },
        async (fileCache, token) =>
        {
            try
            {
                int current = Interlocked.Increment(ref processed);
                if (current % 10 == 0)
                    progress.Report((current, total, fileCache));

                if (!File.Exists(fileCache.ResolvedFilepath))
                {
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Missing));
                    return;
                }

                var expectedHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
                    ? fileCache.Hash
                    : fileCache.ContentHash;
                if (!IsSupportedHashLength(expectedHash))
                {
                    _logger.LogWarning("Unsupported hash length for {file}; source={sourceHash}, content={contentHash}",
                        fileCache.ResolvedFilepath, fileCache.Hash, fileCache.ContentHash);
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Missing));
                    return;
                }

                var algo = Crypto.DetectAlgo(expectedHash);
                string computedHash;
                try
                {
                    if (IsCompressedCacheEntry(fileCache))
                    {
                        await decompressionSem.WaitAsync(token).ConfigureAwait(false);
                        try
                        {
                            var compressed = await File.ReadAllBytesAsync(fileCache.ResolvedFilepath, token).ConfigureAwait(false);
                            var decompressed = LZ4Wrapper.Unwrap(compressed);
                            computedHash = Crypto.ComputeHash(decompressed, algo);
                        }
                        finally
                        {
                            decompressionSem.Release();
                        }
                    }
                    else
                    {
                        computedHash = await Crypto.ComputeFileHashAsync(fileCache.ResolvedFilepath, algo, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error hashing {file}", fileCache.ResolvedFilepath);
                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Error));
                    return;
                }

                if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "Hash mismatch: {file} (got {computedHash}, expected {expected}, source {sourceHash}, algo {algo})",
                        fileCache.ResolvedFilepath, computedHash, expectedHash, fileCache.Hash, algo);

                    failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.HashMismatch));
                }
            }
            catch (OperationCanceledException)
            {
                _logger.LogError("Validation got cancelled for {file}", fileCache.ResolvedFilepath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error validating {file}", fileCache.ResolvedFilepath);
                failures.Add(new ValidationFailure(fileCache, ValidationFailure.Reason.Error));
            }
        }).ConfigureAwait(false);

        foreach (var failure in failures)
        {
            RemoveHashedFile(failure.Entity.Hash, failure.Entity.PrefixedFilePath);

            try
            {
                File.Delete(failure.Entity.ResolvedFilepath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete invalid cache file {file}", failure.Entity.ResolvedFilepath);
            }
        }

        _lightlessMediator.Publish(new ResumeScanMessage(nameof(ValidateLocalIntegrity)));
        _logger.LogInformation("Validation complete. Found {count} invalid entries.", failures.Count);

        return [.. failures];
    }

    public string GetCacheFilePath(string hash, string extension)
    {
        return Path.Combine(_configService.Current.CacheFolder, hash + "." + extension);
    }

    public async Task<(string, byte[])> GetCompressedFileData(string fileHash, CancellationToken uploadToken)
    {
        if (!string.IsNullOrWhiteSpace(CacheFolder))
        {
            var bytes = await EnsureCompressedCacheBytesAsync(fileHash, uploadToken).ConfigureAwait(false);
            UpdateSizeInfo(fileHash, compressed: bytes.LongLength);
            return (fileHash, bytes);
        }

        var fileCache = GetFileCacheByHash(fileHash)!.ResolvedFilepath;
        var raw = await File.ReadAllBytesAsync(fileCache, uploadToken).ConfigureAwait(false);
        var compressed = LZ4Wrapper.WrapHC(raw, 0, raw.Length);
        UpdateSizeInfo(fileHash, original: raw.LongLength, compressed: compressed.LongLength);
        return (fileHash, compressed);
    }

    public FileCacheEntity? GetFileCacheByHash(string hash)
    {
        hash = NormalizeHash(hash);

        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        if (_fileCaches.TryGetValue(hash, out var entries))
        {
            var item = entries.Values
                .OrderBy(p => p.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal) ? 0 : 1)
                .FirstOrDefault();
            if (item != null)
            {
                return GetValidatedFileCache(item);
            }
        }
        return null;
    }

    private FileCacheEntity? GetFileCacheByPath(string path)
    {
        var normalizedPrefixedPath = NormalizeToPrefixedPath(path);
        if (string.IsNullOrEmpty(normalizedPrefixedPath))
        {
            return null;
        }

        if (_fileCachesByPrefixedPath.TryGetValue(normalizedPrefixedPath, out var entry))
        {
            return GetValidatedFileCache(entry);
        }

        _logger.LogDebug("Found no entries for {path}", normalizedPrefixedPath);

        if (normalizedPrefixedPath.Contains(CachePrefix, StringComparison.Ordinal))
        {
            return CreateCacheEntry(path);
        }

        return CreateFileEntry(path) ?? CreateCacheEntry(path);
    }

    public Dictionary<string, FileCacheEntity?> GetFileCachesByPaths(string[] paths)
    {
        _getCachesByPathsSemaphore.Wait();

        try
        {
            var result = new Dictionary<string, FileCacheEntity?>(StringComparer.OrdinalIgnoreCase);
            var seenNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var originalPath in paths)
            {
                if (string.IsNullOrEmpty(originalPath))
                {
                    result[originalPath] = null;
                    continue;
                }

                var normalized = NormalizeToPrefixedPath(originalPath);
                if (seenNormalized.Add(normalized))
                {
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        //_logger.LogTrace("Normalized path {cleaned}", normalized);
                    }
                }
                else if (!string.IsNullOrEmpty(normalized))
                {
                    _logger.LogWarning("Duplicate normalized path detected: {cleaned}", normalized);
                }

                if (_fileCachesByPrefixedPath.TryGetValue(normalized, out var entity))
                {
                    result[originalPath] = GetValidatedFileCache(entity);
                    continue;
                }

                FileCacheEntity? created = null;

                if (normalized.Contains(CachePrefix, StringComparison.Ordinal))
                {
                    created = CreateCacheEntry(originalPath);
                }
                else if (normalized.Contains(PenumbraPrefix, StringComparison.Ordinal))
                {
                    created = CreateFileEntry(originalPath);
                }
                else
                {
                    created = CreateFileEntry(originalPath) ?? CreateCacheEntry(originalPath);
                }

                result[originalPath] = created;
            }

            return result;
        }
        finally
        {
            _getCachesByPathsSemaphore.Release();
        }
    }

    public void RemoveHashedFile(string hash, string prefixedFilePath, bool removeDerivedFiles = true)
    {
        hash = NormalizeHash(hash);
        var normalizedPath = NormalizePrefixedPathKey(prefixedFilePath);
        var removedHash = false;

        if (_fileCaches.TryGetValue(hash, out var caches))
        {
            _logger.LogTrace("Removing from DB: {hash} => {path}", hash, prefixedFilePath);

            if (caches.TryRemove(normalizedPath, out var removedEntity))
            {
                _logger.LogTrace("Removed from DB: {hash} => {path}", hash, removedEntity.PrefixedFilePath);
            }

            if (caches.IsEmpty)
            {
                removedHash = _fileCaches.TryRemove(hash, out _);
            }
        }

        _fileCachesByPrefixedPath.TryRemove(normalizedPath, out _);

        if (removeDerivedFiles && removedHash)
        {
            RemoveDerivedCacheFiles(hash);
        }
    }

    public void UpdateHashedFile(FileCacheEntity fileCache, bool computeProperties = true)
    {
        _logger.LogTrace("Updating hash for {path}", fileCache.ResolvedFilepath);
        var oldHash = fileCache.Hash;
        var oldContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash) ? fileCache.Hash : fileCache.ContentHash;
        var prefixedPath = fileCache.PrefixedFilePath;
        if (computeProperties)
        {
            var fi = new FileInfo(fileCache.ResolvedFilepath);
            var referenceHash = string.IsNullOrWhiteSpace(oldContentHash) ? oldHash : oldContentHash;
            var algo = Crypto.DetectAlgo(referenceHash);
            var computedHash = Crypto.ComputeFileHash(fileCache.ResolvedFilepath, algo);
            fileCache.Size = fi.Length;
            fileCache.CompressedSize = null;
            fileCache.ContentHash = computedHash;
            if (!fileCache.IsCacheEntry || string.Equals(oldContentHash, oldHash, StringComparison.OrdinalIgnoreCase))
            {
                fileCache.Hash = computedHash;
            }
            fileCache.LastModifiedDateTicks = fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        var removeDerivedFiles = !string.Equals(oldHash, fileCache.Hash, StringComparison.OrdinalIgnoreCase);
        RemoveHashedFile(oldHash, prefixedPath, removeDerivedFiles);
        AddHashedFile(fileCache);
    }

    public (FileState State, FileCacheEntity FileCache) ValidateFileCacheEntity(FileCacheEntity fileCache)
    {
        fileCache = ReplacePathPrefixes(fileCache);
        FileInfo fi = new(fileCache.ResolvedFilepath);
        if (!fi.Exists)
        {
            return (FileState.RequireDeletion, fileCache);
        }
        if (!string.Equals(fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileCache.LastModifiedDateTicks, StringComparison.Ordinal))
        {
            return (FileState.RequireUpdate, fileCache);
        }

        return (FileState.Valid, fileCache);
    }

    public void WriteOutFullCsv()
    {
        lock (_fileWriteLock)
        {
            StringBuilder sb = new();
            sb.AppendLine(BuildVersionHeader());
            foreach (var entry in _fileCaches.Values.SelectMany(k => k.Values).OrderBy(f => f.PrefixedFilePath, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine(entry.CsvEntry);
            }

            if (File.Exists(_csvPath))
            {
                File.Copy(_csvPath, CsvBakPath, overwrite: true);
            }

            try
            {
                File.WriteAllText(_csvPath, sb.ToString());
                File.Delete(CsvBakPath);
            }
            catch
            {
                File.WriteAllText(CsvBakPath, sb.ToString());
            }
        }
    }

    public async Task WriteOutFullCsvAsync(CancellationToken cancellationToken = default)
    {
        await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine(BuildVersionHeader());

            foreach (var entry in _fileCaches.Values
                         .SelectMany(k => k.Values)
                         .OrderBy(f => f.PrefixedFilePath, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine(entry.CsvEntry);
            }

            if (File.Exists(_csvPath))
            {
                File.Copy(_csvPath, CsvBakPath, overwrite: true);
            }

            try
            {
                await File.WriteAllTextAsync(_csvPath, sb.ToString(), cancellationToken).ConfigureAwait(false);

                File.Delete(CsvBakPath);
            }
            catch
            {
                await File.WriteAllTextAsync(CsvBakPath, sb.ToString(), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _fileWriteSemaphore.Release();
        }
    }

    private void EnsureCsvHeaderLocked()
    {
        if (!File.Exists(_csvPath))
        {
            return;
        }

        string[] existingLines = File.ReadAllLines(_csvPath);
        if (existingLines.Length > 0 && TryParseVersionHeader(existingLines[0], out var existingVersion) && existingVersion == FileCacheVersion)
        {
            _csvHeaderEnsured = true;
            return;
        }

        StringBuilder rebuilt = new();
        rebuilt.AppendLine(BuildVersionHeader());
        foreach (var line in existingLines)
        {
            if (TryParseVersionHeader(line, out _))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(line))
            {
                rebuilt.AppendLine(line);
            }
        }

        File.WriteAllText(_csvPath, rebuilt.ToString());
        _csvHeaderEnsured = true;
    }

    private void EnsureCsvHeaderLockedCached()
    {
        if (_csvHeaderEnsured)
        {
            return;
        }

        EnsureCsvHeaderLocked();
        _csvHeaderEnsured = true;
    }

    private void BackupUnsupportedCache(string suffix)
    {
        var sanitizedSuffix = string.IsNullOrWhiteSpace(suffix) ? "unsupported" : $"{suffix}.unsupported";
        var backupPath = _csvPath + "." + sanitizedSuffix;

        try
        {
            File.Move(_csvPath, backupPath, overwrite: true);
            _logger.LogWarning("Backed up unsupported file cache to {path}", backupPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to back up unsupported file cache to {path}", backupPath);
        }
    }

    internal FileCacheEntity MigrateFileHashToExtension(FileCacheEntity fileCache, string ext)
    {
        try
        {
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath, removeDerivedFiles: false);
            var extensionPath = fileCache.ResolvedFilepath.ToUpper(CultureInfo.InvariantCulture) + "." + ext;
            File.Move(fileCache.ResolvedFilepath, extensionPath, overwrite: true);
            var newHashedEntity = new FileCacheEntity(fileCache.Hash, fileCache.PrefixedFilePath + "." + ext, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture), contentHash: fileCache.ContentHash);
            newHashedEntity.SetResolvedFilePath(extensionPath);
            AddHashedFile(newHashedEntity);
            _logger.LogTrace("Migrated from {oldPath} to {newPath}", fileCache.ResolvedFilepath, newHashedEntity.ResolvedFilepath);
            return newHashedEntity;
        }
        catch (Exception ex)
        {
            AddHashedFile(fileCache);
            _logger.LogWarning(ex, "Failed to migrate entity {entity}", fileCache.PrefixedFilePath);
            return fileCache;
        }
    }

    private void RemoveDerivedCacheFiles(string hash)
    {
        var cacheFolder = _configService.Current.CacheFolder;
        if (string.IsNullOrWhiteSpace(cacheFolder))
        {
            return;
        }

        TryDeleteDerivedCacheFile(Path.Combine(cacheFolder, "downscaled", $"{hash}.tex"));
        TryDeleteDerivedCacheFile(Path.Combine(cacheFolder, "decimated", $"{hash}.mdl"));
    }

    private void TryDeleteDerivedCacheFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to delete derived cache file {path}", path);
        }
    }

    private void AddHashedFile(FileCacheEntity fileCache)
    {
        fileCache.Hash = NormalizeHash(fileCache.Hash);
        fileCache.ContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
            ? fileCache.Hash
            : NormalizeHash(fileCache.ContentHash);

        var normalizedPath = NormalizePrefixedPathKey(fileCache.PrefixedFilePath);
        var entries = _fileCaches.GetOrAdd(fileCache.Hash, _ => new ConcurrentDictionary<string, FileCacheEntity>(StringComparer.OrdinalIgnoreCase));

        entries[normalizedPath] = fileCache;
        _fileCachesByPrefixedPath[normalizedPath] = fileCache;
    }

    private FileCacheEntity? CreateFileCacheEntity(FileInfo fileInfo, string prefixedPath, string? hash = null, string? contentHash = null)
    {
        hash = string.IsNullOrWhiteSpace(hash)
            ? Crypto.ComputeFileHash(fileInfo.FullName, Crypto.HashAlgo.Sha1)
            : NormalizeHash(hash);
        contentHash = string.IsNullOrWhiteSpace(contentHash) ? hash : NormalizeHash(contentHash);
        var entity = new FileCacheEntity(hash, prefixedPath, fileInfo.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileInfo.Length, contentHash: contentHash);
        entity = ReplacePathPrefixes(entity);
        AddHashedFile(entity);
        
        QueueCsvEntry(entity.CsvEntry);
        
        var result = GetFileCacheByPath(fileInfo.FullName);
        
        _logger.LogTrace("Creating cache entity for {name} success: {success}", fileInfo.FullName, (result != null));
        
        return result;
    }

    private FileCacheEntity? GetValidatedFileCache(FileCacheEntity fileCache)
    {
        var resultingFileCache = ReplacePathPrefixes(fileCache);
        resultingFileCache = Validate(resultingFileCache);
        return resultingFileCache;
    }

    private async Task<FileCacheEntity?> GetValidatedFileCacheAsync(FileCacheEntity fileCache, CancellationToken token = default)
    {
        var resultingFileCache = ReplacePathPrefixes(fileCache);
        resultingFileCache = await ValidateAsync(resultingFileCache, token).ConfigureAwait(false);
        return resultingFileCache;
    }

    private FileCacheEntity ReplacePathPrefixes(FileCacheEntity fileCache)
    {
        if (fileCache.PrefixedFilePath.StartsWith(PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedFilePath(fileCache.PrefixedFilePath.Replace(PenumbraPrefix, _ipcManager.Penumbra.ModDirectory, StringComparison.Ordinal));
        }
        else if (fileCache.PrefixedFilePath.StartsWith(CachePrefix, StringComparison.OrdinalIgnoreCase))
        {
            fileCache.SetResolvedFilePath(fileCache.PrefixedFilePath.Replace(CachePrefix, _configService.Current.CacheFolder, StringComparison.Ordinal));
        }

        return fileCache;
    }

    private FileCacheEntity? Validate(FileCacheEntity fileCache)
    {
        if (string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath))
        {
            _logger.LogWarning("FileCacheEntity has empty ResolvedFilepath for hash {hash}, prefixed path {prefixed}", fileCache.Hash, fileCache.PrefixedFilePath);
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        var file = new FileInfo(fileCache.ResolvedFilepath);
        if (!file.Exists)
        {
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        var lastWriteTicks = file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(lastWriteTicks, fileCache.LastModifiedDateTicks, StringComparison.Ordinal))
        {
            UpdateHashedFile(fileCache);
        }

        return fileCache;
    }

    private async Task<FileCacheEntity?> ValidateAsync(FileCacheEntity fileCache, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath))
        {
            _logger.LogWarning("FileCacheEntity has empty ResolvedFilepath for hash {hash}, prefixed path {prefixed}", fileCache.Hash, fileCache.PrefixedFilePath);
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        return await Task.Run(() =>
        {
            var file = new FileInfo(fileCache.ResolvedFilepath);
            if (!file.Exists)
            {
                RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
                return null;
            }

            if (!string.Equals(file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileCache.LastModifiedDateTicks, StringComparison.Ordinal))
            {
                UpdateHashedFile(fileCache);
            }

            return fileCache;
        }, token).ConfigureAwait(false);
    }

    private async Task EnforceCacheLimitAsync(long maxBytes, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || maxBytes <= 0) return;

        await _evictSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(CacheFolder);

            foreach (var tmp in Directory.EnumerateFiles(CacheFolder, "*" + _compressedCacheExtension + ".tmp"))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }

            var files = Directory.EnumerateFiles(CacheFolder, "*" + _compressedCacheExtension, SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(fi => fi.Exists)
                .OrderBy(fi => fi.LastWriteTimeUtc)
                .ToList();

            long total = files.Sum(f => f.Length);
            if (total <= maxBytes) return;

            foreach (var fi in files)
            {
                token.ThrowIfCancellationRequested();
                if (total <= maxBytes) break;

                var hash = Path.GetFileNameWithoutExtension(fi.Name);

                try
                {
                    var len = fi.Length;
                    fi.Delete();
                    total -= len;
                    _sizeCache.TryRemove(hash, out _);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to evict cache file {file}", fi.FullName);
                }
            }
        }
        finally
        {
            _evictSemaphore.Release();
        }
    }

    private static long GiBToBytes(double gib)
    {
        if (double.IsNaN(gib) || double.IsInfinity(gib) || gib <= 0)
            return 0;

        var bytes = gib * 1024d * 1024d * 1024d;

        if (bytes >= long.MaxValue) return long.MaxValue;

        return (long)Math.Round(bytes, MidpointRounding.AwayFromZero);
    }

    private void CleanupOrphanCompressedCache()
    {
        if (string.IsNullOrWhiteSpace(CacheFolder) || !Directory.Exists(CacheFolder))
            return;

        foreach (var path in Directory.EnumerateFiles(CacheFolder, "*" + _compressedCacheExtension))
        {
            var hash = Path.GetFileNameWithoutExtension(path);
            if (!_fileCaches.ContainsKey(hash))
            {
                try { File.Delete(path); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed deleting orphan {file}", path); }
            }
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting FileCacheManager");

        lock (_fileWriteLock)
        {
            try
            {
                _logger.LogInformation("Checking for {bakPath}", CsvBakPath);

                if (File.Exists(CsvBakPath))
                {
                    _logger.LogInformation("{bakPath} found, moving to {csvPath}", CsvBakPath, _csvPath);

                    File.Move(CsvBakPath, _csvPath, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to move BAK to ORG, deleting BAK");
                try
                {
                    if (File.Exists(CsvBakPath))
                        File.Delete(CsvBakPath);
                }
                catch (Exception ex1)
                {
                    _logger.LogWarning(ex1, "Could not delete bak file");
                }
            }
        }

        if (File.Exists(_csvPath))
        {
            if (!_ipcManager.Penumbra.APIAvailable || string.IsNullOrEmpty(_ipcManager.Penumbra.ModDirectory))
            {
                _lightlessMediator.Publish(new NotificationMessage("Penumbra not connected",
                    "Could not load local file cache data. Penumbra is not connected or not properly set up. Please enable and/or configure Penumbra properly to use Lightless. After, reload Lightless in the Plugin installer.",
                    LightlessConfiguration.Models.NotificationType.Error));
            }

            _logger.LogInformation("{csvPath} found, parsing", _csvPath);

            bool success = false;
            string[] entries = [];
            int attempts = 0;
            while (!success && attempts < 10)
            {
                try
                {
                    _logger.LogInformation("Attempting to read {csvPath}", _csvPath);
                    entries = await File.ReadAllLinesAsync(_csvPath, cancellationToken).ConfigureAwait(false);
                    success = true;
                }
                catch (Exception ex)
                {
                    attempts++;
                    _logger.LogWarning(ex, "Could not open {file}, trying again", _csvPath);
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!entries.Any())
            {
                _logger.LogWarning("Could not load entries from {path}, continuing with empty file cache", _csvPath);
            }

            bool rewriteRequired = false;
            bool parseEntries = entries.Length > 0;
            int startIndex = 0;

            if (entries.Length > 0)
            {
                var headerLine = entries[0];
                var hasHeader = !string.IsNullOrEmpty(headerLine) &&
                                headerLine.StartsWith(FileCacheVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase);

                if (hasHeader)
                {
                    if (!TryParseVersionHeader(headerLine, out var parsedVersion))
                    {
                        _logger.LogWarning("Failed to parse file cache version header \"{header}\". Backing up existing cache.", headerLine);
                        BackupUnsupportedCache("invalid-version");
                        parseEntries = false;
                        rewriteRequired = true;
                        entries = [];
                    }
                    else if (parsedVersion != FileCacheVersion)
                    {
                        _logger.LogWarning("Unsupported file cache version {version} detected (expected {expected}). Backing up existing cache.", parsedVersion, FileCacheVersion);
                        BackupUnsupportedCache($"v{parsedVersion}");
                        parseEntries = false;
                        rewriteRequired = true;
                        entries = [];
                    }
                    else
                    {
                        startIndex = 1;
                    }
                }
                else if (entries.Length > 0)
                {
                    _logger.LogInformation("File cache missing version header, scheduling rewrite.");
                    rewriteRequired = true;
                }
            }

            var totalEntries = Math.Max(0, entries.Length - startIndex);
            Dictionary<string, bool> processedFiles = new(StringComparer.OrdinalIgnoreCase);

            if (parseEntries && totalEntries > 0)
            {
                _logger.LogInformation("Found {amount} files in {path}", totalEntries, _csvPath);

                for (var index = startIndex; index < entries.Length; index++)
                {
                    var entry = entries[index];
                    if (string.IsNullOrWhiteSpace(entry))
                    {
                        continue;
                    }

                    var splittedEntry = entry.Split(CsvSplit, StringSplitOptions.None);
                    try
                    {
                        var hash = NormalizeHash(splittedEntry[0]);
                        if (!IsSupportedHashLength(hash))
                            throw new InvalidOperationException("Expected Hash length of 40 or 64, received " + hash.Length);
                        var path = splittedEntry[1];
                        var time = splittedEntry[2];

                        if (processedFiles.ContainsKey(path))
                        {
                            _logger.LogWarning("Already processed {file}, ignoring", path);
                            continue;
                        }

                        processedFiles.Add(path, value: true);

                        long size = -1;
                        long compressed = -1;
                        string contentHash = hash;
                        var hasPersistedContentHash = false;
                        var requiresContentHashfill = false;
                        if (splittedEntry.Length > 3)
                        {
                            if (long.TryParse(splittedEntry[3], CultureInfo.InvariantCulture, out long result))
                            {
                                size = result;
                            }
                            if (splittedEntry.Length > 4 &&
                                long.TryParse(splittedEntry[4], CultureInfo.InvariantCulture, out long resultCompressed))
                            {
                                compressed = resultCompressed;
                            }
                        }

                        if (splittedEntry.Length > 5 && !string.IsNullOrWhiteSpace(splittedEntry[5]))
                        {
                            var parsedContentHash = NormalizeHash(splittedEntry[5]);
                            if (IsSupportedHashLength(parsedContentHash))
                            {
                                contentHash = parsedContentHash;
                                hasPersistedContentHash = true;
                                if (string.Equals(contentHash, hash, StringComparison.OrdinalIgnoreCase))
                                {
                                    rewriteRequired = true;
                                }
                            }
                            else
                            {
                                _logger.LogWarning("Unsupported content hash length for {path}, defaulting content hash to source hash", path);
                                rewriteRequired = true;
                            }
                        }

                        if (!hasPersistedContentHash && IsDerivedCachePath(path))
                        {
                            requiresContentHashfill = true;
                        }

                        if (size > 0 || compressed > 0)
                        {
                            UpdateSizeInfo(hash,
                                original: size > 0 ? size : null,
                                compressed: compressed > 0 ? compressed : null);
                        }

                        var parsedEntity = ReplacePathPrefixes(new FileCacheEntity(hash, path, time, size, compressed, contentHash));
                        if (requiresContentHashfill
                            && !string.IsNullOrWhiteSpace(parsedEntity.ResolvedFilepath)
                            && File.Exists(parsedEntity.ResolvedFilepath))
                        {
                            try
                            {
                                var derivedAlgo = Crypto.DetectAlgo(parsedEntity.Hash);
                                parsedEntity.ContentHash = NormalizeHash(Crypto.ComputeFileHash(parsedEntity.ResolvedFilepath, derivedAlgo));
                                if (!string.Equals(parsedEntity.ContentHash, hash, StringComparison.OrdinalIgnoreCase))
                                {
                                    rewriteRequired = true;
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Failed to fill content hash for {path}; using source hash fallback", parsedEntity.ResolvedFilepath);
                            }
                        }

                        AddHashedFile(parsedEntity);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to initialize entry {entry}, ignoring", entry);
                    }
                }

                if (processedFiles.Count != totalEntries)
                {
                    rewriteRequired = true;
                }
            }
            else if (!parseEntries && entries.Length > 0)
            {
                _logger.LogInformation("Skipping existing file cache entries due to incompatible version.");
            }

            if (rewriteRequired)
            {
                await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);
            }

            CleanupOrphanCompressedCache();
        }

        _logger.LogInformation("Started FileCacheManager");
        
        _flushTimer.Change(FlushIntervalMs, FlushIntervalMs);
        
		_lightlessMediator.Publish(new FileCacheInitializedMessage());
		await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _flushTimer.DisposeAsync().ConfigureAwait(false);
        
        FlushPendingCsvEntries();
        
        await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);
    }
}
