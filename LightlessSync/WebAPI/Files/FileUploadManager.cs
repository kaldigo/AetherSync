using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Dto.User;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

public sealed class FileUploadManager : DisposableMediatorSubscriberBase
{
    private readonly FileCacheManager _fileDbManager;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ConcurrentDictionary<string, DateTime> _verifiedUploadedHashes = new(StringComparer.Ordinal);
    private readonly Lock _currentUploadsLock = new();
    private readonly Lock _uploadThrottleLock = new();
    private UploadThrottle? _uploadThrottle;
    private readonly Dictionary<string, FileTransfer> _currentUploadsByHash = new(StringComparer.Ordinal);
    private CancellationTokenSource? _uploadCancellationTokenSource = new();
    private int _uploadBatchId;

    public FileUploadManager(ILogger<FileUploadManager> logger, LightlessMediator mediator,
        LightlessConfigService lightlessConfigService,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileDbManager,
        ServerConfigurationManager serverManager) : base(logger, mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _orchestrator = orchestrator;
        _fileDbManager = fileDbManager;
        _serverManager = serverManager;

        Mediator.Subscribe<DisconnectedMessage>(this, (msg) =>
        {
            Reset();
        });
    }

    public List<FileTransfer> CurrentUploads { get; } = [];
    public bool IsReady => _orchestrator.IsInitialized;
    public bool IsUploading
    {
        get
        {
            lock (_currentUploadsLock)
            {
                return CurrentUploads.Count > 0;
            }
        }
    }

    private UploadThrottle? GetOrCreateUploadThrottle(out int maxChunkBytes)
    {
        var cfg = _lightlessConfigService.Current;

        if (cfg.UploadSpeedLimitInBytes <= 0)
        {
            maxChunkBytes = 0;
            return null;
        }

        long bytesPerSecLong = cfg.UploadSpeedType switch
        {
            DownloadSpeeds.Bps => cfg.UploadSpeedLimitInBytes,
            DownloadSpeeds.KBps => (long)cfg.UploadSpeedLimitInBytes * 1024L,
            DownloadSpeeds.MBps => (long)cfg.UploadSpeedLimitInBytes * 1024L * 1024L,
            _ => (long)cfg.UploadSpeedLimitInBytes * 1024L * 1024L,
        };

        var bytesPerSec = (int)Math.Clamp(bytesPerSecLong, 1, int.MaxValue);

        maxChunkBytes = Math.Min(Math.Clamp(bytesPerSec / 4, 512, 64 * 1024), bytesPerSec);

        lock (_uploadThrottleLock)
        {
            _uploadThrottle ??= new UploadThrottle(bytesPerSec);
            _uploadThrottle.SetRate(bytesPerSec);
            return _uploadThrottle;
        }
    }

    public List<FileTransfer> GetCurrentUploadsSnapshot()
    {
        lock (_currentUploadsLock)
        {
            return CurrentUploads.ToList();
        }
    }

    public bool CancelUpload()
    {
        if (IsUploading)
        {
            Logger.LogDebug("Cancelling current upload");
            _uploadCancellationTokenSource?.Cancel();
            _uploadCancellationTokenSource?.Dispose();
            _uploadCancellationTokenSource = null;
            lock (_currentUploadsLock)
            {
                CurrentUploads.Clear();
                _currentUploadsByHash.Clear();
            }
            return true;
        }

        return false;
    }

    public async Task DeleteAllFiles()
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");

        await _orchestrator.SendRequestAsync(HttpMethod.Post, LightlessFiles.ServerFilesDeleteAllFullPath(_orchestrator.FilesCdnUri!)).ConfigureAwait(false);
    }

    public async Task<List<string>> UploadFiles(List<string> hashesToUpload, IProgress<string> progress, CancellationToken? ct = null)
    {
        Logger.LogDebug("Trying to upload files");
        var filesPresentLocally = hashesToUpload.Where(h => _fileDbManager.GetFileCacheByHash(h) != null).ToHashSet(StringComparer.Ordinal);
        var locallyMissingFiles = hashesToUpload.Except(filesPresentLocally, StringComparer.Ordinal).ToList();
        if (locallyMissingFiles.Count != 0)
        {
            return locallyMissingFiles;
        }

        progress.Report($"Starting upload for {filesPresentLocally.Count} files");

        var filesToUpload = await FilesSend([.. filesPresentLocally], [], ct ?? CancellationToken.None).ConfigureAwait(false);

        if (filesToUpload.Exists(f => f.IsForbidden))
        {
            return [.. filesToUpload.Where(f => f.IsForbidden).Select(f => f.Hash)];
        }

        var cancellationToken = ct ?? CancellationToken.None;
        var parallelUploads = Math.Clamp(_lightlessConfigService.Current.ParallelUploads, 1, 8);
        using SemaphoreSlim uploadSlots = new(parallelUploads, parallelUploads);
        List<Task> uploadTasks = new();

        int i = 1;
        foreach (var file in filesToUpload)
        {
            progress.Report($"Uploading file {i++}/{filesToUpload.Count}. Please wait until the upload is completed.");
            uploadTasks.Add(UploadSingleFileAsync(file, uploadSlots, cancellationToken));
        }

        await Task.WhenAll(uploadTasks).ConfigureAwait(false);

        return [];

        async Task UploadSingleFileAsync(UploadFileDto fileDto, SemaphoreSlim gate, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                Logger.LogDebug("[{hash}] Compressing", fileDto.Hash);
                var data = await _fileDbManager.GetCompressedFileData(fileDto.Hash, token).ConfigureAwait(false);

                var cacheEntry = _fileDbManager.GetFileCacheByHash(data.Item1);
                if (cacheEntry != null)
                {
                    Logger.LogDebug("[{hash}] Starting upload for {filePath}", data.Item1, cacheEntry.ResolvedFilepath);
                }

                await UploadFile(data.Item2, fileDto.Hash, postProgress: false, token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public async Task<CharacterData> UploadFiles(CharacterData data, List<UserData> visiblePlayers)
    {
        CancelUpload();

        _uploadCancellationTokenSource = new CancellationTokenSource();
        var uploadToken = _uploadCancellationTokenSource.Token;
        var uploadBatchId = Interlocked.Increment(ref _uploadBatchId);
        Logger.LogDebug("Sending Character data {hash} to service {url}", data.DataHash.Value, _serverManager.CurrentApiUrl);

        HashSet<string> unverifiedUploads = GetUnverifiedFiles(data.FileReplacements);
        EnsureLocalUploadSourcesAvailable(unverifiedUploads);
        if (unverifiedUploads.Any())
        {
            await UploadUnverifiedFiles(unverifiedUploads, visiblePlayers, uploadToken, uploadBatchId).ConfigureAwait(false);
            Logger.LogInformation("Upload complete for {hash}", data.DataHash.Value);
        }

        foreach (var kvp in data.FileReplacements)
        {
            data.FileReplacements[kvp.Key].RemoveAll(i => _orchestrator.ForbiddenTransfers.Exists(f => string.Equals(f.Hash, i.Hash, StringComparison.OrdinalIgnoreCase)));
        }

        return data;
    }

    public async Task<PairModDeltaDto> UploadModFiles(PairModDeltaDto data, List<UserData> visiblePlayers)
    {
        CancelUpload();

        _uploadCancellationTokenSource = new CancellationTokenSource();
        var uploadToken = _uploadCancellationTokenSource.Token;
        var uploadBatchId = Interlocked.Increment(ref _uploadBatchId);
        Logger.LogDebug("Sending mod delta for {count} object kinds to service {url}", data.FileReplacements.Count, _serverManager.CurrentApiUrl);

        HashSet<string> unverifiedUploads = GetUnverifiedFiles(data.FileReplacements);
        EnsureLocalUploadSourcesAvailable(unverifiedUploads);
        if (unverifiedUploads.Any())
        {
            await UploadUnverifiedFiles(unverifiedUploads, visiblePlayers, uploadToken, uploadBatchId).ConfigureAwait(false);
            Logger.LogInformation("Mod delta upload complete for {count} object kinds", data.FileReplacements.Count);
        }

        return new PairModDeltaDto
        {
            FileReplacements = CreateAllowedFileReplacementPayload(data.FileReplacements)
        };
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Reset();
    }

    private async Task<List<UploadFileDto>> FilesSend(List<string> hashes, List<string> uids, CancellationToken ct)
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");
        if (hashes.Count == 0)
        {
            return [];
        }

        FilesSendDto filesSendDto = new()
        {
            FileHashes = hashes,
            UIDs = uids
        };
        using var response = await _orchestrator.SendRequestAsync(
            HttpMethod.Post,
            LightlessFiles.ServerFilesFilesSendFullPath(_orchestrator.FilesCdnUri!),
            filesSendDto,
            ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            Logger.LogWarning("FilesSend returned HTTP {status} for {count} hashes", response.StatusCode, hashes.Count);
            response.EnsureSuccessStatusCode();
        }

        var content = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(content))
        {
            Logger.LogWarning(
                "FilesSend returned blank success body for {count} hashes (status={status}, contentLength={contentLength})",
                hashes.Count,
                response.StatusCode,
                response.Content.Headers.ContentLength);
            throw new HttpRequestException("FilesSend returned blank success body");
        }

        try
        {
            var result = JsonSerializer.Deserialize<List<UploadFileDto>>(content);
            if (result is null)
            {
                Logger.LogWarning(
                    "FilesSend returned null payload for {count} hashes (status={status}, length={length})",
                    hashes.Count,
                    response.StatusCode,
                    content.Length);
                throw new JsonException("FilesSend returned null payload");
            }

            return result;
        }
        catch (JsonException ex)
        {
            Logger.LogWarning(ex,
                "FilesSend returned unreadable payload for {count} hashes (status={status}, length={length})",
                hashes.Count,
                response.StatusCode,
                content.Length);
            throw;
        }
    }

    private HashSet<string> GetUnverifiedFiles(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        HashSet<string> unverifiedUploadHashes = new(StringComparer.Ordinal);
        foreach (var item in fileReplacements.SelectMany(c => c.Value.Where(f => string.IsNullOrEmpty(f.FileSwapPath)).Select(v => v.Hash).Distinct(StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList())
        {
            if (!_verifiedUploadedHashes.TryGetValue(item, out var verifiedTime))
            {
                verifiedTime = DateTime.MinValue;
            }

            if (verifiedTime < DateTime.UtcNow.Subtract(TimeSpan.FromMinutes(10)))
            {
                Logger.LogTrace("Verifying {item}, last verified: {date}", item, verifiedTime);
                unverifiedUploadHashes.Add(item);
            }
        }

        return unverifiedUploadHashes;
    }

    private void EnsureLocalUploadSourcesAvailable(IEnumerable<string> hashes)
    {
        var missingLocalHashes = hashes
            .Where(hash => _fileDbManager.GetFileCacheByHash(hash) == null)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (missingLocalHashes.Count == 0)
        {
            return;
        }

        Logger.LogWarning(
            "Upload payload references {count} hashes that are missing from local cache: {hashes}",
            missingLocalHashes.Count,
            string.Join(',', missingLocalHashes));
        throw new FileNotFoundException("Upload payload references hashes that are missing from local cache");
    }

    private Dictionary<ObjectKind, List<FileReplacementData>> CreateAllowedFileReplacementPayload(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        var forbiddenHashes = _orchestrator.ForbiddenTransfers
            .Select(static transfer => transfer.Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return fileReplacements.ToDictionary(
            static kvp => kvp.Key,
            kvp => kvp.Value
                .Where(replacement => !forbiddenHashes.Contains(replacement.Hash))
                .ToList());
    }

    private void Reset()
    {
        _uploadCancellationTokenSource?.Cancel();
        _uploadCancellationTokenSource?.Dispose();
        _uploadCancellationTokenSource = null;
        lock (_currentUploadsLock)
        {
            CurrentUploads.Clear();
            _currentUploadsByHash.Clear();
        }
        _verifiedUploadedHashes.Clear();
    }

    private async Task UploadFile(byte[] compressedFile, string fileHash, bool postProgress, CancellationToken uploadToken)
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");

        Logger.LogInformation("[{hash}] Uploading {size}", fileHash, UiSharedService.ByteToString(compressedFile.Length));

        uploadToken.ThrowIfCancellationRequested();

        try
        {
            await UploadFileStream(compressedFile, fileHash, _lightlessConfigService.Current.UseAlternativeFileUpload, postProgress, uploadToken).ConfigureAwait(false);
            _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            if (!_lightlessConfigService.Current.UseAlternativeFileUpload && ex is not OperationCanceledException)
            {
                Logger.LogWarning(ex, "[{hash}] Error during file upload, trying alternative file upload", fileHash);
                try
                {
                    await UploadFileStream(compressedFile, fileHash, munged: true, postProgress, uploadToken).ConfigureAwait(false);
                    _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;
                    return;
                }
                catch (OperationCanceledException fallbackCancellation)
                {
                    Logger.LogDebug(fallbackCancellation, "[{hash}] File upload cancelled during alternative upload", fileHash);
                    throw;
                }
                catch (Exception fallbackException)
                {
                    Logger.LogWarning(fallbackException, "[{hash}] Alternative file upload failed", fileHash);
                    throw;
                }
            }

            if (ex is OperationCanceledException)
            {
                Logger.LogDebug(ex, "[{hash}] File upload cancelled", fileHash);
                throw;
            }

            Logger.LogWarning(ex, "[{hash}] File upload failed", fileHash);
            throw;
        }
    }

    private async Task UploadFileStream(byte[] compressedFile, string fileHash, bool munged, bool postProgress, CancellationToken uploadToken)
    {
        if (munged)
        {
            FileDownloadManager.MungeBuffer(compressedFile.AsSpan());
        }

        using var ms = new MemoryStream(compressedFile);

        Stream uploadStream = ms;
        var throttle = GetOrCreateUploadThrottle(out var maxChunkBytes);
        if (throttle != null)
        {
            uploadStream = new ThrottledReadStream(ms, throttle, maxChunkBytes);
        }

        Progress<UploadProgress>? prog = !postProgress ? null : new((prog) =>
        {
            try
            {
                lock (_currentUploadsLock)
                {
                    if (_currentUploadsByHash.TryGetValue(fileHash, out var transfer))
                    {
                        transfer.Transferred = prog.Uploaded;
                    }
                    else
                    {
                        Logger.LogDebug("[{hash}] Could not find upload transfer during progress update", fileHash);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "[{hash}] Could not set upload progress", fileHash);
            }
        });

        var streamContent = new ProgressableStreamContent(uploadStream, prog);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        using HttpResponseMessage response = !munged
            ? await _orchestrator.SendRequestStreamAsync(HttpMethod.Post, LightlessFiles.ServerFilesUploadFullPath(_orchestrator.FilesCdnUri!, fileHash), streamContent, uploadToken).ConfigureAwait(false)
            : await _orchestrator.SendRequestStreamAsync(HttpMethod.Post, LightlessFiles.ServerFilesUploadMunged(_orchestrator.FilesCdnUri!, fileHash), streamContent, uploadToken).ConfigureAwait(false);
        Logger.LogDebug("[{hash}] Upload Status: {status}", fileHash, response.StatusCode);

        if (!response.IsSuccessStatusCode)
        {
            string? responseBody = null;
            try
            {
                responseBody = await response.Content.ReadAsStringAsync(uploadToken).ConfigureAwait(false);
            }
            catch
            {
                // ignore body read failure
            }

            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                Logger.LogWarning("[{hash}] Upload returned HTTP {status}: {body}",
                    fileHash,
                    response.StatusCode,
                    responseBody.Length > 512 ? responseBody[..512] : responseBody);
            }
            else
            {
                Logger.LogWarning("[{hash}] Upload returned HTTP {status}", fileHash, response.StatusCode);
            }

            response.EnsureSuccessStatusCode();
        }
    }

    private async Task UploadUnverifiedFiles(HashSet<string> unverifiedUploadHashes, List<UserData> visiblePlayers, CancellationToken uploadToken, int uploadBatchId)
    {
        unverifiedUploadHashes = unverifiedUploadHashes.Where(h => _fileDbManager.GetFileCacheByHash(h) != null).ToHashSet(StringComparer.Ordinal);

        Logger.LogDebug("Verifying {count} files", unverifiedUploadHashes.Count);
        var filesToUpload = await FilesSend([.. unverifiedUploadHashes], visiblePlayers.Select(p => p.UID).ToList(), uploadToken).ConfigureAwait(false);
        var requestedUploadDtos = filesToUpload
            .Where(static file => !file.IsForbidden)
            .DistinctBy(static file => file.Hash)
            .ToList();
        var missingRequestedLocalHashes = requestedUploadDtos
            .Where(file => _fileDbManager.GetFileCacheByHash(file.Hash) == null)
            .Select(static file => file.Hash)
            .ToList();
        if (missingRequestedLocalHashes.Count > 0)
        {
            Logger.LogWarning(
                "FilesSend requested {count} uploads that are no longer present locally: {hashes}",
                missingRequestedLocalHashes.Count,
                string.Join(',', missingRequestedLocalHashes));
            throw new FileNotFoundException("FilesSend requested uploads that are no longer present locally");
        }

        var requestedUploadHashes = filesToUpload
            .Where(static file => !file.IsForbidden)
            .Select(static file => file.Hash)
            .ToHashSet(StringComparer.Ordinal);
        var alreadyAvailableHashes = unverifiedUploadHashes
            .Where(hash => !requestedUploadHashes.Contains(hash))
            .ToList();

        foreach (var file in requestedUploadDtos)
        {
            var cacheEntry = _fileDbManager.GetFileCacheByHash(file.Hash);
            if (cacheEntry == null)
            {
                throw new FileNotFoundException($"Upload requested for missing local hash {file.Hash}");
            }

            try
            {
                var uploadTransfer = new UploadFileTransfer(file)
                {
                    Total = new FileInfo(cacheEntry.ResolvedFilepath).Length,
                };

                lock (_currentUploadsLock)
                {
                    CurrentUploads.Add(uploadTransfer);
                    _currentUploadsByHash[file.Hash] = uploadTransfer;
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed preparing requested upload {hash}", file.Hash);
                throw;
            }
        }

        foreach (var file in filesToUpload.Where(c => c.IsForbidden))
        {
            if (_orchestrator.ForbiddenTransfers.TrueForAll(f => !string.Equals(f.Hash, file.Hash, StringComparison.Ordinal)))
            {
                _orchestrator.ForbiddenTransfers.Add(new UploadFileTransfer(file)
                {
                    LocalFile = _fileDbManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath ?? string.Empty,
                });
            }

            _verifiedUploadedHashes[file.Hash] = DateTime.UtcNow;
        }

        long totalSize;
        List<FileTransfer> pendingUploads;
        lock (_currentUploadsLock)
        {
            totalSize = CurrentUploads.Sum(c => c.Total);
            pendingUploads = CurrentUploads.Where(f => f.CanBeTransferred && !f.IsTransferred).ToList();
        }

        var parallelUploads = Math.Clamp(_lightlessConfigService.Current.ParallelUploads, 1, 8);
        using SemaphoreSlim uploadSlots = new(parallelUploads, parallelUploads);
        Logger.LogDebug("Compressing and uploading files");
        List<Task> uploadTasks = new();

        foreach (var transfer in pendingUploads)
        {
            uploadTasks.Add(UploadPendingFileAsync(transfer, uploadSlots, uploadToken));
        }

        try
        {
            await Task.WhenAll(uploadTasks).ConfigureAwait(false);

            long compressedSize;
            HashSet<string> uploadedHashes;
            lock (_currentUploadsLock)
            {
                compressedSize = CurrentUploads.Sum(c => c.Total);
                uploadedHashes = CurrentUploads
                    .Where(static u => u.IsTransferred)
                    .Select(static u => u.Hash)
                    .ToHashSet(StringComparer.Ordinal);
            }

            Logger.LogDebug("Upload complete, compressed {size} to {compressed}", UiSharedService.ByteToString(totalSize), UiSharedService.ByteToString(compressedSize));

            foreach (var file in alreadyAvailableHashes)
            {
                _verifiedUploadedHashes[file] = DateTime.UtcNow;
            }
        }
        finally
        {
            lock (_currentUploadsLock)
            {
                if (uploadBatchId == Volatile.Read(ref _uploadBatchId))
                {
                    CurrentUploads.Clear();
                    _currentUploadsByHash.Clear();
                }
            }
        }

        async Task UploadPendingFileAsync(FileTransfer transfer, SemaphoreSlim gate, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                Logger.LogDebug("[{hash}] Compressing", transfer.Hash);
                var data = await _fileDbManager.GetCompressedFileData(transfer.Hash, token).ConfigureAwait(false);
                lock (_currentUploadsLock)
                {
                    if (_currentUploadsByHash.TryGetValue(data.Item1, out var trackedUpload))
                    {
                        trackedUpload.Total = data.Item2.Length;
                    }
                }

                var cacheEntry = _fileDbManager.GetFileCacheByHash(data.Item1);
                if (cacheEntry != null)
                {
                    Logger.LogDebug("[{hash}] Starting upload for {filePath}", data.Item1, cacheEntry.ResolvedFilepath);
                }

                await UploadFile(data.Item2, transfer.Hash, true, token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private sealed class UploadThrottle
    {
        private readonly Lock _lockObj = new();
        private int _bytesPerSec;
        private double _tokens;
        private double _capacity;
        private long _lastTicks;

        public UploadThrottle(int bytesPerSec)
        {
            SetRate(bytesPerSec);
        }

        public void SetRate(int bytesPerSec)
        {
            lock (_lockObj)
            {
                _bytesPerSec = Math.Max(0, bytesPerSec);
                _capacity = _bytesPerSec;
                _tokens = Math.Min(_tokens, _capacity);
                _lastTicks = Stopwatch.GetTimestamp();
            }
        }

        public async ValueTask WaitAsync(int bytes, CancellationToken ct)
        {
            if (bytes <= 0) return;

            while (true)
            {
                TimeSpan delay;
                lock (_lockObj)
                {
                    if (_bytesPerSec <= 0) return;

                    RefillLocked();

                    if (_tokens >= bytes)
                    {
                        _tokens -= bytes;
                        return;
                    }

                    var deficit = bytes - _tokens;
                    _tokens = 0;
                    delay = TimeSpan.FromSeconds(deficit / (double)_bytesPerSec);
                }

                if (delay < TimeSpan.FromMilliseconds(1))
                    delay = TimeSpan.FromMilliseconds(1);

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        private void RefillLocked()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsedSeconds = (now - _lastTicks) / (double)Stopwatch.Frequency;
            if (elapsedSeconds <= 0) return;

            _lastTicks = now;
            _tokens = Math.Min(_capacity, _tokens + elapsedSeconds * _bytesPerSec);
        }
    }

    private sealed class ThrottledReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly UploadThrottle _throttle;
        private readonly int _maxChunk;

        public ThrottledReadStream(Stream inner, UploadThrottle throttle, int maxChunk)
        {
            _inner = inner;
            _throttle = throttle;
            _maxChunk = Math.Max(1, maxChunk);
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var toRead = Math.Min(count, _maxChunk);
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, toRead), cancellationToken).ConfigureAwait(false);
            if (read > 0)
                await _throttle.WaitAsync(read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var toRead = Math.Min(buffer.Length, _maxChunk);
            var read = await _inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            if (read > 0)
                await _throttle.WaitAsync(read, cancellationToken).ConfigureAwait(false);
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.WriteAsync(buffer, offset, count, cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(buffer, cancellationToken);
    }

}