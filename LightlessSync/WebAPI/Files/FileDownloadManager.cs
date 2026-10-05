using ASCF;
using ASCF.Files;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Diagnostics.Profiling;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager : DisposableMediatorSubscriberBase, IHostedService
{
    private static readonly JsonSerializerOptions _httpJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly FileCompactor _fileCompactor;
    private readonly FileCacheManager _fileDbManager;
    private readonly StorageCapacityService _storageCapacity;
    private readonly BlacklistService? _blacklist;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly LightlessConfigService _configService;
    private readonly TextureDerivedCacheService _textureDerivedCacheService;
    private readonly TextureDownloadOptimizationService _textureDownloadOptimizationService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly FileDownloadDeduplicator _downloadDeduplicator;
    private readonly AssetReadinessService _assetReadinessService;
    private readonly ConcurrentDictionary<string, CachedDownloadMetadata> _downloadMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DownloadMetadataOperation> _downloadMetadataInFlight = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DownloadSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly KeyedSerialTaskQueue<string, DownloadRequest> _downloadQueue;
    private readonly Lock _shutdownLock = new();
    private Task? _shutdown;
    private readonly AdaptiveThrottle _directThrottle = new();
    private readonly ConcurrentDictionary<ThrottledStream, byte> _activeDownloadStreams;
    private readonly ShardHealthTracker _shardHealthTracker;
    private readonly DownloadSessionStats _sessionStats;
    private readonly DownloadDecodeLimiter _downloadDecodeLimiter;
    private readonly Lock _ownerDownloadsLock = new();
    private readonly Dictionary<string, OwnerDownloadState> _ownerDownloads = new(StringComparer.Ordinal);
    private long _downloadFinishedEventId;
    private long _downloadStateVersion;
    private TaskCompletionSource<long> _downloadStateChanged = CreateDownloadStateChangeSource();

    private static readonly TimeSpan _noProgressTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _queueReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _queueReadyFallbackPollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _throughputWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _downloadMetadataCacheLifetime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _retryBaseDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan _retryDelayCap = TimeSpan.FromSeconds(15);
    private const long _minTrackedFileBytes = 1024 * 1024;
    private const long _minBytesPerSecondFloor = 1024 * 1024;
    private const int _minPullThroughSeedPercent = 10;
    private const int _maxPullThroughSeedPercent = 30;
    private long _metadataCacheHits;
    private long _metadataJoinedRequests;
    private long _metadataFetchedRequests;
    private long _ownerTransferReuseHits;
    private long _lastAssignedCacheAccessTicks;
    private long _downloadMetadataGeneration;

    private sealed record CachedDownloadMetadata(DownloadFileDto Dto, long ExpiresAtTicks, long Generation);
    private sealed record DownloadMetadataOperation(long Generation, TaskCompletionSource<DownloadFileDto?> Completion);
    private readonly record struct DownloadMetadataClaim(
        bool IsOwner,
        Task<DownloadFileDto?> Completion,
        DownloadMetadataOperation? Operation);
    internal readonly record struct DirectDownloadResumeState(long Offset, bool IsComplete)
    {
        public static DirectDownloadResumeState Restart => default;
        public static DirectDownloadResumeState Resume(long offset) => new(offset, IsComplete: false);
        public static DirectDownloadResumeState Complete(long encodedLength) => new(encodedLength, IsComplete: true);
    }

    internal readonly record struct DownloadTransferMetrics(long BytesTransferred, TimeSpan Duration, bool WasBandwidthLimited);
    internal readonly record struct DownloadTransferResult(DownloadTransferMetrics Metrics, Task ConsumerCompletion);
    private readonly record struct DownloadConsumerCompletion(Task Completion);

    private sealed class OwnerDownloadState
    {
        public int SessionCount;
        public int PendingDownloadCount;
        public Dictionary<string, OwnerTransferReference> TransfersByHash { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct OwnerTransferReference(DownloadFileTransfer Transfer, int RefCount);
    public readonly record struct DownloadPreparationMetrics(
        long MetadataCacheHits,
        long MetadataJoinedRequests,
        long MetadataFetchedRequests,
        long OwnerTransferReuseHits);

    private static TaskCompletionSource<long> CreateDownloadStateChangeSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FileDownloadManager(
        ILogger<FileDownloadManager> logger,
        LightlessMediator mediator,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileCacheManager,
        StorageCapacityService storageCapacity,
        FileCompactor fileCompactor,
        LightlessConfigService configService,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownloadOptimizationService textureDownloadOptimizationService,
        ModelDecimationService modelDecimationService,
        ShardHealthTracker shardHealthTracker,
        DownloadSessionStats sessionStats,
        DownloadDecodeLimiter downloadDecodeLimiter,
        FileDownloadDeduplicator downloadDeduplicator,
        AssetReadinessService assetReadinessService,
        BlacklistService? blacklist) : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _fileDbManager = fileCacheManager;
        _storageCapacity = storageCapacity;
        _fileCompactor = fileCompactor;
        _configService = configService;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownloadOptimizationService = textureDownloadOptimizationService;
        _modelDecimationService = modelDecimationService;
        _downloadDeduplicator = downloadDeduplicator;
        _assetReadinessService = assetReadinessService;
        _shardHealthTracker = shardHealthTracker;
        _sessionStats = sessionStats;
        _downloadDecodeLimiter = downloadDecodeLimiter;
        _blacklist = blacklist;
        _activeDownloadStreams = new();
        _downloadQueue = new KeyedSerialTaskQueue<string, DownloadRequest>(
            ExecuteDownloadRequestAsync,
            HandleDownloadQueueFailure,
            StringComparer.Ordinal);

        Mediator.Subscribe<DownloadLimitChangedMessage>(this, _ =>
        {
            if (_activeDownloadStreams.IsEmpty) return;

            var newLimit = _orchestrator.DownloadLimitPerSlot();

            foreach (var stream in _activeDownloadStreams.Keys)
                stream.BandwidthLimit = newLimit;
        });

        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            Logger.LogDebug("Disconnected from server, clearing in-flight downloads");
            ClearDownload();
            _directThrottle.Reset();
            _downloadDecodeLimiter.ResetMetrics();
            _sessionStats.Reset();
            ResetDownloadMetadata();
        });
    }

    private bool IsBlacklisted(string? uid) => !string.IsNullOrWhiteSpace(uid) && _blacklist?.IsBlacklisted(uid) == true;
    public List<DownloadFileTransfer> CurrentDownloads => [.. _activeSessions.Values.SelectMany(s => s.Downloads)];
    public int ForbiddenTransferCount => _orchestrator.ForbiddenTransferCount;
    public bool IsReady => _orchestrator.IsInitialized;
    public bool IsDownloading => !_activeSessions.IsEmpty || _downloadQueue.HasWork;
    public DownloadPreparationMetrics GetPreparationMetrics()
        => new(
            Volatile.Read(ref _metadataCacheHits),
            Volatile.Read(ref _metadataJoinedRequests),
            Volatile.Read(ref _metadataFetchedRequests),
            Volatile.Read(ref _ownerTransferReuseHits));

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var limiter = _downloadDecodeLimiter.GetSnapshot();
        var contexts = _downloadDecodeLimiter.GetContextSnapshot();
        var recommendation = TransferConcurrencyLimits.Recommended;
        return new Dictionary<string, object?>
        {
            ["isDownloading"] = IsDownloading,
            ["currentDownloadCount"] = CurrentDownloads.Count,
            ["forbiddenTransferCount"] = _orchestrator.ForbiddenTransferCount,
            ["directDownloadsConfigEnabled"] = _configService.Current.UseDirectDownloads,
            ["preferXubc7TextureDownloads"] = _configService.Current.PreferXubc7TextureDownloads,
            ["requestXubc7DerivedDownloads"] = ShouldRequestXubc7DerivedMetadata(),
            ["downloadDecompressionConcurrency"] = _downloadDecodeLimiter.CurrentLimit,
            ["transferConcurrency"] = new
            {
                logicalProcessorCount = Environment.ProcessorCount,
                availablePhysicalCoreCount = TransferConcurrencyLimits.AvailablePhysicalCoreCount,
                physicalCoreCountEstimated = TransferConcurrencyLimits.IsPhysicalCoreCountEstimated,
                configuredParallelDownloads = TransferConcurrencyLimits.ClampParallelDownloads(
                    _configService.Current.ParallelDownloads),
                configuredProcessingWorkers = limiter.Limit,
                configuredConcurrentPairs = TransferConcurrencyLimits.ClampConcurrentPairApplications(
                    _configService.Current.MaxConcurrentPairApplications),
                recommendedParallelDownloads = recommendation.ParallelDownloads,
                recommendedProcessingWorkers = recommendation.ProcessingWorkers,
                recommendedConcurrentPairs = recommendation.ConcurrentPairs,
            },
            ["downloadDecompressionLimiter"] = new
            {
                metricsSinceUtc = limiter.MetricsSinceUtc.ToString("O"),
                limit = limiter.Limit,
                active = limiter.Active,
                waiting = limiter.Waiting,
                peakActive = limiter.PeakActive,
                peakWaiting = limiter.PeakWaiting,
                acquisitionCount = limiter.AcquisitionCount,
                contendedAcquisitionCount = limiter.ContendedAcquisitionCount,
                totalWaitMs = limiter.TotalWaitMs,
                maxWaitMs = limiter.MaxWaitMs,
            },
            ["downloadDecodeContexts"] = new
            {
                limit = contexts.Limit,
                active = contexts.Active,
                waiting = contexts.Waiting,
                peakActive = contexts.PeakActive,
                peakWaiting = contexts.PeakWaiting,
            },
            ["sessionStats"] = _sessionStats.GetDiagnosticInfo(),
            ["storageCapacity"] = _storageCapacity.GetDiagnosticInfo(),
        };
    }

    public bool IsDownloadingFor(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return false;

        lock (_ownerDownloadsLock)
        {
            return _ownerDownloads.TryGetValue(ownerKey, out var state) && state.SessionCount > 0;
        }
    }

    public int GetPendingDownloadCount(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return 0;

        lock (_ownerDownloadsLock)
        {
            return _ownerDownloads.TryGetValue(ownerKey, out var state) ? state.PendingDownloadCount : 0;
        }
    }

    public long GetDownloadStateVersion()
        => Volatile.Read(ref _downloadStateVersion);

    public async Task<bool> WaitForDownloadStateChangeAsync(long observedVersion, TimeSpan timeout, CancellationToken ct)
    {
        if (GetDownloadStateVersion() != observedVersion)
        {
            return true;
        }

        var changedTask = _downloadStateChanged.Task;
        if (GetDownloadStateVersion() != observedVersion)
        {
            return true;
        }

        if (timeout <= TimeSpan.Zero)
        {
            return GetDownloadStateVersion() != observedVersion;
        }

        try
        {
            await changedTask.WaitAsync(timeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
        }

        return GetDownloadStateVersion() != observedVersion;
    }

    private int AddKnownTransfersForOwner(
        string? ownerKey,
        IReadOnlySet<string> requestedHashes,
        Dictionary<string, DownloadFileTransfer> transfersByHash)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
        {
            return 0;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(ownerKey, out var state) || state.TransfersByHash.Count == 0)
            {
                return 0;
            }

            var hits = 0;
            foreach (var hash in requestedHashes)
            {
                if (transfersByHash.ContainsKey(hash)
                    || !state.TransfersByHash.TryGetValue(hash, out var entry))
                {
                    continue;
                }

                transfersByHash[hash] = entry.Transfer;
                hits++;
            }

            return hits;
        }
    }

    private static DownloadFileDto CloneDownloadMetadataDto(DownloadFileDto dto)
        => dto with
        {
            HasFileDirectUrls = dto.HasFileDirectUrls is null ? [] : [.. dto.HasFileDirectUrls],
            PullThroughDirectUrls = dto.PullThroughDirectUrls is null ? [] : [.. dto.PullThroughDirectUrls],
            QueueRouteHashes = dto.QueueRouteHashes is null ? [] : [.. dto.QueueRouteHashes],
            DerivedFiles = DownloadFileTransfer.CloneDerivedFiles(dto.DerivedFiles)
        };

    private static DownloadFileTransfer CreateTransferFromDto(DownloadFileDto dto)
        => new(CloneDownloadMetadataDto(dto));

    private DownloadMetadataClaim CreateMetadataClaim(string hash)
    {
        var generation = Volatile.Read(ref _downloadMetadataGeneration);
        while (true)
        {
            var completion = new TaskCompletionSource<DownloadFileDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var created = new DownloadMetadataOperation(generation, completion);
            var operation = _downloadMetadataInFlight.GetOrAdd(hash, created);

            if (generation != Volatile.Read(ref _downloadMetadataGeneration))
            {
                if (ReferenceEquals(operation, created) &&
                    _downloadMetadataInFlight.TryRemove(
                        new KeyValuePair<string, DownloadMetadataOperation>(hash, created)))
                {
                    completion.TrySetResult(null);
                }

                return new DownloadMetadataClaim(false, Task.FromResult<DownloadFileDto?>(null), null);
            }

            if (operation.Generation != generation)
            {
                if (_downloadMetadataInFlight.TryRemove(
                        new KeyValuePair<string, DownloadMetadataOperation>(hash, operation)))
                {
                    operation.Completion.TrySetResult(null);
                }

                continue;
            }

            return new DownloadMetadataClaim(
                ReferenceEquals(operation, created),
                operation.Completion.Task,
                operation);
        }
    }

    private static string BuildDownloadMetadataCacheKey(
        FileTransferConnection connection,
        string hash,
        bool requestDerivedMetadata)
        => requestDerivedMetadata
            ? $"{connection.Id:N}|{hash}|derived:xubc7:{GetXubc7DerivedProfile(connection)}"
            : $"{connection.Id:N}|{hash}";

    private bool TryGetCachedDownloadMetadata(string cacheKey, out DownloadFileDto dto)
    {
        dto = null!;
        var generation = Volatile.Read(ref _downloadMetadataGeneration);
        if (!_downloadMetadataCache.TryGetValue(cacheKey, out var cached))
        {
            return false;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (cached.Generation != generation || cached.ExpiresAtTicks <= nowTicks)
        {
            _downloadMetadataCache.TryRemove(new KeyValuePair<string, CachedDownloadMetadata>(cacheKey, cached));
            return false;
        }

        dto = CloneDownloadMetadataDto(cached.Dto);
        if (generation == Volatile.Read(ref _downloadMetadataGeneration))
        {
            return true;
        }

        dto = null!;
        return false;
    }

    private void CacheDownloadMetadata(string cacheKey, DownloadFileDto dto, long generation)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || generation != Volatile.Read(ref _downloadMetadataGeneration))
        {
            return;
        }

        _downloadMetadataCache[cacheKey] = new CachedDownloadMetadata(
            CloneDownloadMetadataDto(dto),
            DateTime.UtcNow.Add(_downloadMetadataCacheLifetime).Ticks,
            generation);
    }

    private void CompleteDownloadMetadata(string cacheKey, DownloadMetadataClaim claim, DownloadFileDto? dto)
    {
        if (string.IsNullOrWhiteSpace(cacheKey) || !claim.IsOwner || claim.Operation is not { } operation)
        {
            return;
        }

        if (_downloadMetadataInFlight.TryRemove(
                new KeyValuePair<string, DownloadMetadataOperation>(cacheKey, operation)))
        {
            operation.Completion.TrySetResult(dto is null ? null : CloneDownloadMetadataDto(dto));
        }
    }

    private void ResetDownloadMetadata()
    {
        var generation = Interlocked.Increment(ref _downloadMetadataGeneration);
        foreach (var entry in _downloadMetadataCache.Snapshot())
        {
            if (entry.Value.Generation < generation)
            {
                _downloadMetadataCache.TryRemove(entry);
            }
        }

        foreach (var entry in _downloadMetadataInFlight.Snapshot())
        {
            if (entry.Value.Generation >= generation)
            {
                continue;
            }

            if (_downloadMetadataInFlight.TryRemove(entry))
            {
                entry.Value.Completion.TrySetResult(null);
            }
        }
    }

    private bool ConsumeMetadataDto(
        FileTransferConnection connection,
        DownloadFileDto? dto,
        Dictionary<string, DownloadFileTransfer> transfers,
        ref bool addedForbidden)
    {
        if (dto is null)
        {
            return false;
        }

        if (dto.IsForbidden)
        {
            if (TryTrackForbiddenTransfer(dto, connection))
            {
                addedForbidden = true;
            }

            _sessionStats.RecordMissingFile(dto.Hash, $"forbidden by {dto.ForbiddenBy}");
            return true;
        }

        if (!dto.FileExists)
        {
            _sessionStats.RecordMissingFile(dto.Hash, "not on server");
        }
        else if (dto.Size <= 0)
        {
            _sessionStats.RecordMissingFile(dto.Hash, "size 0");
        }

        var transfer = CreateTransferFromDto(dto);
        if (transfer.CanBeTransferred)
        {
            if (!string.IsNullOrWhiteSpace(transfer.Hash))
            {
                transfers[transfer.Hash] = transfer;
            }

            return true;
        }

        return false;
    }

    private bool TryTrackForbiddenTransfer(DownloadFileDto dto, FileTransferConnection connection)
    {
        if (string.IsNullOrWhiteSpace(dto.Hash))
        {
            return false;
        }

        return _orchestrator.AddForbiddenTransfer(CreateTransferFromDto(dto), connection);
    }

    public bool IsForbiddenHash(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        return _orchestrator.HasForbiddenTransfer(hash);
    }

    private bool ShouldUseDirectDownloads()
        => _configService.Current.UseDirectDownloads;

    private DateTime GetNextCacheAccessTimeUtc()
    {
        while (true)
        {
            var nowTicks = DateTime.UtcNow.Ticks;
            var observedTicks = Volatile.Read(ref _lastAssignedCacheAccessTicks);
            var assignedTicks = Math.Max(nowTicks, observedTicks + 1);
            var originalTicks = Interlocked.CompareExchange(ref _lastAssignedCacheAccessTicks, assignedTicks, observedTicks);
            if (originalTicks == observedTicks)
            {
                return new DateTime(assignedTicks, DateTimeKind.Utc);
            }
        }
    }

    public static void MungeBuffer(Span<byte> buffer)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.DownloadBlockTransform);
        Span<Vector<byte>> vectors = MemoryMarshal.Cast<byte, Vector<byte>>(buffer);
        Vector<byte> mask = new(QueuedBlockStreamReader.XorMask);
        for (int i = 0; i < vectors.Length; ++i)
            vectors[i] ^= mask;

        for (int i = vectors.Length * Vector<byte>.Count; i < buffer.Length; ++i)
            buffer[i] ^= QueuedBlockStreamReader.XorMask;
    }

    public void ClearDownload()
    {
        DownloadSession[] active = _activeSessions.SnapshotValues().ToArray();
        KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed = _downloadQueue.RemoveAllPending();
        DownloadSession[] running = active.Concat(removed.Running.Select(static request => request.Session)).Distinct().ToArray();
        try
        {
            CancelDownloadsAsync(running, removed.Pending).GetAwaiter().GetResult();
        }
        finally
        {
            if (running.Length != 0 || removed.Pending.Count != 0)
                SignalDownloadStateChanged();

            Mediator.Publish(new DownloadClearedMessage());
        }
    }

    // Character runtime teardown must not cancel actorless downloads (for example,
    // subscribed Intoner layouts) merely attributed to the same publisher.
    public void ClearCharacterDownloads(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return;

        HashSet<GameObjectHandler> clearedHandlers = [];
        DownloadSession[] active = _activeSessions.SnapshotValues()
            .Where(session => session.Handler is not null && MatchesOwnerKey(session.OwnerUid, ownerKey)).ToArray();

        Predicate<DownloadRequest> matchesCharacter = request =>
            request.Session.Handler is not null && MatchesOwnerKey(request.Session.OwnerUid, ownerKey);
        KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed =
            _downloadQueue.RemovePending(matchesCharacter);
        DownloadSession[] running = active.Concat(removed.Running.Select(static request => request.Session)).Distinct().ToArray();
        foreach (DownloadSession session in running.Concat(removed.Pending.Select(static request => request.Session)))
        {
            if (session.Handler is not null)
                clearedHandlers.Add(session.Handler);
        }

        try
        {
            CancelDownloadsAsync(running, removed.Pending).GetAwaiter().GetResult();
        }
        finally
        {
            foreach (var handler in clearedHandlers)
                Mediator.Publish(new DownloadClearedMessage(BuildSessionKey(handler, ownerKey), handler, ownerKey));

            if (running.Length != 0 || removed.Pending.Count != 0)
                SignalDownloadStateChanged();
        }
    }

    private void ClearDownload(DownloadSession session)
    {
        foreach (var hash in session.OwnedDownloads.Keys.ToList())
        {
            CompleteOwnedDownload(session, hash, false);
        }

        UntrackSessionForOwner(session);
        session.Status.Clear();
        session.Progress.Clear();
        session.OwnedDownloads.Clear();
        session.OwnedDownloadExtensions.Clear();
        session.Downloads.Clear();

        if (!string.IsNullOrWhiteSpace(session.SessionKey))
            _activeSessions.TryRemove(new KeyValuePair<string, DownloadSession>(session.SessionKey, session));
    }

    private void CancelDownload(DownloadSession session)
    {
        session.Cancel();
    }

    private void CancelPendingDownload(DownloadRequest request)
    {
        DownloadSession session = request.Session;
        try
        {
            CancelDownload(session);
        }
        finally
        {
            ClearDownload(session);
            request.Completion.TrySetCanceled(session.CancellationToken);
            session.Dispose();
        }
    }

    private static bool MatchesOwnerKey(string? sessionOwnerKey, string ownerKey)
        => !string.IsNullOrWhiteSpace(sessionOwnerKey)
            && string.Equals(sessionOwnerKey, ownerKey, StringComparison.Ordinal);

    private void TrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid)
            || Interlocked.Exchange(ref session.OwnerIndexTracked, 1) != 0)
        {
            return;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(session.OwnerUid, out var state))
            {
                state = new OwnerDownloadState();
                _ownerDownloads[session.OwnerUid] = state;
            }

            state.SessionCount++;
            state.PendingDownloadCount += session.Downloads.Count;

            foreach (var download in session.Downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash))
                {
                    continue;
                }

                if (state.TransfersByHash.TryGetValue(download.Hash, out var existing))
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(existing.Transfer, existing.RefCount + 1);
                }
                else
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(download, 1);
                }
            }
        }
    }

    private void UntrackSessionForOwner(DownloadSession session)
    {
        if (string.IsNullOrWhiteSpace(session.OwnerUid)
            || Interlocked.Exchange(ref session.OwnerIndexTracked, 0) == 0)
        {
            return;
        }

        lock (_ownerDownloadsLock)
        {
            if (!_ownerDownloads.TryGetValue(session.OwnerUid, out var state))
            {
                return;
            }

            state.SessionCount = Math.Max(0, state.SessionCount - 1);
            state.PendingDownloadCount = Math.Max(0, state.PendingDownloadCount - session.Downloads.Count);

            foreach (var download in session.Downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash)
                    || !state.TransfersByHash.TryGetValue(download.Hash, out var existing))
                {
                    continue;
                }

                if (existing.RefCount <= 1)
                {
                    state.TransfersByHash.Remove(download.Hash);
                }
                else
                {
                    state.TransfersByHash[download.Hash] = new OwnerTransferReference(existing.Transfer, existing.RefCount - 1);
                }
            }

            if (state.SessionCount == 0 && state.PendingDownloadCount == 0 && state.TransfersByHash.Count == 0)
            {
                _ownerDownloads.Remove(session.OwnerUid);
            }
        }
    }

    public async Task<DownloadExecutionResult> DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null, DownloadPriority priority = DownloadPriority.Normal)
    {
        var preparation = await PrepareDownloadsAsync(
            gameObject,
            fileReplacementDto,
            new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase),
            ct,
            ownerUid,
            allowTextureDownscale: !skipDownscale).ConfigureAwait(false);
        var downloads = preparation.Transfers as List<DownloadFileTransfer> ?? [.. preparation.Transfers];
        if (downloads.Count == 0)
        {
            return DownloadExecutionResult.Completed;
        }

        return await DownloadFiles(
                preparation.Connection ?? throw new InvalidOperationException("Download preparation has no connection"),
                gameObject,
                fileReplacementDto,
                downloads,
                ct,
                skipDownscale,
                skipDecimation,
                ownerUid,
                priority,
                preparation.Xubc7OutputPolicies,
                preparation.OriginalTextureHashes)
            .ConfigureAwait(false);
    }

    public Task<DownloadExecutionResult> DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, List<DownloadFileTransfer> downloads, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null, DownloadPriority priority = DownloadPriority.Normal)
        => DownloadFiles(
            _orchestrator.GetConnection(),
            gameObject,
            fileReplacementDto,
            downloads,
            ct,
            skipDownscale,
            skipDecimation,
            ownerUid,
            priority);

    internal Task<DownloadExecutionResult> DownloadFiles(
        FileTransferConnection connection,
        GameObjectHandler? gameObject,
        List<FileReplacementData> fileReplacementDto,
        List<DownloadFileTransfer> downloads,
        CancellationToken ct,
        bool skipDownscale = false,
        bool skipDecimation = false,
        string? ownerUid = null,
        DownloadPriority priority = DownloadPriority.Normal,
        IReadOnlyDictionary<string, Xubc7TextureOutputPolicy>? xubc7OutputPolicies = null,
        IReadOnlySet<string>? originalTextureHashes = null)
    {
        var session = new DownloadSession(
            connection,
            BuildSessionKey(gameObject, ownerUid),
            gameObject,
            downloads,
            ownerUid,
            priority)
        {
            Xubc7OutputPolicies = xubc7OutputPolicies is null
                ? _textureDownloadOptimizationService.ResolveXubc7OutputPolicies(
                    fileReplacementDto, !skipDownscale, originalTextureHashes)
                : new Dictionary<string, Xubc7TextureOutputPolicy>(xubc7OutputPolicies, StringComparer.OrdinalIgnoreCase),
            OriginalTextureHashes = originalTextureHashes is null
                ? null
                : new HashSet<string>(originalTextureHashes, StringComparer.OrdinalIgnoreCase),
            Xubc7TextureOnlyHashes = BuildXubc7TextureOnlyHashSet(fileReplacementDto) ?? [],
        };
        var completion = new TaskCompletionSource<DownloadExecutionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DownloadRequest(session, fileReplacementDto, ct, skipDownscale, skipDecimation, completion);
        return EnqueueDownloadAsync(request);
    }

    private Task<DownloadExecutionResult> EnqueueDownloadAsync(DownloadRequest request)
    {
        TrackSessionForOwner(request.Session);
        var sessionKey = request.Session.SessionKey;
        if (string.IsNullOrWhiteSpace(sessionKey))
            sessionKey = $"session:{request.Session.Id:N}";

        if (!_downloadQueue.Enqueue(sessionKey, request))
            CancelPendingDownload(request);

        return request.Completion.Task;
    }

    private void HandleDownloadQueueFailure(DownloadRequest request, Exception exception)
    {
        Logger.LogError(exception, "Unexpected failure while processing the download queue for {sessionKey}", request.Session.SessionKey);
        CancelDownload(request.Session);
        ClearDownload(request.Session);
        request.Completion.TrySetException(exception);
        request.Session.Dispose();
    }

    private async Task ExecuteDownloadRequestAsync(DownloadRequest request)
    {
        DownloadSession session = request.Session;
        try
        {
            using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(
                request.CancellationToken,
                session.CancellationToken);
            CancellationToken cancellationToken = executionCts.Token;
            if (cancellationToken.IsCancellationRequested)
            {
                ClearDownload(session);
                request.Completion.TrySetCanceled(cancellationToken);
                return;
            }

            if (IsBlacklisted(session.OwnerUid))
            {
                Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", session.OwnerUid);
                ClearDownload(session);
                request.Completion.TrySetResult(DownloadExecutionResult.Completed);
                return;
            }

            if (!string.IsNullOrWhiteSpace(session.SessionKey))
            {
                _activeSessions[session.SessionKey] = session;
            }

            Mediator.Publish(new HaltScanMessage(nameof(DownloadFiles)));
            try
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.total"))
                {
                    await DownloadFilesInternal(session, request.Replacements, cancellationToken,
                            request.SkipDownscale, request.SkipDecimation)
                        .ConfigureAwait(false);
                }
                request.Completion.TrySetResult(session.CreateResult());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ClearDownload(session);
                request.Completion.TrySetCanceled(cancellationToken);
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                RecordDownloadFailure(session, ex);
                ClearDownload(session);
                request.Completion.TrySetResult(session.CreateResult());
            }
            catch (Exception ex)
            {
                ClearDownload(session);
                request.Completion.TrySetException(ex);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(session.SessionKey))
                    Mediator.Publish(new DownloadFinishedMessage(session.SessionKey, session.Handler, Interlocked.Increment(ref _downloadFinishedEventId), session.OwnerUid));

                if (!string.IsNullOrWhiteSpace(session.SessionKey))
                {
                    _activeSessions.TryRemove(session.SessionKey, out _);
                }

                SignalDownloadStateChanged();
                Mediator.Publish(new ResumeScanMessage(nameof(DownloadFiles)));
            }
        }
        finally
        {
            session.Dispose();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
        => Task.CompletedTask;

    /// <summary> closes download admission and joins processing before dependencies stop </summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_shutdownLock)
        {
            if (_shutdown is null)
            {
                Task processors = _downloadQueue.CompleteAsync();
                KeyedSerialTaskQueue<string, DownloadRequest>.RemovalResult removed = _downloadQueue.RemoveAllPending();
                DownloadSession[] running = removed.Running.Select(static request => request.Session)
                    .Concat(_activeSessions.SnapshotValues()).Distinct().ToArray();
                _shutdown = Task.Run(() => StopDownloadsAsync(processors, running, removed.Pending));
            }

            return _shutdown;
        }
    }

    private Task CancelDownloadsAsync(IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        List<Func<Task>> cancellations = [];
        foreach (DownloadSession session in running)
            cancellations.Add(() => { CancelDownload(session); return Task.CompletedTask; });
        foreach (DownloadRequest request in pending)
            cancellations.Add(() => { CancelPendingDownload(request); return Task.CompletedTask; });

        return ShutdownSequence.RunAsync(cancellations.ToArray());
    }

    private Task StopDownloadsAsync(Task processors, IReadOnlyList<DownloadSession> running, IReadOnlyList<DownloadRequest> pending)
    {
        return ShutdownSequence.RunAsync(() => CancelDownloadsAsync(running, pending), () => processors, () =>
        {
            DisposeDownloadStreams();
            return Task.CompletedTask;
        }, () =>
        {
            SignalDownloadStateChanged();
            Mediator.Publish(new DownloadClearedMessage());
            return Task.CompletedTask;
        });
    }

    private void DisposeDownloadStreams()
    {
        foreach (var stream in _activeDownloadStreams.SnapshotKeys())
        {
            try { stream.Dispose(); }
            catch
            {
                // ignore
            }
            finally { _activeDownloadStreams.TryRemove(stream, out _); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            base.Dispose(disposing);
        }
    }

    private sealed class DownloadSession : IDisposable
    {
        private readonly CancellationTokenSource _cancellationCts;
        private int _failureKind;
        private int _disposeState;

        public DownloadSession(
            FileTransferConnection connection,
            string? sessionKey,
            GameObjectHandler? handler,
            List<DownloadFileTransfer> downloads,
            string? ownerUid,
            DownloadPriority priority)
        {
            _cancellationCts = CancellationTokenSource.CreateLinkedTokenSource(connection.Session.Lifetime);
            Connection = connection;
            SessionKey = sessionKey;
            Handler = handler;
            ObjectName = handler?.Name ?? "Unknown";
            Downloads = downloads;
            OwnerUid = ownerUid;
            Priority = priority;
        }

        public FileTransferConnection Connection { get; }
        public string? SessionKey { get; }
        public Guid Id { get; } = Guid.NewGuid();
        public GameObjectHandler? Handler { get; }
        public string ObjectName { get; }
        public List<DownloadFileTransfer> Downloads { get; }
        public string? OwnerUid { get; }
        public DownloadPriority Priority { get; }
        public long ExpectedStorageBytes { get; set; }
        public AssetProcessingPriority OptimizationPriority
            => Handler is null ? AssetProcessingPriority.Background : AssetProcessingPriority.Foreground;
        public CancellationToken CancellationToken => _cancellationCts.Token;
        public int OwnerIndexTracked;
        public ConcurrentDictionary<string, FileDownloadStatus> Status { get; } = new(StringComparer.Ordinal);
        public DownloadProgressTotals Progress { get; } = new();
        public ConcurrentDictionary<string, DownloadClaim> OwnedDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> OwnedDownloadExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IReadOnlyDictionary<string, Xubc7TextureOutputPolicy>? Xubc7OutputPolicies { get; init; }
        public IReadOnlySet<string>? OriginalTextureHashes { get; init; }
        public IReadOnlySet<string>? Xubc7TextureOnlyHashes { get; init; }
        public HashSet<string> Xubc7DerivedDownloadHashes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Xubc7TextureOutputPolicy GetXubc7OutputPolicy(string hash)
        {
            if (OriginalTextureHashes?.Contains(hash) != true
                && Xubc7OutputPolicies is not null && Xubc7OutputPolicies.TryGetValue(hash, out var policy))
                return policy;

            return Xubc7TextureOutputPolicy.Full;
        }

        public string GetDownloadClaimKey(string hash)
            => CanUseXubc7Derived(hash) && Xubc7DerivedDownloadHashes.Contains(hash)
                ? $"{GetXubc7OutputPolicy(hash).GetCacheKey(hash)}|derived:xubc7"
                : hash;

        public bool CanUseXubc7Derived(string hash)
            => OriginalTextureHashes?.Contains(hash) != true
                && (Xubc7TextureOnlyHashes is null || Xubc7TextureOnlyHashes.Contains(hash));

        public void RecordFailure(DownloadExecutionFailureKind failureKind)
        {
            var incoming = (int)failureKind;
            while (true)
            {
                var current = Volatile.Read(ref _failureKind);
                if (incoming <= current
                    || Interlocked.CompareExchange(ref _failureKind, incoming, current) == current)
                {
                    return;
                }
            }
        }

        public DownloadExecutionResult CreateResult()
            => new((DownloadExecutionFailureKind)Volatile.Read(ref _failureKind));

        public void Cancel()
        {
            try
            {
                _cancellationCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposeState, 1) == 0)
                _cancellationCts.Dispose();
        }
    }

    internal sealed record SlowDownloadSettings(
        TimeSpan NoProgressTimeout,
        TimeSpan ThroughputWindow,
        long MinBytesPerSecond,
        long MinTrackedBytes);

    public sealed record DirectDownloadDebugSnapshot(
        TimeSpan NoProgressTimeout,
        TimeSpan ThroughputWindow,
        long MinBytesPerSecond,
        long MinTrackedBytes,
        int MinSeedPercent,
        int MaxSeedPercent);

    private sealed record ShardDownloadCandidate(string DirectUrl);

    private sealed record DownloadRequest(
        DownloadSession Session,
        List<FileReplacementData> Replacements,
        CancellationToken CancellationToken,
        bool SkipDownscale,
        bool SkipDecimation,
        TaskCompletionSource<DownloadExecutionResult> Completion);

    private static string? BuildSessionKey(GameObjectHandler? handler, string? ownerUid)
    {
        if (!string.IsNullOrWhiteSpace(ownerUid))
        {
            return "owner:" + ownerUid;
        }

        return handler is null ? null : "handler:" + RuntimeHelpers.GetHashCode(handler);
    }

    internal sealed class DownloadSlotLease : IAsyncDisposable
    {
        private readonly FileTransferOrchestrator _orch;
        private readonly Guid _sessionId;
        private readonly DownloadPriority _priority;
        private bool _acquired;

        public DownloadSlotLease(FileTransferOrchestrator orch, Guid sessionId, DownloadPriority priority)
        {
            _orch = orch;
            _sessionId = sessionId;
            _priority = priority;
        }

        public async ValueTask AcquireAsync(CancellationToken token)
        {
            if (_acquired)
                return;

            await _orch.WaitForDownloadSlotAsync(_sessionId, _priority, token).ConfigureAwait(false);
            _acquired = true;
        }

        public void Release()
        {
            if (_acquired)
            {
                _acquired = false;
                _orch.ReleaseDownloadSlot();
            }
        }

        public ValueTask DisposeAsync()
        {
            Release();
            return ValueTask.CompletedTask;
        }
    }

    private async ValueTask<DownloadSlotLease> AcquireSlotAsync(DownloadSession session, CancellationToken ct)
    {
        var lease = new DownloadSlotLease(_orchestrator, session.Id, session.Priority);
        await lease.AcquireAsync(ct).ConfigureAwait(false);
        return lease;
    }

    private void SetStatus(DownloadSession session, string key, DownloadStatus status)
    {
        if (status == DownloadStatus.Failed)
        {
            session.RecordFailure(DownloadExecutionFailureKind.Transfer);
        }

        if (session.Status.TryGetValue(key, out var st))
            st.DownloadStatus = status;
    }

    // null clears the current server wait and restores the transfer stage
    private void ReportServerBackoff(
        DownloadSession session,
        string key,
        TimeSpan? wait,
        DownloadStatus resumedStatus = DownloadStatus.Downloading)
    {
        if (!session.Status.TryGetValue(key, out var st))
            return;

        if (wait is { } w)
        {
            st.RetryAtUtc = DateTime.UtcNow + w;
            st.DownloadStatus = DownloadStatus.WaitingForServer;
        }
        else
        {
            st.DownloadStatus = resumedStatus;
            st.RetryAtUtc = null;
        }
    }

    private void TryDeleteDownloadArtifacts(string path)
    {
        TryDeleteCacheFile(path);
        TryDeleteCacheFile(path + ".etag");
    }

    private void TryDeleteCacheFile(string path)
    {
        try
        {
            if (!_fileDbManager.CanMutateCacheFilePath(path))
            {
                Logger.LogWarning("Refusing to delete file outside managed cache roots: {path}", path);
                return;
            }

            if (File.Exists(path))
            {
                File.Delete(path);
                _fileDbManager.ReportCachePathRemoved(path);
            }
        }
        catch
        {
            _fileDbManager.ReportCacheInventoryDirty();
        }
    }

    private void MarkTransferredFiles(DownloadSession session, string key, int files)
    {
        if (session.Status.TryGetValue(key, out var st))
            st.TransferredFiles = files;
    }

    private void BeginProcessing(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.BeginProcessing();
    }

    private void MarkFileProcessed(DownloadSession session, string key)
    {
        if (session.Status.TryGetValue(key, out var status))
            status.MarkFileProcessed();
    }

    private SlowDownloadSettings BuildSlowDownloadSettings()
    {
        var threshold = CalculateMinBytesPerSecond(_configService.Current);
        return new SlowDownloadSettings(_noProgressTimeout, _throughputWindow, threshold, _minTrackedFileBytes);
    }

    public static DirectDownloadDebugSnapshot BuildDirectDownloadDebugSnapshot(LightlessConfig config)
    {
        var threshold = CalculateMinBytesPerSecond(config);
        return new DirectDownloadDebugSnapshot(
            _noProgressTimeout,
            _throughputWindow,
            threshold,
            _minTrackedFileBytes,
            _minPullThroughSeedPercent,
            _maxPullThroughSeedPercent);
    }

    private static long CalculateMinBytesPerSecond(LightlessConfig config)
    {
        var threshold = _minBytesPerSecondFloor;
        var limit = config.DownloadSpeedLimitInBytes;
        if (limit > 0)
        {
            long bytes = config.DownloadSpeedType switch
            {
                LightlessConfiguration.Models.DownloadSpeeds.Bps => limit,
                LightlessConfiguration.Models.DownloadSpeeds.KBps => limit * 1024L,
                LightlessConfiguration.Models.DownloadSpeeds.MBps => limit * 1024L * 1024L,
                _ => limit
            };

            threshold = Math.Max(threshold, bytes / 10);
        }

        return threshold;
    }

    private double GetHostScore(string url)
    {
        return _shardHealthTracker.GetHostScore(url);
    }

    private static string SanitizeDirectUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var port = uri.IsDefaultPort ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme}://{uri.Host}{port}{uri.AbsolutePath}";
    }

    private string FormatCandidateScores(IReadOnlyList<ShardDownloadCandidate> candidates, int maxItems = 5)
    {
        if (candidates.Count == 0)
            return "none";

        var list = candidates
            .Take(maxItems)
            .Select(c => $"{SanitizeDirectUrl(c.DirectUrl)} (score={GetHostScore(c.DirectUrl):0.##})")
            .ToList();

        if (candidates.Count > maxItems)
            list.Add($"+{candidates.Count - maxItems} more");

        return string.Join(", ", list);
    }

    private void RecordHostSuccess(string url, DownloadTransferMetrics transfer)
    {
        if (!transfer.WasBandwidthLimited)
            _shardHealthTracker.RecordSuccess(url, transfer.BytesTransferred, transfer.Duration);
    }

    private void RecordHostFailure(string url, Exception? ex)
    {
        _shardHealthTracker.RecordFailure(url, ex);
    }

    private void RecordDownloadFailure(DownloadSession session, Exception exception)
    {
        if (StorageFailureClassifier.IsDiskFull(exception))
        {
            session.RecordFailure(DownloadExecutionFailureKind.StorageUnavailable);
            _storageCapacity.ReportWriteFailure(session.ExpectedStorageBytes, exception);
            return;
        }

        session.RecordFailure(DownloadExecutionFailureKind.Transfer);
    }

    private static List<ShardDownloadCandidate> BuildCandidates(IReadOnlyList<string> directUrls)
    {
        var candidates = new List<ShardDownloadCandidate>();
        for (int i = 0; i < directUrls.Count; i++)
        {
            var directUrl = directUrls[i];

            if (string.IsNullOrWhiteSpace(directUrl))
                continue;

            candidates.Add(new ShardDownloadCandidate(directUrl));
        }

        return candidates;
    }

    private static int GetPullThroughSeedPercent(int hasCount, int pullCount)
    {
        if (hasCount <= 0 || pullCount <= 0)
            return 0;

        var total = hasCount + pullCount;
        var ratio = (double)pullCount / total;
        var percent = (int)Math.Round(ratio * _maxPullThroughSeedPercent, MidpointRounding.ToEven);
        return Math.Clamp(percent, _minPullThroughSeedPercent, _maxPullThroughSeedPercent);
    }

    private List<ShardDownloadCandidate> OrderCandidatesByHealth(IReadOnlyList<ShardDownloadCandidate> candidates)
    {
        if (candidates.Count <= 1)
            return candidates.ToList();

        var remaining = new List<ShardDownloadCandidate>(candidates);
        var ordered = new List<ShardDownloadCandidate>(candidates.Count);

        while (remaining.Count > 0)
        {
            if (remaining.Count == 1)
            {
                ordered.Add(remaining[0]);
                break;
            }

            var firstIndex = Random.Shared.Next(remaining.Count);
            var secondIndex = Random.Shared.Next(remaining.Count - 1);
            if (secondIndex >= firstIndex)
                secondIndex++;

            var first = remaining[firstIndex];
            var second = remaining[secondIndex];

            var firstScore = GetHostScore(first.DirectUrl);
            var secondScore = GetHostScore(second.DirectUrl);

            var chosen = firstScore >= secondScore ? first : second;
            ordered.Add(chosen);
            remaining.Remove(chosen);
        }

        return ordered;
    }

    private static void AddAvoidHosts(HashSet<string> avoidHosts, string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return;

        if (!string.IsNullOrWhiteSpace(uri.Host))
            avoidHosts.Add(uri.Host);

        if (!string.IsNullOrWhiteSpace(uri.Authority))
            avoidHosts.Add(uri.Authority);
    }

    private static bool ShouldRetryDirectDownloadOnAnotherShard(Exception ex, CancellationToken ct)
        => ShouldRecordShardFailure(ex, ct);

    internal static bool ShouldRecordDirectDownloadFailure(Exception ex, CancellationToken ct)
        => ex is not OperationCanceledException || !ct.IsCancellationRequested;

    internal static bool ShouldRecordShardFailure(Exception ex, CancellationToken ct)
        => ShouldRecordDirectDownloadFailure(ex, ct)
           && ex is not HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
           && ex is TimeoutException or TaskCanceledException or HttpRequestException;

    // Log 404/403/429/etc concisely, instead of massive stacktraces
    private static bool IsExpectedDownloadFailure(Exception ex) => ex is InvalidDataException;

    private void CompleteOwnedDownload(DownloadSession session, string hash, bool success)
    {
        if (session.OwnedDownloads.TryRemove(hash, out var claim))
        {
            if (session.OwnedDownloadExtensions.TryRemove(hash, out var extension))
            {
                _assetReadinessService.MarkReady(hash, extension, success);
            }

            var result = DownloadExecutionResult.Completed;
            if (!success)
            {
                result = session.CreateResult();
                // The file did not complete, but the session may have no recorded failure reason.
                if (result.NoFailureRecorded)
                    result = DownloadExecutionResult.TransferFailed;
            }

            _downloadDeduplicator.Complete(session.GetDownloadClaimKey(hash), claim, result);
            SignalDownloadStateChanged();
        }
    }

    private static Uri WithPreferredDirectDownloadFormat(FileTransferConnection connection, Uri uri)
        => LightlessFiles.WithFileFormat(uri, GetPreferredDownloadFormat(connection));

    private static string GetPreferredDownloadFormat(FileTransferConnection connection)
        => connection.Capabilities.SupportsAscfDownload
            ? LightlessFiles.FileFormatAscf
            : LightlessFiles.FileFormatWrappedLz4;

    private async Task<HttpResponseMessage> SendQueueRequestAsync(
        DownloadSession session,
        string statusKey,
        HttpMethod method,
        Uri uri,
        IEnumerable<DownloadFileTransfer> transfers,
        CancellationToken ct)
    {
        const int maxAttempts = 5;
        var transferList = transfers as IReadOnlyCollection<DownloadFileTransfer> ?? transfers.ToArray();
        var routeRequest = session.Connection.Capabilities.SupportsAscfDownload
            ? transferList
                .Select(static transfer => new QueuedDownloadFileDto
                {
                    Hash = transfer.Hash,
                    RouteHashes = BuildQueueRouteHashes(transfer)
                })
                .ToList()
            : null;
        var hashRequest = routeRequest == null
            ? transferList.Select(static transfer => transfer.Hash).ToList()
            : null;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var response = routeRequest != null
                ? await _orchestrator.SendJsonRequestAsync(session.Connection, method, uri, routeRequest, ct)
                    .ConfigureAwait(false)
                : await _orchestrator.SendJsonRequestAsync(session.Connection, method, uri, hashRequest!, ct)
                    .ConfigureAwait(false);

            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                ReportServerBackoff(session, statusKey, null, DownloadStatus.WaitingForQueue);
                return response;
            }

            var wait = DownloadBackoff.ForRetry(
                response.Headers.RetryAfter,
                attempt,
                _retryBaseDelay,
                _retryDelayCap);
            response.Dispose();

            if (attempt + 1 >= maxAttempts)
            {
                throw new HttpRequestException(
                    $"Queue request received {maxAttempts} consecutive 429 responses.",
                    null,
                    HttpStatusCode.TooManyRequests);
            }

            ReportServerBackoff(session, statusKey, wait, DownloadStatus.WaitingForQueue);
            await Task.Delay(wait, ct).ConfigureAwait(false);
        }

        throw new InvalidOperationException("Queue retry attempts ended without a response.");
    }

    private static List<string> BuildQueueRouteHashes(DownloadFileTransfer transfer)
    {
        var routeHashes = new List<string>(transfer.QueueRouteHashes.Count + 1);
        AddQueueRouteHash(routeHashes, transfer.Hash);
        foreach (var hash in transfer.QueueRouteHashes)
        {
            AddQueueRouteHash(routeHashes, hash);
        }

        return routeHashes;
    }

    private static void AddQueueRouteHash(List<string> routeHashes, string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return;
        }

        var normalized = hash.ToUpperInvariant();
        if (normalized.Length is not 40 and not 64 || normalized.Any(static c => !Uri.IsHexDigit(c)))
        {
            return;
        }

        if (!routeHashes.Contains(normalized, StringComparer.Ordinal))
        {
            routeHashes.Add(normalized);
        }
    }

    internal async Task<DirectDownloadResumeState> TryPrepareAscfResumeStateAsync(
        string tempFileName,
        long partialLength,
        string expectedHash,
        CancellationToken ct)
    {
        try
        {
            var local = await ClientAscfResumeValidator
                .ValidateLocalAsync(tempFileName, ct)
                .ConfigureAwait(false);
            if (!ClientAscfResumeValidator.MatchesExpectedHash(local, expectedHash))
            {
                TryDeleteDownloadArtifacts(tempFileName);
                return DirectDownloadResumeState.Restart;
            }

            if (local.ResumeOffset != partialLength)
            {
                await TruncateFileAsync(tempFileName, local.ResumeOffset, ct).ConfigureAwait(false);
            }

            return local.Partial.IsComplete
                ? DirectDownloadResumeState.Complete(local.Metadata.EncodedSize)
                : DirectDownloadResumeState.Resume(local.ResumeOffset);
        }
        catch (InvalidDataException ex)
        {
            Logger.LogWarning(ex, "Discarding invalid ASCF partial for {hash}", expectedHash);
            TryDeleteDownloadArtifacts(tempFileName);
            return DirectDownloadResumeState.Restart;
        }
    }

    private static async Task TruncateFileAsync(string path, long length, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        stream.SetLength(length);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private Dictionary<string, (string Extension, string GamePath)> BuildReplacementLookup(List<FileReplacementData> fileReplacement)
    {
        var map = new Dictionary<string, (string Extension, string GamePath)>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in fileReplacement
                     .Where(static replacement => replacement != null && !string.IsNullOrWhiteSpace(replacement.Hash))
                     .GroupBy(static replacement => replacement.Hash, StringComparer.OrdinalIgnoreCase))
        {
            var hash = group.Key;
            var allGamePaths = group
                .SelectMany(static replacement => replacement.GamePaths ?? [])
                .Where(static path => !string.IsNullOrWhiteSpace(path))
                .ToList();

            var gamePath = allGamePaths.FirstOrDefault() ?? string.Empty;

            string ext = "";
            try
            {
                ext = Path.GetExtension(gamePath)?.TrimStart('.') ?? "";
            }
            catch
            {

                // ignore
            }

            if (string.IsNullOrWhiteSpace(ext))
                ext = "bin";

            if (ext.Equals("mdl", StringComparison.OrdinalIgnoreCase))
            {
                var disallowedPath = allGamePaths.FirstOrDefault(path => !_modelDecimationService.IsDecimationAllowedForPath(path));
                if (!string.IsNullOrWhiteSpace(disallowedPath))
                {
                    gamePath = disallowedPath;
                }
            }

            map[hash] = (ext, gamePath);
        }

        return map;
    }

    internal delegate void DownloadDataCallback(Span<byte> data);

    internal async Task<DownloadTransferResult> DownloadFileThrottled(
        Uri requestUrl,
        string destinationFilename,
        DownloadProgress progress,
        DownloadSlotLease downloadSlot,
        DownloadDataCallback? callback,
        CancellationToken ct,
        FileTransferConnection connection,
        bool authenticate,
        bool allowResume,
        SlowDownloadSettings? slowSettings = null,
        long? resumeFromOverride = null,
        Action<TimeSpan?>? reportServerBackoff = null,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null)
    {
        // Note: outer apply loop retries this ~10x more. So ~50x total retries! (with jittered backoff)
        const int maxRetries = 5;
        int retryCount = 0;
        TimeSpan retryDelay = TimeSpan.FromSeconds(2);

        HttpResponseMessage? response = null;
        long resumeFrom = 0;
        bool requestRange = false;
        string? etagPath = null;
        string? resumeEtag = null;
        if (allowResume)
        {
            try
            {
                if (resumeFromOverride is { } preparedResumeFrom)
                {
                    resumeFrom = Math.Max(0, preparedResumeFrom);
                }
                else
                {
                    var fileInfo = new FileInfo(destinationFilename);
                    if (fileInfo.Exists && fileInfo.Length > 0)
                    {
                        resumeFrom = fileInfo.Length;
                    }
                }

                etagPath = destinationFilename + ".etag";
                if (resumeFrom > 0 && File.Exists(etagPath))
                {
                    var savedTag = (await File.ReadAllTextAsync(etagPath, ct).ConfigureAwait(false)).Trim();
                    if (EntityTagHeaderValue.TryParse(savedTag, out var entityTag) && IsWireEntityTag(entityTag))
                        resumeEtag = savedTag;
                }

                requestRange = resumeFrom > 0 && resumeEtag is not null;
                if (!requestRange)
                    resumeFrom = 0;
            }
            catch (IOException)
            {
                resumeFrom = 0;
                requestRange = false;
                resumeEtag = null;
            }
        }

        while (true)
        {
            try
            {
                if (_directThrottle.ShouldReject())
                {
                    downloadSlot.Release();
                    // Self-throttle if there's a decent chance that the server will reject it as 429
                    // ("Decent chance" being calculated by the throttler itself from previous responses)
                    var throttleWait = DownloadBackoff.FullJitter(retryCount, _retryBaseDelay, _retryDelayCap);
                    reportServerBackoff?.Invoke(throttleWait);
                    await Task.Delay(throttleWait, ct).ConfigureAwait(false);
                }
                await downloadSlot.AcquireAsync(ct).ConfigureAwait(false);
                reportServerBackoff?.Invoke(null);

                if (retryCount > 0)
                {
                    Logger.LogDebug("Retry {attempt} - Downloading {requestUrl}", retryCount, requestUrl);
                }
                var responseHeadersStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                Action<HttpRequestMessage> configure = request =>
                {
                    request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
                    if (requestRange)
                    {
                        request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                        request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(resumeEtag!));
                    }
                };
                response = !authenticate
                    ? await _orchestrator.SendDownloadRequestAsync(
                            connection,
                            HttpMethod.Get,
                            requestUrl,
                            ct,
                            HttpCompletionOption.ResponseHeadersRead,
                            configure,
                            allowRetry: false)
                        .ConfigureAwait(false)
                    : await _orchestrator.SendRequestAsync(
                            connection,
                            HttpMethod.Get,
                            requestUrl,
                            ct,
                            HttpCompletionOption.ResponseHeadersRead,
                            configure,
                            allowRetry: false)
                    .ConfigureAwait(false);
                OperationTimingProfile.Current?.RecordElapsed(
                    "download.http_response_headers",
                    responseHeadersStarted);

                var wasRateLimited = response.StatusCode == HttpStatusCode.TooManyRequests;
                _directThrottle.RecordResponse(wasRateLimited);
                if (wasRateLimited)
                {
                    var wait = DownloadBackoff.ForRetry(
                        response.Headers.RetryAfter,
                        retryCount,
                        _retryBaseDelay,
                        _retryDelayCap);
                    response.Dispose();
                    response = null;
                    retryCount++;
                    Logger.LogDebug("429 for {url}; backing off {ms}ms (attempt {n})",
                        SanitizeDirectUrl(requestUrl.ToString()), wait.TotalMilliseconds, retryCount);
                    if (retryCount >= maxRetries || ct.IsCancellationRequested)
                        throw new HttpRequestException($"429 retries exhausted: {requestUrl}", null, HttpStatusCode.TooManyRequests);
                    downloadSlot.Release();
                    reportServerBackoff?.Invoke(wait);
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                if (response.Headers.TryGetValues("cf-cache-status", out var cfValues))
                    _sessionStats.RecordCfCacheStatus(cfValues.FirstOrDefault());
                ValidateDownloadResponse(response, requestRange ? resumeFrom : 0, requestRange ? resumeEtag : null);
                if (requestRange && response.StatusCode == HttpStatusCode.OK)
                {
                    Logger.LogDebug("Resume ignored for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                    resumeFrom = 0;
                    requestRange = false;
                }
                break;
            }
            catch (HttpRequestException ex) when (requestRange && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                downloadSlot.Release();
                response?.Dispose();
                response = null;
                retryCount = 0;
                resumeFrom = 0;
                requestRange = false;
                Logger.LogDebug("Resume range not satisfiable for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                continue;
            }
            catch (HttpRequestException ex) when (ex.InnerException is TimeoutException || ex.StatusCode == null)
            {
                downloadSlot.Release();
                response?.Dispose();
                retryCount++;

                Logger.LogWarning(ex, "Timeout during download of {requestUrl}. Attempt {attempt} of {maxRetries}", requestUrl, retryCount, maxRetries);

                if (retryCount >= maxRetries || ct.IsCancellationRequested)
                {
                    Logger.LogError("Max retries reached or cancelled. Failing download for {requestUrl}", requestUrl);
                    throw;
                }

                var wait = retryCount == 1 && FileTransferOrchestrator.IsTransientNetworkException(ex)
                    ? TimeSpan.FromMilliseconds(200)
                    : retryDelay;
                reportServerBackoff?.Invoke(wait);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                downloadSlot.Release();
                response?.Dispose();
                retryCount++;

                Logger.LogWarning(
                    "Cancellation/timeout during download of {requestUrl}. Attempt {attempt} of {maxRetries}",
                    requestUrl,
                    retryCount,
                    maxRetries);

                if (retryCount >= maxRetries)
                {
                    Logger.LogError("Max retries reached for {requestUrl} after TaskCanceledException", requestUrl);
                    throw;
                }

                reportServerBackoff?.Invoke(retryDelay);
                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                response?.Dispose();
                throw;
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                Logger.LogWarning("Error during download of {requestUrl}, HttpStatusCode: {code}", requestUrl, ex.StatusCode);

                if (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                    throw new InvalidDataException($"Http error {ex.StatusCode} (cancelled: {ct.IsCancellationRequested}): {requestUrl}", ex);

                throw;
            }
        }

        progress.BeginAttempt(resumeFrom, GetResponseTotalBytes(response!, resumeFrom));
        var expectedBodyLength = response!.StatusCode == HttpStatusCode.PartialContent
            ? response.Content.Headers.ContentRange!.Length - resumeFrom
            : response.Content.Headers.ContentLength;

        const int bufferSize = 64 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        ThrottledStream? stream = null;
        ProgressiveDownloadPipeline? downloadPipeline = null;

        try
        {
            if (allowResume && !requestRange && etagPath is not null)
                File.Delete(etagPath);

            var fileStream = new FileStream(
                destinationFilename,
                requestRange ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                streamConsumer is null ? FileShare.None : FileShare.Read,
                bufferSize: 1,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await using (fileStream.ConfigureAwait(false))
            {
                if (allowResume && !requestRange && etagPath is not null && IsWireEntityTag(response!.Headers.ETag))
                    await File.WriteAllTextAsync(etagPath, response.Headers.ETag!.ToString(), ct).ConfigureAwait(false);

                var limit = _orchestrator.DownloadLimitPerSlot();
                stream = new ThrottledStream(await response!.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), limit);
                _activeDownloadStreams.TryAdd(stream, 0);

                if (streamConsumer is not null)
                {
                    downloadPipeline = new ProgressiveDownloadPipeline(
                        destinationFilename,
                        requestRange ? resumeFrom : 0,
                        streamConsumer,
                        _downloadDecodeLimiter.AcquireContextAsync,
                        ct);
                }

                var transferToken = downloadPipeline?.TransferToken ?? ct;
                var noProgressTimeout = slowSettings?.NoProgressTimeout ?? TimeSpan.Zero;
                using var readCts = noProgressTimeout > TimeSpan.Zero
                    ? CancellationTokenSource.CreateLinkedTokenSource(transferToken)
                    : null;
                long bytesTransferred = 0;
                var transferStarted = System.Diagnostics.Stopwatch.GetTimestamp();

                while (true)
                {
                    transferToken.ThrowIfCancellationRequested();

                    if (readCts != null)
                        readCts.CancelAfter(noProgressTimeout);

                    int bytesRead;
                    try
                    {
                        bytesRead = await stream
                            .ReadAsync(buffer.AsMemory(0, bufferSize), readCts?.Token ?? transferToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (readCts != null && !transferToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Download stalled for {noProgressTimeout}.", ex);
                    }
                    finally
                    {
                        if (readCts is { IsCancellationRequested: false })
                            readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                    }

                    if (bytesRead == 0)
                        break;

                    if (expectedBodyLength is { } expectedLength && bytesTransferred > expectedLength - bytesRead)
                        throw new HttpRequestException("Download body exceeded its declared length.");

                    callback?.Invoke(buffer.AsSpan(0, bytesRead));
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), transferToken).ConfigureAwait(false);
                    downloadPipeline?.Publish(fileStream.Position);

                    bytesTransferred += bytesRead;
                    progress.Report(bytesRead);
                }

                if (expectedBodyLength is { } bodyLength && bytesTransferred != bodyLength)
                    throw new HttpRequestException("Download body ended before its declared length.");

                await fileStream.FlushAsync(transferToken).ConfigureAwait(false);
                progress.CompleteAttempt(fileStream.Position);
                var bodyDuration = System.Diagnostics.Stopwatch.GetElapsedTime(transferStarted);
                OperationTimingProfile.Current?.RecordElapsed("download.http_body", transferStarted);
                var metrics = new DownloadTransferMetrics(
                    bytesTransferred,
                    bodyDuration,
                    stream.WasBandwidthLimited);
                if (Logger.IsEnabled(LogLevel.Debug))
                {
                    var rate = bodyDuration.TotalSeconds > 0 ? bytesTransferred / bodyDuration.TotalSeconds : 0;
                    var finalLimit = stream.BandwidthLimit;
                    Logger.LogDebug(
                        "HTTP transfer complete: {url} => {destination}, wireBytes={bytes}, resumedFrom={offset}, " +
                        "elapsedMs={elapsedMs:0.###}, bytesPerSecond={rate:0}, initialLimitBytesPerSecond={initialLimit}, " +
                        "finalLimitBytesPerSecond={finalLimit}, bandwidthLimited={bandwidthLimited}",
                        requestUrl.ToString(), destinationFilename, bytesTransferred, resumeFrom,
                        bodyDuration.TotalMilliseconds, rate, limit,
                        finalLimit == ThrottledStream.Infinite ? 0 : finalLimit,
                        stream.WasBandwidthLimited);
                }
                var completion = downloadPipeline is null
                    ? Task.CompletedTask
                    : downloadPipeline.CompleteAsync();
                return new DownloadTransferResult(metrics, completion);
            }
        }
        catch (Exception ex)
        {
            try
            {
                if (downloadPipeline is not null)
                    await downloadPipeline.AbortAsync(ex).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    var preservePartial = allowResume && ShouldPreservePartialDownload(ex, ct);

                    if (preservePartial)
                    {
                        Logger.LogDebug("Preserving partial download for {url} after failure ({type})", SanitizeDirectUrl(requestUrl.ToString()), ex.GetType().Name);
                    }

                    if (!preservePartial && !string.IsNullOrEmpty(destinationFilename))
                        TryDeleteDownloadArtifacts(destinationFilename);
                }
                catch
                {
                    // ignore
                }
            }

            throw;
        }
        finally
        {
            try
            {
                progress.Flush();
                if (stream != null)
                {
                    _activeDownloadStreams.TryRemove(stream, out _);
                    await stream.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                response?.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    internal static bool IsWireEntityTag(EntityTagHeaderValue? entityTag)
    {
        var tag = entityTag?.Tag;
        return entityTag is { IsWeak: false }
            && tag is { Length: 78 }
            && tag.StartsWith("\"wire-blake3-", StringComparison.Ordinal)
            && tag[^1] == '"'
            && tag[13..^1].All(Uri.IsHexDigit);
    }

    internal static bool ShouldPreservePartialDownload(Exception exception, CancellationToken token)
        => !token.IsCancellationRequested
            && exception is TimeoutException or OperationCanceledException or HttpRequestException or IOException;

    private static void ValidateDownloadResponse(HttpResponseMessage response, long offset, string? savedTag)
    {
        var headers = response.Content.Headers;
        var valid = headers.ContentEncoding.Count <= 1
            && headers.ContentEncoding.All(value => string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, LightlessFiles.FileFormatAscf, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, LightlessFiles.FileFormatWrappedLz4, StringComparison.OrdinalIgnoreCase));
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var range = headers.ContentRange;
            valid = valid
                && offset > 0
                && savedTag is not null
                && IsWireEntityTag(response.Headers.ETag)
                && string.Equals(savedTag, response.Headers.ETag!.ToString(), StringComparison.Ordinal)
                && range is { HasRange: true, HasLength: true }
                && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
                && range.From == offset
                && range.Length > offset
                && range.To == range.Length - 1
                && (!headers.ContentLength.HasValue || headers.ContentLength == range.Length - offset)
                && !string.Equals(headers.ContentType?.MediaType, "multipart/byteranges", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            valid = valid && response.StatusCode == HttpStatusCode.OK && headers.ContentRange is null;
        }

        if (!valid)
            throw new HttpRequestException("Download response does not match the requested representation and byte range.", null, response.StatusCode);
    }

    internal static long? GetResponseTotalBytes(HttpResponseMessage response, long resumeFrom)
    {
        var rangedLength = response.Content.Headers.ContentRange?.Length;
        if (rangedLength is > 0)
            return rangedLength.Value;

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is not > 0)
            return null;

        return response.StatusCode == HttpStatusCode.PartialContent
            ? checked(resumeFrom + contentLength.Value)
            : contentLength.Value;
    }

    private Task StartCompletedDownloadConsumer(
        string path,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? consumer,
        CancellationToken token)
    {
        return consumer is null
            ? Task.CompletedTask
            : ConsumeCompletedDownloadAsync(path, consumer, token);
    }

    private async Task ConsumeCompletedDownloadAsync(
        string path,
        Func<ProgressiveFileReadStream, CancellationToken, Task> consumer,
        CancellationToken token)
    {
        var pipeline = new ProgressiveDownloadPipeline(path, new FileInfo(path).Length,
            consumer, _downloadDecodeLimiter.AcquireContextAsync, token);
        await pipeline.CompleteAsync().ConfigureAwait(false);
    }

    private async Task WaitForDownloadReady(
        DownloadSession session,
        string statusKey,
        List<DownloadFileTransfer> downloadFileTransfer,
        Guid requestId,
        CancellationToken downloadCt)
    {
        var waitTimer = System.Diagnostics.Stopwatch.StartNew();
        var ready = false;
        try
        {
            var readySignal = _orchestrator.WaitForDownloadReadyAsync(requestId, downloadCt);
            while (true)
            {
                downloadCt.ThrowIfCancellationRequested();

                if (readySignal.IsCompletedSuccessfully || _orchestrator.IsDownloadReady(requestId))
                {
                    ready = true;
                    break;
                }

                if (waitTimer.Elapsed >= _queueReadyTimeout)
                {
                    throw new TimeoutException($"Queue readiness timed out after {_queueReadyTimeout} for request {requestId}.");
                }

                using var resp = await SendQueueRequestAsync(
                    session,
                    statusKey,
                    HttpMethod.Post,
                    LightlessFiles.RequestCheckQueueFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                    downloadFileTransfer,
                    downloadCt).ConfigureAwait(false);

                resp.EnsureSuccessStatusCode();

                var body = (await resp.Content.ReadAsStringAsync(downloadCt).ConfigureAwait(false)).Trim();
                if (string.Equals(body, "true", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("\"ready\":true", StringComparison.OrdinalIgnoreCase))
                {
                    ready = true;
                    break;
                }

                var remaining = _queueReadyTimeout - waitTimer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException($"Queue readiness timed out after {_queueReadyTimeout} for request {requestId}.");
                }

                var pollDelay = remaining < _queueReadyFallbackPollInterval ? remaining : _queueReadyFallbackPollInterval;
                try
                {
                    await readySignal.WaitAsync(pollDelay, downloadCt).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // not ready yet, run the HTTP fallback check on the next iteration
                }
            }
        }
        finally
        {
            _orchestrator.ClearDownloadRequest(requestId);

            if (!ready)
            {
                // Tell the server we've given up
                _ = TryCancelQueueRequestAsync(session, downloadFileTransfer, requestId);
            }
        }
    }

    private async Task TryCancelQueueRequestAsync(
        DownloadSession session,
        List<DownloadFileTransfer> downloadFileTransfer,
        Guid requestId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var resp = await _orchestrator.SendRequestAsync(
                session.Connection,
                HttpMethod.Get,
                LightlessFiles.RequestCancelFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Best-effort cancel of queue request {requestId} failed", requestId);
        }
    }

    private async Task<DownloadConsumerCompletion> DownloadQueuedBlockFileAsync(
        DownloadSession session,
        string statusKey,
        Guid requestId,
        List<DownloadFileTransfer> transfers,
        string tempPath,
        DownloadProgress progress,
        Func<ProgressiveFileReadStream, CancellationToken, Task> streamConsumer,
        CancellationToken ct)
    {
        const int maxQueueGetAttempts = 2;
        var currentRequestId = requestId;
        for (var attempt = 1; attempt <= maxQueueGetAttempts; attempt++)
        {
            try
            {
                return await DownloadQueuedBlockFileAttemptAsync(
                        session,
                        statusKey,
                        currentRequestId,
                        transfers,
                        tempPath,
                        progress,
                        streamConsumer,
                        ct)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && attempt < maxQueueGetAttempts)
            {
                progress.BeginAttempt(0);
                Logger.LogInformation(
                    ex,
                    "Queued download request {requestId} for {count} files expired before download; requesting a new queue slot.",
                    currentRequestId,
                    transfers.Count);

                using var requestIdResponse = await SendQueueRequestAsync(
                    session,
                    statusKey,
                    HttpMethod.Post,
                    LightlessFiles.RequestEnqueueFullPath(
                        transfers[0].DownloadUri,
                        GetPreferredDownloadFormat(session.Connection)),
                    transfers,
                    ct).ConfigureAwait(false);

                currentRequestId = await ReadRequestIdResponseAsync(requestIdResponse, transfers.Count, ct)
                    .ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Queued download attempts ended without a result.");
    }

    private async Task<DownloadConsumerCompletion> DownloadQueuedBlockFileAttemptAsync(
        DownloadSession session,
        string statusKey,
        Guid requestId,
        List<DownloadFileTransfer> transfers,
        string tempPath,
        DownloadProgress progress,
        Func<ProgressiveFileReadStream, CancellationToken, Task> streamConsumer,
        CancellationToken ct)
    {
        Logger.LogDebug("GUID {requestId} on server {uri} for files {files}",
            requestId, transfers[0].DownloadUri, string.Join(", ", transfers.Select(c => c.Hash)));

        // Hold the download slot across the queue wait AND the download. Once a queue slot is ready for download,
        // the server will only wait 5s for us to start - so if the slots are all already-occupied, we can easily
        // blow past that and end up missing our shot to download.
        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        Task consumerCompletion;
        await using (var downloadSlot = await AcquireSlotAsync(session, ct).ConfigureAwait(false))
        {
            SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);
            await WaitForDownloadReady(session, statusKey, transfers, requestId, ct).ConfigureAwait(false);

            SetStatus(session, statusKey, DownloadStatus.Downloading);

            var requestUrl = LightlessFiles.CacheGetFullPath(
                transfers[0].DownloadUri,
                requestId,
                GetPreferredDownloadFormat(session.Connection));
            var transfer = await DownloadFileThrottled(
                    requestUrl,
                    tempPath,
                    progress,
                    downloadSlot,
                    MungeBuffer,
                    ct,
                    connection: session.Connection,
                    authenticate: true,
                    allowResume: false,
                    slowSettings: BuildSlowDownloadSettings(),
                    reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                    streamConsumer: streamConsumer)
                .ConfigureAwait(false);
            consumerCompletion = transfer.ConsumerCompletion;
        }

        return new DownloadConsumerCompletion(consumerCompletion);
    }

    private async Task DecompressBlockStreamAsync(
        DownloadSession session,
        string downloadStatusKey,
        ProgressiveFileReadStream fileBlockStream,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var decompressProfile = OperationTimingProfile.MeasureCurrent("download.batch.decompress");
        BeginProcessing(session, downloadStatusKey);
        var failed = false;

        try
        {
            var blockReader = new QueuedBlockStreamReader(fileBlockStream, QueuedBlockStreamReader.XorMask);
            while (await blockReader.ReadNextAsync(ct).ConfigureAwait(false) is { } header)
            {
                var (fileHash, fileLengthBytes) = header;
                var payloadStart = blockReader.Position;

                try
                {
                    if (!session.OwnedDownloads.ContainsKey(fileHash))
                    {
                        await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (!replacementLookup.TryGetValue(fileHash, out var repl))
                    {
                        failed = true;
                        Logger.LogWarning("{dlName}: No replacement mapping for {fileHash}", downloadLabel, fileHash);
                        CompleteOwnedDownload(session, fileHash, false);
                        await blockReader.DrainEntryAsync(payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    var filePath = _fileDbManager.GetCacheFilePath(fileHash, repl.Extension);
                    Logger.LogTrace("{dlName}: Decompressing {file}:{len} => {dest}", downloadLabel, fileHash, fileLengthBytes, filePath);

                    var persisted = await DecodeAndPersistQueuedBlockEntryAsync(
                        session,
                        fileHash,
                        blockReader,
                        fileLengthBytes,
                        filePath,
                        repl,
                        textureOptimization,
                        rawSizeLookup,
                        downloadLabel,
                        encodedFormat,
                        new DownloadAscfDecodeScheduler(fileBlockStream, payloadStart, _downloadDecodeLimiter),
                        ct,
                        skipDecimation).ConfigureAwait(false);
                    if (persisted)
                        CompleteOwnedDownload(session, fileHash, true);
                    else
                    {
                        failed = true;
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                }
                catch (EndOfStreamException)
                {
                    failed = true;
                    Logger.LogWarning("{dlName}: Failure to extract file {fileHash}, stream ended prematurely", downloadLabel, fileHash);
                    CompleteOwnedDownload(session, fileHash, false);
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed = true;
                    RecordDownloadFailure(session, e);
                    await TryDrainBlockEntryAsync(blockReader, payloadStart, fileLengthBytes, ct).ConfigureAwait(false);
                    Logger.LogWarning(e, "{dlName}: Error during decompression", downloadLabel);
                    CompleteOwnedDownload(session, fileHash, false);
                }
                finally
                {
                    MarkFileProcessed(session, downloadStatusKey);
                }
            }
        }
        catch (EndOfStreamException)
        {
            failed = true;
            Logger.LogDebug("{dlName}: Failure to extract file header data, stream ended", downloadLabel);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(session, downloadStatusKey, DownloadStatus.Cancelled);
            throw;
        }
        catch (Exception ex)
        {
            failed = true;
            RecordDownloadFailure(session, ex);
            Logger.LogError(ex, "{dlName}: Error during block file read", downloadLabel);
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                if (session.Status.TryGetValue(downloadStatusKey, out var status)
                    && status.ProcessedFiles < status.TotalFiles)
                {
                    failed = true;
                }

                SetStatus(session, downloadStatusKey, failed ? DownloadStatus.Failed : DownloadStatus.Completed);
            }
        }
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryAsync(
        DownloadSession session,
        string fileHash,
        Stream fileBlockStream,
        long fileLengthBytes,
        string filePath,
        (string Extension, string GamePath) replacement,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        EncodedFileFormat encodedFormat,
        IAscfStreamDecodeScheduler scheduler,
        CancellationToken ct,
        bool skipDecimation)
    {
        var stagingPath = CreateCacheStagingPath(fileHash);
        try
        {
            ClientAscfCodec.DecodedFile decoded;
            using (OperationTimingProfile.MeasureCurrent("download.batch.decode_file"))
            {
                decoded = await ClientAscfCodec
                    .DecodeBlockPayloadToFileAsync(
                        fileBlockStream,
                        fileLengthBytes,
                        stagingPath,
                        fileHash,
                        MungeBuffer,
                        encodedFormat,
                        scheduler,
                        ct)
                    .ConfigureAwait(false);
            }

            if (!ValidateQueuedDecodedSize(fileHash, decoded.RawSize, rawSizeLookup, downloadLabel))
            {
                return false;
            }

            return await PersistFileToStorageAsync(
                session,
                fileHash,
                stagingPath,
                filePath,
                replacement,
                textureOptimization,
                skipDecimation,
                ct,
                decoded.VerifiedHash).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteCacheFile(stagingPath);
        }
    }

    private bool ValidateQueuedDecodedSize(
        string fileHash,
        long actualRawSize,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel)
    {
        if (!rawSizeLookup.TryGetValue(fileHash, out var expectedRawSize)
            || expectedRawSize <= 0
            || actualRawSize == expectedRawSize)
        {
            return true;
        }

        Logger.LogWarning(
            "{dlName}: Decompressed size mismatch for {fileHash} (expected {expected}, got {actual})",
            downloadLabel,
            fileHash,
            expectedRawSize,
            actualRawSize);
        return false;
    }

    private static async Task TryDrainBlockEntryAsync(
        QueuedBlockStreamReader stream,
        long payloadStart,
        long payloadLength,
        CancellationToken token)
    {
        try
        {
            await stream.DrainEntryAsync(payloadStart, payloadLength, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // keep the original extraction error
        }
    }

    internal async Task<DownloadPreparationResult> PrepareDownloadsAsync(
        GameObjectHandler? gameObjectHandler,
        IReadOnlyList<FileReplacementData> fileReplacement,
        IReadOnlyDictionary<string, DownloadFileTransfer> knownTransfersByHash,
        CancellationToken ct,
        string? ownerUid = null,
        bool allowTextureDownscale = true,
        IReadOnlySet<string>? originalTextureHashes = null)
    {
        if (IsBlacklisted(ownerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", ownerUid);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.WaitForStateChange,
                DownloadPreparationWaitReason.MetadataUnavailable,
                [],
                [],
                GetDownloadStateVersion(),
                null);
        }

        var objectName = gameObjectHandler?.Name ?? "Unknown";
        if (fileReplacement.Count == 0)
        {
            Logger.LogDebug("{dlName}: No file replacements provided", objectName);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [],
                GetDownloadStateVersion(),
                null);
        }

        HashSet<string> hashes = new(StringComparer.OrdinalIgnoreCase);
        using (LightlessProfiler.Measure(ProfileZone.DownloadHashCollection))
        {
            foreach (var replacement in fileReplacement)
            {
                if (replacement != null && !string.IsNullOrWhiteSpace(replacement.Hash))
                {
                    hashes.Add(replacement.Hash);
                }
            }
        }

        if (hashes.Count == 0)
        {
            Logger.LogDebug("{dlName}: No valid hashes to download", objectName);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [],
                GetDownloadStateVersion(),
                null);
        }

        FileTransferConnection connection = _orchestrator.GetConnection();
        Dictionary<string, DownloadFileTransfer> transfers = new(hashes.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DownloadFileTransfer> fetchedTransfers = new(StringComparer.OrdinalIgnoreCase);
        List<string> missingHashes = new(hashes.Count);
        var xubc7TextureHashes = ShouldRequestXubc7DerivedMetadata(connection)
            ? BuildXubc7TextureOnlyHashSet(fileReplacement)
            : null;
        if (originalTextureHashes is not null)
            xubc7TextureHashes?.ExceptWith(originalTextureHashes);
        var xubc7OutputPolicies = _textureDownloadOptimizationService.ResolveXubc7OutputPolicies(
            fileReplacement, allowTextureDownscale, originalTextureHashes);
        var shouldResolvePending = false;
        var ownerTransferHits = 0;

        using (LightlessProfiler.Measure(ProfileZone.DownloadCacheLookup))
        {
            foreach (var hash in hashes)
            {
                if (knownTransfersByHash.TryGetValue(hash, out var knownTransfer))
                {
                    transfers[hash] = knownTransfer;
                }
            }

            ownerTransferHits = AddKnownTransfersForOwner(ownerUid, hashes, transfers);
            if (ownerTransferHits > 0)
            {
                Interlocked.Add(ref _ownerTransferReuseHits, ownerTransferHits);
            }

            foreach (var hash in hashes)
            {
                if (transfers.ContainsKey(hash))
                {
                    continue;
                }

                if (_fileDbManager.HasUsableCacheEntryByHash(hash))
                {
                    shouldResolvePending = true;
                    continue;
                }

                if (xubc7TextureHashes is not null
                    && xubc7TextureHashes.Contains(hash)
                    && _textureDerivedCacheService.HasUsableXubc7Texture(hash, xubc7OutputPolicies[hash]))
                {
                    shouldResolvePending = true;
                    continue;
                }

                missingHashes.Add(hash);
            }
        }

        if (missingHashes.Count > 0)
        {
            var metadata = await CollectDownloadMetadataAsync(connection, missingHashes, xubc7TextureHashes, ct)
                .ConfigureAwait(false);
            if (metadata.AddedForbidden)
            {
                shouldResolvePending = true;
            }

            foreach (var (hash, transfer) in metadata.TransfersByHash)
            {
                transfers[hash] = transfer;
                fetchedTransfers[hash] = transfer;
            }
        }

        if (ownerTransferHits > 0 && Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "{dlName}: Reused {OwnerTransferHits} transfer descriptors from active owner download state.",
                objectName,
                ownerTransferHits);
        }

        if (transfers.Count > 0)
        {
            if (ownerTransferHits == transfers.Count
                && fetchedTransfers.Count == 0
                && IsDownloadingFor(ownerUid))
            {
                return new DownloadPreparationResult(
                    DownloadPreparationDisposition.WaitForStateChange,
                    DownloadPreparationWaitReason.DownloadInProgress,
                    [],
                    [],
                    GetDownloadStateVersion(),
                    connection);
            }

            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ExecuteTransfers,
                DownloadPreparationWaitReason.None,
                [.. transfers.Values],
                [.. fetchedTransfers.Values],
                GetDownloadStateVersion(),
                connection)
            {
                Xubc7OutputPolicies = xubc7OutputPolicies,
                OriginalTextureHashes = originalTextureHashes,
            };
        }

        if (shouldResolvePending)
        {
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [.. fetchedTransfers.Values],
                GetDownloadStateVersion(),
                connection);
        }

        var waitReason = IsDownloadingFor(ownerUid)
            ? DownloadPreparationWaitReason.DownloadInProgress
            : DownloadPreparationWaitReason.MetadataUnavailable;

        return new DownloadPreparationResult(
            DownloadPreparationDisposition.WaitForStateChange,
            waitReason,
            [],
            [.. fetchedTransfers.Values],
            GetDownloadStateVersion(),
            connection);
    }

    private async Task<(Dictionary<string, DownloadFileTransfer> TransfersByHash, bool AddedForbidden)> CollectDownloadMetadataAsync(
        FileTransferConnection connection,
        IReadOnlyList<string> missingHashes,
        IReadOnlySet<string>? xubc7TextureHashes,
        CancellationToken ct)
    {
        if (missingHashes.Count == 0)
        {
            return (new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase), false);
        }

        Dictionary<string, DownloadFileTransfer> transfers = new(missingHashes.Count, StringComparer.OrdinalIgnoreCase);
        List<(string Hash, DownloadMetadataClaim Claim)> ownedHashes = new(missingHashes.Count);
        List<(string Hash, DownloadMetadataClaim Claim)> ownedDerivedHashes = new(missingHashes.Count);
        List<(string Hash, Task<DownloadFileDto?> Completion)> joinedRequests = [];
        var addedForbidden = false;
        var cacheHits = 0;
        var joinedCount = 0;
        var fetchedCount = 0;

        HashSet<string> uniqueMissingHashes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var hash in missingHashes)
        {
            if (string.IsNullOrWhiteSpace(hash) || !uniqueMissingHashes.Add(hash))
            {
                continue;
            }

            var requestDerivedMetadata = xubc7TextureHashes?.Contains(hash) == true;
            var metadataCacheKey = BuildDownloadMetadataCacheKey(connection, hash, requestDerivedMetadata);

            if (TryGetCachedDownloadMetadata(metadataCacheKey, out var cachedDto))
            {
                cacheHits++;
                ConsumeMetadataDto(connection, cachedDto, transfers, ref addedForbidden);
                continue;
            }

            var claim = CreateMetadataClaim(metadataCacheKey);
            if (claim.IsOwner)
            {
                if (requestDerivedMetadata)
                {
                    ownedDerivedHashes.Add((hash, claim));
                }
                else
                {
                    ownedHashes.Add((hash, claim));
                }
                continue;
            }

            joinedCount++;
            joinedRequests.Add((hash, claim.Completion));
        }

        if (ownedHashes.Count > 0)
        {
            var result = await FetchOwnedDownloadMetadataAsync(
                    connection, ownedHashes, requestDerivedMetadata: false, transfers, ct)
                .ConfigureAwait(false);
            fetchedCount += result.FetchedCount;
            addedForbidden |= result.AddedForbidden;
        }

        if (ownedDerivedHashes.Count > 0)
        {
            var result = await FetchOwnedDownloadMetadataAsync(
                    connection, ownedDerivedHashes, requestDerivedMetadata: true, transfers, ct)
                .ConfigureAwait(false);
            fetchedCount += result.FetchedCount;
            addedForbidden |= result.AddedForbidden;
        }

        if (joinedRequests.Count > 0)
        {
            Task<DownloadFileDto?>[] completions = new Task<DownloadFileDto?>[joinedRequests.Count];
            for (var i = 0; i < joinedRequests.Count; i++)
            {
                completions[i] = joinedRequests[i].Completion;
            }

            var joinedDtos = await Task.WhenAll(completions).WaitAsync(ct).ConfigureAwait(false);
            foreach (var dto in joinedDtos)
            {
                ConsumeMetadataDto(connection, dto, transfers, ref addedForbidden);
            }
        }

        if (cacheHits > 0)
        {
            Interlocked.Add(ref _metadataCacheHits, cacheHits);
        }

        if (joinedCount > 0)
        {
            Interlocked.Add(ref _metadataJoinedRequests, joinedCount);
        }

        if (fetchedCount > 0)
        {
            Interlocked.Add(ref _metadataFetchedRequests, fetchedCount);
        }

        if ((cacheHits > 0 || joinedCount > 0 || fetchedCount > 0) && Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "Download metadata summary: cacheHits={CacheHits}, joined={Joined}, fetched={Fetched}, requested={Requested}",
                cacheHits,
                joinedCount,
                fetchedCount,
                missingHashes.Count);
        }

        if (addedForbidden)
        {
            SignalDownloadStateChanged();
        }

        return (transfers, addedForbidden);
    }

    private async Task<(int FetchedCount, bool AddedForbidden)> FetchOwnedDownloadMetadataAsync(
        FileTransferConnection connection,
        List<(string Hash, DownloadMetadataClaim Claim)> ownedHashes,
        bool requestDerivedMetadata,
        Dictionary<string, DownloadFileTransfer> transfers,
        CancellationToken ct)
    {
        Dictionary<string, DownloadFileDto> fetchedDtosByHash = new(StringComparer.OrdinalIgnoreCase);
        var addedForbidden = false;
        try
        {
            var fetchedDtos = await FilesGetSizes(
                    connection,
                    ownedHashes.Select(static owned => owned.Hash).ToList(),
                    ct,
                    requestDerivedMetadata: requestDerivedMetadata)
                .ConfigureAwait(false);
            List<string>? zeroSizeHashes = null;
            foreach (var dto in fetchedDtos)
            {
                if (string.IsNullOrWhiteSpace(dto.Hash) || fetchedDtosByHash.ContainsKey(dto.Hash))
                {
                    continue;
                }

                fetchedDtosByHash.Add(dto.Hash, dto);
                if (dto.Size <= 0)
                {
                    zeroSizeHashes ??= [];
                    zeroSizeHashes.Add(dto.Hash);
                }
            }

            if (zeroSizeHashes is { Count: > 0 })
            {
                Logger.LogDebug("Files with size 0 or less: {files}", string.Join(", ", zeroSizeHashes));
            }
        }
        finally
        {
            foreach (var (hash, claim) in ownedHashes)
            {
                var cacheKey = BuildDownloadMetadataCacheKey(connection, hash, requestDerivedMetadata);
                fetchedDtosByHash.TryGetValue(hash, out var dto);
                if (dto is not null && claim.Operation is { } operation)
                {
                    CacheDownloadMetadata(cacheKey, dto, operation.Generation);
                }

                CompleteDownloadMetadata(cacheKey, claim, dto);
            }
        }

        var fetchedCount = 0;
        foreach (var dto in fetchedDtosByHash.Values)
        {
            fetchedCount++;
            ConsumeMetadataDto(connection, dto, transfers, ref addedForbidden);
        }

        return (fetchedCount, addedForbidden);
    }

    private long SignalDownloadStateChanged()
    {
        var nextVersion = Interlocked.Increment(ref _downloadStateVersion);
        var previous = Interlocked.Exchange(ref _downloadStateChanged, CreateDownloadStateChangeSource());
        previous.TrySetResult(nextVersion);
        return nextVersion;
    }

    private sealed record BatchChunk(string HostKey, string StatusKey, List<DownloadFileTransfer> Items);

    private static IEnumerable<List<T>> ChunkList<T>(List<T> items, int chunkSize)
    {
        for (int i = 0; i < items.Count; i += chunkSize)
            yield return items.GetRange(i, Math.Min(chunkSize, items.Count - i));
    }

    private async Task DownloadFilesInternal(DownloadSession session, List<FileReplacementData> fileReplacement, CancellationToken ct, bool skipDownscale, bool skipDecimation)
    {
        var objectName = session.ObjectName;

        var allowDirectDownloads = ShouldUseDirectDownloads();
        var replacementLookup = BuildReplacementLookup(fileReplacement);
        var textureOptimization = _textureDownloadOptimizationService.CreateSession(
            fileReplacement,
            !skipDownscale,
            session.OptimizationPriority,
            session.Xubc7OutputPolicies);
        var rawSizeLookup = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        foreach (var download in session.Downloads)
        {
            if (string.IsNullOrWhiteSpace(download.Hash))
            {
                continue;
            }

            if (!rawSizeLookup.TryGetValue(download.Hash, out var existing) || existing <= 0)
            {
                rawSizeLookup[download.Hash] = download.TotalRaw;
            }
        }

        var directDownloads = new List<DownloadFileTransfer>();
        var batchDownloads = new List<DownloadFileTransfer>();

        foreach (var download in session.Downloads)
        {
            if (allowDirectDownloads && HasDirectDownloadCandidate(download))
                directDownloads.Add(download);
            else
                batchDownloads.Add(download);
        }

        foreach (var download in directDownloads)
        {
            if (session.CanUseXubc7Derived(download.Hash)
                && replacementLookup.TryGetValue(download.Hash, out var replacement)
                && ShouldUseXubc7DerivedDirect(session.Connection, download, replacement, out _))
                session.Xubc7DerivedDownloadHashes.Add(download.Hash);
        }

        if (Logger.IsEnabled(LogLevel.Debug) && directDownloads.Count > 0)
        {
            var withHas = directDownloads.Count(d => d.HasFileDirectUrls.Count > 0);
            var withPull = directDownloads.Count(d => d.PullThroughDirectUrls.Count > 0);
            var withoutCandidates = directDownloads.Count(d => d.HasFileDirectUrls.Count == 0 && d.PullThroughDirectUrls.Count == 0);
            var totalHas = directDownloads.Sum(d => d.HasFileDirectUrls.Count);
            var totalPull = directDownloads.Sum(d => d.PullThroughDirectUrls.Count);

            Logger.LogDebug(
                "{dlName}: Direct download candidate summary: direct={direct}, withHas={withHas}, withPull={withPull}, noCandidates={without}, totalHasUrls={totalHas}, totalPullUrls={totalPull}",
                objectName, directDownloads.Count, withHas, withPull, withoutCandidates, totalHas, totalPull);

            if (withoutCandidates > 0)
            {
                const int maxLogs = 5;
                foreach (var entry in directDownloads
                    .Where(d => d.HasFileDirectUrls.Count == 0 && d.PullThroughDirectUrls.Count == 0)
                    .Take(maxLogs))
                {
                    Logger.LogDebug(
                        "{hash}: Direct download has no shard candidate lists; using CDN url {url}",
                        entry.Hash,
                        SanitizeDirectUrl(entry.DirectDownloadUrl ?? string.Empty));
                }

                if (withoutCandidates > maxLogs)
                {
                    Logger.LogDebug("{dlName}: {count} additional direct downloads without candidate lists", objectName, withoutCandidates - maxLogs);
                }
            }
        }

        session.OwnedDownloads.Clear();
        var waitingHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var waitTasks = new List<Task<DownloadExecutionResult>>();
        var claims = new Dictionary<string, DownloadClaim>(StringComparer.OrdinalIgnoreCase);

        DownloadClaim GetClaim(string hash)
        {
            if (!claims.TryGetValue(hash, out var claim))
            {
                claim = _downloadDeduplicator.Claim(session.GetDownloadClaimKey(hash));
                claims[hash] = claim;
            }

            return claim;
        }

        List<DownloadFileTransfer> FilterOwned(List<DownloadFileTransfer> downloads)
        {
            if (downloads.Count == 0)
            {
                return downloads;
            }

            var owned = new List<DownloadFileTransfer>(downloads.Count);
            foreach (var download in downloads)
            {
                if (string.IsNullOrWhiteSpace(download.Hash))
                {
                    continue;
                }

                var claim = GetClaim(download.Hash);
                if (claim.IsOwner)
                {
                    session.OwnedDownloads.TryAdd(download.Hash, claim);
                    if (replacementLookup.TryGetValue(download.Hash, out var replacement)
                        && !string.IsNullOrWhiteSpace(replacement.Extension)
                        && session.OwnedDownloadExtensions.TryAdd(download.Hash, replacement.Extension))
                    {
                        _assetReadinessService.MarkInFlight(download.Hash, replacement.Extension);
                    }

                    owned.Add(download);
                }
                else if (waitingHashes.Add(download.Hash))
                {
                    waitTasks.Add(claim.Completion);
                }
            }

            return owned;
        }

        directDownloads = FilterOwned(directDownloads);
        batchDownloads = FilterOwned(batchDownloads);
        session.ExpectedStorageBytes = StorageCapacityPolicy.EstimateDownloadWorkingSet(
            directDownloads.Concat(batchDownloads)
                .Select(static download => (download.Total, download.TotalRaw)));
        IDisposable? storageReservation = null;
        if (session.ExpectedStorageBytes > 0
            && !_storageCapacity.TryReserve(session.ExpectedStorageBytes, out storageReservation))
        {
            Logger.LogWarning(
                "Download blocked because storage capacity is insufficient ({requiredBytes} estimated bytes)",
                session.ExpectedStorageBytes);
            session.RecordFailure(DownloadExecutionFailureKind.StorageUnavailable);
            ClearDownload(session);
            return;
        }

        using var storageReservationScope = storageReservation;
        OrderDirectDownloadsBySize(
            directDownloads,
            download => GetExpectedDirectDownloadSize(session, download, replacementLookup));

        if (waitTasks.Count > 0)
        {
            Logger.LogDebug("{dlName}: {count} files already downloading elsewhere; waiting for completion.", objectName, waitTasks.Count);
        }

        // Chunk per host so we can fill all slots
        var slots = TransferConcurrencyLimits.ClampParallelDownloads(_configService.Current.ParallelDownloads);

        var batchChunks = batchDownloads
            .GroupBy(f => $"{f.DownloadUri.Host}:{f.DownloadUri.Port}", StringComparer.Ordinal)
            .SelectMany(g =>
            {
                var list = g.ToList();
                var chunkCount = Math.Min(slots, Math.Max(1, list.Count));
                var chunkSize = (int)Math.Ceiling(list.Count / (double)chunkCount);

                return ChunkList(list, chunkSize)
                    .Select((chunk, index) => new BatchChunk(g.Key, $"{g.Key}#{index + 1}", chunk));
            })
            .ToArray();

        // init statuses
        session.Status.Clear();
        session.Progress.Clear();

        // direct downloads and batch downloads tracked separately
        foreach (var d in directDownloads)
        {
            session.Status[GetDirectDownloadStatusKey(d)] = new FileDownloadStatus(session.Progress)
            {
                DownloadStatus = DownloadStatus.WaitingForSlot,
                TotalBytes = GetExpectedDirectDownloadSize(session, d, replacementLookup),
                TotalFiles = 1,
                TransferredBytes = 0,
                TransferredFiles = 0
            };
        }

        foreach (var chunk in batchChunks)
        {
            session.Status[chunk.StatusKey] = new FileDownloadStatus(session.Progress)
            {
                DownloadStatus = DownloadStatus.WaitingForQueue,
                TotalBytes = chunk.Items.Sum(x => x.Total),
                TotalFiles = chunk.Items.Count,
                TransferredBytes = 0,
                TransferredFiles = 0
            };
        }

        if (directDownloads.Count > 0 || batchChunks.Length > 0)
        {
            Logger.LogInformation("Downloading {direct} files directly, and {batchtotal} queued in {chunks} chunks.",
                directDownloads.Count, batchDownloads.Count, batchChunks.Length);
        }

        if (!string.IsNullOrWhiteSpace(session.SessionKey))
            Mediator.Publish(new DownloadStartedMessage(session.SessionKey, session.Handler, session.ObjectName, session.Status, session.Progress, session.OwnerUid));

        // allow some extra workers so downloads can continue while earlier items decompress.
        var workerDop = Math.Clamp(
            slots * 2,
            2,
            TransferConcurrencyLimits.MaxParallelDownloads);
        var decompressionTasks = new TrackedTaskCollection();

        // batch downloads
        Task batchTask = batchChunks.Length == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(batchChunks, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (chunk, token) => await ProcessBatchChunkAsync(session, chunk, replacementLookup, textureOptimization, rawSizeLookup, decompressionTasks, token, skipDecimation).ConfigureAwait(false));

        // direct downloads
        Task directTask = directDownloads.Count == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(directDownloads, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (d, token) => await ProcessDirectAsync(session, d, replacementLookup, textureOptimization, decompressionTasks, token, skipDecimation).ConfigureAwait(false));

        Task<DownloadExecutionResult[]> dedupWaitTask = waitTasks.Count == 0
            ? Task.FromResult(Array.Empty<DownloadExecutionResult>())
            : Task.WhenAll(waitTasks);

        try
        {
            try
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.transfer"))
                {
                    await Task.WhenAll(batchTask, directTask).ConfigureAwait(false);
                }
            }
            finally
            {
                using (OperationTimingProfile.MeasureCurrent("download.manager.decompression_wait"))
                {
                    await WaitForAllTasksAsync(decompressionTasks).ConfigureAwait(false);
                }
            }

            DownloadExecutionResult[] dedupResults;
            using (OperationTimingProfile.MeasureCurrent("download.manager.dedup_wait"))
            {
                dedupResults = await dedupWaitTask.WaitAsync(ct).ConfigureAwait(false);
            }

            foreach (var result in dedupResults)
            {
                session.RecordFailure(result.FailureKind);
            }

            if (dedupResults.Any(static result => !result.NoFailureRecorded))
            {
                Logger.LogWarning("{dlName}: One or more shared downloads failed; missing files may remain.", objectName);
            }
        }
        finally
        {
            textureOptimization.Flush(ct);
        }

        Logger.LogDebug("Download end: {id}", objectName);
        ClearDownload(session);
    }

    private async Task ProcessBatchChunkAsync(
        DownloadSession session,
        BatchChunk chunk,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        TextureDownloadOptimizationSession textureOptimization,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        TrackedTaskCollection decompressionTasks,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var batchProfile = OperationTimingProfile.MeasureCurrent("download.batch.total");
        var statusKey = chunk.StatusKey;
        // enqueue (no slot)
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

        Guid requestId;
        using (OperationTimingProfile.MeasureCurrent("download.batch.queue_request"))
        {
            using var requestIdResponse = await SendQueueRequestAsync(
                session,
                statusKey,
                HttpMethod.Post,
                LightlessFiles.RequestEnqueueFullPath(
                    chunk.Items[0].DownloadUri,
                    GetPreferredDownloadFormat(session.Connection)),
                chunk.Items,
                ct).ConfigureAwait(false);

            requestId = await ReadRequestIdResponseAsync(requestIdResponse, chunk.Items.Count, ct).ConfigureAwait(false);
        }

        var blockFile = _fileDbManager.GetDownloadArtifactPath(requestId.ToString("N"), "blk");
        var fi = new FileInfo(blockFile);
        var encodedFormat = session.Connection.Capabilities.SupportsAscfDownload
            ? EncodedFileFormat.Ascf
            : EncodedFileFormat.WrappedLz4;

        var decompressionQueued = false;

        try
        {
            // download (with slot)
            var progress = CreateDownloadProgress(session, statusKey);

            // Download slot held on get
            DownloadConsumerCompletion decompression;
            using (OperationTimingProfile.MeasureCurrent("download.batch.transfer"))
            {
                decompression = await DownloadQueuedBlockFileAsync(
                        session,
                        statusKey,
                        requestId,
                        chunk.Items,
                        blockFile,
                        progress,
                        async (stream, token) =>
                        {
                            await DecompressBlockStreamAsync(
                                    session,
                                    statusKey,
                                    stream,
                                    replacementLookup,
                                    textureOptimization,
                                    rawSizeLookup,
                                    fi.Name,
                                    encodedFormat,
                                    token,
                                    skipDecimation)
                                .ConfigureAwait(false);
                        },
                        ct)
                    .ConfigureAwait(false);
            }

            MarkTransferredFiles(session, statusKey, chunk.Items.Count);
            decompressionTasks.Add(ObserveQueuedBlockCompletionAsync(
                decompression.Completion,
                session,
                chunk.Items,
                blockFile));
            decompressionQueued = true;
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedSuccess();
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("{dlName}: Detected cancellation of download, partially extracting files for {id}", fi.Name, requestId);
            SetStatus(session, statusKey, DownloadStatus.Cancelled);
        }
        catch (Exception ex)
        {
            RecordDownloadFailure(session, ex);
            Logger.LogWarning(ex, "{dlName}: Error during batch chunk processing", fi.Name);
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedFailure(item.Hash, ex.GetType().Name, ex.Message);
            SetStatus(session, statusKey, DownloadStatus.Failed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                TryDeleteCacheFile(blockFile);
                if (session.Status.TryGetValue(statusKey, out var status)
                    && status.DownloadStatus is not (DownloadStatus.Failed or DownloadStatus.Cancelled))
                {
                    status.DownloadStatus = DownloadStatus.Failed;
                }
                foreach (var item in chunk.Items)
                {
                    if (!string.IsNullOrWhiteSpace(item.Hash))
                    {
                        CompleteOwnedDownload(session, item.Hash, false);
                    }
                }
            }
        }
    }

    private async Task<DownloadConsumerCompletion> DownloadDirectWithShardFailoverAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        string statusKey,
        string tempFilename,
        DownloadProgress progress,
        CancellationToken ct,
        Func<ProgressiveFileReadStream, CancellationToken, Task>? streamConsumer = null)
    {
        using var directTransferProfile = OperationTimingProfile.MeasureCurrent("download.direct.transfer");
        var hasCandidates = BuildCandidates(directDownload.HasFileDirectUrls);
        var pullCandidates = BuildCandidates(directDownload.PullThroughDirectUrls);
        var slowSettings = BuildSlowDownloadSettings();
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Exception? lastFailure = null;

        long GetLocalPartialLength()
        {
            try
            {
                var fi = new FileInfo(tempFilename);
                return fi.Exists ? fi.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        async Task<DirectDownloadResumeState> PrepareResumeAsync()
        {
            var partialLength = GetLocalPartialLength();
            if (partialLength <= 0)
            {
                return DirectDownloadResumeState.Restart;
            }

            if (!string.Equals(
                    GetPreferredDownloadFormat(session.Connection),
                    LightlessFiles.FileFormatAscf,
                    StringComparison.Ordinal))
            {
                return DirectDownloadResumeState.Resume(partialLength);
            }

            return await TryPrepareAscfResumeStateAsync(
                    tempFilename,
                    partialLength,
                    directDownload.Hash,
                    ct)
                .ConfigureAwait(false);
        }

        async Task<DownloadConsumerCompletion?> TryCandidatesAsync(List<ShardDownloadCandidate> candidates, string sourceName, int? maxAttempts = null)
        {
            var ordered = OrderCandidatesByHealth(candidates);

            var attempts = 0;
            foreach (var candidate in ordered)
            {
                if (maxAttempts.HasValue && attempts >= maxAttempts.Value)
                    break;

                if (!attempted.Add(candidate.DirectUrl))
                    continue;

                attempts++;

                var requestUri = WithPreferredDirectDownloadFormat(session.Connection, new Uri(candidate.DirectUrl));

                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                var resume = await PrepareResumeAsync().ConfigureAwait(false);
                progress.BeginAttempt(resume.Offset);

                if (resume.IsComplete)
                {
                    progress.CompleteAttempt(resume.Offset);
                    Logger.LogDebug(
                        "{hash}: Reusing complete ASCF direct download temp file from {url} ({bytes} bytes)",
                        directDownload.Hash,
                        SanitizeDirectUrl(candidate.DirectUrl),
                        resume.Offset);
                    return new DownloadConsumerCompletion(StartCompletedDownloadConsumer(tempFilename, streamConsumer, ct));
                }

                try
                {
                    DownloadTransferResult transfer;
                    await using (var downloadSlot = new DownloadSlotLease(_orchestrator, session.Id, session.Priority))
                    {
                        transfer = await DownloadFileThrottled(
                                requestUri,
                                tempFilename,
                                progress,
                                downloadSlot,
                                callback: null,
                                ct,
                                connection: session.Connection,
                                authenticate: false,
                                allowResume: true,
                                slowSettings: slowSettings,
                                resumeFromOverride: resume.Offset,
                                reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                                streamConsumer: streamConsumer)
                            .ConfigureAwait(false);
                    }

                    RecordHostSuccess(candidate.DirectUrl, transfer.Metrics);
                    _sessionStats.RecordDirectSuccess(transfer.Metrics.BytesTransferred, null);
                    return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
                }
                catch (Exception ex)
                {
                    if (!ShouldRecordDirectDownloadFailure(ex, ct))
                        throw;

                    lastFailure = ex;
                    if (ShouldRecordShardFailure(ex, ct))
                    {
                        RecordHostFailure(candidate.DirectUrl, ex);
                    }
                    _sessionStats.RecordDirectFailure(directDownload.Hash, candidate.DirectUrl, ex.GetType().Name, ex.Message);

                    if (!ShouldRetryDirectDownloadOnAnotherShard(ex, ct))
                    {
                        Logger.LogDebug(
                            "{hash}: Direct download not retryable (source={source}, url={url}, exception={type})",
                            directDownload.Hash,
                            sourceName,
                            SanitizeDirectUrl(candidate.DirectUrl),
                            ex.GetType().Name);
                        throw;
                    }

                    Logger.LogWarning("{hash}: Direct download failed from {url} ({reason}), trying another shard.", directDownload.Hash, SanitizeDirectUrl(candidate.DirectUrl), ex.Message);
                }
            }

            return null;
        }

        var seedPercent = GetPullThroughSeedPercent(hasCandidates.Count, pullCandidates.Count);
        if (seedPercent > 0 && Random.Shared.Next(100) < seedPercent)
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug(
                    "{hash}: Seeding pull-through shard ({percent}%), candidates={candidates}",
                    directDownload.Hash,
                    seedPercent,
                    FormatCandidateScores(pullCandidates, maxItems: 3));
            }
            var completion = await TryCandidatesAsync(pullCandidates, "pull-through-seed", maxAttempts: 1).ConfigureAwait(false);
            if (completion is not null)
                return completion.Value;
        }

        if (hasCandidates.Count > 0)
        {
            var completion = await TryCandidatesAsync(hasCandidates, "has-file").ConfigureAwait(false);
            if (completion is not null)
                return completion.Value;
        }

        if (pullCandidates.Count > 0)
        {
            var completion = await TryCandidatesAsync(pullCandidates, "pull-through").ConfigureAwait(false);
            if (completion is not null)
                return completion.Value;
        }

        var hadShardCandidates = hasCandidates.Count > 0 || pullCandidates.Count > 0;
        var directUrlFallback = directDownload.DirectDownloadUrl;
        if (!string.IsNullOrWhiteSpace(directUrlFallback))
        {
            Logger.LogDebug(
                hadShardCandidates
                    ? "{hash}: Shard candidates exhausted; falling back to CDN url {url}"
                    : "{hash}: No shard candidates; falling back to CDN url {url}",
                directDownload.Hash,
                SanitizeDirectUrl(directUrlFallback));
            var avoidHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                try
                {
                    var requestUri = WithPreferredDirectDownloadFormat(
                        session.Connection,
                        new Uri(directUrlFallback));

                    SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                    var resume = await PrepareResumeAsync().ConfigureAwait(false);
                    progress.BeginAttempt(resume.Offset);

                    if (resume.IsComplete)
                    {
                        progress.CompleteAttempt(resume.Offset);
                        Logger.LogDebug(
                            "{hash}: Reusing complete ASCF direct download temp file from {url} ({bytes} bytes)",
                            directDownload.Hash,
                            SanitizeDirectUrl(directUrlFallback),
                            resume.Offset);
                        return new DownloadConsumerCompletion(StartCompletedDownloadConsumer(tempFilename, streamConsumer, ct));
                    }

                    DownloadTransferResult transfer;
                    await using (var downloadSlot = new DownloadSlotLease(_orchestrator, session.Id, session.Priority))
                    {
                        Logger.LogDebug("Beginning direct download of {hash} from {url}", directDownload.Hash, directUrlFallback);

                        transfer = await DownloadFileThrottled(
                                requestUri,
                                tempFilename,
                                progress,
                                downloadSlot,
                                callback: null,
                                ct,
                                connection: session.Connection,
                                authenticate: false,
                                allowResume: true,
                                slowSettings: slowSettings,
                                resumeFromOverride: resume.Offset,
                                reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                                streamConsumer: streamConsumer)
                            .ConfigureAwait(false);
                    }

                    RecordHostSuccess(directUrlFallback, transfer.Metrics);
                    _sessionStats.RecordDirectSuccess(transfer.Metrics.BytesTransferred, null);
                    return new DownloadConsumerCompletion(transfer.ConsumerCompletion);
                }
                catch (Exception ex)
                {
                    if (!ShouldRecordDirectDownloadFailure(ex, ct))
                        throw;

                    if (ShouldRecordShardFailure(ex, ct))
                    {
                        RecordHostFailure(directUrlFallback, ex);
                    }
                    _sessionStats.RecordDirectFailure(directDownload.Hash, directUrlFallback, ex.GetType().Name, ex.Message);

                    if (!ShouldRetryDirectDownloadOnAnotherShard(ex, ct))
                    {
                        Logger.LogDebug(
                            "{hash}: Direct download not retryable (fallback url={url}, exception={type})",
                            directDownload.Hash,
                            SanitizeDirectUrl(directUrlFallback),
                            ex.GetType().Name);
                        throw;
                    }

                    Logger.LogWarning("{hash}: Direct download failed from {url} ({reason}), trying another shard.", directDownload.Hash, SanitizeDirectUrl(directUrlFallback), ex.Message);

                    if (!await TrySwitchDirectDownloadAsync(
                            session.Connection,
                            directDownload,
                            avoidHosts,
                            ct).ConfigureAwait(false))
                        throw;

                    directUrlFallback = directDownload.DirectDownloadUrl;
                    if (string.IsNullOrWhiteSpace(directUrlFallback))
                        throw;
                }
            }
        }

        if (lastFailure != null)
            throw lastFailure;

        throw new InvalidDataException("No direct download candidates were available.");
    }

    private async Task<bool> TryProcessXubc7DerivedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        (string Extension, string GamePath) replacement,
        string statusKey,
        DownloadProgress progress,
        CancellationToken ct,
        TextureDownloadOptimizationSession textureOptimization)
    {
        using var derivedProfile = OperationTimingProfile.MeasureCurrent("download.direct.derived");
        if (!session.CanUseXubc7Derived(directDownload.Hash)
            || !ShouldUseXubc7DerivedDirect(
                session.Connection,
                directDownload,
                replacement,
                out var derivedFile))
        {
            return false;
        }

        var candidates = BuildCandidates(derivedFile.DirectUrls);
        if (candidates.Count == 0)
        {
            progress.BeginAttempt(0, directDownload.Total);
            return false;
        }

        progress.BeginAttempt(0, derivedFile.Size);
        var tempFilename = _fileDbManager.GetDownloadArtifactPath(
            $"{directDownload.Hash}.{Guid.NewGuid():N}",
            "xubc7.ascf.bin");
        var slowSettings = BuildSlowDownloadSettings();
        Exception? lastFailure = null;
        var completed = false;

        foreach (var candidate in OrderCandidatesByHealth(candidates))
        {
            ct.ThrowIfCancellationRequested();
            progress.BeginAttempt(0, derivedFile.Size);

            var requestUri = new Uri(candidate.DirectUrl);
            try
            {
                string? derivedPath = null;
                DownloadTransferResult transfer;
                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await using (var downloadSlot = new DownloadSlotLease(_orchestrator, session.Id, session.Priority))
                {
                    transfer = await DownloadFileThrottled(
                            requestUri,
                            tempFilename,
                            progress,
                            downloadSlot,
                            callback: null,
                            ct,
                            connection: session.Connection,
                            authenticate: false,
                            allowResume: false,
                            slowSettings: slowSettings,
                            reportServerBackoff: wait => ReportServerBackoff(session, statusKey, wait),
                            streamConsumer: async (encodedStream, token) =>
                            {
                                BeginProcessing(session, statusKey);
                                using var processingProfile =
                                    OperationTimingProfile.MeasureCurrent("download.xubc7.process");
                                derivedPath = await _textureDerivedCacheService
                                    .TryPersistDownloadedXubc7Async(
                                        directDownload.Hash,
                                        encodedStream,
                                        derivedFile.Profile,
                                        session.GetXubc7OutputPolicy(directDownload.Hash),
                                        token,
                                        encodedStream is ProgressiveFileReadStream source
                                            ? new DownloadAscfDecodeScheduler(source, 0, _downloadDecodeLimiter)
                                            : null,
                                        derivedFile.Size)
                                    .ConfigureAwait(false);
                            })
                        .ConfigureAwait(false);
                }

                using (OperationTimingProfile.MeasureCurrent("download.xubc7.consumer_completion_wait"))
                {
                    await transfer.ConsumerCompletion.ConfigureAwait(false);
                }
                var bytes = File.Exists(tempFilename) ? new FileInfo(tempFilename).Length : 0;
                if (bytes != derivedFile.Size)
                {
                    throw new InvalidDataException(
                        $"{directDownload.Hash}: XUBC7 derived download size mismatch (expected {derivedFile.Size}, got {bytes}).");
                }

                if (string.IsNullOrWhiteSpace(derivedPath))
                {
                    throw new InvalidDataException($"{directDownload.Hash}: XUBC7 derived texture could not be persisted.");
                }

                textureOptimization.ScheduleDerivedTexture(directDownload.Hash, derivedPath, ct, "derived direct");

                RecordHostSuccess(candidate.DirectUrl, transfer.Metrics);
                _sessionStats.RecordDirectSuccess(transfer.Metrics.BytesTransferred, null);
                CompleteOwnedDownload(session, directDownload.Hash, true);
                MarkTransferredFiles(session, statusKey, 1);
                MarkFileProcessed(session, statusKey);
                SetStatus(session, statusKey, DownloadStatus.Completed);
                var canonicalBytes = directDownload.Total;
                var sizeDeltaPercent = canonicalBytes > 0
                    ? (1.0 - bytes / (double)canonicalBytes) * 100.0
                    : 0.0;
                Logger.LogDebug(
                    "{hash}: XUBC7 derived download completed from {host} (wireBytes={wireBytes}, canonicalBytes={canonicalBytes}, sizeDelta={sizeDeltaPercent:F1}%).",
                    directDownload.Hash,
                    requestUri.Host,
                    bytes,
                    canonicalBytes,
                    sizeDeltaPercent);
                completed = true;
                TryDeleteDownloadArtifacts(tempFilename);

                if (completed)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteDownloadArtifacts(tempFilename);
                SetStatus(session, statusKey, DownloadStatus.Cancelled);
                throw;
            }
            catch (Exception ex)
            {
                lastFailure = ex;
                if (StorageFailureClassifier.IsDiskFull(ex))
                {
                    RecordDownloadFailure(session, ex);
                    TryDeleteDownloadArtifacts(tempFilename);
                    throw;
                }

                if (ShouldRecordShardFailure(ex, ct))
                {
                    RecordHostFailure(candidate.DirectUrl, ex);
                }
                _sessionStats.RecordDirectFailure(directDownload.Hash, candidate.DirectUrl, ex.GetType().Name, ex.Message);
                TryDeleteDownloadArtifacts(tempFilename);

                Logger.LogInformation(
                    ex,
                    "{hash}: XUBC7 derived direct download failed from {url}; trying canonical download.",
                    directDownload.Hash,
                    SanitizeDirectUrl(candidate.DirectUrl));
            }
        }

        if (completed)
        {
            return true;
        }

        if (lastFailure is not null)
        {
            Logger.LogDebug(lastFailure, "{hash}: All XUBC7 derived direct candidates failed.", directDownload.Hash);
        }

        progress.BeginAttempt(0, directDownload.Total);
        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        return false;
    }

    private static bool HasDirectDownloadCandidate(DownloadFileTransfer download)
        => !string.IsNullOrEmpty(download.DirectDownloadUrl)
            || download.DerivedFiles.Any(static derived =>
                derived.Size > 0
                && string.Equals(derived.Kind, LightlessFiles.Derived_Xubc7, StringComparison.OrdinalIgnoreCase)
                && derived.DirectUrls is { Count: > 0 });

    internal static void OrderDirectDownloadsBySize(
        List<DownloadFileTransfer> downloads,
        Func<DownloadFileTransfer, long> getExpectedSize)
    {
        downloads.Sort((left, right) =>
        {
            var sizeComparison = getExpectedSize(right).CompareTo(getExpectedSize(left));
            return sizeComparison != 0
                ? sizeComparison
                : StringComparer.OrdinalIgnoreCase.Compare(left.Hash, right.Hash);
        });
    }

    private long GetExpectedDirectDownloadSize(
        DownloadSession session,
        DownloadFileTransfer download,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup)
    {
        return session.CanUseXubc7Derived(download.Hash)
            && replacementLookup.TryGetValue(download.Hash, out var replacement)
            && ShouldUseXubc7DerivedDirect(session.Connection, download, replacement, out var derivedFile)
                ? derivedFile.Size
                : download.Total;
    }

    private bool ShouldUseXubc7DerivedDirect(
        FileTransferConnection connection,
        DownloadFileTransfer directDownload,
        (string Extension, string GamePath) replacement,
        out DownloadFileDerivedDto derivedFile)
    {
        derivedFile = null!;
        if (!ShouldRequestXubc7DerivedMetadata(connection) || !IsTextureReplacement(replacement))
        {
            return false;
        }

        var profile = GetXubc7DerivedProfile(connection);
        derivedFile = directDownload.FindDerivedFile(LightlessFiles.Derived_Xubc7, profile)
            ?? directDownload.FindDerivedFile(LightlessFiles.Derived_Xubc7, string.Empty)!;
        return derivedFile is not null
            && derivedFile.Size > 0
            && derivedFile.DirectUrls is { Count: > 0 };
    }

    private static bool IsTextureReplacement((string Extension, string GamePath) replacement)
        => AssetPathClassifier.IsTexturePath(replacement.GamePath)
            || replacement.Extension.TrimStart('.').Equals("tex", StringComparison.OrdinalIgnoreCase);

    private async Task ProcessDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        TextureDownloadOptimizationSession textureOptimization,
        TrackedTaskCollection decompressionTasks,
        CancellationToken ct,
        bool skipDecimation)
    {
        using var directProfile = OperationTimingProfile.MeasureCurrent("download.direct.total");
        var directStatusKey = GetDirectDownloadStatusKey(directDownload);
        if (!ShouldUseDirectDownloads())
        {
            Logger.LogWarning("{hash}: Direct download not usable (direct disabled); failing.", directDownload.Hash);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            return;
        }

        if (!replacementLookup.TryGetValue(directDownload.Hash, out var repl))
        {
            Logger.LogWarning("{hash}: No replacement data found for direct download.", directDownload.Hash);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            return;
        }

        var progress = CreateDownloadProgress(session, directStatusKey);
        if (await TryProcessXubc7DerivedDirectAsync(
                session,
                directDownload,
                repl,
                directStatusKey,
                progress,
                ct,
                textureOptimization).ConfigureAwait(false))
        {
            return;
        }

        if (string.IsNullOrEmpty(directDownload.DirectDownloadUrl))
        {
            Logger.LogWarning("{hash}: Direct download not usable (no canonical URL); failing.", directDownload.Hash);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
            return;
        }

        var tempFilename = _fileDbManager.GetDownloadArtifactPath(
            directDownload.Hash,
            GetDirectDownloadTempExtension(session.Connection));
        var decompressionQueued = false;
        var preservePartial = false;

        try
        {
            var finalFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, repl.Extension);
            if (session.Connection.Capabilities.SupportsAscfDownload)
            {
                var streamCompletion = await DownloadDirectWithShardFailoverAsync(
                        session,
                        directDownload,
                        directStatusKey,
                        tempFilename,
                        progress,
                        ct,
                        (encodedStream, token) => DecodeAndPersistStreamedDirectAsync(
                            session,
                            directDownload,
                            directStatusKey,
                            encodedStream,
                            finalFilename,
                            repl,
                            textureOptimization,
                            skipDecimation,
                            token))
                    .ConfigureAwait(false);

                var observedCompletion = ObserveStreamedDirectCompletionAsync(
                    streamCompletion.Completion,
                    session,
                    directDownload,
                    directStatusKey,
                    tempFilename,
                    ct);
                decompressionTasks.Add(observedCompletion);
                decompressionQueued = true;
                return;
            }

            await DownloadDirectWithShardFailoverAsync(
                    session,
                    directDownload,
                    directStatusKey,
                    tempFilename,
                    progress,
                    ct)
                .ConfigureAwait(false);

            BeginProcessing(session, directStatusKey);
            var decodePersisted = false;
            _ = EnqueueTaskWithFailureHandler(
                decompressionTasks,
                async token =>
                {
                    var stagingFilename = CreateCacheStagingPath(directDownload.Hash);
                    try
                    {
                        ClientAscfCodec.DecodedFile decodedFile;
                        await using (await _downloadDecodeLimiter.AcquireContextAsync(token).ConfigureAwait(false))
                        await using (await _downloadDecodeLimiter.AcquireAsync(token).ConfigureAwait(false))
                        {
                            using var decodeProfile = OperationTimingProfile.MeasureCurrent("download.direct.decode");
                            decodedFile = await ClientAscfCodec
                                .DecodeDownloadToFileAsync(tempFilename, stagingFilename, directDownload.Hash, token)
                                .ConfigureAwait(false);
                        }

                        ValidateDecodedDirect(directDownload, decodedFile);
                        await PersistDecodedDirectAsync(
                            session,
                            directDownload,
                            directStatusKey,
                            stagingFilename,
                            finalFilename,
                            repl,
                            textureOptimization,
                            skipDecimation,
                            decodedFile,
                            token).ConfigureAwait(false);
                        decodePersisted = true;
                    }
                    finally
                    {
                        TryDeleteCacheFile(stagingFilename);
                    }
                },
                async (ex, token) =>
                {
                    RecordDownloadFailure(session, ex);
                    Logger.LogWarning(ex, "{hash}: Direct download decode/persist failed.", directDownload.Hash);
                    SetStatus(session, directStatusKey, DownloadStatus.Failed);
                },
                ct,
                () =>
                {
                    TryDeleteDownloadArtifacts(tempFilename);
                    CompleteOwnedDownload(session, directDownload.Hash, decodePersisted);
                });
            decompressionQueued = true;
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
                Logger.LogDebug("{hash}: Direct download cancelled by caller, discarding file.", directDownload.Hash);
            else
                Logger.LogWarning(ex, "{hash}: Direct download cancelled unexpectedly.", directDownload.Hash);

            preservePartial = ShouldPreservePartialDownload(ex, ct);
            SetStatus(session, directStatusKey, DownloadStatus.Cancelled);
        }
        catch (Exception ex)
        {
            RecordDownloadFailure(session, ex);
            if (IsExpectedDownloadFailure(ex))
            {
                Logger.LogWarning("{hash}: Direct download unavailable: {reason}", directDownload.Hash, ex.Message);
                // Throttle for "expected" failures, so they don't spam-retry for thigns like a 404
                try { await Task.Delay(DownloadBackoff.JitteredFloor(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            else
            {
                Logger.LogWarning(ex, "{hash}: Direct download failed.", directDownload.Hash);
            }
            preservePartial = ShouldPreservePartialDownload(ex, ct);
            SetStatus(session, directStatusKey, DownloadStatus.Failed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                if (!preservePartial)
                    TryDeleteDownloadArtifacts(tempFilename);
                CompleteOwnedDownload(session, directDownload.Hash, false);
            }
        }
    }

    private async Task ObserveQueuedBlockCompletionAsync(
        Task completion,
        DownloadSession session,
        IReadOnlyList<DownloadFileTransfer> transfers,
        string blockFile)
    {
        try
        {
            using (OperationTimingProfile.MeasureCurrent("download.batch.decompress_task"))
            {
                await completion.ConfigureAwait(false);
            }
        }
        finally
        {
            TryDeleteCacheFile(blockFile);
            foreach (var item in transfers)
            {
                if (!string.IsNullOrWhiteSpace(item.Hash))
                {
                    CompleteOwnedDownload(session, item.Hash, false);
                }
            }
        }
    }

    private async Task DecodeAndPersistStreamedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        ProgressiveFileReadStream encodedStream,
        string finalFilename,
        (string Extension, string GamePath) replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        CancellationToken token)
    {
        BeginProcessing(session, statusKey);
        var stagingFilename = CreateCacheStagingPath(download.Hash);

        try
        {
            ClientAscfCodec.DecodedFile decodedFile;
            using (OperationTimingProfile.MeasureCurrent("download.direct.decode_stream"))
            {
                decodedFile = await ClientAscfCodec
                    .DecodeAscfDownloadStreamToFileAsync(encodedStream, stagingFilename, download.Hash,
                        new DownloadAscfDecodeScheduler(encodedStream, 0, _downloadDecodeLimiter), token)
                    .ConfigureAwait(false);
            }

            ValidateDecodedDirect(download, decodedFile);
            await PersistDecodedDirectAsync(
                session,
                download,
                statusKey,
                stagingFilename,
                finalFilename,
                replacement,
                textureOptimization,
                skipDecimation,
                decodedFile,
                token).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteCacheFile(stagingFilename);
        }
    }

    private async Task PersistDecodedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        string stagingFilename,
        string finalFilename,
        (string Extension, string GamePath) replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        ClientAscfCodec.DecodedFile decodedFile,
        CancellationToken token)
    {
        var persisted = await PersistFileToStorageAsync(
            session,
            download.Hash,
            stagingFilename,
            finalFilename,
            replacement,
            textureOptimization,
            skipDecimation,
            token,
            decodedFile.VerifiedHash).ConfigureAwait(false);

        if (!persisted)
            throw new InvalidDataException($"{download.Hash}: Direct download failed persistence validation.");

        MarkTransferredFiles(session, statusKey, 1);
        MarkFileProcessed(session, statusKey);
        SetStatus(session, statusKey, DownloadStatus.Completed);
        Logger.LogDebug("Finished direct download of {hash}.", download.Hash);
    }

    private static void ValidateDecodedDirect(
        DownloadFileTransfer download,
        ClientAscfCodec.DecodedFile decodedFile)
    {
        if (download.TotalRaw > 0 && decodedFile.RawSize != download.TotalRaw)
        {
            throw new InvalidDataException(
                $"{download.Hash}: Decompressed size mismatch (expected {download.TotalRaw}, got {decodedFile.RawSize})");
        }
    }

    private async Task ObserveStreamedDirectCompletionAsync(
        Task completion,
        DownloadSession session,
        DownloadFileTransfer download,
        string statusKey,
        string tempFilename,
        CancellationToken token)
    {
        var completed = false;
        try
        {
            await completion.ConfigureAwait(false);
            completed = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            RecordDownloadFailure(session, ex);
            Logger.LogWarning(ex, "{hash}: Streamed direct download decode/persist failed.", download.Hash);
            SetStatus(session, statusKey, DownloadStatus.Failed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetStatus(session, statusKey, DownloadStatus.Cancelled);
            throw;
        }
        finally
        {
            TryDeleteDownloadArtifacts(tempFilename);
            CompleteOwnedDownload(session, download.Hash, completed);
        }
    }

    internal static string GetDirectDownloadStatusKey(DownloadFileTransfer download)
        => $"direct:{download.Hash}";

    private async Task<bool> TrySwitchDirectDownloadAsync(
        FileTransferConnection connection,
        DownloadFileTransfer directDownload,
        HashSet<string> avoidHosts,
        CancellationToken ct)
    {
        var currentUrl = directDownload.DirectDownloadUrl;
        AddAvoidHosts(avoidHosts, currentUrl);
        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug(
                "{hash}: Direct download avoid hosts: {hosts}",
                directDownload.Hash,
                string.Join(", ", avoidHosts));
        }

        var results = await FilesGetSizes(connection, [directDownload.Hash], ct, avoidHosts).ConfigureAwait(false);
        var dto = results.FirstOrDefault();
        if (dto == null)
        {
            Logger.LogDebug("{hash}: No download info returned while switching direct download", directDownload.Hash);
            return false;
        }
        if (dto.IsForbidden || !dto.FileExists || string.IsNullOrWhiteSpace(dto.CDNDownloadUrl))
        {
            Logger.LogDebug(
                "{hash}: Direct download switch unavailable (forbidden={forbidden}, exists={exists}, urlEmpty={empty})",
                directDownload.Hash,
                dto.IsForbidden,
                dto.FileExists,
                string.IsNullOrWhiteSpace(dto.CDNDownloadUrl));
            return false;
        }

        if (string.Equals(dto.CDNDownloadUrl, currentUrl, StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogDebug("{hash}: Direct download switch returned the same URL", directDownload.Hash);
            return false;
        }

        directDownload.UpdateFromDto(dto);
        AddAvoidHosts(avoidHosts, dto.CDNDownloadUrl);

        Logger.LogDebug(
            "{hash}: Switched direct download to {url} (has={hasCount}, pull={pullCount})",
            directDownload.Hash,
            SanitizeDirectUrl(dto.CDNDownloadUrl),
            dto.HasFileDirectUrls?.Count ?? 0,
            dto.PullThroughDirectUrls?.Count ?? 0);

        Logger.LogWarning("{hash}: Switching direct download shard from {oldUrl} to {newUrl}", directDownload.Hash, currentUrl, dto.CDNDownloadUrl);
        return true;
    }

    private static Uri AppendAvoidHostsToUri(Uri baseUri, IReadOnlyCollection<string>? avoidHosts)
    {
        if (avoidHosts == null || avoidHosts.Count == 0)
            return baseUri;

        var builder = new StringBuilder(baseUri.ToString());
        var separator = string.IsNullOrEmpty(baseUri.Query) ? '?' : '&';

        foreach (var host in avoidHosts)
        {
            if (string.IsNullOrWhiteSpace(host))
                continue;

            builder.Append(separator);
            builder.Append("avoidHost=");
            builder.Append(Uri.EscapeDataString(host));
            separator = '&';
        }

        return new Uri(builder.ToString());
    }

    internal async Task<List<DownloadFileDto>> FilesGetSizes(
        FileTransferConnection connection,
        List<string> hashes,
        CancellationToken ct,
        IReadOnlyCollection<string>? avoidHosts = null,
        bool requestDerivedMetadata = false)
    {
        using var response = await _orchestrator.SendJsonRequestAsync(
            connection,
            HttpMethod.Post,
            AppendAvoidHostsToUri(
                LightlessFiles.ServerFilesGetSizesFullPath(
                    connection.FilesServiceUri,
                    GetPreferredDownloadFormat(connection),
                    requestDerivedMetadata ? GetPreferredDerivedDownloadKind(connection) : null),
                avoidHosts),
            hashes,
            ct).ConfigureAwait(false);

        return await ReadJsonResponseAsync<List<DownloadFileDto>>(
            response,
            $"FilesGetSizes for {hashes.Count} hashes",
            ct).ConfigureAwait(false) ?? [];
    }

    private bool ShouldRequestXubc7DerivedMetadata()
        => _orchestrator.SupportsXubc7DerivedDownload
            && _textureDerivedCacheService.ShouldRequestXubc7Downloads;

    private string? GetPreferredDerivedDownloadKind(FileTransferConnection connection)
        => ShouldRequestXubc7DerivedMetadata(connection) ? LightlessFiles.Derived_Xubc7 : null;

    private bool ShouldRequestXubc7DerivedMetadata(FileTransferConnection connection)
        => connection.Capabilities.SupportsXubc7DerivedDownload
            && _textureDerivedCacheService.ShouldRequestXubc7Downloads;

    private static string GetXubc7DerivedProfile(FileTransferConnection connection)
        => connection.Capabilities.Xubc7DerivedProfile;

    internal static HashSet<string>? BuildXubc7TextureOnlyHashSet(
        IReadOnlyList<FileReplacementData> fileReplacement)
    {
        HashSet<string>? textureHashes = null;
        HashSet<string>? nonTextureHashes = null;
        foreach (var replacement in fileReplacement)
        {
            if (replacement == null || string.IsNullOrWhiteSpace(replacement.Hash))
            {
                continue;
            }

            var hasPath = false;
            var hasTexturePath = false;
            var hasNonTexturePath = false;
            foreach (var path in replacement.GamePaths ?? [])
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                hasPath = true;
                if (AssetPathClassifier.IsTexturePath(path))
                {
                    hasTexturePath = true;
                }
                else
                {
                    hasNonTexturePath = true;
                }
            }

            if (hasTexturePath)
            {
                textureHashes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                textureHashes.Add(replacement.Hash);
            }

            if (!hasPath || hasNonTexturePath)
            {
                nonTextureHashes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                nonTextureHashes.Add(replacement.Hash);
            }
        }

        if (textureHashes is null)
        {
            return null;
        }

        if (nonTextureHashes is not null)
        {
            textureHashes.ExceptWith(nonTextureHashes);
        }

        return textureHashes.Count == 0 ? null : textureHashes;
    }

    private async Task<Guid> ReadRequestIdResponseAsync(HttpResponseMessage response, int hashCount, CancellationToken ct)
    {
        var content = await ReadSuccessBodyAsync(response, $"RequestEnqueue for {hashCount} hashes", ct).ConfigureAwait(false);
        var requestIdText = content.Trim().Trim('"');
        if (Guid.TryParse(requestIdText, out var requestId))
        {
            return requestId;
        }

        var body = FileHttpResponseDiagnostics.TrimBody(content);
        Logger.LogWarning(
            "RequestEnqueue returned invalid request id for {count} hashes (status={status}, length={length}): {body}",
            hashCount,
            response.StatusCode,
            content.Length,
            body);
        throw new FormatException($"RequestEnqueue returned invalid request id for {hashCount} hashes: {body}");
    }

    private async Task<T?> ReadJsonResponseAsync<T>(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        var content = await ReadSuccessBodyAsync(response, operation, ct).ConfigureAwait(false);
        try
        {
            using var profile = LightlessProfiler.Measure(ProfileZone.DownloadResponseParse);
            return JsonSerializer.Deserialize<T>(content, _httpJsonOptions);
        }
        catch (JsonException ex)
        {
            var body = FileHttpResponseDiagnostics.TrimBody(content);
            Logger.LogWarning(
                ex,
                "{operation} returned unreadable payload (status={status}, length={length}): {body}",
                operation,
                response.StatusCode,
                content.Length,
                body);
            throw new JsonException(
                $"{operation} returned unreadable payload (status={response.StatusCode}, length={content.Length}): {body}",
                ex);
        }
    }

    private async Task<string> ReadSuccessBodyAsync(HttpResponseMessage response, string operation, CancellationToken ct)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(_noProgressTimeout);

        string content;
        try
        {
            content = await response.Content.ReadAsStringAsync(readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{operation} response stalled for {_noProgressTimeout}.", ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = FileHttpResponseDiagnostics.TrimBody(content);
            Logger.LogWarning(
                "{operation} returned HTTP {status}: {body}",
                operation,
                response.StatusCode,
                body);
            throw new HttpRequestException(
                $"{operation} returned HTTP {(int)response.StatusCode} ({response.StatusCode}): {body}",
                null,
                response.StatusCode);
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            return content;
        }

        Logger.LogWarning(
            "{operation} returned blank success body (status={status}, contentLength={contentLength})",
            operation,
            response.StatusCode,
            response.Content.Headers.ContentLength);
        throw new HttpRequestException($"{operation} returned blank success body");
    }

    private static DateTime GetRandomDayInThePast()
    {
        DateTime start = new(1995, 1, 1, 1, 1, 1, DateTimeKind.Local);
        int range = (DateTime.Today - start).Days;
        return start.AddDays(Random.Shared.Next(range));
    }

    private async Task<bool> PersistFileToStorageAsync(
        DownloadSession session,
        string fileHash,
        string stagingPath,
        string filePath,
        (string Extension, string GamePath) replacement,
        TextureDownloadOptimizationSession textureOptimization,
        bool skipDecimation,
        CancellationToken cancellationToken,
        string? validatedContentHash)
    {
        using var persistProfile = OperationTimingProfile.MeasureCurrent("download.persist");
        var persisted = false;

        try
        {
            string computedHash;
            try
            {
                computedHash = !string.IsNullOrWhiteSpace(validatedContentHash)
                    ? validatedContentHash
                    : await Crypto.ComputeFileHashAsync(
                        stagingPath,
                        Crypto.DetectAlgo(fileHash),
                        cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Error hashing downloaded file {file}", stagingPath);
                return false;
            }

            if (!string.Equals(computedHash, fileHash, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogError("Hash mismatch after download, got {hash}, expected {expectedHash}, deleting file",
                    computedHash, fileHash);
                return false;
            }

            using (OperationTimingProfile.MeasureCurrent("download.persist.compaction"))
            {
                await _fileCompactor
                    .CompactWrittenFileAsync(stagingPath, cancellationToken)
                    .ConfigureAwait(false);
            }

            await using (await _assetReadinessService
                .AcquireMutationLeaseAsync(fileHash, replacement.Extension, cancellationToken)
                .ConfigureAwait(false))
            {
                SetCacheFileTimestamps(stagingPath);
                using var cacheWrite = _fileDbManager.BeginManagedCacheWrite(filePath);
                File.Move(stagingPath, filePath, overwrite: true);

                using (LightlessProfiler.Measure(ProfileZone.DownloadRegistration))
                {
                    FileCacheEntity? entry;
                    using (LightlessProfiler.Measure(ProfileZone.DownloadCacheRegistration))
                    {
                        entry = _fileDbManager.CreateCacheEntryWithKnownHash(filePath, fileHash, computedHash);
                    }

                    if (entry != null && string.Equals(entry.Hash, fileHash, StringComparison.OrdinalIgnoreCase))
                    {
                        persisted = true;
                        using (LightlessProfiler.Measure(ProfileZone.DownloadTextureTracking))
                        {
                            textureOptimization.TrackStoredFile(fileHash, filePath, replacement.GamePath, cancellationToken);
                        }
                    }

                    if (!skipDecimation)
                    {
                        using (LightlessProfiler.Measure(ProfileZone.DownloadDecimationScheduling))
                        {
                            _modelDecimationService.TryScheduleDecimation(
                                fileHash,
                                filePath,
                                replacement.GamePath,
                                cancellationToken,
                                session.OptimizationPriority);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (StorageFailureClassifier.IsDiskFull(ex))
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error creating cache entry");
        }
        return persisted;
    }

    private void SetCacheFileTimestamps(string path)
    {
        using var profile = LightlessProfiler.Measure(ProfileZone.DownloadFileMetadata);
        try
        {
            FileInfo file = new(path);
            file.CreationTime = GetRandomDayInThePast();
            file.LastAccessTimeUtc = GetNextCacheAccessTimeUtc();
            file.LastWriteTime = GetRandomDayInThePast();
        }
        catch (Exception ex) when (ex is IOException
            or UnauthorizedAccessException
            or ArgumentOutOfRangeException
            or PlatformNotSupportedException)
        {
            Logger.LogDebug(ex, "Could not update cache file timestamps for {path}", path);
        }
    }

    private string CreateCacheStagingPath(string hash)
        => _fileDbManager.GetDownloadArtifactPath($"{hash}.{Guid.NewGuid():N}", "tmp");

    private static string GetDirectDownloadTempExtension(FileTransferConnection connection)
        => connection.Capabilities.SupportsAscfDownload ? "ascf.bin" : "lz4.bin";

    private static Task EnqueueTaskWithFailureHandler(
        TrackedTaskCollection tasks,
        Func<CancellationToken, Task> work,
        Func<Exception, CancellationToken, Task> onFailure,
        CancellationToken ct,
        Action? onCompleted = null)
    {
        var task = Task.Run(async () =>
        {
            try
            {
                Exception? failure = null;

                try
                {
                    ct.ThrowIfCancellationRequested();
                    await work(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failure = ex;
                }

                if (failure != null)
                {
                    await onFailure(failure, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                onCompleted?.Invoke();
            }
        });

        tasks.Add(task);
        return task;
    }

    private static async Task WaitForAllTasksAsync(TrackedTaskCollection tasks)
    {
        while (true)
        {
            var snapshot = tasks.Snapshot();
            if (snapshot.Length == 0)
            {
                return;
            }

            await Task.WhenAll(snapshot).ConfigureAwait(false);

            if (tasks.Count == snapshot.Length)
            {
                return;
            }
        }
    }

    private static DownloadProgress CreateDownloadProgress(DownloadSession session, string statusKey)
        => session.Status.TryGetValue(statusKey, out var status)
            ? new DownloadProgress(status)
            : throw new InvalidOperationException($"Missing download status for {statusKey}.");

    private sealed class TrackedTaskCollection
    {
        private readonly Lock _lock = new();
        private readonly List<Task> _tasks = [];

        public int Count
        {
            get
            {
                lock (_lock)
                {
                    return _tasks.Count;
                }
            }
        }

        public void Add(Task task)
        {
            lock (_lock)
            {
                _tasks.Add(task);
            }
        }

        public Task[] Snapshot()
        {
            lock (_lock)
            {
                return [.. _tasks];
            }
        }
    }

    internal sealed class DownloadProgress : IProgress<long>
    {
        internal const long ReportThreshold = 512 * 1024;
        private static readonly long DefaultReportIntervalTicks = System.Diagnostics.Stopwatch.Frequency / 20;

        private readonly FileDownloadStatus _status;
        private readonly long _reportIntervalTicks;
        private long _lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _pending;

        public DownloadProgress(FileDownloadStatus status, long? reportIntervalTicks = null)
        {
            _status = status;
            _reportIntervalTicks = reportIntervalTicks ?? DefaultReportIntervalTicks;
        }

        public void BeginAttempt(long transferredBytes, long? totalBytes = null)
        {
            Flush();
            _status.BeginTransfer(transferredBytes, totalBytes);
        }

        public void CompleteAttempt(long totalBytes)
        {
            Flush();
            _status.CompleteTransfer(totalBytes);
        }

        public void Report(long value)
        {
            if (value <= 0)
                return;

            _pending += value;
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_pending >= ReportThreshold || now - _lastReport >= _reportIntervalTicks)
                Flush(now);
        }

        public void Flush()
            => Flush(System.Diagnostics.Stopwatch.GetTimestamp());

        private void Flush(long now)
        {
            if (_pending == 0)
                return;

            _status.AddTransferredBytes(_pending);
            _pending = 0;
            _lastReport = now;
        }
    }
}
