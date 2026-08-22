using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Utils;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;
using System.Collections.Concurrent;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairAssetResolutionStatus
{
    Pending,
    Resolved,
    Missing,
    Forbidden,
    Invalid,
}

internal sealed class PairAssetResolutionPassCache
{
    public ConcurrentDictionary<string, FileCacheEntity> PrimaryFileCacheByHash { get; } =
        new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, IReadOnlyList<FileCacheEntity>> AllFileCachesByHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, PairAssetHashResolutionState> HashResolutionStates { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, Lock> HashLocks { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Lock GetHashLock(string hash)
    {
        return HashLocks.GetOrAdd(hash, static _ => new Lock());
    }

    public PairAssetHashResolutionState GetHashResolutionState(string hash)
        => HashResolutionStates.GetOrAdd(hash, static _ => new PairAssetHashResolutionState());

    public void UpdatePrimaryFileCache(string hash, FileCacheEntity fileCache)
    {
        PrimaryFileCacheByHash[hash] = fileCache;
        AllFileCachesByHash.TryRemove(hash, out _);
    }

    public void InvalidateHash(string hash)
    {
        PrimaryFileCacheByHash.TryRemove(hash, out _);
        AllFileCachesByHash.TryRemove(hash, out _);
        HashResolutionStates.TryRemove(hash, out _);
    }
}

internal sealed class PairAssetResolutionGroupCounters
{
    public int MissingCount;
    public int ForbiddenCount;
}

internal sealed class PairAssetHashResolutionState
{
    private readonly Dictionary<string, string> _actualCachePathsByExtension = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _forcedOriginalPathsByGamePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _pathExistence = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _preferredResolvedPathsByKey = new(StringComparer.OrdinalIgnoreCase);

    public string SourcePath { get; private set; } = string.Empty;

    public void BeginResolutionPass()
    {
        _pathExistence.Clear();
        _preferredResolvedPathsByKey.Clear();
    }

    public bool PathExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (_pathExistence.TryGetValue(path, out var exists))
        {
            return exists;
        }

        exists = File.Exists(path);
        _pathExistence[path] = exists;
        return exists;
    }

    public bool TryGetLiveSourcePath(out string path)
    {
        if (PathExists(SourcePath))
        {
            path = SourcePath;
            return true;
        }

        SourcePath = string.Empty;
        path = string.Empty;
        return false;
    }

    public void UpdateSourcePath(string path)
    {
        SourcePath = path ?? string.Empty;
    }

    public string GetOrAddActualCachePath(string extension, Func<string> pathFactory)
    {
        if (_actualCachePathsByExtension.TryGetValue(extension, out var cached))
        {
            return cached;
        }

        var path = pathFactory();
        _actualCachePathsByExtension[extension] = path;
        return path;
    }

    public bool TryGetLivePreferredResolvedPath(string key, out string path)
    {
        if (_preferredResolvedPathsByKey.TryGetValue(key, out var cached) && PathExists(cached))
        {
            path = cached;
            return true;
        }

        _preferredResolvedPathsByKey.Remove(key);
        path = string.Empty;
        return false;
    }

    public void TrackPreferredResolvedPath(string key, string path)
    {
        if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(path))
        {
            _preferredResolvedPathsByKey[key] = path;
        }
    }

    public bool TryGetLiveForcedOriginalPath(string gamePath, out string path)
    {
        if (_forcedOriginalPathsByGamePath.TryGetValue(gamePath, out var cached) && PathExists(cached))
        {
            path = cached;
            return true;
        }

        _forcedOriginalPathsByGamePath.Remove(gamePath);
        path = string.Empty;
        return false;
    }

    public void TrackForcedOriginalPath(string gamePath, string path)
    {
        if (!string.IsNullOrWhiteSpace(gamePath) && !string.IsNullOrWhiteSpace(path))
        {
            _forcedOriginalPathsByGamePath[gamePath] = path;
        }
    }
}

internal sealed class PairAssetResolutionWorkItem
{
    public PairAssetResolutionWorkItem(
        int sequence,
        ObjectKind objectKind,
        string gamePath,
        string hash,
        string fileSwapPath,
        PairAssetResolutionStatus status)
    {
        Sequence = sequence;
        ObjectKind = objectKind;
        GamePath = gamePath;
        GamePathExtension = Path.GetExtension(gamePath);
        GamePathExtensionWithoutDot = GamePathExtension.TrimStart('.');
        IsTexturePath = AssetPathClassifier.IsTexturePath(gamePath);
        IsModelPath = AssetPathClassifier.IsModelPath(gamePath);
        Hash = hash;
        FileSwapPath = fileSwapPath;
        Status = status;
        ResolvedPath = status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(fileSwapPath)
            ? fileSwapPath
            : string.Empty;
    }

    public int Sequence { get; }
    public ObjectKind ObjectKind { get; }
    public string GamePath { get; }
    public string GamePathExtension { get; }
    public string GamePathExtensionWithoutDot { get; }
    public bool IsTexturePath { get; }
    public bool IsModelPath { get; }
    public string Hash { get; }
    public string FileSwapPath { get; }
    public PairAssetResolutionStatus Status { get; set; }
    public string ResolvedPath { get; set; }
    public bool IsFileSwap => !string.IsNullOrWhiteSpace(FileSwapPath);
    public bool NeedsResolution => !IsFileSwap && (Status == PairAssetResolutionStatus.Pending || Status == PairAssetResolutionStatus.Missing);
}

internal sealed class PairAssetResolutionSession
{
    private readonly Dictionary<string, PairAssetResolutionGroupCounters> _groupCounters =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string GamePath, string? Hash), string> _resolvedModdedPaths = new();
    private int _hashlessMissingOrInvalidCount;
    private int _hashlessForbiddenCount;

    public PairAssetResolutionSession(Guid applicationBase, List<PairAssetResolutionWorkItem> workItems,
        IReadOnlySet<string> originalTextureHashes, IReadOnlySet<string> originalModelHashes)
    {
        ApplicationBase = applicationBase;
        OriginalTextureHashes = originalTextureHashes;
        OriginalModelHashes = originalModelHashes;

        Dictionary<string, List<PairAssetResolutionWorkItem>> workItemsByHash = new(StringComparer.OrdinalIgnoreCase);
        List<PairAssetResolutionWorkItem> hashlessWorkItems = [];
        Dictionary<string, List<string>> downloadRepresentativePathsByHash = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, HashSet<string>> seenPathsByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var workItem in workItems)
        {
            if (workItem.IsFileSwap)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(workItem.Hash))
            {
                hashlessWorkItems.Add(workItem);
                continue;
            }

            if (!workItemsByHash.TryGetValue(workItem.Hash, out var groupedItems))
            {
                groupedItems = [];
                workItemsByHash[workItem.Hash] = groupedItems;
                _groupCounters[workItem.Hash] = new PairAssetResolutionGroupCounters();
                seenPathsByHash[workItem.Hash] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                downloadRepresentativePathsByHash[workItem.Hash] = [];
            }

            groupedItems.Add(workItem);

            var seenPaths = seenPathsByHash[workItem.Hash];
            if (seenPaths.Add(workItem.GamePath))
            {
                downloadRepresentativePathsByHash[workItem.Hash].Add(workItem.GamePath);
            }
        }

        WorkItemsByHash = workItemsByHash;
        HashlessWorkItems = hashlessWorkItems;
        Dictionary<string, FileReplacementData> downloadRepresentativesByHash = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (hash, gamePaths) in downloadRepresentativePathsByHash)
        {
            downloadRepresentativesByHash[hash] = new FileReplacementData
            {
                FileSwapPath = string.Empty,
                GamePaths = [.. gamePaths],
                Hash = hash,
            };
        }

        DownloadRepresentativesByHash = downloadRepresentativesByHash;

        foreach (var workItem in workItems)
        {
            ApplyStateDelta(workItem, workItem.Status, 1);
            if (workItem.Status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(workItem.ResolvedPath))
            {
                _resolvedModdedPaths[(workItem.GamePath, workItem.IsFileSwap ? null : workItem.Hash)] = workItem.ResolvedPath;
            }
        }
    }

    public Guid ApplicationBase { get; }
    public PairAssetResolutionPassCache PassCache { get; } = new();
    public Dictionary<string, FileReplacementData> DownloadRepresentativesByHash { get; }
    public Dictionary<string, List<PairAssetResolutionWorkItem>> WorkItemsByHash { get; }
    public List<PairAssetResolutionWorkItem> HashlessWorkItems { get; }
    public IReadOnlySet<string> OriginalTextureHashes { get; }
    public IReadOnlySet<string> OriginalModelHashes { get; }

    public bool ShouldUseOriginalAsset(PairAssetResolutionWorkItem workItem)
    {
        return workItem.IsTexturePath
            ? OriginalTextureHashes.Contains(workItem.Hash)
            : workItem.IsModelPath && OriginalModelHashes.Contains(workItem.Hash);
    }

    public void SetWorkItemState(PairAssetResolutionWorkItem workItem, PairAssetResolutionStatus status, string resolvedPath)
    {
        var previousStatus = workItem.Status;
        var previousResolvedPath = workItem.ResolvedPath;
        if (previousStatus == status && string.Equals(previousResolvedPath, resolvedPath, StringComparison.Ordinal))
        {
            return;
        }

        ApplyStateDelta(workItem, previousStatus, -1);
        ApplyStateDelta(workItem, status, 1);

        workItem.Status = status;
        workItem.ResolvedPath = resolvedPath;

        var key = (workItem.GamePath, workItem.IsFileSwap ? null : workItem.Hash);
        if (status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(resolvedPath))
        {
            _resolvedModdedPaths[key] = resolvedPath;
        }
        else
        {
            _resolvedModdedPaths.TryRemove(key, out _);
        }
    }

    public Dictionary<(string GamePath, string? Hash), string> CreateResolvedModdedPathSnapshot()
    {
        return new Dictionary<(string GamePath, string? Hash), string>(_resolvedModdedPaths);
    }

    public void RefreshHashes(IReadOnlyCollection<string> hashes)
    {
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash) || !WorkItemsByHash.TryGetValue(hash, out var workItems))
            {
                continue;
            }

            PassCache.InvalidateHash(hash);
            foreach (var workItem in workItems)
            {
                if (!workItem.IsFileSwap)
                {
                    SetWorkItemState(workItem, PairAssetResolutionStatus.Missing, string.Empty);
                }
            }
        }
    }

    public int GetMissingCriticalModCount()
    {
        var count = 0;
        foreach (var groupCounter in _groupCounters.Values)
        {
            if (groupCounter.MissingCount > 0)
            {
                count++;
            }
        }

        return count;
    }

    public int GetMissingForbiddenModCount()
    {
        var count = _hashlessForbiddenCount;
        foreach (var groupCounter in _groupCounters.Values)
        {
            if (groupCounter.MissingCount == 0 && groupCounter.ForbiddenCount > 0)
            {
                count++;
            }
        }

        return count;
    }

    public int GetMissingInvalidModCount()
        => _hashlessMissingOrInvalidCount;

    public List<FileReplacementData> CreateMissingCriticalReplacementSnapshot()
    {
        List<FileReplacementData> missingFiles = [];
        foreach (var (hash, counters) in _groupCounters)
        {
            if (counters.MissingCount > 0 && DownloadRepresentativesByHash.TryGetValue(hash, out var replacement))
            {
                missingFiles.Add(replacement);
            }
        }

        return missingFiles;
    }

    private void ApplyStateDelta(PairAssetResolutionWorkItem workItem, PairAssetResolutionStatus status, int delta)
    {
        if (workItem.IsFileSwap)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(workItem.Hash))
        {
            if (status is PairAssetResolutionStatus.Missing or PairAssetResolutionStatus.Invalid)
            {
                _hashlessMissingOrInvalidCount += delta;
            }
            else if (status == PairAssetResolutionStatus.Forbidden)
            {
                _hashlessForbiddenCount += delta;
            }

            return;
        }

        if (!_groupCounters.TryGetValue(workItem.Hash, out var counters))
        {
            return;
        }

        if (status == PairAssetResolutionStatus.Missing)
        {
            counters.MissingCount += delta;
        }
        else if (status == PairAssetResolutionStatus.Forbidden)
        {
            counters.ForbiddenCount += delta;
        }
    }
}
