using System.Collections.Concurrent;
using System.Text.Json;
using LightlessSync.LightlessConfiguration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ClientFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using Task = System.Threading.Tasks.Task;

namespace LightlessSync.Services.Animation;

internal sealed class AnimationRuntimeCacheManager : IHostedService, IDisposable
{
    private const int SnapshotVersion = 1;
    private const int CheckpointIntervalMs = 5000;
    private const int CheckpointMutationThreshold = 64;
    private static readonly TimeSpan CheckpointAttemptInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CheckpointStaleness = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PapEntryMaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan SkeletonEntryMaxAge = TimeSpan.FromDays(7);
    private static readonly TimeSpan PapValidationEntryMaxAge = TimeSpan.FromMinutes(60);
    private const int MaxPapEntries = 2000;
    private const int MaxSkeletonEntries = 500;
    private const int MaxPapValidationEntries = 1337;

    private readonly ILogger<AnimationRuntimeCacheManager> _logger;
    private readonly AnimationCacheMutationService _mutationService;
    private readonly string _snapshotPath;
    private readonly string _snapshotBakPath;
    private readonly string _currentGameDataVersion;
    private readonly Lock _mutationLock = new();
    private readonly Lock _snapshotLock = new();
    private readonly SemaphoreSlim _checkpointSemaphore = new(1, 1);
    private readonly Timer _checkpointTimer;
    private readonly ConcurrentDictionary<string, CachedPapMetadataCacheEntry> _papMetadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedSkeletonCapabilityCacheEntry> _skeletonCapabilities = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PapValidationRuntimeCacheEntry> _papValidationResults = new(StringComparer.Ordinal);
    private long _mutationCountSinceCheckpoint;
    private long _mutationVersion;
    private DateTime _lastCheckpointUtc = DateTime.UtcNow;
    private DateTime _lastCheckpointAttemptUtc = DateTime.MinValue;
    private volatile bool _checkpointDirty;
    private bool _disposed;

    private readonly record struct PapValidationRuntimeCacheEntry(bool IsCompatible, string Reason, DateTime CreatedUtc);

    public AnimationRuntimeCacheManager(
        ILogger<AnimationRuntimeCacheManager> logger,
        LightlessConfigService configService,
        AnimationCacheMutationService mutationService)
        : this(logger, configService.ConfigurationDirectory, mutationService, ResolveGameDataVersion())
    {
    }

    internal AnimationRuntimeCacheManager(
        ILogger<AnimationRuntimeCacheManager> logger,
        string configurationDirectory,
        AnimationCacheMutationService mutationService,
        string currentGameDataVersion)
    {
        _logger = logger;
        _mutationService = mutationService;
        _currentGameDataVersion = AnimationCacheUtility.NormalizeGameDataVersion(currentGameDataVersion);
        _snapshotPath = Path.Combine(configurationDirectory, "AnimationRuntimeCache.json");
        _snapshotBakPath = _snapshotPath + ".bak";
        _checkpointTimer = new Timer(CheckpointTimerCallback, null, Timeout.Infinite, Timeout.Infinite);
    }

    public bool TryGetPapMetadata(string hash, out PapMetadata metadata)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (_papMetadata.TryGetValue(normalizedHash, out var cachedEntry))
        {
            TouchPapMetadataOnRead(normalizedHash, cachedEntry);
            metadata = ToPapMetadata(cachedEntry);
            return true;
        }

        metadata = null!;
        return false;
    }

    public void UpsertPapMetadata(string hash, CachedPapMetadataCacheEntry entry, bool persistMutation = true)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return;

        var clonedEntry = ClonePapMetadataEntry(entry);
        clonedEntry.LastSeenUtc = DateTime.UtcNow;
        lock (_mutationLock)
        {
            _papMetadata[normalizedHash] = clonedEntry;
            if (persistMutation)
                _mutationService.AppendUpsertPapMetadata(normalizedHash, ClonePapMetadataEntry(clonedEntry));

            MarkMutationPersisted();
        }
    }

    public void DeletePapMetadata(string hash, bool persistMutation = true)
    {
        var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
        if (string.IsNullOrWhiteSpace(normalizedHash))
            return;

        lock (_mutationLock)
        {
            _papMetadata.TryRemove(normalizedHash, out _);
            if (persistMutation)
                _mutationService.AppendDeletePapMetadata(normalizedHash);

            MarkMutationPersisted();
        }
    }

    public bool TryGetSkeletonCapability(string identity, out SkeletonDefinition definition)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
        if (_skeletonCapabilities.TryGetValue(normalizedIdentity, out var cachedEntry))
        {
            TouchSkeletonCapabilityOnRead(normalizedIdentity, cachedEntry);
            definition = ToSkeletonDefinition(cachedEntry);
            return true;
        }

        definition = null!;
        return false;
    }

    public bool TryGetPapValidationResult(string cacheKey, out bool isCompatible, out string reason)
    {
        isCompatible = default;
        reason = string.Empty;

        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(cacheKey);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return false;

        if (!_papValidationResults.TryGetValue(normalizedKey, out var entry))
            return false;

        if ((DateTime.UtcNow - entry.CreatedUtc) > PapValidationEntryMaxAge)
        {
            _papValidationResults.TryRemove(new KeyValuePair<string, PapValidationRuntimeCacheEntry>(normalizedKey, entry));
            return false;
        }

        isCompatible = entry.IsCompatible;
        reason = entry.Reason;
        return true;
    }

    public void UpsertPapValidationResult(string cacheKey, bool isCompatible, string reason)
    {
        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(cacheKey);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return;

        _papValidationResults[normalizedKey] = new PapValidationRuntimeCacheEntry(isCompatible, reason, DateTime.UtcNow);
        PruneValidationResults();
    }

    public void UpsertSkeletonCapability(string identity, CachedSkeletonCapabilityCacheEntry entry, bool persistMutation = true)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
        if (string.IsNullOrWhiteSpace(normalizedIdentity))
            return;

        var clonedEntry = CloneSkeletonCapabilityEntry(entry);
        clonedEntry.LastSeenUtc = DateTime.UtcNow;
        lock (_mutationLock)
        {
            _skeletonCapabilities[normalizedIdentity] = clonedEntry;
            if (persistMutation)
                _mutationService.AppendUpsertSkeletonCapability(normalizedIdentity, CloneSkeletonCapabilityEntry(clonedEntry), _currentGameDataVersion);

            MarkMutationPersisted();
        }
    }

    public void DeleteSkeletonCapability(string identity, bool persistMutation = true)
    {
        var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
        if (string.IsNullOrWhiteSpace(normalizedIdentity))
            return;

        lock (_mutationLock)
        {
            _skeletonCapabilities.TryRemove(normalizedIdentity, out _);
            if (persistMutation)
                _mutationService.AppendDeleteSkeletonCapability(normalizedIdentity, _currentGameDataVersion);

            MarkMutationPersisted();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        LoadSnapshotAndReplayMutations();
        _checkpointTimer.Change(CheckpointIntervalMs, CheckpointIntervalMs);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _checkpointTimer.Change(Timeout.Infinite, Timeout.Infinite);
        await TryCheckpointAsync(cancellationToken, force: true).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _checkpointTimer.Dispose();
        _checkpointSemaphore.Dispose();
    }

    private void LoadSnapshotAndReplayMutations()
    {
        var staleVanillaSkeletonsSkipped = false;
        var loadedSnapshot = TryLoadSnapshot();
        var ignorePersistedVanillaSkeletons = loadedSnapshot != null
            && ShouldIgnorePersistedVanillaSkeletons(loadedSnapshot.GameDataVersion);
        if (loadedSnapshot != null)
        {
            foreach (var (hash, entry) in loadedSnapshot.PapMetadata)
            {
                var normalizedHash = AnimationCacheUtility.NormalizeCacheKey(hash);
                if (string.IsNullOrWhiteSpace(normalizedHash))
                    continue;

                _papMetadata[normalizedHash] = NormalizePapMetadataEntry(entry);
            }

            foreach (var (identity, entry) in loadedSnapshot.SkeletonCapabilities)
            {
                var normalizedIdentity = AnimationCacheUtility.NormalizeCacheKey(identity);
                if (string.IsNullOrWhiteSpace(normalizedIdentity))
                    continue;

                if (ignorePersistedVanillaSkeletons && AnimationSkeletonUtility.IsVanillaSkeletonIdentity(normalizedIdentity))
                {
                    staleVanillaSkeletonsSkipped = true;
                    continue;
                }

                _skeletonCapabilities[normalizedIdentity] = NormalizeSkeletonCapabilityEntry(entry);
            }
        }

        foreach (var mutation in _mutationService.ReadAll())
        {
            if (ShouldSkipMutationForCurrentGameDataVersion(mutation))
            {
                staleVanillaSkeletonsSkipped = true;
                continue;
            }

            ApplyMutation(mutation);
        }

        var prunedPersistedEntries = PruneCaches();
        if (staleVanillaSkeletonsSkipped)
        {
            _logger.LogInformation(
                "Ignored stale vanilla skeleton animation cache entries for game data version '{GameDataVersion}'",
                string.IsNullOrWhiteSpace(_currentGameDataVersion) ? "<unknown>" : _currentGameDataVersion);
        }

        var checkpointRequired = staleVanillaSkeletonsSkipped || prunedPersistedEntries;
        _lastCheckpointUtc = checkpointRequired ? DateTime.MinValue : DateTime.UtcNow;
        _checkpointDirty = checkpointRequired;
        Interlocked.Exchange(ref _mutationCountSinceCheckpoint, checkpointRequired ? CheckpointMutationThreshold : 0);
    }

    private AnimationRuntimeCacheSnapshot? TryLoadSnapshot()
    {
        lock (_snapshotLock)
        {
            if (!File.Exists(_snapshotPath))
                return null;

            try
            {
                using var stream = OpenSnapshotReadStream(_snapshotPath);
                var snapshot = JsonSerializer.Deserialize<AnimationRuntimeCacheSnapshot>(
                    stream,
                    AnimationCacheUtility.ReadJsonSerializerOptions);
                if (snapshot != null && snapshot.Version == SnapshotVersion)
                    return AnimationCacheUtility.NormalizeSnapshot(snapshot);

                _logger.LogWarning("Unsupported animation runtime cache snapshot version in {Path}", _snapshotPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read animation runtime cache snapshot {Path}", _snapshotPath);
            }

            if (!File.Exists(_snapshotBakPath))
                return null;

            try
            {
                using var stream = OpenSnapshotReadStream(_snapshotBakPath);
                var backupSnapshot = JsonSerializer.Deserialize<AnimationRuntimeCacheSnapshot>(
                    stream,
                    AnimationCacheUtility.ReadJsonSerializerOptions);
                if (backupSnapshot != null && backupSnapshot.Version == SnapshotVersion)
                    return AnimationCacheUtility.NormalizeSnapshot(backupSnapshot);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read animation runtime cache snapshot backup {Path}", _snapshotBakPath);
            }

            return null;
        }
    }

    private void ApplyMutation(AnimationCacheMutationRecord mutation)
    {
        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(mutation.Key);
        if (string.IsNullOrWhiteSpace(normalizedKey))
            return;

        switch (mutation.Type)
        {
            case AnimationCacheMutationType.UpsertPapMetadata when mutation.PapMetadata != null:
                _papMetadata[normalizedKey] = NormalizePapMetadataEntry(mutation.PapMetadata);
                break;
            case AnimationCacheMutationType.DeletePapMetadata:
                _papMetadata.TryRemove(normalizedKey, out _);
                break;
            case AnimationCacheMutationType.UpsertSkeletonCapability when mutation.SkeletonCapability != null:
                _skeletonCapabilities[normalizedKey] = NormalizeSkeletonCapabilityEntry(mutation.SkeletonCapability);
                break;
            case AnimationCacheMutationType.DeleteSkeletonCapability:
                _skeletonCapabilities.TryRemove(normalizedKey, out _);
                break;
        }
    }

    private void CheckpointTimerCallback(object? state)
    {
        _ = TryCheckpointAsync(CancellationToken.None, force: false);
    }

    private void MarkMutationPersisted()
    {
        _mutationVersion++;
        Interlocked.Increment(ref _mutationCountSinceCheckpoint);
        _checkpointDirty = true;
    }

    private void TouchPapMetadataOnRead(string normalizedHash, CachedPapMetadataCacheEntry entry)
    {
        lock (_mutationLock)
        {
            if (_papMetadata.TryGetValue(normalizedHash, out var current) && ReferenceEquals(current, entry))
                current.LastSeenUtc = DateTime.UtcNow;
        }
    }

    private void TouchSkeletonCapabilityOnRead(string normalizedIdentity, CachedSkeletonCapabilityCacheEntry entry)
    {
        lock (_mutationLock)
        {
            if (_skeletonCapabilities.TryGetValue(normalizedIdentity, out var current) && ReferenceEquals(current, entry))
                current.LastSeenUtc = DateTime.UtcNow;
        }
    }

    private async Task TryCheckpointAsync(CancellationToken cancellationToken, bool force)
    {
        if (!_checkpointDirty && !force)
            return;

        if (!force)
        {
            var now = DateTime.UtcNow;
            var mutationCount = Interlocked.Read(ref _mutationCountSinceCheckpoint);
            var enoughMutations = mutationCount >= CheckpointMutationThreshold;
            var staleCheckpoint = (now - _lastCheckpointUtc) >= CheckpointStaleness;
            var canAttempt = (now - _lastCheckpointAttemptUtc) >= CheckpointAttemptInterval;
            if (!canAttempt || (!enoughMutations && !staleCheckpoint))
                return;
        }

        _lastCheckpointAttemptUtc = DateTime.UtcNow;
        await _checkpointSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_checkpointDirty && !force)
                return;

            var (snapshot, snapshotMutationVersion) = CaptureCheckpoint();

            lock (_snapshotLock)
            {
                var directory = Path.GetDirectoryName(_snapshotPath);
                if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
                    Directory.CreateDirectory(directory);

                var tempPath = _snapshotPath + ".tmp";
                using (var stream = new FileStream(
                           tempPath,
                           FileMode.Create,
                           FileAccess.Write,
                           FileShare.None,
                           64 * 1024,
                           FileOptions.SequentialScan))
                {
                    JsonSerializer.Serialize(
                        stream,
                        snapshot,
                        AnimationCacheUtility.SnapshotWriteJsonSerializerOptions);
                }

                if (File.Exists(_snapshotPath))
                    File.Copy(_snapshotPath, _snapshotBakPath, overwrite: true);

                File.Move(tempPath, _snapshotPath, overwrite: true);
            }

            TryFinalizeCheckpoint(snapshotMutationVersion);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to checkpoint animation runtime cache");
        }
        finally
        {
            _checkpointSemaphore.Release();
        }
    }

    private (AnimationRuntimeCacheSnapshot Snapshot, long MutationVersion) CaptureCheckpoint()
    {
        lock (_mutationLock)
        {
            PruneCaches();
            return (new AnimationRuntimeCacheSnapshot
            {
                Version = SnapshotVersion,
                GameDataVersion = _currentGameDataVersion,
                PapMetadata = _papMetadata.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => ClonePapMetadataEntry(kvp.Value),
                    StringComparer.OrdinalIgnoreCase),
                SkeletonCapabilities = _skeletonCapabilities.ToDictionary(
                    static kvp => kvp.Key,
                    static kvp => CloneSkeletonCapabilityEntry(kvp.Value),
                    StringComparer.OrdinalIgnoreCase),
            }, _mutationVersion);
        }
    }

    private void TryFinalizeCheckpoint(long snapshotMutationVersion)
    {
        lock (_mutationLock)
        {
            if (_mutationVersion != snapshotMutationVersion)
            {
                _checkpointDirty = true;
                return;
            }

            if (!_mutationService.Clear())
            {
                _checkpointDirty = true;
                return;
            }

            Interlocked.Exchange(ref _mutationCountSinceCheckpoint, 0);
            _checkpointDirty = false;
            _lastCheckpointUtc = DateTime.UtcNow;
        }
    }

    private bool PruneCaches()
    {
        var now = DateTime.UtcNow;
        var prunedPapMetadata = PruneDictionary(
            _papMetadata,
            now - PapEntryMaxAge,
            MaxPapEntries,
            static entry => entry.LastSeenUtc,
            _mutationService.AppendDeletePapMetadata);
        var prunedSkeletonCapabilities = PruneDictionary(
            _skeletonCapabilities,
            now - SkeletonEntryMaxAge,
            MaxSkeletonEntries,
            static entry => entry.LastSeenUtc,
            key => _mutationService.AppendDeleteSkeletonCapability(key, _currentGameDataVersion));

        PruneValidationResults();
        return prunedPapMetadata || prunedSkeletonCapabilities;
    }

    private void PruneValidationResults()
    {
        var cutoffUtc = DateTime.UtcNow - PapValidationEntryMaxAge;

        foreach (var (key, entry) in _papValidationResults)
        {
            if (entry.CreatedUtc < cutoffUtc)
                _papValidationResults.TryRemove(new KeyValuePair<string, PapValidationRuntimeCacheEntry>(key, entry));
        }

        if (_papValidationResults.Count <= MaxPapValidationEntries)
            return;

        var entriesToRemove = _papValidationResults
            .OrderBy(static pair => pair.Value.CreatedUtc)
            .Take(Math.Max(0, _papValidationResults.Count - MaxPapValidationEntries))
            .ToList();

        foreach (var entry in entriesToRemove)
            _papValidationResults.TryRemove(entry);
    }

    private static bool PruneDictionary<TEntry>(
        ConcurrentDictionary<string, TEntry> dictionary,
        DateTime cutoffUtc,
        int maxEntries,
        Func<TEntry, DateTime> getLastSeenUtc,
        Action<string> onRemoved)
        where TEntry : class
    {
        var removed = false;
        foreach (var (key, entry) in dictionary)
        {
            if (getLastSeenUtc(entry) < cutoffUtc
                && dictionary.TryRemove(new KeyValuePair<string, TEntry>(key, entry)))
            {
                onRemoved(key);
                removed = true;
            }
        }

        if (dictionary.Count <= maxEntries)
            return removed;

        var entriesToRemove = dictionary
            .OrderBy(kvp => getLastSeenUtc(kvp.Value))
            .Take(Math.Max(0, dictionary.Count - maxEntries))
            .ToList();

        foreach (var entry in entriesToRemove)
        {
            if (dictionary.TryRemove(entry))
            {
                onRemoved(entry.Key);
                removed = true;
            }
        }

        return removed;
    }

    private static CachedPapMetadataCacheEntry NormalizePapMetadataEntry(CachedPapMetadataCacheEntry entry)
    {
        if (entry.LastSeenUtc == default)
            entry.LastSeenUtc = DateTime.UtcNow;

        return entry;
    }

    private static CachedSkeletonCapabilityCacheEntry NormalizeSkeletonCapabilityEntry(CachedSkeletonCapabilityCacheEntry entry)
    {
        if (entry.LastSeenUtc == default)
            entry.LastSeenUtc = DateTime.UtcNow;

        return entry;
    }

    private static FileStream OpenSnapshotReadStream(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);

    private static CachedPapMetadataCacheEntry ClonePapMetadataEntry(CachedPapMetadataCacheEntry entry)
        => new()
        {
            Bindings =
            [
                .. entry.Bindings.Select(static binding => new CachedPapBindingMetadataCacheEntry
                {
                    RawSkeletonName = binding.RawSkeletonName,
                    NormalizedSkeletonName = binding.NormalizedSkeletonName,
                    TransformTrackCount = binding.TransformTrackCount,
                    MaxTransformBoneIndex = binding.MaxTransformBoneIndex,
                    TransformBoneIndices = [.. binding.TransformBoneIndices],
                    HasNegativeTransformBoneIndices = binding.HasNegativeTransformBoneIndices,
                    HasPartitionIndices = binding.HasPartitionIndices,
                    HasAnnotationTracks = binding.HasAnnotationTracks,
                    AnimationType = binding.AnimationType,
                    IsCompressed = binding.IsCompressed,
                })
            ],
            MaxTransformBoneIndex = entry.MaxTransformBoneIndex,
            HasCompressedBindings = entry.HasCompressedBindings,
            HasAnnotationTracks = entry.HasAnnotationTracks,
            HasPartitionIndices = entry.HasPartitionIndices,
            LastSeenUtc = entry.LastSeenUtc,
        };

    private static PapMetadata ToPapMetadata(CachedPapMetadataCacheEntry entry)
    {
        var bindings = new PapBindingMetadata[entry.Bindings.Count];
        for (var i = 0; i < entry.Bindings.Count; i++)
        {
            var binding = entry.Bindings[i];
            bindings[i] = new PapBindingMetadata(
                binding.RawSkeletonName,
                binding.NormalizedSkeletonName,
                binding.TransformTrackCount,
                binding.MaxTransformBoneIndex,
                [.. binding.TransformBoneIndices],
                binding.HasNegativeTransformBoneIndices,
                binding.HasPartitionIndices,
                binding.HasAnnotationTracks,
                binding.AnimationType,
                binding.IsCompressed);
        }

        return new PapMetadata(
            bindings,
            entry.MaxTransformBoneIndex,
            entry.HasCompressedBindings,
            entry.HasAnnotationTracks,
            entry.HasPartitionIndices);
    }

    private static CachedSkeletonCapabilityCacheEntry CloneSkeletonCapabilityEntry(CachedSkeletonCapabilityCacheEntry entry)
        => new()
        {
            RawName = entry.RawName,
            NormalizedName = entry.NormalizedName,
            BucketKey = entry.BucketKey,
            BoneCount = entry.BoneCount,
            Identity = entry.Identity,
            GamePath = entry.GamePath,
            ResolvedPath = AnimationSkeletonUtility.NormalizeCacheResolvedPath(entry.Identity, entry.ResolvedPath),
            BoneNameToIndex = new Dictionary<string, ushort>(entry.BoneNameToIndex, StringComparer.OrdinalIgnoreCase),
            IndexToBoneName = new Dictionary<ushort, string>(entry.IndexToBoneName),
            LastSeenUtc = entry.LastSeenUtc,
        };

    private static SkeletonDefinition ToSkeletonDefinition(CachedSkeletonCapabilityCacheEntry entry)
        => new(
            entry.RawName,
            entry.NormalizedName,
            entry.BucketKey,
            entry.BoneCount,
            entry.Identity,
            entry.GamePath,
            AnimationSkeletonUtility.NormalizeCacheResolvedPath(entry.Identity, entry.ResolvedPath),
            new Dictionary<string, ushort>(entry.BoneNameToIndex, StringComparer.OrdinalIgnoreCase),
            new Dictionary<ushort, string>(entry.IndexToBoneName));

    private bool ShouldIgnorePersistedVanillaSkeletons(string normalizedCachedGameDataVersion)
        => !string.IsNullOrWhiteSpace(_currentGameDataVersion)
           && !string.Equals(_currentGameDataVersion, normalizedCachedGameDataVersion, StringComparison.OrdinalIgnoreCase);

    private bool ShouldSkipMutationForCurrentGameDataVersion(AnimationCacheMutationRecord mutation)
    {
        if (mutation.Type is not AnimationCacheMutationType.UpsertSkeletonCapability
            and not AnimationCacheMutationType.DeleteSkeletonCapability)
            return false;

        var normalizedKey = AnimationCacheUtility.NormalizeCacheKey(mutation.Key);
        if (!AnimationSkeletonUtility.IsVanillaSkeletonIdentity(normalizedKey))
            return false;

        return ShouldIgnorePersistedVanillaSkeletons(mutation.GameDataVersion);
    }

    private static unsafe string ResolveGameDataVersion()
    {
        var framework = ClientFramework.Instance();
        if (framework == null)
            return string.Empty;

        return AnimationCacheUtility.NormalizeGameDataVersion(framework->GameVersionString);
    }
}
