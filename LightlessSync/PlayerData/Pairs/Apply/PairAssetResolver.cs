using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> default apply asset resolver for modded dictionary and forbidden hash decisions </summary>
internal sealed class PairAssetResolver : IPairAssetResolver
{
    private readonly ILogger _logger;
    private readonly FileCacheManager _fileDbManager;
    private readonly FileDownloadManager _downloadManager;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly LightlessConfigService _configService;
    private readonly Func<string, string, bool> _shouldUseOriginalAsset;

    public PairAssetResolver(
        ILogger logger,
        FileCacheManager fileDbManager,
        FileDownloadManager downloadManager,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        LightlessConfigService configService,
        Func<string, string, bool> shouldUseOriginalAsset)
    {
        _logger = logger;
        _fileDbManager = fileDbManager;
        _downloadManager = downloadManager;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _shouldUseOriginalAsset = shouldUseOriginalAsset;
        _configService = configService;
    }

    public PairAssetResolutionResult TryCalculateModdedDictionary(Guid applicationBase, CharacterData charaData, CancellationToken token)
    {
        Stopwatch st = Stopwatch.StartNew();
        ConcurrentBag<FileReplacementData> missingFiles = [];
        Dictionary<(string GamePath, string? Hash), string> moddedDictionary = [];
        ConcurrentDictionary<(string GamePath, string? Hash), string> outputDict = new();
        ConcurrentDictionary<string, byte> invalidatedHashes = new(StringComparer.OrdinalIgnoreCase);
        var hasMigrationChanges = 0;
        var hasInvalidatedHashChanges = 0;

        try
        {
            var replacementList = charaData.FileReplacements.SelectMany(k => k.Value.Where(v => string.IsNullOrEmpty(v.FileSwapPath))).ToList();

            if (_configService.Current.BlockCharacterLegacyShpk)
            {
                foreach (var item in replacementList)
                {
                    item.GamePaths = item.GamePaths
                        .Where(p => !Path.GetFileName(p).Equals("characterlegacy.shpk", StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                }
                replacementList.RemoveAll(r => r.GamePaths.Length == 0);
            }

            Parallel.ForEach(replacementList, new ParallelOptions()
            {
                CancellationToken = token,
                MaxDegreeOfParallelism = 4
            },
            (item) =>
            {
                token.ThrowIfCancellationRequested();
                var fileCache = _fileDbManager.GetFileCacheByHash(item.Hash);
                var originalPath = fileCache?.ResolvedFilepath ?? string.Empty;

                if (fileCache != null
                    && fileCache.IsCacheEntry
                    && !string.IsNullOrWhiteSpace(fileCache.ResolvedFilepath)
                    && string.IsNullOrEmpty(new FileInfo(fileCache.ResolvedFilepath).Extension))
                {
                    Interlocked.Exchange(ref hasMigrationChanges, 1);
                    fileCache = _fileDbManager.MigrateFileHashToExtension(fileCache, item.GamePaths[0].Split(".")[^1]);
                    originalPath = fileCache.ResolvedFilepath;
                }

                foreach (var gamePath in item.GamePaths)
                {
                    var sourcePath = originalPath;
                    if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                    {
                        if (!TryResolveActualCachePath(item.Hash, gamePath, out sourcePath))
                        {
                            EnsureHashCanBeRedownloaded(item.Hash, invalidatedHashes, ref hasInvalidatedHashChanges);
                            _logger.LogTrace("Missing file: {hash}", item.Hash);
                            missingFiles.Add(item);
                            return;
                        }
                    }

                    var resolvedPath = ResolvePreferredPath(item.Hash, sourcePath, gamePath, out var isMissing);
                    if (isMissing && TryResolveActualCachePath(item.Hash, gamePath, out var fallbackPath))
                    {
                        resolvedPath = ResolvePreferredPath(item.Hash, fallbackPath, gamePath, out isMissing);
                    }

                    if (isMissing)
                    {
                        EnsureHashCanBeRedownloaded(item.Hash, invalidatedHashes, ref hasInvalidatedHashChanges);
                        _logger.LogTrace("Missing file: {hash}", item.Hash);
                        missingFiles.Add(item);
                        return;
                    }

                    outputDict[(gamePath, item.Hash)] = resolvedPath;
                }
            });

            moddedDictionary = outputDict.ToDictionary(k => k.Key, k => k.Value);

            foreach (var item in charaData.FileReplacements.SelectMany(k => k.Value.Where(v => !string.IsNullOrEmpty(v.FileSwapPath))).ToList())
            {
                foreach (var gamePath in item.GamePaths)
                {
                    _logger.LogTrace("[BASE-{appBase}] Adding file swap for {path}: {fileSwap}", applicationBase, gamePath, item.FileSwapPath);
                    moddedDictionary[(gamePath, null)] = item.FileSwapPath;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger.LogDebug("[BASE-{appBase}] Replacement calculation canceled", applicationBase);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[BASE-{appBase}] Something went wrong during calculation replacements", applicationBase);
        }

        if (hasMigrationChanges != 0 || hasInvalidatedHashChanges != 0)
        {
            _fileDbManager.RequestCsvCheckpoint();
        }

        var missingEntries = missingFiles.ToList();
        var missingForbiddenMods = 0;
        var missingCriticalMods = 0;
        const int missingNonCriticalMods = 0;

        if (missingEntries.Count > 0)
        {
            foreach (var entry in missingEntries)
            {
                if (!string.IsNullOrWhiteSpace(entry.Hash) && IsForbiddenHash(entry.Hash))
                {
                    missingForbiddenMods++;
                }
            }

            missingCriticalMods = missingEntries.Count - missingForbiddenMods;
        }

        st.Stop();
        _logger.LogDebug("[BASE-{appBase}] ModdedPaths calculated in {time}ms, missing files: {count}, total files: {total}",
            applicationBase,
            st.ElapsedMilliseconds,
            missingEntries.Count,
            moddedDictionary.Keys.Count);

        return new PairAssetResolutionResult(
            missingEntries,
            moddedDictionary,
            missingCriticalMods,
            missingNonCriticalMods,
            missingForbiddenMods);
    }

    private string ResolvePreferredPath(string hash, string originalPath, string gamePath, out bool isMissing)
    {
        isMissing = false;

        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(originalPath))
        {
            return originalPath;
        }

        if (_shouldUseOriginalAsset(hash, gamePath))
        {
            if (TryResolveForcedOriginalPath(hash, originalPath, gamePath, out var forcedOriginalPath))
            {
                return forcedOriginalPath;
            }

            isMissing = true;
            return string.Empty;
        }

        if (AssetPathClassifier.IsTexturePath(gamePath))
        {
            var preferredPath = _textureDownscaleService.GetPreferredPath(hash, originalPath);
            if (!File.Exists(preferredPath))
            {
                isMissing = true;
                return string.Empty;
            }

            return preferredPath;
        }

        if (AssetPathClassifier.IsModelPath(gamePath))
        {
            var preferredPath = _modelDecimationService.GetPreferredPath(hash, originalPath, gamePath);
            if (!File.Exists(preferredPath))
            {
                isMissing = true;
                return string.Empty;
            }

            return preferredPath;
        }

        if (!File.Exists(originalPath))
        {
            isMissing = true;
            return string.Empty;
        }

        return originalPath;
    }

    private void EnsureHashCanBeRedownloaded(string hash, ConcurrentDictionary<string, byte> invalidatedHashes, ref int hasInvalidatedHashChanges)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        if (!invalidatedHashes.TryAdd(hash, 1))
        {
            return;
        }

        try
        {
            var cacheEntries = _fileDbManager.GetAllFileCachesByHash(hash, validate: false);
            foreach (var entry in cacheEntries)
            {
                if (entry is null)
                {
                    continue;
                }

                _fileDbManager.RemoveHashedFile(entry.Hash, entry.PrefixedFilePath, removeDerivedFiles: false);
                Interlocked.Exchange(ref hasInvalidatedHashChanges, 1);
            }
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to invalidate cache entries for hash {Hash}", hash);
        }
    }

    private bool TryResolveForcedOriginalPath(string hash, string originalPath, string gamePath, out string resolvedPath)
    {
        resolvedPath = string.Empty;

        if (TryUseOriginalCandidatePath(originalPath, gamePath))
        {
            resolvedPath = originalPath;
            return true;
        }

        var cachedEntries = _fileDbManager.GetAllFileCachesByHash(hash);
        foreach (var cacheEntry in cachedEntries)
        {
            var candidatePath = cacheEntry.ResolvedFilepath;
            if (!TryUseOriginalCandidatePath(candidatePath, gamePath))
            {
                continue;
            }

            resolvedPath = candidatePath;
            return true;
        }

        if (!TryResolveActualCachePath(hash, gamePath, out var fallbackPath))
        {
            return false;
        }

        if (!TryUseOriginalCandidatePath(fallbackPath, gamePath))
        {
            return false;
        }

        resolvedPath = fallbackPath;
        return true;
    }

    private bool TryResolveActualCachePath(string hash, string gamePath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrWhiteSpace(gamePath))
        {
            return false;
        }

        var extension = Path.GetExtension(gamePath).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var candidatePath = _fileDbManager.GetCacheFilePath(hash, extension);
        if (!File.Exists(candidatePath))
        {
            return false;
        }

        resolvedPath = candidatePath;

        try
        {
            _fileDbManager.CreateCacheEntryWithKnownHash(candidatePath, hash);
        }
        catch (Exception ex)
        {
            _logger.LogTrace(ex, "Failed to recreate cache entry for hash {Hash} at {Path}", hash, candidatePath);
        }

        return true;
    }

    private static bool TryUseOriginalCandidatePath(string? candidatePath, string gamePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !File.Exists(candidatePath))
        {
            return false;
        }

        if (candidatePath.EndsWith(".llz4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (candidatePath.Contains($"{Path.DirectorySeparatorChar}downscaled{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.DirectorySeparatorChar}decimated{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}downscaled{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            || candidatePath.Contains($"{Path.AltDirectorySeparatorChar}decimated{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var expectedExtension = Path.GetExtension(gamePath);
        if (!string.IsNullOrWhiteSpace(expectedExtension)
            && !candidatePath.EndsWith(expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public HashSet<string> SnapshotForbiddenHashes()
    {
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transfer in _downloadManager.ForbiddenTransfers)
        {
            if (!string.IsNullOrWhiteSpace(transfer.Hash))
            {
                hashes.Add(transfer.Hash);
            }
        }

        return hashes;
    }

    public bool IsForbiddenHash(string hash, HashSet<string>? forbiddenHashes = null)
    {
        if (forbiddenHashes is not null)
        {
            return forbiddenHashes.Contains(hash);
        }

        return _downloadManager.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, hash, StringComparison.Ordinal));
    }
}

/// <summary> immutable result for one modded dictionary resolution pass </summary>
internal readonly record struct PairAssetResolutionResult(
    List<FileReplacementData> MissingFiles,
    Dictionary<(string GamePath, string? Hash), string> ModdedDictionary,
    int MissingCriticalMods,
    int MissingNonCriticalMods,
    int MissingForbiddenMods);
