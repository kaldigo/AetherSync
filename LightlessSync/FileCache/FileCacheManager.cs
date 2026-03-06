using Blake3;
using K4os.Compression.LZ4.Legacy;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.Mediator;
using LightlessSync.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Lz4Codec = K4os.Compression.LZ4.LZ4Codec;

namespace LightlessSync.FileCache;

public sealed class FileCacheManager : IHostedService
{
    public readonly record struct ClearLocalCacheResult(int RemovedEntries, int DeletedFiles, int DeletedDirectories);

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
    private readonly object _fileWriteLock = new();
    private readonly object _mutationSync = new();
    private readonly IpcManager _ipcManager;
    private readonly FileCacheMutationService _mutationPersistenceService;
    private readonly ILogger<FileCacheManager> _logger;
    private readonly SemaphoreSlim _checkpointSemaphore = new(1, 1);
    private readonly Timer _checkpointTimer;
    private long _mutationCountSinceCheckpoint;
    private long _mutationVersion;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastCheckpointAttemptUtc = DateTime.MinValue;
    private volatile bool _checkpointDirty;

    private const int CheckpointIntervalMs = 5000;
    private const int CheckpointMutationThreshold = 128;
    private static readonly TimeSpan CheckpointAttemptInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckpointStaleness = TimeSpan.FromSeconds(30);
    
    public string CacheFolder => _configService.Current.CacheFolder;

    private const string _compressedCacheExtension = ".llz4";
    private const int WrappedLz4HeaderSize = 8;
    private const int ValidationReadBufferSize = 81920;
    private const int MaxValidationDecompressionParallelism = 2;

    private static bool IsCompressedCacheEntry(FileCacheEntity entity)
        => entity.ResolvedFilepath?.EndsWith(_compressedCacheExtension, StringComparison.OrdinalIgnoreCase) ?? false;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _compressLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SizeInfo> _sizeCache =
        new(StringComparer.OrdinalIgnoreCase);

    public event Action<string>? HashRemoved;

    [StructLayout(LayoutKind.Auto)]
    public readonly record struct SizeInfo(long Original, long Compressed);

    public readonly record struct ValidationFailure(FileCacheEntity Entity, ValidationFailure.Reason FailureReason) {
        public enum Reason { Missing, HashMismatch, Error }
    }

    public FileCacheManager(
        ILogger<FileCacheManager> logger,
        IpcManager ipcManager,
        LightlessConfigService configService,
        LightlessMediator lightlessMediator,
        FileCacheMutationService mutationPersistenceService)
    {
        _logger = logger;
        _ipcManager = ipcManager;
        _configService = configService;
        _lightlessMediator = lightlessMediator;
        _mutationPersistenceService = mutationPersistenceService;
        _csvPath = Path.Combine(configService.ConfigurationDirectory, "FileCache.csv");
        _checkpointTimer = new Timer(CheckpointTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    private void CheckpointTimerCallback(object? state)
    {
        _ = TryCheckpointAsync(CancellationToken.None, force: false);
    }

    private void MarkMutationPersisted()
    {
        Interlocked.Increment(ref _mutationVersion);
        Interlocked.Increment(ref _mutationCountSinceCheckpoint);
        _checkpointDirty = true;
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

            if (fi.Extension.Equals(".bin", StringComparison.OrdinalIgnoreCase))
            {
                var contentAlgo = Crypto.DetectAlgo(sourceHash);
                var contentHash = NormalizeHash(Crypto.ComputeFileHash(fi.FullName, contentAlgo));
                if (!string.Equals(contentHash, sourceHash, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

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

        // keep this bounded so parallel validation does not spike memory usage
        var maxParallelDecompression = Math.Min(MaxValidationDecompressionParallelism, Math.Max(2, Environment.ProcessorCount / 4));
        using var decompressionSem = new SemaphoreSlim(maxParallelDecompression, maxParallelDecompression);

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
                            computedHash = await ComputeWrappedLz4FileHashAsync(fileCache.ResolvedFilepath, algo, token).ConfigureAwait(false);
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
                if (!CanMutateCacheFilePath(failure.Entity.ResolvedFilepath))
                {
                    _logger.LogError("Refusing to delete invalid cache file outside managed cache roots: {file}", failure.Entity.ResolvedFilepath);
                    continue;
                }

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

    private static async Task<string> ComputeWrappedLz4FileHashAsync(string compressedFilePath, Crypto.HashAlgo algo, CancellationToken token)
    {
        await using var stream = new FileStream(
            compressedFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            ValidationReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var header = new byte[WrappedLz4HeaderSize];
        await ReadExactlyAsync(stream, header.AsMemory(0, header.Length), token).ConfigureAwait(false);

        var outputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var inputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (outputLength < 0 || inputLength < 0)
        {
            throw new InvalidDataException("LZ4 header contained a negative length.");
        }

        var remainingLength = stream.Length - WrappedLz4HeaderSize;
        if (inputLength > remainingLength)
        {
            throw new InvalidDataException("LZ4 header length exceeds file size.");
        }

        if (outputLength == 0)
        {
            return ComputeHashFromBuffer(ReadOnlySpan<byte>.Empty, algo);
        }

        if (inputLength == 0)
        {
            throw new InvalidDataException("LZ4 header contained a zero compressed length for non-empty data.");
        }

        if (inputLength >= outputLength)
        {
            return await ComputeHashFromStreamAsync(stream, outputLength, algo, token).ConfigureAwait(false);
        }

        var compressedBuffer = ArrayPool<byte>.Shared.Rent(inputLength);
        var decodedBuffer = ArrayPool<byte>.Shared.Rent(outputLength);
        try
        {
            await ReadExactlyAsync(stream, compressedBuffer.AsMemory(0, inputLength), token).ConfigureAwait(false);
            var decodedLength = DecodeLz4Block(compressedBuffer, inputLength, decodedBuffer, outputLength);
            if (decodedLength != outputLength)
            {
                throw new InvalidDataException($"LZ4 decode length mismatch (expected {outputLength}, got {decodedLength}).");
            }

            return ComputeHashFromBuffer(decodedBuffer.AsSpan(0, outputLength), algo);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(decodedBuffer);
            ArrayPool<byte>.Shared.Return(compressedBuffer);
        }
    }

    private static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.Slice(offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }
    }

    private static async Task<string> ComputeHashFromStreamAsync(Stream stream, long bytesToRead, Crypto.HashAlgo algo, CancellationToken token)
    {
        if (bytesToRead <= 0)
        {
            return ComputeHashFromBuffer(ReadOnlySpan<byte>.Empty, algo);
        }

        var buffer = ArrayPool<byte>.Shared.Rent(ValidationReadBufferSize);
        try
        {
            var remaining = bytesToRead;
            return algo switch
            {
                Crypto.HashAlgo.Blake3 => await ComputeBlake3FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
                Crypto.HashAlgo.Sha1 => await ComputeSha1FromStreamAsync(stream, buffer, remaining, token).ConfigureAwait(false),
                _ => throw new ArgumentOutOfRangeException(nameof(algo), algo, null)
            };
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ComputeBlake3FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var hasher = Hasher.New();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            hasher.Update(buffer.AsSpan(0, read));
            remaining -= read;
        }

        return hasher.Finalize().ToString();
    }

    private static async Task<string> ComputeSha1FromStreamAsync(Stream stream, byte[] buffer, long remaining, CancellationToken token)
    {
        using var sha1 = SHA1.Create();
        while (remaining > 0)
        {
            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), token).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            sha1.TransformBlock(buffer, 0, read, outputBuffer: null, 0);
            remaining -= read;
        }

        sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha1.Hash!);
    }

    private static string ComputeHashFromBuffer(ReadOnlySpan<byte> data, Crypto.HashAlgo algo)
    {
        switch (algo)
        {
            case Crypto.HashAlgo.Blake3:
                using (var hasher = Hasher.New())
                {
                    hasher.Update(data);
                    return hasher.Finalize().ToString();
                }
            case Crypto.HashAlgo.Sha1:
                return Convert.ToHexString(SHA1.HashData(data));
            default:
                throw new ArgumentOutOfRangeException(nameof(algo), algo, null);
        }
    }

    private static unsafe int DecodeLz4Block(byte[] compressedBuffer, int compressedLength, byte[] decodedBuffer, int decodedLength)
    {
        fixed (byte* inputPtr = compressedBuffer)
        fixed (byte* outputPtr = decodedBuffer)
        {
            return Lz4Codec.Decode(inputPtr, compressedLength, outputPtr, decodedLength);
        }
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
            var orderedEntries = entries.Values
                .Where(p => !IsCompressedCacheEntry(p))
                .OrderBy(p => p.PrefixedFilePath.Contains(PenumbraPrefix, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(p => IsDerivedCachePath(p.PrefixedFilePath) ? 1 : 0)
                .ToArray();

            foreach (var item in orderedEntries)
            {
                var validated = GetValidatedFileCache(item);
                if (validated != null)
                {
                    return validated;
                }
            }
        }

        return null;
    }

    public bool HasValidCacheEntryByHash(string hash)
    {
        hash = NormalizeHash(hash);
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        if (!_fileCaches.TryGetValue(hash, out var entries))
        {
            return false;
        }

        var orderedEntries = entries.Values
            .Where(static entry => entry.IsCacheEntry)
            .OrderBy(p => IsDerivedCachePath(p.PrefixedFilePath) ? 1 : 0)
            .ToArray();

        foreach (var entry in orderedEntries)
        {
            var validated = GetValidatedFileCache(entry);
            if (validated != null && validated.IsCacheEntry)
            {
                return true;
            }
        }

        return false;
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
                if (!seenNormalized.Add(normalized) && !string.IsNullOrEmpty(normalized))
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
        lock (_mutationSync)
        {
            RemoveHashedFileInternal(hash, prefixedFilePath, removeDerivedFiles, persistMutation: true);
        }
    }

    private void RemoveHashedFileInternal(string hash, string prefixedFilePath, bool removeDerivedFiles, bool persistMutation)
    {
        hash = NormalizeHash(hash);
        var normalizedPath = NormalizePrefixedPathKey(prefixedFilePath);
        var effectiveHash = hash;
        var effectivePath = prefixedFilePath;
        var removedHash = false;
        var removedEntry = false;

        if (_fileCachesByPrefixedPath.TryGetValue(normalizedPath, out var existingByPath))
        {
            effectiveHash = NormalizeHash(existingByPath.Hash);
            effectivePath = existingByPath.PrefixedFilePath;
        }

        if (_fileCaches.TryGetValue(effectiveHash, out var caches))
        {
            removedEntry = caches.TryRemove(normalizedPath, out _);

            if (caches.IsEmpty)
            {
                removedHash = _fileCaches.TryRemove(effectiveHash, out _);
            }

            if (removedEntry)
            {
                _logger.LogTrace("Removed {count} entry from DB for hash {hash}", 1, effectiveHash);
            }
        }

        _fileCachesByPrefixedPath.TryRemove(normalizedPath, out _);

        if (removedEntry && persistMutation)
        {
            _mutationPersistenceService.AppendDelete(effectiveHash, effectivePath);
            MarkMutationPersisted();
        }

        if (removeDerivedFiles && removedHash)
        {
            RemoveDerivedCacheFiles(effectiveHash);
        }

        if (removedHash)
        {
            NotifyHashRemoved(effectiveHash);
        }
    }

    private void NotifyHashRemoved(string hash)
    {
        try
        {
            HashRemoved?.Invoke(hash);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed notifying hash removal for {hash}", hash);
        }
    }

    public bool UpdateHashedFile(FileCacheEntity fileCache, bool computeProperties = true)
    {
        var oldHash = fileCache.Hash;
        var oldContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash) ? fileCache.Hash : fileCache.ContentHash;
        var prefixedPath = fileCache.PrefixedFilePath;
        var contentChanged = false;
        if (computeProperties)
        {
            var fi = new FileInfo(fileCache.ResolvedFilepath);
            var referenceHash = string.IsNullOrWhiteSpace(oldContentHash) ? oldHash : oldContentHash;
            var algo = Crypto.DetectAlgo(referenceHash);
            var computedHash = Crypto.ComputeFileHash(fileCache.ResolvedFilepath, algo);
            contentChanged = !string.Equals(oldContentHash, computedHash, StringComparison.OrdinalIgnoreCase);
            fileCache.Size = fi.Length;
            fileCache.CompressedSize = null;
            fileCache.ContentHash = computedHash;
            if (!fileCache.IsCacheEntry || string.Equals(oldContentHash, oldHash, StringComparison.OrdinalIgnoreCase))
            {
                fileCache.Hash = computedHash;
            }
            fileCache.LastModifiedDateTicks = fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }

        lock (_mutationSync)
        {
            var removeDerivedFiles = !string.Equals(oldHash, fileCache.Hash, StringComparison.OrdinalIgnoreCase);
            RemoveHashedFileInternal(oldHash, prefixedPath, removeDerivedFiles, persistMutation: false);
            AddHashedFileInternal(fileCache, persistMutation: false);
            _mutationPersistenceService.AppendUpsert(fileCache);
            MarkMutationPersisted();
        }

        return contentChanged;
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
        _fileWriteSemaphore.Wait();
        try
        {
            var (csvContent, snapshotMutationVersion) = BuildCsvSnapshot();

            if (File.Exists(_csvPath))
            {
                File.Copy(_csvPath, CsvBakPath, overwrite: true);
            }

            try
            {
                File.WriteAllText(_csvPath, csvContent);
                File.Delete(CsvBakPath);
                TryFinalizeCheckpoint(snapshotMutationVersion);
            }
            catch
            {
                File.WriteAllText(CsvBakPath, csvContent);
            }
        }
        finally
        {
            _fileWriteSemaphore.Release();
        }
    }

    public async Task WriteOutFullCsvAsync(CancellationToken cancellationToken = default)
    {
        await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var (csvContent, snapshotMutationVersion) = BuildCsvSnapshot();

            if (File.Exists(_csvPath))
            {
                File.Copy(_csvPath, CsvBakPath, overwrite: true);
            }

            try
            {
                await File.WriteAllTextAsync(_csvPath, csvContent, cancellationToken).ConfigureAwait(false);

                File.Delete(CsvBakPath);
                TryFinalizeCheckpoint(snapshotMutationVersion);
            }
            catch
            {
                await File.WriteAllTextAsync(CsvBakPath, csvContent, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _fileWriteSemaphore.Release();
        }
    }

    private (string CsvContent, long MutationVersion) BuildCsvSnapshot()
    {
        lock (_mutationSync)
        {
            StringBuilder sb = new();
            sb.AppendLine(BuildVersionHeader());
            foreach (var entry in _fileCaches.Values
                         .SelectMany(k => k.Values)
                         .OrderBy(f => f.PrefixedFilePath, StringComparer.OrdinalIgnoreCase))
            {
                sb.AppendLine(entry.CsvEntry);
            }

            return (sb.ToString(), _mutationVersion);
        }
    }

    private void TryFinalizeCheckpoint(long snapshotMutationVersion)
    {
        lock (_mutationSync)
        {
            if (_mutationVersion != snapshotMutationVersion)
            {
                _checkpointDirty = true;
                return;
            }

            _mutationPersistenceService.Clear();
            Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
            _checkpointDirty = false;
            _lastCheckpointUtc = DateTime.UtcNow;
        }
    }

    public void RequestCsvCheckpoint()
    {
        _checkpointDirty = true;
    }

    public Task ForceCsvCheckpointAsync(CancellationToken cancellationToken = default)
        => TryCheckpointAsync(cancellationToken, force: true);

    private async Task TryCheckpointAsync(CancellationToken cancellationToken, bool force)
    {
        if (!force && !ShouldCheckpoint())
        {
            return;
        }

        var entered = await _checkpointSemaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false);
        if (!entered)
        {
            return;
        }

        try
        {
            if (!force && !ShouldCheckpoint())
            {
                return;
            }

            _lastCheckpointAttemptUtc = DateTime.UtcNow;
            await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to checkpoint file cache csv");
        }
        finally
        {
            _checkpointSemaphore.Release();
        }
    }

    private bool ShouldCheckpoint()
    {
        if (!_checkpointDirty)
        {
            return false;
        }

        var mutationCount = Interlocked.Read(ref _mutationCountSinceCheckpoint);
        if (mutationCount >= CheckpointMutationThreshold)
        {
            return DateTime.UtcNow - _lastCheckpointAttemptUtc >= CheckpointAttemptInterval;
        }

        return DateTime.UtcNow - _lastCheckpointUtc >= CheckpointStaleness;
    }

    public readonly record struct CacheRebuildResult(
        bool Success,
        string? Error,
        long OldFileSize,
        int OldEntryCount);

    public async Task<CacheRebuildResult> RebuildFromCacheFolderAsync(
        IProgress<(int current, int total, string? currentFile)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long oldFileSize = 0;
        int oldEntryCount = 0;

        try
        {
            await _fileWriteSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(_csvPath))
                {
                    try
                    {
                        var oldFileInfo = new FileInfo(_csvPath);
                        oldFileSize = oldFileInfo.Length;
                        var oldLines = await File.ReadAllLinesAsync(_csvPath, cancellationToken).ConfigureAwait(false);
                        oldEntryCount = oldLines.Count(line =>
                            !string.IsNullOrWhiteSpace(line) &&
                            !line.StartsWith(FileCacheVersionHeaderPrefix, StringComparison.OrdinalIgnoreCase));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to read old CSV stats before rebuild");
                    }

                    File.Delete(_csvPath);
                    if (File.Exists(CsvBakPath))
                        File.Delete(CsvBakPath);
                }

                _fileCaches.Clear();
                _fileCachesByPrefixedPath.Clear();
                _sizeCache.Clear();
                _mutationPersistenceService.Clear();
                Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
                _checkpointDirty = false;

                if (!string.IsNullOrWhiteSpace(CacheFolder) && Directory.Exists(CacheFolder))
                {
                    var compressedFiles = Directory.EnumerateFiles(CacheFolder, "*" + _compressedCacheExtension, SearchOption.TopDirectoryOnly)
                        .ToList();

                    var total = compressedFiles.Count;
                    var current = 0;

                    foreach (var filePath in compressedFiles)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        current++;
                        progress?.Report((current, total, Path.GetFileName(filePath)));

                        try
                        {
                            var fi = new FileInfo(filePath);
                            if (!fi.Exists)
                                continue;

                            if (!TryGetHashFromFileName(fi, out var hash))
                            {
                                _logger.LogWarning("Skipping file with invalid hash name: {file}", filePath);
                                continue;
                            }

                            var prefixedPath = CachePrefix + "\\" + fi.Name;
                            var entity = new FileCacheEntity(
                                hash,
                                prefixedPath,
                                fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                                size: null,
                                compressedSize: fi.Length,
                                contentHash: hash);

                            entity.SetResolvedFilePath(filePath);
                            AddHashedFileInternal(entity, persistMutation: false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to process cache file during rebuild: {file}", filePath);
                        }
                    }
                }
            }
            finally
            {
                _fileWriteSemaphore.Release();
            }

            await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Cache rebuild complete. Deleted old CSV: {oldSize} bytes/{oldCount} entries.",
                oldFileSize, oldEntryCount);

            return new CacheRebuildResult(
                Success: true,
                Error: null,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (OperationCanceledException)
        {
            return new CacheRebuildResult(
                Success: false,
                Error: "Operation was cancelled",
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to rebuild file cache from folder");
            return new CacheRebuildResult(
                Success: false,
                Error: ex.Message,
                OldFileSize: oldFileSize,
                OldEntryCount: oldEntryCount);
        }
    }

    public async Task<ClearLocalCacheResult> ClearLocalCacheStorageAsync(CancellationToken cancellationToken = default)
    {
        var removedEntries = 0;
        var deletedFiles = 0;
        var deletedDirectories = 0;
        var cacheFolder = CacheFolder;

        List<FileCacheEntity> cacheEntries;
        lock (_mutationSync)
        {
            cacheEntries = _fileCachesByPrefixedPath.Values
                .Where(static entry => entry.IsCacheEntry)
                .DistinctBy(static entry => entry.PrefixedFilePath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var entry in cacheEntries)
            {
                RemoveHashedFileInternal(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
                removedEntries++;
            }

            if (removedEntries > 0)
            {
                _sizeCache.Clear();
                Interlocked.Increment(ref _mutationVersion);
                Interlocked.Increment(ref _mutationCountSinceCheckpoint);
                _checkpointDirty = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(cacheFolder) && Directory.Exists(cacheFolder))
        {
            foreach (var file in Directory.GetFiles(cacheFolder))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CanMutateCacheFilePath(file))
                {
                    _logger.LogWarning("Refusing to delete file outside managed cache roots: {path}", file);
                    continue;
                }

                try
                {
                    File.Delete(file);
                    deletedFiles++;
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} because it is in use.", file);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete file {file} due to access restrictions.", file);
                }
            }

            foreach (var directory in Directory.GetDirectories(cacheFolder))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CanMutateCacheFilePath(directory))
                {
                    _logger.LogWarning("Refusing to delete directory outside managed cache roots: {path}", directory);
                    continue;
                }

                try
                {
                    Directory.Delete(directory, recursive: true);
                    deletedDirectories++;
                }
                catch (IOException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} because it is in use.", directory);
                }
                catch (UnauthorizedAccessException ex)
                {
                    _logger.LogWarning(ex, "Could not delete directory {directory} due to access restrictions.", directory);
                }
            }
        }

        await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);
        return new ClearLocalCacheResult(removedEntries, deletedFiles, deletedDirectories);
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
            if (!fileCache.IsCacheEntry || !CanMutateCacheFilePath(fileCache.ResolvedFilepath))
            {
                _logger.LogWarning("Skipping hash migration for unmanaged file path {path}", fileCache.ResolvedFilepath);
                return fileCache;
            }

            var extensionPath = fileCache.ResolvedFilepath.ToUpper(CultureInfo.InvariantCulture) + "." + ext;
            if (!CanMutateCacheFilePath(extensionPath))
            {
                _logger.LogWarning("Skipping hash migration for unmanaged destination path {path}", extensionPath);
                return fileCache;
            }

            lock (_mutationSync)
            {
                RemoveHashedFileInternal(fileCache.Hash, fileCache.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
                File.Move(fileCache.ResolvedFilepath, extensionPath, overwrite: true);
                var newHashedEntity = new FileCacheEntity(fileCache.Hash, fileCache.PrefixedFilePath + "." + ext, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture), contentHash: fileCache.ContentHash);
                newHashedEntity.SetResolvedFilePath(extensionPath);
                AddHashedFileInternal(newHashedEntity, persistMutation: true);
                return newHashedEntity;
            }
        }
        catch (Exception ex)
        {
            lock (_mutationSync)
            {
                AddHashedFileInternal(fileCache, persistMutation: false);
            }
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
        if (!CanMutateCacheFilePath(path))
        {
            _logger.LogWarning("Refusing to delete derived cache file outside managed cache roots: {path}", path);
            return;
        }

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

    public bool CanMutateCacheFilePath(string? path)
        => CachePathUtils.IsCacheMutationAllowed(
            path,
            _configService.Current.CacheFolder,
            _ipcManager.Penumbra.ModDirectory);

    public bool CanMutateManagedFilePath(string? path, bool allowPenumbraMutations = false)
    {
        if (CanMutateCacheFilePath(path))
        {
            return true;
        }

        if (!allowPenumbraMutations)
        {
            return false;
        }

        return CachePathUtils.TryResolveMutationPath(
            path,
            _ipcManager.Penumbra.ModDirectory,
            out _,
            out _);
    }

    private void AddHashedFileInternal(FileCacheEntity fileCache, bool persistMutation)
    {
        fileCache.Hash = NormalizeHash(fileCache.Hash);
        fileCache.ContentHash = string.IsNullOrWhiteSpace(fileCache.ContentHash)
            ? fileCache.Hash
            : NormalizeHash(fileCache.ContentHash);

        var normalizedPath = NormalizePrefixedPathKey(fileCache.PrefixedFilePath);
        var entries = _fileCaches.GetOrAdd(fileCache.Hash, _ => new ConcurrentDictionary<string, FileCacheEntity>(StringComparer.OrdinalIgnoreCase));

        entries[normalizedPath] = fileCache;
        _fileCachesByPrefixedPath[normalizedPath] = fileCache;

        if (persistMutation)
        {
            _mutationPersistenceService.AppendUpsert(fileCache);
            MarkMutationPersisted();
        }
    }

    private FileCacheEntity? CreateFileCacheEntity(FileInfo fileInfo, string prefixedPath, string? hash = null, string? contentHash = null)
    {
        hash = string.IsNullOrWhiteSpace(hash)
            ? Crypto.ComputeFileHash(fileInfo.FullName, Crypto.HashAlgo.Sha1)
            : NormalizeHash(hash);
        contentHash = string.IsNullOrWhiteSpace(contentHash) ? hash : NormalizeHash(contentHash);
        var entity = new FileCacheEntity(hash, prefixedPath, fileInfo.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), fileInfo.Length, contentHash: contentHash);
        entity = ReplacePathPrefixes(entity);
        lock (_mutationSync)
        {
            AddHashedFileInternal(entity, persistMutation: true);
        }
        
        var result = GetFileCacheByPath(fileInfo.FullName);
        
        return result;
    }

    private FileCacheEntity? GetValidatedFileCache(FileCacheEntity fileCache)
    {
        if (string.IsNullOrEmpty(fileCache.ResolvedFilepath))
            fileCache = ReplacePathPrefixes(fileCache);
        return Validate(fileCache);
    }

    private Task<FileCacheEntity?> GetValidatedFileCacheAsync(FileCacheEntity fileCache, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(fileCache.ResolvedFilepath))
            fileCache = ReplacePathPrefixes(fileCache);
        return Task.FromResult(Validate(fileCache));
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
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        if (!File.Exists(fileCache.ResolvedFilepath))
        {
            RemoveHashedFile(fileCache.Hash, fileCache.PrefixedFilePath);
            return null;
        }

        var lastWriteTicks = File.GetLastWriteTimeUtc(fileCache.ResolvedFilepath).Ticks.ToString(CultureInfo.InvariantCulture);
        if (!string.Equals(lastWriteTicks, fileCache.LastModifiedDateTicks, StringComparison.Ordinal))
        {
            var contentChanged = UpdateHashedFile(fileCache);
            if (contentChanged)
                return null;
        }

        return fileCache;
    }

    private FileCacheEntity? ValidateAsync_Sync(FileCacheEntity fileCache)
    {
        // Kept as a separate method for callers that still need async signature;
        // delegates to Validate directly to avoid Task.Run overhead.
        return Validate(fileCache);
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
                if (!CanMutateCacheFilePath(path))
                {
                    _logger.LogWarning("Refusing to delete orphan compressed cache file outside managed cache roots: {file}", path);
                    continue;
                }

                try { File.Delete(path); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed deleting orphan {file}", path); }
            }
        }
    }

    private int ReplayMutationLog()
    {
        List<FileCacheMutationOperation> operations;
        try
        {
            operations = _mutationPersistenceService.ReadAll();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read file cache mutation log");
            return 0;
        }

        if (operations.Count == 0)
        {
            return 0;
        }

        var applied = 0;
        foreach (var operation in operations)
        {
            switch (operation.Type)
            {
                case FileCacheMutationType.Upsert:
                {
                    var entity = operation.Entity;
                    if (entity is null)
                    {
                        continue;
                    }

                    var normalizedPath = NormalizePrefixedPathKey(entity.PrefixedFilePath);
                    if (_fileCachesByPrefixedPath.TryGetValue(normalizedPath, out var existingByPath))
                    {
                        RemoveHashedFileInternal(existingByPath.Hash, existingByPath.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
                    }

                    AddHashedFileInternal(ReplacePathPrefixes(entity), persistMutation: false);
                    applied++;
                    break;
                }
                case FileCacheMutationType.Delete:
                    RemoveHashedFileInternal(operation.Hash, operation.PrefixedFilePath, removeDerivedFiles: false, persistMutation: false);
                    applied++;
                    break;
            }
        }

        if (applied > 0)
        {
            _logger.LogInformation("Applied {Count} file cache mutation operations", applied);
        }

        return applied;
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

                        AddHashedFileInternal(parsedEntity, persistMutation: false);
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

        var replayedMutations = ReplayMutationLog();
        if (replayedMutations > 0)
        {
            await WriteOutFullCsvAsync(cancellationToken).ConfigureAwait(false);
        }

        _logger.LogInformation("Started FileCacheManager");
        
        _checkpointTimer.Change(CheckpointIntervalMs, CheckpointIntervalMs);
        
			_lightlessMediator.Publish(new FileCacheInitializedMessage());
			await Task.CompletedTask.ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _checkpointTimer.DisposeAsync().ConfigureAwait(false);
        
        await TryCheckpointAsync(cancellationToken, force: true).ConfigureAwait(false);
    }
}
