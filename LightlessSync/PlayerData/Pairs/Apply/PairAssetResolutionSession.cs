using LightlessSync.API.Data;
using LightlessSync.FileCache;
using LightlessSync.Utils;
using System.Collections.Concurrent;
using ObjectKind = LightlessSync.API.Data.Enum.ObjectKind;

namespace LightlessSync.PlayerData.Pairs;

internal enum PairAssetResolutionStatus
{
    Pending,
    Resolved,
    Missing,
    Forbidden,
    Invalid,
}

internal sealed class PairAssetResolutionGroup(string hash)
{
    private PairAssetHashResolutionState? _state;
    private FileCacheEntity? _primaryFile;
    private IReadOnlyList<FileCacheEntity>? _allFiles;

    public List<PairAssetResolutionWorkItem> Items { get; } = [];
    public FileReplacementData Download { get; } = new() { Hash = hash };
    public PairAssetHashResolutionState State => _state ??= new();
    public int MissingCount;
    public int ForbiddenCount;

    public FileCacheEntity? GetPrimaryFile(FileCacheManager files)
    {
        if (_primaryFile is null || !State.PathExists(_primaryFile.ResolvedFilepath))
            UpdatePrimaryFile(files.GetFileCacheByHash(Download.Hash));
        return _primaryFile;
    }

    public IReadOnlyList<FileCacheEntity> GetAllFiles(FileCacheManager files)
        => _allFiles ??= files.GetAllFileCachesByHash(Download.Hash, validate: false);

    public void UpdatePrimaryFile(FileCacheEntity? file)
    {
        _primaryFile = file;
        _allFiles = null;
    }

    public void Invalidate()
    {
        UpdatePrimaryFile(null);
        _state = null;
    }
}

internal sealed class PairAssetHashResolutionState
{
    private readonly Dictionary<string, string?> _actualCachePathsByExtension = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _forcedOriginalPathsByGamePath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _pathExistence = new(CachePathUtils.LocalPathComparer);
    private readonly Dictionary<string, string> _preferredResolvedPathsByKey = new(StringComparer.OrdinalIgnoreCase);

    public string SourcePath { get; set; } = string.Empty;
    public string? PendingRecoveryPath { get; private set; }

    public void BeginResolutionPass()
    {
        PendingRecoveryPath = null;
        _actualCachePathsByExtension.Clear();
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

    public string? GetVerifiedCachePath(string extension, Func<string?> findCandidate)
    {
        if (_actualCachePathsByExtension.TryGetValue(extension, out var cached))
        {
            return cached;
        }

        PendingRecoveryPath ??= findCandidate();
        if (PendingRecoveryPath is null)
            _actualCachePathsByExtension[extension] = null;
        return null;
    }

    public void CompleteRecovery(string extension, FileGenerationSnapshot? verified)
    {
        var path = PendingRecoveryPath!;
        _actualCachePathsByExtension[extension] = verified?.IsCurrent(path) == true ? path : null;
        PendingRecoveryPath = null;
        _pathExistence.Clear();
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
    private readonly Dictionary<string, PairAssetResolutionGroup> _groups = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string GamePath, string? Hash), string> _resolvedModdedPaths = new();
    private int _hashlessMissingOrInvalidCount;
    private int _hashlessForbiddenCount;

    public PairAssetResolutionSession(Guid applicationBase, List<PairAssetResolutionWorkItem> workItems,
        IReadOnlySet<string> originalTextureHashes, IReadOnlySet<string> originalModelHashes)
    {
        ApplicationBase = applicationBase;
        OriginalTextureHashes = originalTextureHashes;
        OriginalModelHashes = originalModelHashes;

        foreach (var workItem in workItems)
        {
            if (!workItem.IsFileSwap)
            {
                if (string.IsNullOrWhiteSpace(workItem.Hash))
                    HashlessWorkItems.Add(workItem);
                else
                {
                    if (!_groups.TryGetValue(workItem.Hash, out var group))
                    {
                        group = new(workItem.Hash);
                        _groups.Add(workItem.Hash, group);
                    }
                    group.Items.Add(workItem);
                }
                ApplyStateDelta(workItem, workItem.Status, 1);
            }
            if (workItem.Status == PairAssetResolutionStatus.Resolved && !string.IsNullOrWhiteSpace(workItem.ResolvedPath))
            {
                _resolvedModdedPaths[(workItem.GamePath, workItem.IsFileSwap ? null : workItem.Hash)] = workItem.ResolvedPath;
            }
        }

        foreach (var group in _groups.Values)
            group.Download.GamePaths = group.Items.Select(static item => item.GamePath).ToArray();
    }

    public Guid ApplicationBase { get; }
    public IReadOnlyDictionary<string, PairAssetResolutionGroup> Groups => _groups;
    public List<PairAssetResolutionWorkItem> HashlessWorkItems { get; } = [];
    public IReadOnlySet<string> OriginalTextureHashes { get; }
    public IReadOnlySet<string> OriginalModelHashes { get; }
    public bool AllowTextureDownscale { get; init; } = true;
    public int ResolvedPathCount => _resolvedModdedPaths.Count;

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

    public PairAssetResolutionProgress CaptureProgress()
    {
        List<FileReplacementData> missing = [];
        int forbiddenCount = _hashlessForbiddenCount;
        foreach (var group in _groups.Values)
        {
            if (group.MissingCount > 0)
            {
                missing.Add(group.Download);
            }
            else if (group.ForbiddenCount > 0)
            {
                forbiddenCount++;
            }
        }

        return new PairAssetResolutionProgress(missing, missing.Count, 0, forbiddenCount, _hashlessMissingOrInvalidCount);
    }

    public void RefreshHashes(IReadOnlyCollection<string> hashes)
    {
        foreach (var hash in hashes)
        {
            if (string.IsNullOrWhiteSpace(hash) || !_groups.TryGetValue(hash, out var group))
            {
                continue;
            }

            group.Invalidate();
            foreach (var workItem in group.Items)
                SetWorkItemState(workItem, PairAssetResolutionStatus.Missing, string.Empty);
        }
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

        if (!_groups.TryGetValue(workItem.Hash, out var counters))
        {
            return;
        }

        if (status is PairAssetResolutionStatus.Pending or PairAssetResolutionStatus.Missing)
        {
            counters.MissingCount += delta;
        }
        else if (status == PairAssetResolutionStatus.Forbidden)
        {
            counters.ForbiddenCount += delta;
        }
    }
}
