using K4os.Compression.LZ4;
using K4os.Compression.LZ4.Legacy;
using LightlessSync.API.Data;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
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
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text;

namespace LightlessSync.WebAPI.Files;

public partial class FileDownloadManager : DisposableMediatorSubscriberBase
{
    private readonly FileCompactor _fileCompactor;
    private readonly FileCacheManager _fileDbManager;
    private readonly BlacklistService? _blacklist;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly LightlessConfigService _configService;
    private readonly TextureDownscaleService _textureDownscaleService;
    private readonly ModelDecimationService _modelDecimationService;
    private readonly TextureMetadataHelper _textureMetadataHelper;
    private readonly FileDownloadDeduplicator _downloadDeduplicator;
    private readonly AssetReadinessService _assetReadinessService;

    private readonly ConcurrentDictionary<GameObjectHandler, DownloadSession> _activeSessions = new();
    private readonly ConcurrentDictionary<GameObjectHandler, ConcurrentQueue<DownloadRequest>> _downloadQueues = new();
    private readonly TaskRegistry<GameObjectHandler> _downloadQueueWaiters = new();
    private readonly ConcurrentDictionary<ThrottledStream, byte> _activeDownloadStreams;
    private readonly SemaphoreSlim _decompressGate =
    new(Math.Max(1, Environment.ProcessorCount / 2), Math.Max(1, Environment.ProcessorCount / 2));
    private readonly ShardHealthTracker _shardHealthTracker;
    private long _downloadFinishedEventId;

    private volatile bool _disableDirectDownloads;
    private int _consecutiveDirectDownloadFailures;
    private bool _lastConfigDirectDownloadsState;
    private static readonly TimeSpan NoProgressTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QueueReadyTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ThroughputWindow = TimeSpan.FromSeconds(15);
    private const long MinTrackedFileBytes = 1024 * 1024;
    private const long MinBytesPerSecondFloor = 1024 * 1024;
    private const int MinPullThroughSeedPercent = 10;
    private const int MaxPullThroughSeedPercent = 30;

    public FileDownloadManager(
        ILogger<FileDownloadManager> logger,
        LightlessMediator mediator,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileCacheManager,
        FileCompactor fileCompactor,
        LightlessConfigService configService,
        TextureDownscaleService textureDownscaleService,
        ModelDecimationService modelDecimationService,
        TextureMetadataHelper textureMetadataHelper,
        ShardHealthTracker shardHealthTracker,
        FileDownloadDeduplicator downloadDeduplicator,
        AssetReadinessService assetReadinessService,
        BlacklistService? blacklist) : base(logger, mediator)
    {
        _orchestrator = orchestrator;
        _fileDbManager = fileCacheManager;
        _fileCompactor = fileCompactor;
        _configService = configService;
        _textureDownscaleService = textureDownscaleService;
        _modelDecimationService = modelDecimationService;
        _textureMetadataHelper = textureMetadataHelper;
        _downloadDeduplicator = downloadDeduplicator;
        _assetReadinessService = assetReadinessService;
        _shardHealthTracker = shardHealthTracker;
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
        });
    }

    private bool IsBlacklisted(string? uid) => !string.IsNullOrWhiteSpace(uid) && _blacklist?.IsBlacklisted(uid) == true;
    public List<DownloadFileTransfer> CurrentDownloads => [.. _activeSessions.Values.SelectMany(s => s.Downloads)];
    public List<FileTransfer> ForbiddenTransfers => _orchestrator.ForbiddenTransfers;
    public bool IsReady => _orchestrator.IsInitialized;
    public bool IsDownloading => !_activeSessions.IsEmpty || _downloadQueues.Any(kvp => !kvp.Value.IsEmpty);

    public bool IsDownloadingFor(GameObjectHandler? handler)
    {
        if (handler is null)
            return false;

        return _activeSessions.ContainsKey(handler)
            || (_downloadQueues.TryGetValue(handler, out var queue) && !queue.IsEmpty);
    }

    public int GetPendingDownloadCount(GameObjectHandler? handler)
    {
        if (handler is null)
            return 0;

        var count = 0;

        if (_activeSessions.TryGetValue(handler, out var session))
            count += session.Downloads.Count;

        if (_downloadQueues.TryGetValue(handler, out var queue))
        {
            foreach (var request in queue)
                count += request.Session.Downloads.Count;
        }

        return count;
    }

    private bool ShouldUseDirectDownloads()
        => _configService.Current.EnableDirectDownloads && !_disableDirectDownloads;

    public static void MungeBuffer(Span<byte> buffer)
    {
        for (int i = 0; i < buffer.Length; ++i)
            buffer[i] ^= 42;
    }

    public void ClearDownload()
    {
        foreach (var session in _activeSessions.Values.ToList())
            ClearDownload(session);

        Mediator.Publish(new DownloadClearedMessage());
    }

    private void ClearDownload(DownloadSession session)
    {
        foreach (var hash in session.OwnedDownloads.Keys.ToList())
        {
            CompleteOwnedDownload(session, hash, false);
        }

        session.Status.Clear();
        session.OwnedDownloads.Clear();
        session.OwnedDownloadExtensions.Clear();
        session.Downloads.Clear();

        if (session.Handler is not null)
            _activeSessions.TryRemove(session.Handler, out _);
    }

    public async Task DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null)
    {
        var downloads = await InitiateDownloadList(gameObject, fileReplacementDto, ct, ownerUid: ownerUid).ConfigureAwait(false);
        await DownloadFiles(gameObject, fileReplacementDto, downloads, ct, skipDownscale, skipDecimation).ConfigureAwait(false);
    }

    public Task DownloadFiles(GameObjectHandler? gameObject, List<FileReplacementData> fileReplacementDto, List<DownloadFileTransfer> downloads, CancellationToken ct, bool skipDownscale = false, bool skipDecimation = false, string? ownerUid = null)
    {
        var session = new DownloadSession(gameObject, downloads, ownerUid);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new DownloadRequest(session, fileReplacementDto, ct, skipDownscale, skipDecimation, completion);
        return EnqueueDownloadAsync(request);
    }

    private Task EnqueueDownloadAsync(DownloadRequest request)
    {
        var handler = request.Session.Handler;
        if (handler is null)
        {
            _ = ExecuteDownloadRequestAsync(request);
            return request.Completion.Task;
        }

        var queue = _downloadQueues.GetOrAdd(handler, _ => new ConcurrentQueue<DownloadRequest>());
        queue.Enqueue(request);

        _ = _downloadQueueWaiters.GetOrStart(handler, () => ProcessDownloadQueueAsync(handler));

        return request.Completion.Task;
    }

    private async Task ProcessDownloadQueueAsync(GameObjectHandler handler)
    {
        if (!_downloadQueues.TryGetValue(handler, out var queue))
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
            request.Completion.TrySetCanceled(request.CancellationToken);
            return;
        }

        if (IsBlacklisted(request.Session.OwnerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", request.Session.OwnerUid);
            request.Completion.TrySetResult(true);
            return;
        }

        var session = request.Session;
        if (session.Handler is not null)
        {
            _activeSessions[session.Handler] = session;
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
                Mediator.Publish(new DownloadFinishedMessage(session.Handler, Interlocked.Increment(ref _downloadFinishedEventId)));
                _activeSessions.TryRemove(session.Handler, out _);
            }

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
        public DownloadSession(GameObjectHandler? handler, List<DownloadFileTransfer> downloads, string? ownerUid)
        {
            Handler = handler;
            ObjectName = handler?.Name ?? "Unknown";
            Downloads = downloads;
            OwnerUid = ownerUid;
        }

        public GameObjectHandler? Handler { get; }
        public string ObjectName { get; }
        public List<DownloadFileTransfer> Downloads { get; }
        public string? OwnerUid { get; }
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
            }
        }
        catch
        {
            // ignore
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

    private static async Task ReadExactlyAsync(FileStream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.Slice(offset), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private static async Task CopyExactlyAsync(Stream source, Stream destination, long bytesToCopy, CancellationToken ct)
    {
        if (bytesToCopy <= 0)
            return;

        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long remaining = bytesToCopy;
            while (remaining > 0)
            {
                int read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException();
                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<long> DecompressWrappedLz4ToFileAsync(string compressedPath, string outputPath, CancellationToken ct)
    {
        await using var input = new FileStream(compressedPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] header = new byte[8];
        await ReadExactlyAsync(input, header, ct).ConfigureAwait(false);

        int outputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        int inputLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));

        if (outputLength < 0 || inputLength < 0)
            throw new InvalidDataException("LZ4 header contained a negative length.");

        long remainingLength = input.Length - 8;
        if (inputLength > remainingLength)
            throw new InvalidDataException("LZ4 header length exceeds file size.");

        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        if (outputLength == 0)
        {
            await using var emptyStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await emptyStream.FlushAsync(ct).ConfigureAwait(false);
            return 0;
        }

        if (inputLength >= outputLength)
        {
            await using var outputStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await CopyExactlyAsync(input, outputStream, inputLength, ct).ConfigureAwait(false);
            await outputStream.FlushAsync(ct).ConfigureAwait(false);
            return outputLength;
        }

        await using var mappedOutputStream = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.SequentialScan);
        mappedOutputStream.SetLength(outputLength);

        using var inputMap = MemoryMappedFile.CreateFromFile(compressedPath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        using var inputView = inputMap.CreateViewAccessor(8, inputLength, MemoryMappedFileAccess.Read);
        using var outputMap = MemoryMappedFile.CreateFromFile(mappedOutputStream, null, outputLength, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        using var outputView = outputMap.CreateViewAccessor(0, outputLength, MemoryMappedFileAccess.Write);

        unsafe
        {
            byte* inputPtr = null;
            byte* outputPtr = null;
            try
            {
                inputView.SafeMemoryMappedViewHandle.AcquirePointer(ref inputPtr);
                outputView.SafeMemoryMappedViewHandle.AcquirePointer(ref outputPtr);

                inputPtr += inputView.PointerOffset;
                outputPtr += outputView.PointerOffset;

                int decoded = LZ4Codec.Decode(inputPtr, inputLength, outputPtr, outputLength);
                if (decoded != outputLength)
                    throw new InvalidDataException($"LZ4 decode length mismatch (expected {outputLength}, got {decoded}).");
            }
            finally
            {
                if (inputPtr != null)
                    inputView.SafeMemoryMappedViewHandle.ReleasePointer();
                if (outputPtr != null)
                    outputView.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        outputView.Flush();
        return outputLength;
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
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                response?.Dispose();
                retryCount++;

                Logger.LogWarning(ex, "Cancellation/timeout during download of {requestUrl}. Attempt {attempt} of {maxRetries}", requestUrl, retryCount, maxRetries);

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
                Logger.LogWarning(ex, "Error during download of {requestUrl}, HttpStatusCode: {code}", requestUrl, ex.StatusCode);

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

                using var resp = await _orchestrator.SendRequestAsync(
                    HttpMethod.Get,
                    LightlessFiles.RequestCheckQueueFullPath(downloadFileTransfer[0].DownloadUri, requestId),
                    downloadFileTransfer.Select(t => t.Hash).ToList(),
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

            var requestUrl = LightlessFiles.CacheGetFullPath(transfers[0].DownloadUri, requestId);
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

                    try
                    {
                        if (fileLengthBytes < 0 || fileLengthBytes > int.MaxValue)
                            throw new InvalidDataException($"Invalid block entry length: {fileLengthBytes}");

                        var len = checked((int)fileLengthBytes);

                        if (!replacementLookup.TryGetValue(fileHash, out var repl))
                        {
                            Logger.LogWarning("{dlName}: No replacement mapping for {fileHash}", downloadLabel, fileHash);
                            CompleteOwnedDownload(session, fileHash, false);
                            // still need to skip bytes:
                            var skip = checked((int)fileLengthBytes);
                            fileBlockStream.Position += skip;
                            continue;
                        }

                        var filePath = _fileDbManager.GetCacheFilePath(fileHash, repl.Extension);
                        Logger.LogTrace("{dlName}: Decompressing {file}:{len} => {dest}", downloadLabel, fileHash, fileLengthBytes, filePath);

                        var compressed = new byte[len];

                        await ReadExactlyAsync(fileBlockStream, compressed.AsMemory(0, len), ct).ConfigureAwait(false);

                        MungeBuffer(compressed);
                        var decompressed = LZ4Wrapper.Unwrap(compressed);

                        if (rawSizeLookup.TryGetValue(fileHash, out var expectedRawSize)
                            && expectedRawSize > 0
                            && decompressed.LongLength != expectedRawSize)
                        {
                            Logger.LogWarning("{dlName}: Decompressed size mismatch for {fileHash} (expected {expected}, got {actual})",
                                downloadLabel, fileHash, expectedRawSize, decompressed.LongLength);
                            CompleteOwnedDownload(session, fileHash, false);
                            continue;
                        }

                        await _fileCompactor.WriteAllBytesAsync(filePath, decompressed, ct).ConfigureAwait(false);
                        PersistFileToStorage(session, fileHash, filePath, repl.GamePath, skipDownscale, skipDecimation, ct);
                    }
                    catch (EndOfStreamException)
                    {
                        Logger.LogWarning("{dlName}: Failure to extract file {fileHash}, stream ended prematurely", downloadLabel, fileHash);
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                    catch (Exception e)
                    {
                        Logger.LogWarning(e, "{dlName}: Error during decompression", downloadLabel);
                        CompleteOwnedDownload(session, fileHash, false);
                    }
                }
            }

            SetStatus(session, downloadStatusKey, DownloadStatus.Completed);
        }
        catch (EndOfStreamException)
        {
            Logger.LogDebug("{dlName}: Failure to extract file header data, stream ended", downloadLabel);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{dlName}: Error during block file read", downloadLabel);
        }
    }

    public async Task<List<DownloadFileTransfer>> InitiateDownloadList(
        GameObjectHandler? gameObjectHandler,
        List<FileReplacementData> fileReplacement,
        CancellationToken ct,
        Guid? ownerToken = null,
        string? ownerUid = null)
    {
        _ = ownerToken;

        if (IsBlacklisted(ownerUid))
        {
            Logger.LogInformation("Download blocked: owner UID is blacklisted ({uid})", ownerUid);
            return [];
        }

        var objectName = gameObjectHandler?.Name ?? "Unknown";
        Logger.LogDebug("Download start: {id}", objectName);

        if (fileReplacement == null || fileReplacement.Count == 0)
        {
            Logger.LogDebug("{dlName}: No file replacements provided", objectName);
            return [];
        }

        var hashes = fileReplacement
            .Where(f => f != null && !string.IsNullOrWhiteSpace(f.Hash))
            .Select(f => f.Hash)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (hashes.Count == 0)
        {
            Logger.LogDebug("{dlName}: No valid hashes to download", objectName);
            return [];
        }

        var missingHashes = new List<string>(hashes.Count);
        foreach (var hash in hashes)
        {
            if (!_fileDbManager.HasValidCacheEntryByHash(hash))
            {
                missingHashes.Add(hash);
            }
        }

        if (missingHashes.Count == 0)
        {
            Logger.LogDebug("{dlName}: All requested hashes already present in cache", objectName);
            return [];
        }

        if (missingHashes.Count < hashes.Count)
        {
            Logger.LogDebug("{dlName}: Skipping {count} hashes already present in cache", objectName, hashes.Count - missingHashes.Count);
        }

        List<DownloadFileDto> downloadFileInfoFromService =
        [
            .. await FilesGetSizes(missingHashes, ct).ConfigureAwait(false),
        ];

        Logger.LogDebug("Files with size 0 or less: {files}",
            string.Join(", ", downloadFileInfoFromService.Where(f => f.Size <= 0).Select(f => f.Hash)));

        foreach (var dto in downloadFileInfoFromService.Where(c => c.IsForbidden))
        {
            if (!_orchestrator.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, dto.Hash, StringComparison.Ordinal)))
                _orchestrator.ForbiddenTransfers.Add(new DownloadFileTransfer(dto));
        }

        var downloads = downloadFileInfoFromService
            .Distinct()
            .Select(d => new DownloadFileTransfer(d))
            .Where(d => d.CanBeTransferred)
            .ToList();

        return downloads;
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

        if (session.Handler is not null)
            Mediator.Publish(new DownloadStartedMessage(session.Handler, session.Status));

        // allow some extra workers so downloads can continue while earlier items decompress.
        var workerDop = Math.Clamp(slots * 2, 2, 16);
        var decompressionTasks = new ConcurrentBag<Task>();
        using var decompressionLimiter = new SemaphoreSlim(CalculateDecompressionLimit(slots));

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
        ConcurrentBag<Task> decompressionTasks,
        SemaphoreSlim decompressionLimiter,
        CancellationToken ct,
        bool skipDownscale,
        bool skipDecimation)
    {
        var statusKey = chunk.StatusKey;

        // enqueue (no slot)
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

        var requestIdResponse = await _orchestrator.SendRequestAsync(
            HttpMethod.Post,
            LightlessFiles.RequestEnqueueFullPath(chunk.Items[0].DownloadUri),
            chunk.Items.Select(c => c.Hash),
            ct).ConfigureAwait(false);

        var requestId = Guid.Parse((await requestIdResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim('"'));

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
        }
        catch (OperationCanceledException)
        {
            Logger.LogDebug("{dlName}: Detected cancellation of download, partially extracting files for {id}", fi.Name, requestId);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{dlName}: Error during batch chunk processing", fi.Name);
            SetStatus(session, statusKey, DownloadStatus.Completed);
        }
        finally
        {
            if (!decompressionQueued)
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

        long TryGetResumeLength()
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

                SetStatus(session, candidate.DirectUrl, DownloadStatus.WaitingForSlot);
                var resumeLength = TryGetResumeLength();
                if (resumeLength > 0)
                {
                    EnsureTransferredBytesAtLeast(session, candidate.DirectUrl, resumeLength);
                }

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
                    {
                        SetStatus(session, candidate.DirectUrl, DownloadStatus.Downloading);

                        await DownloadFileThrottled(new Uri(candidate.DirectUrl), tempFilename, progress, callback: null, ct, withToken: false, allowResume: true, slowSettings: slowSettings, resumeFromOverride: resumeLength)
                            .ConfigureAwait(false);
                    }

                    stopwatch.Stop();
                    var bytes = File.Exists(tempFilename) ? new FileInfo(tempFilename).Length : 0;
                    RecordHostSuccess(candidate.DirectUrl, bytes, stopwatch.Elapsed);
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
                    SetStatus(session, directUrlFallback, DownloadStatus.WaitingForSlot);
                    var resumeLength = TryGetResumeLength();
                    if (resumeLength > 0)
                    {
                        EnsureTransferredBytesAtLeast(session, directUrlFallback, resumeLength);
                    }

                    await using ((await AcquireSlotAsync(ct).ConfigureAwait(false)).ConfigureAwait(false))
                    {
                        SetStatus(session, directUrlFallback, DownloadStatus.Downloading);
                        Logger.LogDebug("Beginning direct download of {hash} from {url}", directDownload.Hash, directUrlFallback);

                        await DownloadFileThrottled(new Uri(directUrlFallback), tempFilename, progress, callback: null, ct, withToken: false, allowResume: true, slowSettings: slowSettings, resumeFromOverride: resumeLength)
                            .ConfigureAwait(false);
                    }

                    return;
                }
                catch (Exception ex)
                {
                    RecordHostFailure(directUrlFallback, ex);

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

    private async Task ProcessDirectAsync(
        DownloadSession session,
        DownloadFileTransfer directDownload,
        Dictionary<string, (string Extension, string GamePath)> replacementLookup,
        IReadOnlyDictionary<string, long> rawSizeLookup,
        ConcurrentBag<Task> decompressionTasks,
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

        var tempFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, "bin");
        var decompressionQueued = false;
        var directStatusKey = directDownload.DirectDownloadUrl!;
        var progress = CreateInlineProgress(bytes => AddTransferredBytes(session, directStatusKey, bytes));

        try
        {
            await DownloadDirectWithShardFailoverAsync(session, directDownload, tempFilename, progress, ct).ConfigureAwait(false);

            Interlocked.Exchange(ref _consecutiveDirectDownloadFailures, 0);

            if (!replacementLookup.TryGetValue(directDownload.Hash, out var repl))
            {
                Logger.LogWarning("{hash}: No replacement data found for direct download.", directDownload.Hash);
                SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
                CompleteOwnedDownload(session, directDownload.Hash, false);
                return;
            }

            var finalFilename = _fileDbManager.GetCacheFilePath(directDownload.Hash, repl.Extension);

            SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Decompressing);
            _ = EnqueueLimitedTask(
                decompressionTasks,
                decompressionLimiter,
                async token =>
                {
                    try
                    {
                        var decompressedLength = await DecompressWrappedLz4ToFileAsync(tempFilename, finalFilename, token).ConfigureAwait(false);

                        if (directDownload.TotalRaw > 0 && decompressedLength != directDownload.TotalRaw)
                        {
                            throw new InvalidDataException(
                                $"{directDownload.Hash}: Decompressed size mismatch (expected {directDownload.TotalRaw}, got {decompressedLength})");
                        }

                        _fileCompactor.NotifyFileWritten(finalFilename);
                        PersistFileToStorage(session, directDownload.Hash, finalFilename, repl.GamePath, skipDownscale, skipDecimation, token);

                        MarkTransferredFiles(session, directDownload.DirectDownloadUrl!, 1);
                        SetStatus(session, directDownload.DirectDownloadUrl!, DownloadStatus.Completed);
                        Logger.LogDebug("Finished direct download of {hash}.", directDownload.Hash);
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
                    }
                    finally
                    {
                        TryDeleteDownloadArtifacts(tempFilename);
                    }
                },
                ct);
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
        ConcurrentBag<Task> decompressionTasks,
        SemaphoreSlim decompressionLimiter)
    {
        SetStatus(session, statusKey, DownloadStatus.WaitingForQueue);

        var requestIdResponse = await _orchestrator.SendRequestAsync(
            HttpMethod.Post,
            LightlessFiles.RequestEnqueueFullPath(directDownload.DownloadUri),
            new[] { directDownload.Hash },
            ct).ConfigureAwait(false);

        var requestId = Guid.Parse((await requestIdResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false)).Trim('"'));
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

    private async Task<List<DownloadFileDto>> FilesGetSizes(List<string> hashes, CancellationToken ct, IReadOnlyCollection<string>? avoidHosts = null)
    {
        if (!_orchestrator.IsInitialized)
            throw new InvalidOperationException("FileTransferManager is not initialized");

        var response = await _orchestrator.SendRequestAsync(
            HttpMethod.Get,
            AppendAvoidHostsToUri(LightlessFiles.ServerFilesGetSizesFullPath(_orchestrator.FilesCdnUri!), avoidHosts),
            hashes,
            ct).ConfigureAwait(false);

        return await response.Content.ReadFromJsonAsync<List<DownloadFileDto>>(cancellationToken: ct).ConfigureAwait(false) ?? [];
    }

    private bool PersistFileToStorage(
        DownloadSession session,
        string fileHash,
        string filePath,
        string gamePath,
        bool skipDownscale,
        bool skipDecimation,
        CancellationToken cancellationToken)
    {
        var fi = new FileInfo(filePath);
        var persisted = false;

        Func<DateTime> RandomDayInThePast()
        {
            DateTime start = new(1995, 1, 1, 1, 1, 1, DateTimeKind.Local);
            Random gen = new();
            int range = (DateTime.Today - start).Days;
            return () => start.AddDays(gen.Next(range));
        }

        fi.CreationTime = RandomDayInThePast().Invoke();
        fi.LastAccessTime = DateTime.Today;
        fi.LastWriteTime = RandomDayInThePast().Invoke();

        try
        {
            var algo = Crypto.DetectAlgo(fileHash);
            string computedHash;
            try
            {
                computedHash = Crypto.ComputeFileHash(filePath, algo);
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

            if (!skipDownscale && _textureDownscaleService.ShouldScheduleDownscale(filePath))
            {
                _textureDownscaleService.ScheduleDownscale(
                    fileHash,
                    filePath,
                    () => _textureMetadataHelper.DetermineMapKind(gamePath, filePath),
                    cancellationToken);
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
            CompleteOwnedDownload(session, fileHash, persisted);
        }

        return persisted;
    }

    private static int CalculateDecompressionLimit(int downloadSlots)
    {
        var cpuBound = Math.Max(1, Math.Min(Environment.ProcessorCount, 4));
        return Math.Clamp(downloadSlots, 1, cpuBound);
    }

    private static Task EnqueueLimitedTask(
        ConcurrentBag<Task> tasks,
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

    private static async Task WaitForAllTasksAsync(ConcurrentBag<Task> tasks)
    {
        while (true)
        {
            var snapshot = tasks.ToArray();
            if (snapshot.Length == 0)
                return;

            await Task.WhenAll(snapshot).ConfigureAwait(false);

            if (tasks.Count == snapshot.Length)
                return;
        }
    }

    private static IProgress<long> CreateInlineProgress(Action<long> callback) => new InlineProgress(callback);

    private sealed class InlineProgress : IProgress<long>
    {
        private readonly Action<long> _callback;
        public InlineProgress(Action<long> callback) => _callback = callback ?? throw new ArgumentNullException(nameof(callback));
        public void Report(long value) => _callback(value);
    }
}
