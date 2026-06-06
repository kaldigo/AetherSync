using LightlessSync.API.Data;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.FileFormats.Ascf;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.PlayerData.Handlers;
using LightlessSync.Services;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ModelDecimation;
using LightlessSync.Services.TextureCompression;
using LightlessSync.Utils;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager : DisposableMediatorSubscriberBase
{
    private static readonly JsonSerializerOptions HttpJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly FileCompactor _fileCompactor;
    private readonly FileCacheManager _fileDbManager;
    private readonly BlacklistService? _blacklist;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly LightlessConfigService _configService;
    private readonly TextureDerivedCacheService _textureDerivedCacheService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly FileDownloadDeduplicator _downloadDeduplicator;
    private readonly AssetReadinessService _assetReadinessService;
    private readonly ConcurrentDictionary<string, CachedDownloadMetadata> _downloadMetadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<DownloadFileDto?>> _downloadMetadataInFlight = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, DownloadSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DownloadRequest>> _downloadQueues = new(StringComparer.Ordinal);
    private readonly TaskRegistry<string> _downloadQueueWaiters = new();
    private readonly ConcurrentDictionary<ThrottledStream, byte> _activeDownloadStreams;
    private readonly ShardHealthTracker _shardHealthTracker;
    private readonly DownloadSessionStats _sessionStats;
    private readonly Lock _forbiddenTransfersLock = new();
    private readonly Lock _ownerDownloadsLock = new();
    private readonly HashSet<string> _forbiddenTransferHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, OwnerDownloadState> _ownerDownloads = new(StringComparer.Ordinal);
    private long _downloadFinishedEventId;
    private long _downloadStateVersion;
    private TaskCompletionSource<long> _downloadStateChanged = CreateDownloadStateChangeSource();

    private volatile bool _disableDirectDownloads;
    private int _consecutiveDirectDownloadFailures;
    private bool _lastConfigDirectDownloadsState;
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QueueReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ThroughputWindow = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadMetadataCacheLifetime = TimeSpan.FromSeconds(20);
    private const long MinTrackedFileBytes = 1024 * 1024;
    private const long MinBytesPerSecondFloor = 1024 * 1024;
    private const int MaxQueuedInMemoryDecodeBytes = 64 * 1024 * 1024;
    private const int MaxConcurrentDecompressionTasks = 1;
    private const int MinPullThroughSeedPercent = 10;
    private const int MaxPullThroughSeedPercent = 30;
    private long _metadataCacheHits;
    private long _metadataJoinedRequests;
    private long _metadataFetchedRequests;
    private long _ownerTransferReuseHits;
    private long _lastAssignedCacheAccessTicks;

    private sealed record CachedDownloadMetadata(DownloadFileDto Dto, long ExpiresAtTicks);
    private readonly record struct DownloadMetadataClaim(bool IsOwner, Task<DownloadFileDto?> Completion);
    private readonly record struct DirectDownloadResumeState(long Offset, bool IsComplete)
    {
        public static DirectDownloadResumeState Restart => default;
        public static DirectDownloadResumeState Resume(long offset) => new(offset, IsComplete: false);
        public static DirectDownloadResumeState Complete(long encodedLength) => new(encodedLength, IsComplete: true);
    }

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
        FileCompactor fileCompactor,
        LightlessConfigService configService,
        TextureDerivedCacheService textureDerivedCacheService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        ShardHealthTracker shardHealthTracker,
        DownloadSessionStats sessionStats,
        FileDownloadDeduplicator downloadDeduplicator,
        AssetReadinessService assetReadinessService,
        BlacklistService? blacklist) : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _fileDbManager = fileCacheManager;
        _fileCompactor = fileCompactor;
        _configService = configService;
        _textureDerivedCacheService = textureDerivedCacheService;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _downloadDeduplicator = downloadDeduplicator;
        _assetReadinessService = assetReadinessService;
        _shardHealthTracker = shardHealthTracker;
        _sessionStats = sessionStats;
        _blacklist = blacklist;
        _activeDownloadStreams = new();
        _lastConfigDirectDownloadsState = _configService.Current.EnableDirectDownloads;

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
            _downloadDeduplicator.CompleteAll(false);
            foreach (var entry in _downloadMetadataInFlight.ToArray())
            {
                CompleteDownloadMetadata(entry.Key, null);
            }
        });
    }

    private bool IsBlacklisted(string? uid) => !string.IsNullOrWhiteSpace(uid) && _blacklist?.IsBlacklisted(uid) == true;
    public List<DownloadFileTransfer> CurrentDownloads => [.. _activeSessions.Values.SelectMany(s => s.Downloads)];
    public List<FileTransfer> ForbiddenTransfers => _orchestrator.ForbiddenTransfers;
    public bool IsReady => _orchestrator.IsInitialized;
    public bool IsDownloading => !_activeSessions.IsEmpty || _downloadQueues.Any(kvp => !kvp.Value.IsEmpty);
    public DownloadPreparationMetrics GetPreparationMetrics()
        => new(
            Volatile.Read(ref _metadataCacheHits),
            Volatile.Read(ref _metadataJoinedRequests),
            Volatile.Read(ref _metadataFetchedRequests),
            Volatile.Read(ref _ownerTransferReuseHits));

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        return new Dictionary<string, object?>
        {
            ["isDownloading"] = IsDownloading,
            ["currentDownloadCount"] = CurrentDownloads.Count,
            ["forbiddenTransferCount"] = ForbiddenTransfers.Count,
            ["directDownloadsConfigEnabled"] = _configService.Current.EnableDirectDownloads,
            ["directDownloadsDisabledByFailures"] = _disableDirectDownloads,
            ["consecutiveDirectDownloadFailures"] = _consecutiveDirectDownloadFailures,
            ["preferXuastcTextureDownloads"] = _configService.Current.PreferXuastcTextureDownloads,
            ["requestXuastcDerivedDownloads"] = ShouldRequestXuastcDerivedMetadata(),
            ["sessionStats"] = _sessionStats.GetDiagnosticInfo(),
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

        var delayTask = Task.Delay(timeout, ct);
        var completed = await Task.WhenAny(changedTask, delayTask).WaitAsync(ct).ConfigureAwait(false);
        if (completed == changedTask)
        {
            return true;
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

    private static DownloadMetadataClaim CreateMetadataClaim(
        ConcurrentDictionary<string, TaskCompletionSource<DownloadFileDto?>> inFlight,
        string hash)
    {
        var tcs = new TaskCompletionSource<DownloadFileDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var existing = inFlight.GetOrAdd(hash, tcs);
        return new DownloadMetadataClaim(ReferenceEquals(existing, tcs), existing.Task);
    }

    private string BuildDownloadMetadataCacheKey(string hash, bool requestDerivedMetadata)
        => requestDerivedMetadata ? $"{hash}|derived:xuastc:{_orchestrator.XuastcDerivedProfile}" : hash;

    private bool TryGetCachedDownloadMetadata(string cacheKey, out DownloadFileDto dto)
    {
        dto = null!;
        if (!_downloadMetadataCache.TryGetValue(cacheKey, out var cached))
        {
            return false;
        }

        var nowTicks = DateTime.UtcNow.Ticks;
        if (cached.ExpiresAtTicks <= nowTicks)
        {
            _downloadMetadataCache.TryRemove(new KeyValuePair<string, CachedDownloadMetadata>(cacheKey, cached));
            return false;
        }

        dto = CloneDownloadMetadataDto(cached.Dto);
        return true;
    }

    private void CacheDownloadMetadata(string cacheKey, DownloadFileDto dto)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            return;
        }

        _downloadMetadataCache[cacheKey] = new CachedDownloadMetadata(
            CloneDownloadMetadataDto(dto),
            DateTime.UtcNow.Add(DownloadMetadataCacheLifetime).Ticks);
    }

    private void CompleteDownloadMetadata(string cacheKey, DownloadFileDto? dto)
    {
        if (string.IsNullOrWhiteSpace(cacheKey))
        {
            return;
        }

        if (_downloadMetadataInFlight.TryRemove(cacheKey, out var completion))
        {
            completion.TrySetResult(dto is null ? null : CloneDownloadMetadataDto(dto));
        }
    }

    private bool ConsumeMetadataDto(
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
            if (TryTrackForbiddenTransfer(dto))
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

    private bool TryTrackForbiddenTransfer(DownloadFileDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            if (!_forbiddenTransferHashes.Add(dto.Hash))
            {
                return false;
            }

            _orchestrator.ForbiddenTransfers.Add(CreateTransferFromDto(dto));
            return true;
        }
    }

    public bool IsForbiddenHash(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            if (_forbiddenTransferHashes.Contains(hash))
            {
                return true;
            }

            if (_orchestrator.ForbiddenTransfers.Exists(
                    f => string.Equals(f.Hash, hash, StringComparison.OrdinalIgnoreCase)))
            {
                _forbiddenTransferHashes.Add(hash);
                return true;
            }

            return false;
        }
    }

    private bool ShouldUseDirectDownloads()
        => _configService.Current.EnableDirectDownloads && !_disableDirectDownloads;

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

    private void RegisterExpectedManagedCacheCreate(string filePath)
        => _fileDbManager.RegisterExpectedCacheWatcherChange(filePath, WatcherChangeTypes.Created);

    public static void MungeBuffer(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; ++i)
            buffer[i] ^= 42;
    }

    public void ClearDownload()
    {
        var clearedAnything = false;
        foreach (var session in _activeSessions.Values.ToList())
        {
            ClearDownload(session);
            clearedAnything = true;
        }

        foreach (var (sessionKey, queue) in _downloadQueues.ToArray())
        {
            while (queue.TryDequeue(out var request))
            {
                ClearDownload(request.Session);
                request.Completion.TrySetCanceled();
                clearedAnything = true;
            }

            _downloadQueues.TryRemove(sessionKey, out _);
        }

        if (clearedAnything)
        {
            SignalDownloadStateChanged();
        }

        Mediator.Publish(new DownloadClearedMessage());
    }

    public void ClearDownload(string? ownerKey)
    {
        if (string.IsNullOrWhiteSpace(ownerKey))
            return;

        HashSet<GameObjectHandler> clearedHandlers = [];
        var clearedAnything = false;

        foreach (var session in _activeSessions.Values.ToList())
        {
            if (!MatchesOwnerKey(session.OwnerUid, ownerKey))
                continue;

            if (session.Handler is not null)
                clearedHandlers.Add(session.Handler);

            ClearDownload(session);
            clearedAnything = true;
        }

        foreach (var (sessionKey, queue) in _downloadQueues.ToArray())
        {
            var keptRequests = new Queue<DownloadRequest>();

            while (queue.TryDequeue(out var request))
            {
                if (MatchesOwnerKey(request.Session.OwnerUid, ownerKey))
                {
                    if (request.Session.Handler is not null)
                    {
                        clearedHandlers.Add(request.Session.Handler);
                    }

                    ClearDownload(request.Session);
                    request.Completion.TrySetCanceled();
                    clearedAnything = true;
                    continue;
                }

                keptRequests.Enqueue(request);
            }

            if (keptRequests.Count == 0)
            {
                _downloadQueues.TryRemove(sessionKey, out _);
                continue;
            }

            var rebuiltQueue = new ConcurrentQueue<DownloadRequest>(keptRequests);
            _downloadQueues[sessionKey] = rebuiltQueue;
        }

        foreach (var handler in clearedHandlers)
        {
            Mediator.Publish(new DownloadClearedMessage(BuildSessionKey(handler, ownerKey), handler, ownerKey));
        }

        if (clearedAnything)
        {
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
        session.OwnedDownloads.Clear();
        session.OwnedDownloadExtensions.Clear();
        session.Downloads.Clear();

        if (!string.IsNullOrWhiteSpace(session.SessionKey))
            _activeSessions.TryRemove(session.SessionKey, out _);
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

    public async Task DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null)
    {
        var preparation = await PrepareDownloadsAsync(
            gameObject,
            fileReplacementDto,
            new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase),
            ct,
            ownerUid).ConfigureAwait(false);
        var downloads = preparation.Transfers as List<DownloadFileTransfer> ?? [.. preparation.Transfers];
        if (downloads.Count == 0)
        {
            return;
        }

        await DownloadFiles(gameObject, fileReplacementDto, downloads, ct, skipDownscale, skipDecimation, ownerUid).ConfigureAwait(false);
    }

    public Task DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, List<DownloadFileTransfer> downloads, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null)
    {
        var session = new DownloadSession(BuildSessionKey(gameObject, ownerUid), gameObject, downloads, ownerUid);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DownloadRequest(session, fileReplacementDto, ct, skipDownscale, skipDecimation, completion);
        return EnqueueDownloadAsync(request);
    }

    private Task EnqueueDownloadAsync(DownloadRequest request)
    {
        TrackSessionForOwner(request.Session);
        var sessionKey = request.Session.SessionKey;
        if (string.IsNullOrWhiteSpace(sessionKey))
        {
            _ = ExecuteDownloadRequestAsync(request);
            return request.Completion.Task;
        }

        var queue = _downloadQueues.GetOrAdd(sessionKey, _ => new ConcurrentQueue<DownloadRequest>());
        queue.Enqueue(request);

        _ = _downloadQueueWaiters.GetOrStart(sessionKey, () => ProcessDownloadQueueAsync(sessionKey));

        return request.Completion.Task;
    }

    private async Task ProcessDownloadQueueAsync(string sessionKey)
    {
        if (!_downloadQueues.TryGetValue(sessionKey, out var queue))
            return;

        while (true)
        {
            while (queue.TryDequeue(out var request))
            {
                await ExecuteDownloadRequestAsync(request).ConfigureAwait(false);
            }

            await Task.Yield();
            if (queue.IsEmpty)
                return;
        }
    }

    private async Task ExecuteDownloadRequestAsync(DownloadRequest request)
    {
        if (request.CancellationToken.IsCancellationRequested)
        {
            ClearDownload(request.Session);
            request.Completion.TrySetCanceled(request.CancellationToken);
            return;
        }

        if (IsBlacklisted(request.Session.OwnerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", request.Session.OwnerUid);
            ClearDownload(request.Session);
            request.Completion.TrySetResult(true);
            return;
        }

        var session = request.Session;
        if (!string.IsNullOrWhiteSpace(session.SessionKey))
        {
            _activeSessions[session.SessionKey] = session;
        }

        Mediator.Publish(new HaltScanMessage(nameof(DownloadFiles)));
        try
        {
            await DownloadFilesInternal(session, request.Replacements, request.CancellationToken, request.SkipDownscale, request.SkipDecimation).ConfigureAwait(false);
            request.Completion.TrySetResult(true);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            ClearDownload(session);
            request.Completion.TrySetCanceled(request.CancellationToken);
        }
        catch (Exception ex)
        {
            ClearDownload(session);
            request.Completion.TrySetException(ex);
        }
        finally
        {
            if (session.Handler is not null)
            {
                if (!string.IsNullOrWhiteSpace(session.SessionKey))
                    Mediator.Publish(new DownloadFinishedMessage(session.SessionKey, session.Handler, Interlocked.Increment(ref _downloadFinishedEventId), session.OwnerUid));
            }

            if (!string.IsNullOrWhiteSpace(session.SessionKey))
            {
                _activeSessions.TryRemove(session.SessionKey, out _);
            }

            SignalDownloadStateChanged();
            Mediator.Publish(new ResumeScanMessage(nameof(DownloadFiles)));
        }
    }

    protected override void Dispose(bool disposing)
    {
        ClearDownload();

        foreach (var stream in _activeDownloadStreams.Keys.ToList())
        {
            try { stream.Dispose(); }
            catch
            {
                // ignore
            }
            finally { _activeDownloadStreams.TryRemove(stream, out _); }
        }

        base.Dispose(disposing);
    }

    private sealed class DownloadSession
    {
        public DownloadSession(string? sessionKey, GameObjectHandler? handler, List<DownloadFileTransfer> downloads, string? ownerUid)
        {
            SessionKey = sessionKey;
            Handler = handler;
            ObjectName = handler?.Name ?? "Unknown";
            Downloads = downloads;
            OwnerUid = ownerUid;
        }

        public string? SessionKey { get; }
        public GameObjectHandler? Handler { get; }
        public string ObjectName { get; }
        public List<DownloadFileTransfer> Downloads { get; }
        public string? OwnerUid { get; }
        public int OwnerIndexTracked;
        public ConcurrentDictionary<string, FileDownloadStatus> Status { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, byte> OwnedDownloads { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, string> OwnedDownloadExtensions { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record SlowDownloadSettings(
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
        TaskCompletionSource<bool> Completion);

    private static string? BuildSessionKey(GameObjectHandler? handler, string? ownerUid)
    {
        if (!string.IsNullOrWhiteSpace(ownerUid))
        {
            return "owner:" + ownerUid;
        }

        return handler is null ? null : "handler:" + RuntimeHelpers.GetHashCode(handler);
    }

    private sealed class DownloadSlotLease : IAsyncDisposable
    {
        private readonly FileTransferOrchestrator _orch;
        private bool _released;

        public DownloadSlotLease(FileTransferOrchestrator orch) => _orch = orch;

        public ValueTask DisposeAsync()
        {
            if (!_released)
            {
                _released = true;
                _orch.ReleaseDownloadSlot();
            }
            return ValueTask.CompletedTask;
        }
    }

    private async ValueTask<DownloadSlotLease> AcquireSlotAsync(CancellationToken ct)
    {
        await _orchestrator.WaitForDownloadSlotAsync(ct).ConfigureAwait(false);
        return new DownloadSlotLease(_orchestrator);
    }

    private void SetStatus(DownloadSession session, string key, DownloadStatus status)
    {
        if (session.Status.TryGetValue(key, out var st))
            st.DownloadStatus = status;
    }

    private void AddTransferredBytes(DownloadSession session, string key, long delta)
    {
        if (session.Status.TryGetValue(key, out var st))
            st.AddTransferredBytes(delta);
    }

    private void EnsureTransferredBytesAtLeast(DownloadSession session, string key, long value)
    {
        if (session.Status.TryGetValue(key, out var st))
        {
            var current = st.TransferredBytes;
            if (value > current)
                st.TransferredBytes = value;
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
            st.SetTransferredFiles(files);
    }

    private SlowDownloadSettings BuildSlowDownloadSettings()
    {
        var threshold = CalculateMinBytesPerSecond(_configService.Current);
        return new SlowDownloadSettings(NoProgressTimeout, ThroughputWindow, threshold, MinTrackedFileBytes);
    }

    public static DirectDownloadDebugSnapshot BuildDirectDownloadDebugSnapshot(LightlessConfig config)
    {
        var threshold = CalculateMinBytesPerSecond(config);
        return new DirectDownloadDebugSnapshot(
            NoProgressTimeout,
            ThroughputWindow,
            threshold,
            MinTrackedFileBytes,
            MinPullThroughSeedPercent,
            MaxPullThroughSeedPercent);
    }

    private static long CalculateMinBytesPerSecond(LightlessConfig config)
    {
        var threshold = MinBytesPerSecondFloor;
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

    private void RecordHostSuccess(string url, long bytes, TimeSpan duration)
    {
        _shardHealthTracker.RecordSuccess(url, bytes, duration);
    }

    private void RecordHostFailure(string url, Exception? ex)
    {
        _shardHealthTracker.RecordFailure(url, ex);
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
        var percent = (int)Math.Round(ratio * MaxPullThroughSeedPercent);
        return Math.Clamp(percent, MinPullThroughSeedPercent, MaxPullThroughSeedPercent);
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

    private void ReplaceStatusKey(DownloadSession session, string? oldKey, string newKey, long totalBytes)
    {
        if (string.IsNullOrWhiteSpace(newKey))
            return;

        if (!string.IsNullOrWhiteSpace(oldKey) && string.Equals(oldKey, newKey, StringComparison.Ordinal))
            return;

        if (!string.IsNullOrWhiteSpace(oldKey) && session.Status.TryRemove(oldKey, out var existing))
        {
            existing.DownloadStatus = DownloadStatus.WaitingForSlot;
            existing.TotalBytes = totalBytes;
            existing.TotalFiles = 1;
            existing.TransferredBytes = 0;
            existing.TransferredFiles = 0;
            session.Status[newKey] = existing;
            return;
        }

        session.Status[newKey] = new FileDownloadStatus
        {
            DownloadStatus = DownloadStatus.WaitingForSlot,
            TotalBytes = totalBytes,
            TotalFiles = 1,
            TransferredBytes = 0,
            TransferredFiles = 0
        };
    }

    private static string BuildQueuedStatusKey(DownloadFileTransfer download)
    {
        var uri = download.DownloadUri;
        var hostKey = $"{uri.Host}:{uri.Port}";
        var suffix = string.IsNullOrWhiteSpace(download.Hash) ? Guid.NewGuid().ToString("N") : download.Hash;
        return $"{hostKey}#{suffix}";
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
    {
        if (ex is InvalidDataException)
            return false;

        if (ex is OperationCanceledException && ct.IsCancellationRequested)
            return false;

        return ex is TimeoutException or TaskCanceledException or HttpRequestException;
    }

    private void CompleteOwnedDownload(DownloadSession session, string hash, bool success)
    {
        if (session.OwnedDownloads.TryRemove(hash, out _))
        {
            if (session.OwnedDownloadExtensions.TryRemove(hash, out var extension))
            {
                _assetReadinessService.MarkReady(hash, extension, success);
            }

            _downloadDeduplicator.Complete(hash, success);
            SignalDownloadStateChanged();
        }
    }

    private static byte MungeByte(int byteOrEof)
    {
        if (byteOrEof == -1) throw new EndOfStreamException();
        return (byte)(byteOrEof ^ 42);
    }

    private static (string fileHash, long fileLengthBytes) ReadBlockFileHeader(FileStream fileBlockStream)
    {
        List<char> hashName = [];
        List<char> fileLength = [];

        var separator = (char)MungeByte(fileBlockStream.ReadByte());
        if (separator != '#') throw new InvalidDataException("Data is invalid, first char is not #");

        bool readHash = false;
        while (true)
        {
            int readByte = fileBlockStream.ReadByte();
            if (readByte == -1) throw new EndOfStreamException();

            var readChar = (char)MungeByte(readByte);
            if (readChar == ':')
            {
                readHash = true;
                continue;
            }
            if (readChar == '#') break;

            if (!readHash) hashName.Add(readChar);
            else fileLength.Add(readChar);
        }

        return (string.Join("", hashName), long.Parse(string.Join("", fileLength)));
    }

    private Uri WithPreferredDirectDownloadFormat(Uri uri)
        => LightlessFiles.WithFileFormat(uri, GetPreferredDownloadFormat());

    private string GetPreferredDownloadFormat()
        => _orchestrator.SupportsAscfDownload
            ? LightlessFiles.FileFormatAscf
            : LightlessFiles.FileFormatWrappedLz4;

    private Task<HttpResponseMessage> SendQueueRequestAsync(
        HttpMethod method,
        Uri uri,
        IEnumerable<DownloadFileTransfer> transfers,
        CancellationToken ct)
    {
        if (_orchestrator.SupportsAscfDownload)
        {
            var request = transfers
                .Select(static transfer => new QueuedDownloadFileDto
                {
                    Hash = transfer.Hash,
                    RouteHashes = BuildQueueRouteHashes(transfer)
                })
                .ToList();
            return _orchestrator.SendRequestAsync(method, uri, request, ct);
        }

        return _orchestrator.SendRequestAsync(method, uri, transfers.Select(static transfer => transfer.Hash).ToList(), ct);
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

    private async Task<DirectDownloadResumeState> TryPrepareAscfResumeStateAsync(Uri directDownloadUri, string tempFileName, long partialLength, CancellationToken ct)
    {
        var resumeUri = LightlessFiles.ServerFilesAscfResumeFromDirectDownloadFullPath(directDownloadUri, partialLength);
        HttpResponseMessage? response = null;
        try
        {
            response = await _orchestrator
                .SendRequestAsync(HttpMethod.Get, resumeUri, ct, HttpCompletionOption.ResponseHeadersRead, withToken: false)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                TryDeleteDownloadArtifacts(tempFileName);
                return DirectDownloadResumeState.Restart;
            }

            var resume = await ReadJsonResponseAsync<AscfResumeDto>(response, "ASCF resume probe", ct).ConfigureAwait(false);
            if (resume == null)
            {
                TryDeleteDownloadArtifacts(tempFileName);
                return DirectDownloadResumeState.Restart;
            }

            if (resume.IsComplete)
            {
                if (resume.EncodedSize <= 0 || resume.EncodedSize > partialLength)
                {
                    TryDeleteDownloadArtifacts(tempFileName);
                    return DirectDownloadResumeState.Restart;
                }

                if (resume.EncodedSize < partialLength)
                {
                    await TruncateFileAsync(tempFileName, resume.EncodedSize, ct).ConfigureAwait(false);
                }

                return DirectDownloadResumeState.Complete(resume.EncodedSize);
            }

            if (!resume.CanResume
                || resume.NextEncodedOffset <= 0
                || resume.NextEncodedOffset > partialLength)
            {
                TryDeleteDownloadArtifacts(tempFileName);
                return DirectDownloadResumeState.Restart;
            }

            if (resume.NextEncodedOffset < partialLength)
            {
                await TruncateFileAsync(tempFileName, resume.NextEncodedOffset, ct).ConfigureAwait(false);
            }

            return DirectDownloadResumeState.Resume(resume.NextEncodedOffset);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Failed to prepare ASCF resume for {url}", SanitizeDirectUrl(directDownloadUri.ToString()));
            TryDeleteDownloadArtifacts(tempFileName);
            return DirectDownloadResumeState.Restart;
        }
        finally
        {
            response?.Dispose();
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

    private delegate void DownloadDataCallback(Span<byte> data);

    private async Task DownloadFileThrottled(
        Uri requestUrl,
        string destinationFilename,
        IProgress<long> progress,
        DownloadDataCallback? callback,
        CancellationToken ct,
        bool withToken,
        bool allowResume,
        SlowDownloadSettings? slowSettings = null,
        long? resumeFromOverride = null)
    {
        const int maxRetries = 3;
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
                var fileInfo = new FileInfo(destinationFilename);
                if (fileInfo.Exists && fileInfo.Length > 0)
                {
                    var desiredResume = resumeFromOverride.GetValueOrDefault(0);
                    resumeFrom = desiredResume > 0 ? Math.Min(fileInfo.Length, desiredResume) : fileInfo.Length;
                    requestRange = resumeFrom > 0;
                    Logger.LogDebug("Resuming download for {url} at byte {offset}", SanitizeDirectUrl(requestUrl.ToString()), resumeFrom);
                }

                etagPath = destinationFilename + ".etag";
                if (File.Exists(etagPath))
                {
                    resumeEtag = File.ReadAllText(etagPath).Trim();
                }
            }
            catch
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
                Logger.LogDebug("Attempt {attempt} - Downloading {requestUrl}", retryCount + 1, requestUrl);
                response = await _orchestrator.SendRequestAsync(
                        HttpMethod.Get,
                        requestUrl,
                        ct,
                        HttpCompletionOption.ResponseHeadersRead,
                        withToken,
                        requestRange
                            ? request =>
                            {
                                request.Headers.Range = new RangeHeaderValue(resumeFrom, null);
                                if (!string.IsNullOrWhiteSpace(resumeEtag)
                                    && EntityTagHeaderValue.TryParse(resumeEtag, out var entityTag))
                                {
                                    request.Headers.IfRange = new RangeConditionHeaderValue(entityTag);
                                }
                            }
                            : null)
                    .ConfigureAwait(false);

                response.EnsureSuccessStatusCode();
                if (response.Headers.TryGetValues("cf-cache-status", out var cfValues))
                    _sessionStats.RecordCfCacheStatus(cfValues.FirstOrDefault());
                if (allowResume && response.Headers.ETag is { } responseEtag && !string.IsNullOrWhiteSpace(etagPath))
                {
                    try
                    {
                        var value = responseEtag.ToString();
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            File.WriteAllText(etagPath, value);
                            resumeEtag = value;
                        }
                    }
                    catch
                    {
                        // ignore
                    }
                }
                if (requestRange && response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var contentRange = response.Content.Headers.ContentRange;
                    if (contentRange?.From.HasValue == true && contentRange.From.Value != resumeFrom)
                    {
                        response.Dispose();
                        response = null;
                        resumeFrom = 0;
                        requestRange = false;
                        TryDeleteDownloadArtifacts(destinationFilename);

                        continue;
                    }

                    Logger.LogDebug("Resume accepted for {url} at byte {offset}", SanitizeDirectUrl(requestUrl.ToString()), resumeFrom);
                }
                else if (requestRange && response.StatusCode == HttpStatusCode.OK)
                {
                    Logger.LogDebug("Resume ignored for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                    resumeFrom = 0;
                    requestRange = false;
                }
                break;
            }
            catch (HttpRequestException ex) when (requestRange && ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                response?.Dispose();
                response = null;
                retryCount = 0;
                resumeFrom = 0;
                requestRange = false;
                Logger.LogDebug("Resume range not satisfiable for {url}; restarting from 0", SanitizeDirectUrl(requestUrl.ToString()));
                TryDeleteDownloadArtifacts(destinationFilename);

                continue;
            }
            catch (HttpRequestException ex) when (ex.InnerException is TimeoutException || ex.StatusCode == null)
            {
                response?.Dispose();
                retryCount++;

                Logger.LogWarning(ex, "Timeout during download of {requestUrl}. Attempt {attempt} of {maxRetries}", requestUrl, retryCount, maxRetries);

                if (retryCount >= maxRetries || ct.IsCancellationRequested)
                {
                    Logger.LogError("Max retries reached or cancelled. Failing download for {requestUrl}", requestUrl);
                    throw;
                }

                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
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

        ThrottledStream? stream = null;

        try
        {
            // Determine buffer size based on content length
            var contentLen = response!.Content.Headers.ContentLength ?? 0;
            var bufferSize = contentLen > 1024 * 1024 ? 65536 : 8196;
            var buffer = new byte[bufferSize];

            // Create destination file stream
            var fileStream = new FileStream(
                destinationFilename,
                requestRange ? FileMode.Append : FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);

            // Download with throttling
            await using (fileStream.ConfigureAwait(false))
            {
                var limit = _orchestrator.DownloadLimitPerSlot();
                Logger.LogTrace("Starting Download with a speed limit of {limit} to {destination}", limit, destinationFilename);

                stream = new ThrottledStream(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), limit);
                _activeDownloadStreams.TryAdd(stream, 0);

                var checkThroughput = slowSettings != null
                    && (contentLen == 0 || contentLen >= slowSettings.MinTrackedBytes);
                var windowBytes = 0L;
                var windowTimer = System.Diagnostics.Stopwatch.StartNew();

                while (true)
                {
                    ct.ThrowIfCancellationRequested();

                    int bytesRead;
                    if (slowSettings != null && slowSettings.NoProgressTimeout > TimeSpan.Zero)
                    {
                        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        readCts.CancelAfter(slowSettings.NoProgressTimeout);
                        try
                        {
                            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), readCts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                        {
                            throw new TimeoutException($"Download stalled for {slowSettings.NoProgressTimeout}.", ex);
                        }
                    }
                    else
                    {
                        bytesRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    }

                    if (bytesRead == 0) break;

                    callback?.Invoke(buffer.AsSpan(0, bytesRead));
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);

                    progress.Report(bytesRead);

                    if (checkThroughput)
                    {
                        windowBytes += bytesRead;
                        if (windowTimer.Elapsed >= slowSettings!.ThroughputWindow)
                        {
                            var elapsedSeconds = windowTimer.Elapsed.TotalSeconds;
                            if (elapsedSeconds > 0)
                            {
                                var rate = windowBytes / elapsedSeconds;
                                if (rate < slowSettings.MinBytesPerSecond)
                                {
                                    throw new TimeoutException($"Download below threshold ({rate:0} B/s) for {slowSettings.ThroughputWindow}.");
                                }
                            }

                            windowBytes = 0;
                            windowTimer.Restart();
                        }
                    }
                }

                Logger.LogDebug("{requestUrl} downloaded to {destination}", requestUrl, destinationFilename);
            }
        }
        catch (Exception ex)
        {
            try
            {
                var preservePartial = allowResume
                    && !ct.IsCancellationRequested
                    && ex is TimeoutException or TaskCanceledException or HttpRequestException;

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
            throw;
        }
        finally
        {
            if (stream != null)
            {
                _activeDownloadStreams.TryRemove(stream, out _);
                await stream.DisposeAsync().ConfigureAwait(false);
            }

            response?.Dispose();
        }
    }

    private async Task WaitForDownloadReady(List<DownloadFileTransfer> downloadFileTransfer, Guid requestId, CancellationToken downloadCt)
    {
        var waitTimer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (true)
            {
                downloadCt.ThrowIfCancellationRequested();

                if (_orchestrator.IsDownloadReady(requestId))
                    break;

                if (waitTimer.Elapsed >= QueueReadyTimeout)
                {
                    throw new TimeoutException($"Queue readiness timed out after {QueueReadyTimeout} for request {requestId}.");
                }

                using var resp = await SendQueueRequestAsync(
                    HttpMethod.Post,
                    LightlessFiles.RequestCheckQueueFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                    downloadFileTransfer,
                    downloadCt).ConfigureAwait(false);

                resp.EnsureSuccessStatusCode();

                var body = (await resp.Content.ReadAsStringAsync(downloadCt).ConfigureAwait(false)).Trim();
                if (string.Equals(body, "true", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("\"ready\":true", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                var remaining = QueueReadyTimeout - waitTimer.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException($"Queue readiness timed out after {QueueReadyTimeout} for request {requestId}.");
                }

                var pollDelay = remaining < TimeSpan.FromMilliseconds(250) ? remaining : TimeSpan.FromMilliseconds(250);
                await Task.Delay(pollDelay, downloadCt).ConfigureAwait(false);
            }
        }
        finally
        {
            _orchestrator.ClearDownloadRequest(requestId);
        }
    }

    private async Task DownloadQueuedBlockFileAsync(
        DownloadSession session,
        string statusKey,
        Guid requestId,
        List<DownloadFileTransfer> transfers,
        string tempPath,
        IProgress<long> progress,
        CancellationToken ct)
    {
        const int maxQueueGetAttempts = 2;
        var currentRequestId = requestId;
        for (var attempt = 1; attempt <= maxQueueGetAttempts; attempt++)
        {
            try
            {
                await DownloadQueuedBlockFileAttemptAsync(session, statusKey, currentRequestId, transfers, tempPath, progress, ct)
                    .ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest && attempt < maxQueueGetAttempts)
            {
                Logger.LogInformation(
                    ex,
                    "Queued download request {requestId} for {count} files expired before download; requesting a new queue slot.",
                    currentRequestId,
                    transfers.Count);

                using var requestIdResponse = await SendQueueRequestAsync(
                    HttpMethod.Post,
                    LightlessFiles.RequestEnqueueFullPath(transfers[0].DownloadUri, GetPreferredDownloadFormat()),
                    transfers,
                    ct).ConfigureAwait(false);

                currentRequestId = await ReadRequestIdResponseAsync(requestIdResponse, transfers.Count, ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task DownloadQueuedBlockFileAttemptAsync(
        DownloadSession session,
        string statusKey,
        Guid requestId,
        List<DownloadFileTransfer> transfers,
        string tempPath,
        IProgress<long> progress,
        CancellationToken ct)
    {
        Logger.LogDebug("GUID {requestId} on server {uri} for files {files}",
            requestId, transfers[0].DownloadUri, string.Join(", ", transfers.Select(c => c.Hash)));

        // Wait for ready WITHOUT holding a slot
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);
        await WaitForDownloadReady(transfers, requestId, ct).ConfigureAwait(false);

        // Hold slot ONLY for the GET
        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
        {
            SetStatus(session, statusKey, DownloadStatus.Downloading);

            var requestUrl = LightlessFiles.CacheGetFullPath(transfers[0].DownloadUri, requestId, GetPreferredDownloadFormat());
            await DownloadFileThrottled(requestUrl, tempPath, progress, MungeBuffer, ct, withToken: true, allowResume: false).ConfigureAwait(false);
        }
    }

    private async Task DecompressBlockFileAsync(
        DownloadSession session,
        string downloadStatusKey,
        string blockFilePath,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        SetStatus(session, downloadStatusKey, DownloadStatus.Decompressing);
        MarkTransferredFiles(session, downloadStatusKey, 1);

        try
        {
            var fileBlockStream = File.OpenRead(blockFilePath);
            await using (fileBlockStream.ConfigureAwait(false))
            {
                while (fileBlockStream.Position < fileBlockStream.Length)
                {
                    (string fileHash, long fileLengthBytes) = ReadBlockFileHeader(fileBlockStream);
                    var payloadStart = fileBlockStream.Position;

                    try
                    {
                        if (fileLengthBytes < 0)
                            throw new InvalidDataException($"Invalid block entry length: {fileLengthBytes}");

                        if (!replacementLookup.TryGetValue(fileHash, out var repl))
                        {
                            Logger.LogWarning("{dlName}: No replacement mapping for {fileHash}", downloadLabel, fileHash);
                            CompleteOwnedDownload(session, fileHash, false);
                            SeekToBlockEntryEnd(fileBlockStream, payloadStart, fileLengthBytes);
                            continue;
                        }

                        var filePath = _fileDbManager.GetCacheFilePath(fileHash, repl.Extension);
                        Logger.LogTrace("{dlName}: Decompressing {file}:{len} => {dest}", downloadLabel, fileHash, fileLengthBytes, filePath);

                        var persisted = await DecodeAndPersistQueuedBlockEntryAsync(
                            session,
                            fileHash,
                            fileBlockStream,
                            fileLengthBytes,
                            filePath,
                            repl,
                            rawSizeLookup,
                            downloadLabel,
                            ct,
                            skipDownscale,
                            skipDecimation).ConfigureAwait(false);
                        if (persisted)
                            _fileCompactor.NotifyFileWritten(filePath);
                        else
                            CompleteOwnedDownload(session, fileHash, false);
                    }
                    catch (EndOfStreamException)
                    {
                        Logger.LogWarning("{dlName}: Failure to extract file {fileHash}, stream ended prematurely", downloadLabel, fileHash);
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                    catch (Exception e)
                    {
                        TrySeekToBlockEntryEnd(fileBlockStream, payloadStart, fileLengthBytes);
                        Logger.LogWarning(e, "{dlName}: Error during decompression", downloadLabel);
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                }
            }

        }
        catch (EndOfStreamException)
        {
            Logger.LogDebug("{dlName}: Failure to extract file header data, stream ended", downloadLabel);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{dlName}: Error during block file read", downloadLabel);
        }
        finally
        {
            SetStatus(session, downloadStatusKey, DownloadStatus.Completed);
        }
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryAsync(
        DownloadSession session,
        string fileHash,
        FileStream fileBlockStream,
        long fileLengthBytes,
        string filePath,
        (string Extension, string GamePath) replacement,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        if (await CanDecodeQueuedBlockInMemoryAsync(fileHash, fileBlockStream, fileLengthBytes, rawSizeLookup, ct).ConfigureAwait(false))
        {
            return await DecodeAndPersistQueuedBlockEntryInMemoryAsync(
                session,
                fileHash,
                fileBlockStream,
                checked((int)fileLengthBytes),
                filePath,
                replacement,
                rawSizeLookup,
                downloadLabel,
                ct,
                skipDownscale,
                skipDecimation).ConfigureAwait(false);
        }

        return await DecodeAndPersistQueuedBlockEntryToFileAsync(
            session,
            fileHash,
            fileBlockStream,
            fileLengthBytes,
            filePath,
            replacement,
            rawSizeLookup,
            downloadLabel,
            ct,
            skipDownscale,
            skipDecimation).ConfigureAwait(false);
    }

    private static async Task<bool> CanDecodeQueuedBlockInMemoryAsync(
        string fileHash,
        FileStream fileBlockStream,
        long encodedLength,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        CancellationToken ct)
    {
        if (encodedLength > MaxQueuedInMemoryDecodeBytes)
        {
            return false;
        }

        if (rawSizeLookup.TryGetValue(fileHash, out var rawSize)
            && rawSize > MaxQueuedInMemoryDecodeBytes)
        {
            return false;
        }

        return await ClientAscfCodec
            .CanDecodeBlockPayloadInMemoryAsync(fileBlockStream, encodedLength, MaxQueuedInMemoryDecodeBytes, MungeBuffer, ct)
            .ConfigureAwait(false);
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryInMemoryAsync(
        DownloadSession session,
        string fileHash,
        FileStream fileBlockStream,
        int encodedLength,
        string filePath,
        (string Extension, string GamePath) replacement,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        var compressed = new byte[encodedLength];
        await fileBlockStream.ReadExactlyAsync(compressed.AsMemory(0, encodedLength), ct).ConfigureAwait(false);

        MungeBuffer(compressed);
        var decoded = ClientAscfCodec.DecodeToArray(compressed, fileHash);

        if (!ValidateQueuedDecodedSize(fileHash, decoded.Raw.LongLength, rawSizeLookup, downloadLabel))
        {
            return false;
        }

        await using var mutationLease = await _assetReadinessService
            .AcquireMutationLeaseAsync(fileHash, replacement.Extension, ct)
            .ConfigureAwait(false);

        RegisterExpectedManagedCacheCreate(filePath);
        await _fileCompactor.WriteAllBytesAsync(filePath, decoded.Raw, ct, enqueueCompaction: false).ConfigureAwait(false);
        return await PersistFileToStorageAsync(
            session,
            fileHash,
            filePath,
            replacement.GamePath,
            skipDownscale,
            skipDecimation,
            decoded.Raw,
            ct,
            validatedContentHash: decoded.VerifiedHash).ConfigureAwait(false);
    }

    private async Task<bool> DecodeAndPersistQueuedBlockEntryToFileAsync(
        DownloadSession session,
        string fileHash,
        FileStream fileBlockStream,
        long encodedLength,
        string filePath,
        (string Extension, string GamePath) replacement,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        string downloadLabel,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        await using var mutationLease = await _assetReadinessService
            .AcquireMutationLeaseAsync(fileHash, replacement.Extension, ct)
            .ConfigureAwait(false);

        RegisterExpectedManagedCacheCreate(filePath);
        var decoded = await ClientAscfCodec
            .DecodeBlockPayloadToFileAsync(fileBlockStream, encodedLength, filePath, fileHash, MungeBuffer, ct)
            .ConfigureAwait(false);

        if (!ValidateQueuedDecodedSize(fileHash, decoded.RawSize, rawSizeLookup, downloadLabel))
        {
            TryDeleteCacheFile(filePath);
            return false;
        }

        return await PersistFileToStorageAsync(
            session,
            fileHash,
            filePath,
            replacement.GamePath,
            skipDownscale,
            skipDecimation,
            null,
            ct,
            validatedContentHash: decoded.VerifiedHash).ConfigureAwait(false);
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

    private static void SeekToBlockEntryEnd(FileStream fileBlockStream, long payloadStart, long payloadLength)
    {
        var payloadEnd = checked(payloadStart + payloadLength);
        if (payloadEnd > fileBlockStream.Length)
        {
            throw new EndOfStreamException();
        }

        fileBlockStream.Position = payloadEnd;
    }

    private static void TrySeekToBlockEntryEnd(FileStream fileBlockStream, long payloadStart, long payloadLength)
    {
        try
        {
            SeekToBlockEntryEnd(fileBlockStream, payloadStart, payloadLength);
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
        string? ownerUid = null)
    {
        if (IsBlacklisted(ownerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", ownerUid);
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.WaitForStateChange,
                DownloadPreparationWaitReason.MetadataUnavailable,
                [],
                [],
                GetDownloadStateVersion());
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
                GetDownloadStateVersion());
        }

        HashSet<string> hashes = new(StringComparer.OrdinalIgnoreCase);
        foreach (var replacement in fileReplacement)
        {
            if (replacement != null && !string.IsNullOrWhiteSpace(replacement.Hash))
            {
                hashes.Add(replacement.Hash);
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
                GetDownloadStateVersion());
        }

        Dictionary<string, DownloadFileTransfer> transfers = new(hashes.Count, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, DownloadFileTransfer> fetchedTransfers = new(StringComparer.OrdinalIgnoreCase);
        List<string> missingHashes = new(hashes.Count);
        var (xuastcTextureHashes, xuastcCacheSatisfiedHashes) = ShouldRequestXuastcDerivedMetadata()
            ? BuildXuastcTextureHashSets(fileReplacement)
            : (null, null);
        var shouldResolvePending = false;

        foreach (var hash in hashes)
        {
            if (knownTransfersByHash.TryGetValue(hash, out var knownTransfer))
            {
                transfers[hash] = knownTransfer;
            }
        }

        var ownerTransferHits = AddKnownTransfersForOwner(ownerUid, hashes, transfers);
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

            if (xuastcCacheSatisfiedHashes is not null
                && xuastcCacheSatisfiedHashes.Contains(hash)
                && _textureDerivedCacheService.HasUsableXuastcTexture(hash))
            {
                shouldResolvePending = true;
                continue;
            }

            missingHashes.Add(hash);
        }

        if (missingHashes.Count > 0)
        {
            var metadata = await CollectDownloadMetadataAsync(missingHashes, xuastcTextureHashes, ct).ConfigureAwait(false);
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
                    GetDownloadStateVersion());
            }

            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ExecuteTransfers,
                DownloadPreparationWaitReason.None,
                [.. transfers.Values],
                [.. fetchedTransfers.Values],
                GetDownloadStateVersion());
        }

        if (shouldResolvePending)
        {
            return new DownloadPreparationResult(
                DownloadPreparationDisposition.ResolvePending,
                DownloadPreparationWaitReason.None,
                [],
                [.. fetchedTransfers.Values],
                GetDownloadStateVersion());
        }

        var waitReason = IsDownloadingFor(ownerUid)
            ? DownloadPreparationWaitReason.DownloadInProgress
            : DownloadPreparationWaitReason.MetadataUnavailable;

        return new DownloadPreparationResult(
            DownloadPreparationDisposition.WaitForStateChange,
            waitReason,
            [],
            [.. fetchedTransfers.Values],
            GetDownloadStateVersion());
    }

    private async Task<(Dictionary<string, DownloadFileTransfer> TransfersByHash, bool AddedForbidden)> CollectDownloadMetadataAsync(
        IReadOnlyList<string> missingHashes,
        IReadOnlySet<string>? xuastcTextureHashes,
        CancellationToken ct)
    {
        if (missingHashes.Count == 0)
        {
            return (new Dictionary<string, DownloadFileTransfer>(StringComparer.OrdinalIgnoreCase), false);
        }

        Dictionary<string, DownloadFileTransfer> transfers = new(missingHashes.Count, StringComparer.OrdinalIgnoreCase);
        List<string> ownedHashes = new(missingHashes.Count);
        List<string> ownedDerivedHashes = new(missingHashes.Count);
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

            var requestDerivedMetadata = ShouldRequestXuastcDerivedMetadata()
                && xuastcTextureHashes is not null
                && xuastcTextureHashes.Contains(hash);
            var metadataCacheKey = BuildDownloadMetadataCacheKey(hash, requestDerivedMetadata);

            if (TryGetCachedDownloadMetadata(metadataCacheKey, out var cachedDto))
            {
                cacheHits++;
                ConsumeMetadataDto(cachedDto, transfers, ref addedForbidden);
                continue;
            }

            var claim = CreateMetadataClaim(_downloadMetadataInFlight, metadataCacheKey);
            if (claim.IsOwner)
            {
                if (requestDerivedMetadata)
                {
                    ownedDerivedHashes.Add(hash);
                }
                else
                {
                    ownedHashes.Add(hash);
                }
                continue;
            }

            joinedCount++;
            joinedRequests.Add((hash, claim.Completion));
        }

        if (ownedHashes.Count > 0)
        {
            var result = await FetchOwnedDownloadMetadataAsync(ownedHashes, requestDerivedMetadata: false, transfers, ct)
                .ConfigureAwait(false);
            fetchedCount += result.FetchedCount;
            addedForbidden |= result.AddedForbidden;
        }

        if (ownedDerivedHashes.Count > 0)
        {
            var result = await FetchOwnedDownloadMetadataAsync(ownedDerivedHashes, requestDerivedMetadata: true, transfers, ct)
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

            var joinedDtos = await Task.WhenAll(completions).ConfigureAwait(false);
            foreach (var dto in joinedDtos)
            {
                ConsumeMetadataDto(dto, transfers, ref addedForbidden);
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
        List<string> ownedHashes,
        bool requestDerivedMetadata,
        Dictionary<string, DownloadFileTransfer> transfers,
        CancellationToken ct)
    {
        Dictionary<string, DownloadFileDto> fetchedDtosByHash = new(StringComparer.OrdinalIgnoreCase);
        var addedForbidden = false;
        try
        {
            var fetchedDtos = await FilesGetSizes([.. ownedHashes], ct, requestDerivedMetadata: requestDerivedMetadata)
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
            foreach (var hash in ownedHashes)
            {
                var cacheKey = BuildDownloadMetadataCacheKey(hash, requestDerivedMetadata);
                fetchedDtosByHash.TryGetValue(hash, out var dto);
                if (dto is not null)
                {
                    CacheDownloadMetadata(cacheKey, dto);
                }

                CompleteDownloadMetadata(cacheKey, dto);
            }
        }

        var fetchedCount = 0;
        foreach (var dto in fetchedDtosByHash.Values)
        {
            fetchedCount++;
            ConsumeMetadataDto(dto, transfers, ref addedForbidden);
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
        // config toggles
        var configAllowsDirect = _configService.Current.EnableDirectDownloads;
        if (configAllowsDirect != _lastConfigDirectDownloadsState)
        {
            _lastConfigDirectDownloadsState = configAllowsDirect;
            if (configAllowsDirect)
            {
                _disableDirectDownloads = false;
                _consecutiveDirectDownloadFailures = 0;
            }
        }

        var allowDirectDownloads = ShouldUseDirectDownloads();
        var replacementLookup = BuildReplacementLookup(fileReplacement);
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
            if (!string.IsNullOrEmpty(download.DirectDownloadUrl) && allowDirectDownloads)
                directDownloads.Add(download);
            else
                batchDownloads.Add(download);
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
        var waitTasks = new List<Task<bool>>();
        var claims = new Dictionary<string, DownloadClaim>(StringComparer.OrdinalIgnoreCase);

        DownloadClaim GetClaim(string hash)
        {
            if (!claims.TryGetValue(hash, out var claim))
            {
                claim = _downloadDeduplicator.Claim(hash);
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
                    session.OwnedDownloads.TryAdd(download.Hash, 0);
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

        if (waitTasks.Count > 0)
        {
            Logger.LogDebug("{dlName}: {count} files already downloading elsewhere; waiting for completion.", objectName, waitTasks.Count);
        }

        // Chunk per host so we can fill all slots
        var slots = Math.Max(1, _configService.Current.ParallelDownloads);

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

        // direct downloads and batch downloads tracked separately
        foreach (var d in directDownloads)
        {
            session.Status[d.DirectDownloadUrl!] = new FileDownloadStatus
            {
                DownloadStatus = DownloadStatus.WaitingForSlot,
                TotalBytes = d.Total,
                TotalFiles = 1,
                TransferredBytes = 0,
                TransferredFiles = 0
            };
        }

        foreach (var chunk in batchChunks)
        {
            session.Status[chunk.StatusKey] = new FileDownloadStatus
            {
                DownloadStatus = DownloadStatus.WaitingForQueue,
                TotalBytes = chunk.Items.Sum(x => x.Total),
                TotalFiles = 1,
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
            Mediator.Publish(new DownloadStartedMessage(session.SessionKey, session.Handler, session.ObjectName, session.Status, session.OwnerUid));

        // allow some extra workers so downloads can continue while earlier items decompress.
        var workerDop = Math.Clamp(slots * 2, 2, 16);
        var decompressionTasks = new TrackedTaskCollection();
        using var decompressionLimiter = new SemaphoreSlim(MaxConcurrentDecompressionTasks);

        // batch downloads
        Task batchTask = batchChunks.Length == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(batchChunks, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (chunk, token) => await ProcessBatchChunkAsync(session, chunk, replacementLookup, rawSizeLookup, decompressionTasks, decompressionLimiter, token, skipDownscale, skipDecimation).ConfigureAwait(false));

        // direct downloads
        Task directTask = directDownloads.Count == 0
            ? Task.CompletedTask
            : Parallel.ForEachAsync(directDownloads, new ParallelOptions { MaxDegreeOfParallelism = workerDop, CancellationToken = ct },
                async (d, token) => await ProcessDirectAsync(session, d, replacementLookup, rawSizeLookup, decompressionTasks, decompressionLimiter, token, skipDownscale, skipDecimation).ConfigureAwait(false));

        Task<bool[]> dedupWaitTask = waitTasks.Count == 0
            ? Task.FromResult(Array.Empty<bool>())
            : Task.WhenAll(waitTasks);

        try
        {
            await Task.WhenAll(batchTask, directTask).ConfigureAwait(false);
        }
        finally
        {
            await WaitForAllTasksAsync(decompressionTasks).ConfigureAwait(false);
        }

        var dedupResults = await dedupWaitTask.ConfigureAwait(false);

        if (waitTasks.Count > 0 && dedupResults.Any(r => !r))
        {
            Logger.LogWarning("{dlName}: One or more shared downloads failed; missing files may remain.", objectName);
        }

        Logger.LogDebug("Download end: {id}", objectName);
        ClearDownload(session);
    }

    private async Task ProcessBatchChunkAsync(
        DownloadSession session,
        BatchChunk chunk,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        TrackedTaskCollection decompressionTasks,
        SemaphoreSlim decompressionLimiter,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        var statusKey = chunk.StatusKey;
        // enqueue (no slot)
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

        using var requestIdResponse = await SendQueueRequestAsync(
            HttpMethod.Post,
            LightlessFiles.RequestEnqueueFullPath(chunk.Items[0].DownloadUri, GetPreferredDownloadFormat()),
            chunk.Items,
            ct).ConfigureAwait(false);

        var requestId = await ReadRequestIdResponseAsync(requestIdResponse, chunk.Items.Count, ct).ConfigureAwait(false);

        var blockFile = _fileDbManager.GetCacheFilePath(requestId.ToString("N"), "blk");
        var fi = new FileInfo(blockFile);

        var decompressionQueued = false;

        try
        {
            // download (with slot)
            var progress = CreateInlineProgress(bytes => AddTransferredBytes(session, statusKey, bytes));

            // Download slot held on get
            await DownloadQueuedBlockFileAsync(session, statusKey, requestId, chunk.Items, blockFile, progress, ct).ConfigureAwait(false);

            // decompress if file exists
            if (!File.Exists(blockFile))
            {
                Logger.LogWarning("{dlName}: Block file missing before extraction, skipping", fi.Name);
                SetStatus(session, statusKey, DownloadStatus.Completed);
                return;
            }
            SetStatus(session, statusKey, DownloadStatus.Decompressing);

            _ = EnqueueLimitedTask(
                decompressionTasks,
                decompressionLimiter,
                async token =>
                {
                    try
                    {
                        await DecompressBlockFileAsync(session, statusKey, blockFile, replacementLookup, rawSizeLookup, fi.Name, token, skipDownscale, skipDecimation)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        TryDeleteCacheFile(blockFile);
                        foreach (var item in chunk.Items)
                        {
                            if (!string.IsNullOrWhiteSpace(item.Hash))
                            {
                                CompleteOwnedDownload(session, item.Hash, false);
                            }
                        }
                    }
                },
                ct);
            decompressionQueued = true;
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedSuccess();
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("{dlName}: Detected cancellation of download, partially extracting files for {id}", fi.Name, requestId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{dlName}: Error during batch chunk processing", fi.Name);
            foreach (var item in chunk.Items)
                _sessionStats.RecordQueuedFailure(item.Hash, ex.GetType().Name, ex.Message);
            SetStatus(session, statusKey, DownloadStatus.Completed);
        }
        finally
        {
            if (!decompressionQueued)
            {
                TryDeleteCacheFile(blockFile);
                SetStatus(session, statusKey, DownloadStatus.Completed);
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

    private async Task DownloadDirectWithShardFailoverAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        string tempFilename,
        IProgress<long> progress,
        CancellationToken ct)
    {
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

        async Task<DirectDownloadResumeState> PrepareResumeAsync(Uri requestUri)
        {
            var partialLength = GetLocalPartialLength();
            if (partialLength <= 0)
            {
                return DirectDownloadResumeState.Restart;
            }

            if (!string.Equals(GetPreferredDownloadFormat(), LightlessFiles.FileFormatAscf, StringComparison.Ordinal))
            {
                return DirectDownloadResumeState.Resume(partialLength);
            }

            if (!_orchestrator.SupportsAscfResume)
            {
                TryDeleteDownloadArtifacts(tempFilename);
                return DirectDownloadResumeState.Restart;
            }

            return await TryPrepareAscfResumeStateAsync(requestUri, tempFilename, partialLength, ct).ConfigureAwait(false);
        }

        async Task<bool> TryCandidatesAsync(List<ShardDownloadCandidate> candidates, string sourceName, int? maxAttempts = null)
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

                var previousUrl = directDownload.DirectDownloadUrl;
                directDownload.SetDirectUrl(candidate.DirectUrl);
                ReplaceStatusKey(session, previousUrl, candidate.DirectUrl, directDownload.Total);

                var requestUri = WithPreferredDirectDownloadFormat(new Uri(candidate.DirectUrl));

                SetStatus(session, candidate.DirectUrl, DownloadStatus.WaitingForSlot);
                var resume = await PrepareResumeAsync(requestUri).ConfigureAwait(false);
                if (resume.Offset > 0)
                {
                    EnsureTransferredBytesAtLeast(session, candidate.DirectUrl, resume.Offset);
                }

                if (resume.IsComplete)
                {
                    Logger.LogDebug(
                        "{hash}: Reusing complete ASCF direct download temp file from {url} ({bytes} bytes)",
                        directDownload.Hash,
                        SanitizeDirectUrl(candidate.DirectUrl),
                        resume.Offset);
                    return true;
                }

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
                    {
                        SetStatus(session, candidate.DirectUrl, DownloadStatus.Downloading);

                        await DownloadFileThrottled(requestUri, tempFilename, progress, callback: null, ct, withToken: false, allowResume: true, slowSettings: slowSettings, resumeFromOverride: resume.Offset)
                            .ConfigureAwait(false);
                    }

                    stopwatch.Stop();
                    var bytes = File.Exists(tempFilename) ? new FileInfo(tempFilename).Length : 0;
                    RecordHostSuccess(candidate.DirectUrl, bytes, stopwatch.Elapsed);
                    _sessionStats.RecordDirectSuccess(bytes, null);
                    if (Logger.IsEnabled(LogLevel.Debug))
                    {
                        var rate = stopwatch.Elapsed.TotalSeconds > 0
                            ? bytes / stopwatch.Elapsed.TotalSeconds
                            : 0;
                        Logger.LogDebug(
                            "{hash}: Direct download succeeded from {url} in {elapsedMs:0}ms ({rate:0} B/s)",
                            directDownload.Hash,
                            SanitizeDirectUrl(candidate.DirectUrl),
                            stopwatch.Elapsed.TotalMilliseconds,
                            rate);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    stopwatch.Stop();
                    lastFailure = ex;
                    RecordHostFailure(candidate.DirectUrl, ex);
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

                    Logger.LogWarning(ex, "{hash}: Direct download failed from {url}, trying another shard.", directDownload.Hash, candidate.DirectUrl);
                }
            }

            return false;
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
            if (await TryCandidatesAsync(pullCandidates, "pull-through-seed", maxAttempts: 1).ConfigureAwait(false))
                return;
        }

        if (hasCandidates.Count > 0)
        {
            if (await TryCandidatesAsync(hasCandidates, "has-file").ConfigureAwait(false))
                return;
        }

        if (pullCandidates.Count > 0)
        {
            if (await TryCandidatesAsync(pullCandidates, "pull-through").ConfigureAwait(false))
                return;
        }

        if (hasCandidates.Count > 0 || pullCandidates.Count > 0)
        {
            if (lastFailure != null)
                throw lastFailure;

            throw new InvalidDataException("All direct download candidates failed.");
        }

        var directUrlFallback = directDownload.DirectDownloadUrl;
        if (!string.IsNullOrWhiteSpace(directUrlFallback))
        {
            Logger.LogDebug(
                "{hash}: No shard candidates; falling back to CDN url {url}",
                directDownload.Hash,
                SanitizeDirectUrl(directUrlFallback));
            var avoidHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                try
                {
                    var requestUri = WithPreferredDirectDownloadFormat(new Uri(directUrlFallback));

                    SetStatus(session, directUrlFallback, DownloadStatus.WaitingForSlot);
                    var resume = await PrepareResumeAsync(requestUri).ConfigureAwait(false);
                    if (resume.Offset > 0)
                    {
                        EnsureTransferredBytesAtLeast(session, directUrlFallback, resume.Offset);
                    }

                    if (resume.IsComplete)
                    {
                        Logger.LogDebug(
                            "{hash}: Reusing complete ASCF direct download temp file from {url} ({bytes} bytes)",
                            directDownload.Hash,
                            SanitizeDirectUrl(directUrlFallback),
                            resume.Offset);
                        return;
                    }

                    await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
                    {
                        SetStatus(session, directUrlFallback, DownloadStatus.Downloading);
                        Logger.LogDebug("Beginning direct download of {hash} from {url}", directDownload.Hash, directUrlFallback);

                        await DownloadFileThrottled(requestUri, tempFilename, progress, callback: null, ct, withToken: false, allowResume: true, slowSettings: slowSettings, resumeFromOverride: resume.Offset)
                            .ConfigureAwait(false);
                    }

                    return;
                }
                catch (Exception ex)
                {
                    RecordHostFailure(directUrlFallback, ex);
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

                    Logger.LogWarning(ex, "{hash}: Direct download failed from {url}, trying another shard.", directDownload.Hash, directUrlFallback);

                    if (!await TrySwitchDirectDownloadAsync(session, directDownload, avoidHosts, ct).ConfigureAwait(false))
                        throw;

                    directUrlFallback = directDownload.DirectDownloadUrl;
                    if (string.IsNullOrWhiteSpace(directUrlFallback))
                        throw;
                }
            }
        }

        throw new InvalidDataException("No direct download candidates were available.");
    }

    private async Task<bool> TryProcessXuastcDerivedDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        (string Extension, string GamePath) replacement,
        string statusKey,
        IProgress<long> progress,
        SemaphoreSlim decompressionLimiter,
        CancellationToken ct,
        bool skipDownscale)
    {
        if (!ShouldUseXuastcDerivedDirect(directDownload, replacement, out var derivedFile))
        {
            return false;
        }

        var candidates = BuildCandidates(derivedFile.DirectUrls);
        if (candidates.Count == 0)
        {
            return false;
        }

        var tempFilename = _fileDbManager.GetCacheFilePath(
            $"{directDownload.Hash}.{Guid.NewGuid():N}",
            "xuastc.ascf.bin");
        var slowSettings = BuildSlowDownloadSettings();
        Exception? lastFailure = null;
        var completed = false;

        foreach (var candidate in OrderCandidatesByHealth(candidates))
        {
            ct.ThrowIfCancellationRequested();

            var requestUri = new Uri(candidate.DirectUrl);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
                await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
                {
                    SetStatus(session, statusKey, DownloadStatus.Downloading);
                    await DownloadFileThrottled(
                            requestUri,
                            tempFilename,
                            progress,
                            callback: null,
                            ct,
                            withToken: false,
                            allowResume: true,
                            slowSettings: slowSettings)
                        .ConfigureAwait(false);
                }

                stopwatch.Stop();
                var bytes = File.Exists(tempFilename) ? new FileInfo(tempFilename).Length : 0;
                if (bytes != derivedFile.Size)
                {
                    throw new InvalidDataException(
                        $"{directDownload.Hash}: XUASTC derived download size mismatch (expected {derivedFile.Size}, got {bytes}).");
                }

                SetStatus(session, statusKey, DownloadStatus.Decompressing);
                await decompressionLimiter.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var derivedPath = await _textureDerivedCacheService
                        .TryPersistDownloadedXuastcAsync(
                            directDownload.Hash,
                            tempFilename,
                            derivedFile.Profile,
                            ct)
                        .ConfigureAwait(false);

                    if (string.IsNullOrWhiteSpace(derivedPath))
                    {
                        throw new InvalidDataException($"{directDownload.Hash}: XUASTC derived texture could not be persisted.");
                    }

                    if (!skipDownscale)
                    {
                        var textureDecision = _textureDownscaleService.EvaluateScheduleDecision(directDownload.Hash, derivedPath, replacement.GamePath);
                        if (textureDecision.ShouldSchedule)
                        {
                            _textureDownscaleService.ScheduleDownscale(
                                directDownload.Hash,
                                derivedPath,
                                () => textureDecision.MapKind,
                                ct);
                        }
                    }

                    RecordHostSuccess(candidate.DirectUrl, bytes, stopwatch.Elapsed);
                    _sessionStats.RecordDirectSuccess(bytes, null);
                    CompleteOwnedDownload(session, directDownload.Hash, true);
                    _fileCompactor.NotifyFileWritten(derivedPath);
                    MarkTransferredFiles(session, statusKey, 1);
                    SetStatus(session, statusKey, DownloadStatus.Completed);
                    Logger.LogDebug("Finished XUASTC derived direct download of {hash}.", directDownload.Hash);
                    completed = true;
                }
                finally
                {
                    decompressionLimiter.Release();
                    TryDeleteDownloadArtifacts(tempFilename);
                }

                if (completed)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteDownloadArtifacts(tempFilename);
                throw;
            }
            catch (Exception ex)
            {
                stopwatch.Stop();
                lastFailure = ex;
                RecordHostFailure(candidate.DirectUrl, ex);
                _sessionStats.RecordDirectFailure(directDownload.Hash, candidate.DirectUrl, ex.GetType().Name, ex.Message);
                TryDeleteDownloadArtifacts(tempFilename);

                Logger.LogInformation(
                    ex,
                    "{hash}: XUASTC derived direct download failed from {url}; trying canonical download.",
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
            Logger.LogDebug(lastFailure, "{hash}: All XUASTC derived direct candidates failed.", directDownload.Hash);
        }

        SetStatus(session, statusKey, DownloadStatus.WaitingForSlot);
        return false;
    }

    private bool ShouldUseXuastcDerivedDirect(
        DownloadFileTransfer directDownload,
        (string Extension, string GamePath) replacement,
        out DownloadFileDerivedDto derivedFile)
    {
        derivedFile = null!;
        if (!ShouldRequestXuastcDerivedMetadata() || !IsTextureReplacement(replacement))
        {
            return false;
        }

        var profile = _orchestrator.XuastcDerivedProfile;
        derivedFile = directDownload.FindDerivedFile(LightlessFiles.Derived_Xuastc, profile)
            ?? directDownload.FindDerivedFile(LightlessFiles.Derived_Xuastc, string.Empty)!;
        return derivedFile is not null
            && derivedFile.Size > 0
            && derivedFile.DirectUrls is { Count: > 0 };
    }

    private static bool IsTextureReplacement((string Extension, string GamePath) replacement)
    {
        var extension = replacement.Extension.TrimStart('.');
        return extension.Equals("tex", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("atex", StringComparison.OrdinalIgnoreCase)
            || replacement.GamePath.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
            || replacement.GamePath.EndsWith(".atex", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ProcessDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        TrackedTaskCollection decompressionTasks,
        SemaphoreSlim decompressionLimiter,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        if (!ShouldUseDirectDownloads() || string.IsNullOrEmpty(directDownload.DirectDownloadUrl))
        {
            try
            {
                var queuedStatusKey = BuildQueuedStatusKey(directDownload);
                ReplaceStatusKey(session, directDownload.DirectDownloadUrl, queuedStatusKey, directDownload.Total);
                var queuedProgress = CreateInlineProgress(bytes => AddTransferredBytes(session, queuedStatusKey, bytes));

                await ProcessDirectAsQueuedFallbackAsync(session, directDownload, queuedStatusKey, replacementLookup, rawSizeLookup, queuedProgress, ct, skipDownscale, skipDecimation, decompressionTasks, decompressionLimiter).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "{hash}: Error during direct queued fallback; continuing remaining downloads.", directDownload.Hash);
                CompleteOwnedDownload(session, directDownload.Hash, false);
                if (!string.IsNullOrWhiteSpace(directDownload.DirectDownloadUrl))
                    SetStatus(session, directDownload.DirectDownloadUrl, DownloadStatus.Completed);
            }
            return;
        }

        if (!replacementLookup.TryGetValue(directDownload.Hash, out var repl))
        {
            Logger.LogWarning("{hash}: No replacement data found for direct download.", directDownload.Hash);
            SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
            CompleteOwnedDownload(session, directDownload.Hash, false);
            return;
        }

        var directStatusKey = directDownload.DirectDownloadUrl!;
        var progress = CreateInlineProgress(bytes => AddTransferredBytes(session, directStatusKey, bytes));
        if (await TryProcessXuastcDerivedDirectAsync(
                session,
                directDownload,
                repl,
                directStatusKey,
                progress,
                decompressionLimiter,
                ct,
                skipDownscale).ConfigureAwait(false))
        {
            return;
        }

        var tempFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, GetDirectDownloadTempExtension());
        var decompressionQueued = false;

        try
        {
            await DownloadDirectWithShardFailoverAsync(session, directDownload, tempFilename, progress, ct).ConfigureAwait(false);

            Interlocked.Exchange(ref _consecutiveDirectDownloadFailures, 0);

            var finalFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, repl.Extension);

            SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Decompressing);
            _ = EnqueueLimitedTaskWithFailureHandler(
                decompressionTasks,
                decompressionLimiter,
                async token =>
                {
                    await using var mutationLease = await _assetReadinessService
                        .AcquireMutationLeaseAsync(directDownload.Hash, repl.Extension, token)
                        .ConfigureAwait(false);

                    RegisterExpectedManagedCacheCreate(finalFilename);
                    var decodedFile = await ClientAscfCodec
                        .DecodeDownloadToFileAsync(tempFilename, finalFilename, directDownload.Hash, token)
                        .ConfigureAwait(false);

                    if (directDownload.TotalRaw > 0 && decodedFile.RawSize != directDownload.TotalRaw)
                    {
                        throw new InvalidDataException(
                            $"{directDownload.Hash}: Decompressed size mismatch (expected {directDownload.TotalRaw}, got {decodedFile.RawSize})");
                    }

                    var persisted = await PersistFileToStorageAsync(
                        session,
                        directDownload.Hash,
                        finalFilename,
                        repl.GamePath,
                        skipDownscale,
                        skipDecimation,
                        null,
                        token,
                        validatedContentHash: decodedFile.VerifiedHash,
                        completeOwnedDownload: false).ConfigureAwait(false);

                    if (!persisted)
                        throw new InvalidDataException($"{directDownload.Hash}: Direct download failed persistence validation.");

                    CompleteOwnedDownload(session, directDownload.Hash, true);
                    _fileCompactor.NotifyFileWritten(finalFilename);
                    MarkTransferredFiles(session, directDownload.DirectDownloadUrl!, 1);
                    SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
                    Logger.LogDebug("Finished direct download of {hash}.", directDownload.Hash);
                },
                async (ex, token) =>
                {
                    var expectedDirectDownloadFailure = ex is InvalidDataException;
                    var failureCount = expectedDirectDownloadFailure ? 0 : Interlocked.Increment(ref _consecutiveDirectDownloadFailures);

                    if (expectedDirectDownloadFailure)
                        Logger.LogInformation(ex, "{hash}: Direct download unavailable, attempting queued fallback.", directDownload.Hash);
                    else
                        Logger.LogWarning(ex, "{hash}: Direct download failed, attempting queued fallback.", directDownload.Hash);

                    try
                    {
                        var queuedStatusKey = BuildQueuedStatusKey(directDownload);
                        ReplaceStatusKey(session, directStatusKey, queuedStatusKey, directDownload.Total);
                        var queuedProgress = CreateInlineProgress(bytes => AddTransferredBytes(session, queuedStatusKey, bytes));

                        await ProcessDirectAsQueuedFallbackAsync(session, directDownload, queuedStatusKey, replacementLookup, rawSizeLookup, queuedProgress, token, skipDownscale, skipDecimation, decompressionTasks, decompressionLimiter).ConfigureAwait(false);

                        if (!expectedDirectDownloadFailure && failureCount >= 3 && !_disableDirectDownloads)
                        {
                            _disableDirectDownloads = true;
                            Logger.LogWarning("Disabling direct downloads for this session after {count} consecutive failures.", failureCount);
                        }
                    }
                    catch (Exception fallbackEx)
                    {
                        Logger.LogWarning(fallbackEx, "{hash}: Error during direct download fallback; continuing remaining downloads.", directDownload.Hash);
                        CompleteOwnedDownload(session, directDownload.Hash, false);
                        SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
                    }
                },
                ct,
                () =>
                {
                    TryDeleteDownloadArtifacts(tempFilename);
                });
            decompressionQueued = true;
        }
        catch (OperationCanceledException ex)
        {
            if (ct.IsCancellationRequested)
                Logger.LogDebug("{hash}: Direct download cancelled by caller, discarding file.", directDownload.Hash);
            else
                Logger.LogWarning(ex, "{hash}: Direct download cancelled unexpectedly.", directDownload.Hash);

            CompleteOwnedDownload(session, directDownload.Hash, false);
            SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
        }
        catch (Exception ex)
        {
            var expectedDirectDownloadFailure = ex is InvalidDataException;
            var failureCount = expectedDirectDownloadFailure ? 0 : Interlocked.Increment(ref _consecutiveDirectDownloadFailures);

            if (expectedDirectDownloadFailure)
                Logger.LogInformation(ex, "{hash}: Direct download unavailable, attempting queued fallback.", directDownload.Hash);
            else
                Logger.LogWarning(ex, "{hash}: Direct download failed, attempting queued fallback.", directDownload.Hash);

            try
            {
                var queuedStatusKey = BuildQueuedStatusKey(directDownload);
                ReplaceStatusKey(session, directStatusKey, queuedStatusKey, directDownload.Total);
                var queuedProgress = CreateInlineProgress(bytes => AddTransferredBytes(session, queuedStatusKey, bytes));

                await ProcessDirectAsQueuedFallbackAsync(session, directDownload, queuedStatusKey, replacementLookup, rawSizeLookup, queuedProgress, ct, skipDownscale, skipDecimation, decompressionTasks, decompressionLimiter).ConfigureAwait(false);

                if (!expectedDirectDownloadFailure && failureCount >= 3 && !_disableDirectDownloads)
                {
                    _disableDirectDownloads = true;
                    Logger.LogWarning("Disabling direct downloads for this session after {count} consecutive failures.", failureCount);
                }
            }
            catch (Exception fallbackEx)
            {
                Logger.LogWarning(fallbackEx, "{hash}: Error during direct download fallback; continuing remaining downloads.", directDownload.Hash);
                CompleteOwnedDownload(session, directDownload.Hash, false);
                SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
            }
        }
        finally
        {
            if (!decompressionQueued)
            {
                TryDeleteDownloadArtifacts(tempFilename);
            }
        }
    }
    private async Task ProcessDirectAsQueuedFallbackAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        string statusKey,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        IProgress<long> progress,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation,
        TrackedTaskCollection decompressionTasks,
        SemaphoreSlim decompressionLimiter)
    {
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

        using var requestIdResponse = await SendQueueRequestAsync(
            HttpMethod.Post,
            LightlessFiles.RequestEnqueueFullPath(directDownload.DownloadUri, GetPreferredDownloadFormat()),
            [directDownload],
            ct).ConfigureAwait(false);

        var requestId = await ReadRequestIdResponseAsync(requestIdResponse, 1, ct).ConfigureAwait(false);
        var blockFile = _fileDbManager.GetCacheFilePath(requestId.ToString("N"), "blk");
        var fi = new FileInfo(blockFile);
        var decompressionQueued = false;

        try
        {
            await DownloadQueuedBlockFileAsync(session, statusKey, requestId, [directDownload], blockFile, progress, ct).ConfigureAwait(false);

            if (!File.Exists(blockFile))
            {
                Logger.LogWarning("{dlName}: Block file missing before extraction, skipping", fi.Name);
                SetStatus(session, statusKey, DownloadStatus.Completed);
                return;
            }

            SetStatus(session, statusKey, DownloadStatus.Decompressing);
            await EnqueueLimitedTask(
                decompressionTasks,
                decompressionLimiter,
                async token =>
                {
                    try
                    {
                        await DecompressBlockFileAsync(session, statusKey, blockFile, replacementLookup, rawSizeLookup, $"fallback-{directDownload.Hash}", token, skipDownscale, skipDecimation)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        TryDeleteCacheFile(blockFile);
                        CompleteOwnedDownload(session, directDownload.Hash, false);
                    }
                },
                ct);
            decompressionQueued = true;
        }
        finally
        {
            if (!decompressionQueued)
            {
                TryDeleteCacheFile(blockFile);
                SetStatus(session, statusKey, DownloadStatus.Completed);
                CompleteOwnedDownload(session, directDownload.Hash, false);
            }
        }
    }

    private async Task<bool> TrySwitchDirectDownloadAsync(
        DownloadSession session,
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

        var results = await FilesGetSizes([directDownload.Hash], ct, avoidHosts).ConfigureAwait(false);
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
        ReplaceStatusKey(session, currentUrl, dto.CDNDownloadUrl, directDownload.Total);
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

    private async Task<List<DownloadFileDto>> FilesGetSizes(
        List<string> hashes,
        CancellationToken ct,
        IReadOnlyCollection<string>? avoidHosts = null,
        bool requestDerivedMetadata = false)
    {
        if (!_orchestrator.IsInitialized)
            throw new InvalidOperationException("FileTransferManager is not initialized");

        using var response = await _orchestrator.SendRequestAsync(
            HttpMethod.Post,
            AppendAvoidHostsToUri(
                LightlessFiles.ServerFilesGetSizesFullPath(
                    _orchestrator.FilesCdnUri!,
                    GetPreferredDownloadFormat(),
                    requestDerivedMetadata ? GetPreferredDerivedDownloadKind() : null),
                avoidHosts),
            hashes,
            ct).ConfigureAwait(false);

        return await ReadJsonResponseAsync<List<DownloadFileDto>>(
            response,
            $"FilesGetSizes for {hashes.Count} hashes",
            ct).ConfigureAwait(false) ?? [];
    }

    private string? GetPreferredDerivedDownloadKind()
        => ShouldRequestXuastcDerivedMetadata() ? LightlessFiles.Derived_Xuastc : null;

    private bool ShouldRequestXuastcDerivedMetadata()
        => _orchestrator.SupportsXuastcDerivedDownload
            && _textureDerivedCacheService.ShouldRequestXuastcDownloads;

    private static (HashSet<string>? MetadataHashes, HashSet<string>? CacheSatisfiedHashes) BuildXuastcTextureHashSets(
        IReadOnlyList<FileReplacementData> fileReplacement)
    {
        HashSet<string>? metadataHashes = null;
        HashSet<string>? mixedUseHashes = null;
        foreach (var replacement in fileReplacement)
        {
            if (replacement == null || string.IsNullOrWhiteSpace(replacement.Hash))
            {
                continue;
            }

            if (IsTextureReplacement(replacement))
            {
                metadataHashes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                metadataHashes.Add(replacement.Hash);
            }

            if (!IsOnlyTextureReplacement(replacement))
            {
                mixedUseHashes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                mixedUseHashes.Add(replacement.Hash);
            }
        }

        if (metadataHashes is null)
        {
            return (null, null);
        }

        var cacheSatisfiedHashes = new HashSet<string>(metadataHashes, StringComparer.OrdinalIgnoreCase);
        if (mixedUseHashes is not null)
        {
            cacheSatisfiedHashes.ExceptWith(mixedUseHashes);
        }

        return (metadataHashes, cacheSatisfiedHashes.Count == 0 ? null : cacheSatisfiedHashes);
    }

    private static bool IsTextureReplacement(FileReplacementData replacement)
    {
        foreach (var path in replacement.GamePaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOnlyTextureReplacement(FileReplacementData replacement)
    {
        var hasPath = false;
        foreach (var path in replacement.GamePaths ?? [])
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            hasPath = true;
            if (!path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)
                && !path.EndsWith(".atex", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return hasPath;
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
            return JsonSerializer.Deserialize<T>(content, HttpJsonOptions);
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
        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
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
        string filePath,
        string gamePath,
        bool skipDownscale,
        bool skipDecimation,
        byte[]? decompressedData,
        CancellationToken cancellationToken,
        string? validatedContentHash = null,
        bool completeOwnedDownload = true)
    {
        var fi = new FileInfo(filePath);
        var persisted = false;

        var accessTimeUtc = GetNextCacheAccessTimeUtc();
        fi.CreationTime = GetRandomDayInThePast();
        fi.LastAccessTimeUtc = accessTimeUtc;
        fi.LastWriteTime = GetRandomDayInThePast();

        try
        {
            var algo = Crypto.DetectAlgo(fileHash);
            string computedHash;
            try
            {
                if (!string.IsNullOrWhiteSpace(validatedContentHash))
                {
                    computedHash = validatedContentHash;
                }
                else if (decompressedData != null)
                {
                    computedHash = Crypto.ComputeHash(decompressedData, algo);
                }
                else
                {
                    computedHash = await Crypto.ComputeFileHashAsync(filePath, algo, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Error hashing downloaded file {file}", filePath);
                TryDeleteCacheFile(filePath);
                return false;
            }

            if (!string.Equals(computedHash, fileHash, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogError("Hash mismatch after download, got {hash}, expected {expectedHash}, deleting file",
                    computedHash, fileHash);
                TryDeleteCacheFile(filePath);
                return false;
            }

            var entry = _fileDbManager.CreateCacheEntryWithKnownHash(filePath, fileHash, computedHash);
            if (entry != null && string.Equals(entry.Hash, fileHash, StringComparison.OrdinalIgnoreCase))
            {
                persisted = true;
            }

            if (!skipDownscale)
            {
                var textureDecision = _textureDownscaleService.EvaluateScheduleDecision(fileHash, filePath, gamePath);
                if (textureDecision.ShouldSchedule)
                {
                    _textureDownscaleService.ScheduleDownscale(
                        fileHash,
                        filePath,
                        () => textureDecision.MapKind,
                        cancellationToken);
                }
                else if (Logger.IsEnabled(LogLevel.Debug))
                {
                    Logger.LogDebug(
                        "Skipping queued texture processing for {Hash}; {Reason} ({Decision})",
                        fileHash,
                        textureDecision.Reason,
                        textureDecision.Kind);
                }
            }

            if (!skipDecimation && _modelDecimationService.ShouldScheduleDecimation(fileHash, filePath, gamePath))
            {
                _modelDecimationService.ScheduleDecimation(fileHash, filePath, gamePath, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Error creating cache entry");
        }
        finally
        {
            if (completeOwnedDownload)
                CompleteOwnedDownload(session, fileHash, persisted);
        }

        return persisted;
    }

    private string GetDirectDownloadTempExtension()
        => _orchestrator.SupportsAscfDownload ? "ascf.bin" : "lz4.bin";

    private static Task EnqueueLimitedTask(
        TrackedTaskCollection tasks,
        SemaphoreSlim limiter,
        Func<CancellationToken, Task> work,
        CancellationToken ct)
    {
        var task = Task.Run(async () =>
        {
            await limiter.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await work(ct).ConfigureAwait(false);
            }
            finally
            {
                limiter.Release();
            }
        }, ct);

        tasks.Add(task);
        return task;
    }

    private static Task EnqueueLimitedTaskWithFailureHandler(
        TrackedTaskCollection tasks,
        SemaphoreSlim limiter,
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

                await limiter.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await work(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failure = ex;
                }
                finally
                {
                    limiter.Release();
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
        }, ct);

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

    private static IProgress<long> CreateInlineProgress(Action<long> callback) => new InlineProgress(callback);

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

    private sealed class InlineProgress : IProgress<long>
    {
        private readonly Action<long> _callback;
        public InlineProgress(Action<long> callback) => _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        public void Report(long value) => _callback(value);
    }
}
