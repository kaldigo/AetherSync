using Dalamud.Interface;
using LightlessSync.API.Data;
using LightlessSync.API.Data.Enum;
using LightlessSync.API.Dto.Files;
using LightlessSync.API.Dto.User;
using LightlessSync.API.Routes;
using LightlessSync.FileCache;
using LightlessSync.Interop.Ipc;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Models;
using LightlessSync.Services.Mediator;
using LightlessSync.Services.ServerConfiguration;
using LightlessSync.UI;
using LightlessSync.UI.Models;
using LightlessSync.WebAPI.Files.Models;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace LightlessSync.WebAPI.Files;

internal sealed class MissingLocalUploadFilesException(IReadOnlyCollection<string> hashes)
    : IOException($"Upload requires {hashes.Count} files that are missing from the local cache")
{
    public IReadOnlyCollection<string> Hashes { get; } = hashes;
}

public sealed class FileUploadManager : DisposableMediatorSubscriberBase
{
    internal readonly record struct UploadMetrics(int TotalUploads, int DoneUploads, long TransferredBytes, long TotalBytes)
    {
        public bool HasUploads => TotalUploads > 0 || TotalBytes > 0;
    }

    private const string _binaryContentType = "application/octet-stream";
    private const int _minAscfUploadChunkSize = 256 * 1024;
    private const int _defaultAscfUploadChunkSize = 4 * 1024 * 1024;
    private const int _maxChunkUploadSessionAttempts = 2;
    private const int _maxChunkUploadChunkAttempts = 2;
    private static readonly JsonSerializerOptions _httpJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan _oversizedUploadNotificationCooldown = TimeSpan.FromMinutes(5);

    private readonly FileCacheManager _fileDbManager;
    private readonly IpcManager _ipcManager;
    private readonly LightlessConfigService _lightlessConfigService;
    private readonly FileTransferOrchestrator _orchestrator;
    private readonly ServerConfigurationManager _serverManager;
    private readonly ConcurrentDictionary<string, DateTime> _verifiedUploadedHashes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _notifiedOversizedUploadHashes = new(StringComparer.Ordinal);
    private readonly Lock _currentUploadsLock = new();
    private readonly Lock _oversizedUploadNotificationLock = new();
    private readonly Lock _uploadThrottleLock = new();
    private UploadThrottle? _uploadThrottle;
    private readonly Dictionary<string, FileTransfer> _currentUploadsByHash = new(StringComparer.Ordinal);
    private CancellationTokenSource? _uploadCancellationTokenSource;
    private int _uploadBatchId;

    public FileUploadManager(ILogger<FileUploadManager> logger, LightlessMediator mediator,
        LightlessConfigService lightlessConfigService,
        FileTransferOrchestrator orchestrator,
        FileCacheManager fileDbManager,
        IpcManager ipcManager,
        ServerConfigurationManager serverManager) : base(logger, mediator)
    {
        _lightlessConfigService = lightlessConfigService;
        _orchestrator = orchestrator;
        _fileDbManager = fileDbManager;
        _ipcManager = ipcManager;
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
                return _uploadCancellationTokenSource != null;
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

    internal UploadMetrics GetCurrentUploadMetrics()
    {
        lock (_currentUploadsLock)
        {
            int doneUploads = 0;
            long transferredBytes = 0;
            long totalBytes = 0;

            foreach (FileTransfer upload in CurrentUploads)
            {
                if (upload.IsTransferred)
                {
                    doneUploads++;
                }

                transferredBytes += upload.Transferred;
                totalBytes += upload.Total;
            }

            return new UploadMetrics(CurrentUploads.Count, doneUploads, transferredBytes, totalBytes);
        }
    }

    public bool CancelUpload()
    {
        CancellationTokenSource? cancellationTokenSource;
        lock (_currentUploadsLock)
        {
            cancellationTokenSource = _uploadCancellationTokenSource;
            _uploadCancellationTokenSource = null;
            CurrentUploads.Clear();
            _currentUploadsByHash.Clear();
        }

        if (cancellationTokenSource == null)
        {
            return false;
        }

        Logger.LogDebug("Cancelling current upload");
        cancellationTokenSource.Cancel();
        cancellationTokenSource.Dispose();
        return true;
    }

    private (CancellationTokenSource CancellationTokenSource, CancellationToken Token, int BatchId) StartUploadBatch()
    {
        var cancellationTokenSource = new CancellationTokenSource();
        var token = cancellationTokenSource.Token;
        CancellationTokenSource? previous;
        int batchId;

        lock (_currentUploadsLock)
        {
            previous = _uploadCancellationTokenSource;
            _uploadCancellationTokenSource = cancellationTokenSource;
            CurrentUploads.Clear();
            _currentUploadsByHash.Clear();
            batchId = Interlocked.Increment(ref _uploadBatchId);
        }

        if (previous != null)
        {
            Logger.LogDebug("Cancelling superseded upload");
            previous.Cancel();
            previous.Dispose();
        }

        return (cancellationTokenSource, token, batchId);
    }

    private void FinishUploadBatch(CancellationTokenSource cancellationTokenSource)
    {
        lock (_currentUploadsLock)
        {
            if (!ReferenceEquals(_uploadCancellationTokenSource, cancellationTokenSource))
            {
                return;
            }

            _uploadCancellationTokenSource = null;
        }

        cancellationTokenSource.Dispose();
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
        ConcurrentBag<string> blockedUploadHashes = [];

        int i = 1;
        foreach (var file in filesToUpload)
        {
            progress.Report($"Uploading file {i++}/{filesToUpload.Count}. Please wait until the upload is completed.");
            uploadTasks.Add(UploadSingleFileAsync(file, uploadSlots, blockedUploadHashes, cancellationToken));
        }

        await Task.WhenAll(uploadTasks).ConfigureAwait(false);

        return [.. blockedUploadHashes];

        async Task UploadSingleFileAsync(UploadFileDto fileDto, SemaphoreSlim gate, ConcurrentBag<string> blockedHashes, CancellationToken token)
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                Logger.LogDebug("[{hash}] Preparing file upload", fileDto.Hash);
                var cacheEntry = _fileDbManager.GetFileCacheByHash(fileDto.Hash);
                if (cacheEntry != null)
                {
                    Logger.LogDebug("[{hash}] Starting upload for {filePath}", fileDto.Hash, cacheEntry.ResolvedFilepath);
                }

                var result = await UploadFile(fileDto.Hash, postProgress: false, token).ConfigureAwait(false);
                if (result == UploadFileResult.Blocked)
                {
                    blockedHashes.Add(fileDto.Hash);
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    public async Task<CharacterData> UploadFiles(CharacterData data, List<UserData> visiblePlayers)
    {
        var (uploadCancellationTokenSource, uploadToken, uploadBatchId) = StartUploadBatch();
        try
        {
            Logger.LogDebug("Sending Character data {hash} to service {url}", data.DataHash.Value, _serverManager.CurrentApiUrl);

            HashSet<string> unverifiedUploads = GetUnverifiedFiles(data.FileReplacements);
            if (unverifiedUploads.Any())
            {
                await UploadUnverifiedFiles(unverifiedUploads, visiblePlayers, uploadToken, uploadBatchId).ConfigureAwait(false);
                Logger.LogInformation("Upload complete for {hash}", data.DataHash.Value);
            }

            var forbiddenHashes = _orchestrator.GetForbiddenTransferHashes();
            foreach (var kvp in data.FileReplacements)
            {
                data.FileReplacements[kvp.Key].RemoveAll(i => forbiddenHashes.Contains(i.Hash));
            }

            return data;
        }
        finally
        {
            FinishUploadBatch(uploadCancellationTokenSource);
        }
    }

    public async Task<PairModDeltaDto> UploadModFiles(PairModDeltaDto data, List<UserData> visiblePlayers)
    {
        var (uploadCancellationTokenSource, uploadToken, uploadBatchId) = StartUploadBatch();
        try
        {
            Logger.LogDebug("Sending mod delta for {count} object kinds to service {url}", data.FileReplacements.Count, _serverManager.CurrentApiUrl);

            HashSet<string> unverifiedUploads = GetUnverifiedFiles(data.FileReplacements);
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
        finally
        {
            FinishUploadBatch(uploadCancellationTokenSource);
        }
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
            var errorBody = await FileHttpResponseDiagnostics.ReadTrimmedBodyAsync(response.Content, ct).ConfigureAwait(false);
            Logger.LogWarning(
                "FilesSend returned HTTP {status} for {count} hashes: {body}",
                response.StatusCode,
                hashes.Count,
                errorBody);
            throw new HttpRequestException(
                $"FilesSend returned HTTP {(int)response.StatusCode} ({response.StatusCode}) for {hashes.Count} hashes: {errorBody}",
                null,
                response.StatusCode);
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
            var result = JsonSerializer.Deserialize<List<UploadFileDto>>(content, _httpJsonOptions);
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
            var body = FileHttpResponseDiagnostics.TrimBody(content);
            Logger.LogWarning(
                ex,
                "FilesSend returned unreadable payload for {count} hashes (status={status}, length={length}): {body}",
                hashes.Count,
                response.StatusCode,
                content.Length,
                body);
            throw new JsonException(
                $"FilesSend returned unreadable payload for {hashes.Count} hashes (status={response.StatusCode}, length={content.Length}): {body}",
                ex);
        }
    }

    private HashSet<string> GetUnverifiedFiles(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        HashSet<string> unverifiedUploadHashes = new(StringComparer.Ordinal);
        var forbiddenHashes = _orchestrator.GetForbiddenTransferHashes();

        foreach (var item in fileReplacements.SelectMany(c => c.Value.Where(f => string.IsNullOrEmpty(f.FileSwapPath)).Select(v => v.Hash).Distinct(StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList())
        {
            if (forbiddenHashes.Contains(item))
            {
                continue;
            }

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

    private Dictionary<ObjectKind, List<FileReplacementData>> CreateAllowedFileReplacementPayload(IReadOnlyDictionary<ObjectKind, List<FileReplacementData>> fileReplacements)
    {
        var forbiddenHashes = _orchestrator.GetForbiddenTransferHashes();

        return fileReplacements.ToDictionary(
            static kvp => kvp.Key,
            kvp => kvp.Value
                .Where(replacement => !forbiddenHashes.Contains(replacement.Hash))
                .ToList());
    }

    private bool IsOverUploadLimit(long uploadSize, out long maxUploadSize)
    {
        maxUploadSize = _orchestrator.MaxUploadSizeBytes;
        return maxUploadSize > 0 && uploadSize > maxUploadSize;
    }

    private async Task<UploadFileResult> BlockOversizedUpload(string fileHash, long uploadSize, long maxUploadSize, string formatName, Exception? exception)
    {
        var reason = maxUploadSize > 0
            ? $"File too large to upload: {UiSharedService.ByteToString(uploadSize)} > {UiSharedService.ByteToString(maxUploadSize)}"
            : $"File too large to upload: {UiSharedService.ByteToString(uploadSize)}";

        Logger.LogWarning(exception,
            "[{hash}] Blocking {format} upload because it exceeds the server upload size limit: {size} / {limit}",
            fileHash,
            formatName,
            UiSharedService.ByteToString(uploadSize),
            maxUploadSize > 0 ? UiSharedService.ByteToString(maxUploadSize) : "unknown");

        AddForbiddenUploadTransfer(new UploadFileDto
        {
            Hash = fileHash,
            IsForbidden = true,
            ForbiddenBy = reason,
        });

        await NotifyOversizedUploadBlocked(fileHash, uploadSize, maxUploadSize).ConfigureAwait(false);
        return UploadFileResult.Blocked;
    }

    private bool AddForbiddenUploadTransfer(UploadFileDto file)
    {
        var newlyForbidden = _orchestrator.AddForbiddenTransfer(new UploadFileTransfer(file)
        {
            LocalFile = _fileDbManager.GetFileCacheByHash(file.Hash)?.ResolvedFilepath ?? string.Empty,
        });

        _verifiedUploadedHashes[file.Hash] = DateTime.UtcNow;
        return newlyForbidden;
    }

    private async Task NotifyOversizedUploadBlocked(string fileHash, long uploadSize, long maxUploadSize)
    {
        if (!ShouldNotifyOversizedUpload(fileHash))
        {
            return;
        }

        var cacheEntry = _fileDbManager.GetFileCacheByHash(fileHash);
        var fileName = GetNotificationFileName(fileHash, cacheEntry);
        var (modText, actions) = await BuildModNotificationContext(cacheEntry).ConfigureAwait(false);

        var sizeText = UiSharedService.ByteToString(uploadSize);
        var limitText = maxUploadSize > 0 ? $" Server limit: {UiSharedService.ByteToString(maxUploadSize)}." : string.Empty;
        Mediator.Publish(new NotificationMessage(
            "Upload blocked: file too large",
            $"{fileName} ({sizeText}){modText} is too large to upload.{limitText} Lightless skipped it so other uploads can continue, nearby pairs may not see the affected mod.",
            NotificationType.Error,
            TimeSpan.FromSeconds(15),
            actions));
    }

    private async Task NotifyForbiddenUpload(UploadFileDto file)
    {
        if (!ShouldNotifyOversizedUpload(file.Hash))
        {
            return;
        }

        var cacheEntry = _fileDbManager.GetFileCacheByHash(file.Hash);
        var fileName = GetNotificationFileName(file.Hash, cacheEntry);
        var (modText, actions) = await BuildModNotificationContext(cacheEntry).ConfigureAwait(false);

        var reasonText = string.IsNullOrWhiteSpace(file.ForbiddenBy) ? string.Empty : $" Reason: {file.ForbiddenBy}.";
        Mediator.Publish(new NotificationMessage(
            "Upload rejected by server",
            $"{fileName}{modText} was rejected by the server and will not be uploaded.{reasonText} Nearby pairs may not see the affected mod.",
            NotificationType.Error,
            TimeSpan.FromSeconds(15),
            actions));
    }

    private static string GetNotificationFileName(string fileHash, FileCacheEntity? cacheEntry)
    {
        var filePath = cacheEntry?.ResolvedFilepath;
        return string.IsNullOrWhiteSpace(filePath) ? fileHash : Path.GetFileName(filePath);
    }

    private async Task<(string ModText, List<LightlessNotificationAction> Actions)> BuildModNotificationContext(FileCacheEntity? cacheEntry)
    {
        var modText = string.Empty;
        List<LightlessNotificationAction> actions = [];

        var modFolder = GetPenumbraModFolder(cacheEntry);
        if (!string.IsNullOrEmpty(modFolder))
        {
            var modName = await _ipcManager.Penumbra.GetModDisplayNameAsync(modFolder).ConfigureAwait(false);
            modText = $" from mod \"{modName ?? modFolder}\"";
            actions.Add(new LightlessNotificationAction
            {
                Id = "open_penumbra",
                Label = "Open in Penumbra",
                Icon = FontAwesomeIcon.ExternalLinkAlt,
                Color = UIColors.Get("LightlessPurple"),
                IsPrimary = true,
                Tooltip = "Opens the mod page in Penumbra",
                OnClick = _ => _ipcManager.Penumbra.OpenModPage(modFolder, modName ?? string.Empty),
            });
        }

        actions.Add(new LightlessNotificationAction
        {
            Id = "dismiss",
            Label = "Close",
            Icon = FontAwesomeIcon.Times,
            Color = UIColors.Get("DimRed"),
            Tooltip = "Dismisses this notification",
            OnClick = n => Mediator.Publish(new LightlessNotificationDismissMessage(n.Id)),
        });

        return (modText, actions);
    }

    private static string? GetPenumbraModFolder(FileCacheEntity? cacheEntry)
    {
        var prefixedPath = cacheEntry?.PrefixedFilePath;
        if (string.IsNullOrEmpty(prefixedPath)
            || !prefixedPath.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var remainder = prefixedPath[FileCacheManager.PenumbraPrefix.Length..].TrimStart('\\', '/');
        var separatorIndex = remainder.IndexOfAny(['\\', '/']);
        return separatorIndex > 0 ? remainder[..separatorIndex] : null;
    }

    public async Task TestSizeLimitNotification()
    {
        try
        {
            var entry = GetRandomPenumbraCacheFileForTest();
            if (entry == null)
            {
                return;
            }

            long fileSize = 0;
            try
            {
                fileSize = new FileInfo(entry.ResolvedFilepath).Length;
            }
            catch
            {
                // size is informational only
            }

            await NotifyOversizedUploadBlocked(entry.Hash, fileSize, _orchestrator.MaxUploadSizeBytes).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Size limit notification test failed");
        }
    }

    public async Task TestForbiddenUploadNotification()
    {
        try
        {
            var entry = GetRandomPenumbraCacheFileForTest();
            if (entry == null)
            {
                return;
            }

            await NotifyForbiddenUpload(new UploadFileDto
            {
                Hash = entry.Hash,
                IsForbidden = true,
                ForbiddenBy = "Debug test rejection",
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Forbidden upload notification test failed");
        }
    }

    private FileCacheEntity? GetRandomPenumbraCacheFileForTest()
    {
        var penumbraFiles = _fileDbManager.GetAllFileCaches()
            .Where(e => e.PrefixedFilePath.StartsWith(FileCacheManager.PenumbraPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (penumbraFiles.Count == 0)
        {
            Mediator.Publish(new NotificationMessage(
                "Notification test",
                "No Penumbra-sourced files found in the local file cache.",
                NotificationType.Warning,
                TimeSpan.FromSeconds(5)));
            return null;
        }

        var entry = penumbraFiles[Random.Shared.Next(penumbraFiles.Count)];
        lock (_oversizedUploadNotificationLock)
        {
            _notifiedOversizedUploadHashes.Remove(entry.Hash);
        }

        return entry;
    }

    private bool ShouldNotifyOversizedUpload(string fileHash)
    {
        var now = DateTime.UtcNow;
        lock (_oversizedUploadNotificationLock)
        {
            if (_notifiedOversizedUploadHashes.TryGetValue(fileHash, out var lastNotification)
                && now - lastNotification < _oversizedUploadNotificationCooldown)
            {
                return false;
            }

            _notifiedOversizedUploadHashes[fileHash] = now;
            return true;
        }
    }

    private void Reset()
    {
        CancelUpload();
        _verifiedUploadedHashes.Clear();
    }

    private async Task<UploadFileResult> UploadFile(string fileHash, bool postProgress, CancellationToken uploadToken)
    {
        if (!_orchestrator.IsInitialized) throw new InvalidOperationException("FileTransferManager is not initialized");

        uploadToken.ThrowIfCancellationRequested();

        var ascfSizeRejected = false;

        if (_orchestrator.SupportsAscfUpload)
        {
            try
            {
                using var ascfFile = await _fileDbManager.PrepareAscfUploadAsync(fileHash, uploadToken).ConfigureAwait(false);
                UpdateTrackedUploadTotal(fileHash, ascfFile.Length);
                if (IsOverUploadLimit(ascfFile.Length, out var maxUploadSize))
                {
                    Logger.LogWarning("[{hash}] Skipping .ascf upload because {size} exceeds server upload limit {limit}; using wrapped LZ4 upload",
                        fileHash,
                        UiSharedService.ByteToString(ascfFile.Length),
                        UiSharedService.ByteToString(maxUploadSize));
                }
                else
                {
                    Logger.LogInformation("[{hash}] Uploading {size} as .ascf", fileHash, UiSharedService.ByteToString(ascfFile.Length));
                    await UploadAscfWithTransportFallback(ascfFile, fileHash, postProgress, uploadToken).ConfigureAwait(false);
                    _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;
                    return UploadFileResult.Uploaded;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ShouldFallbackToWrappedUpload(ex))
            {
                ascfSizeRejected = IsOversizedUploadRejection(ex);
                Logger.LogWarning("[{hash}] .ascf upload cannot be used ({type}: {message}); using wrapped LZ4 upload",
                    fileHash,
                    ex.GetType().Name,
                    ex.Message);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($".ascf upload failed for {fileHash}.", ex);
            }
        }

        using var compressedFile = await _fileDbManager.PrepareCompressedUploadAsync(fileHash, uploadToken).ConfigureAwait(false);
        UpdateTrackedUploadTotal(fileHash, compressedFile.Length);
        if (IsOverUploadLimit(compressedFile.Length, out var compressedMaxUploadSize))
        {
            return await BlockOversizedUpload(fileHash, compressedFile.Length, compressedMaxUploadSize, "wrapped LZ4", null).ConfigureAwait(false);
        }

        Logger.LogInformation("[{hash}] Uploading {size} as wrapped LZ4", fileHash, UiSharedService.ByteToString(compressedFile.Length));
        try
        {
            await UploadWrappedFile(compressedFile, fileHash, postProgress, uploadToken).ConfigureAwait(false);
            return UploadFileResult.Uploaded;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ascfSizeRejected || IsOversizedUploadRejection(ex))
        {
            var maxUploadSize = _orchestrator.MaxUploadSizeBytes;
            return await BlockOversizedUpload(fileHash, compressedFile.Length, maxUploadSize, "wrapped LZ4", ex).ConfigureAwait(false);
        }
    }

    private async Task UploadAscfWithTransportFallback(FileCacheManager.PreparedAscfUpload ascfFile, string fileHash, bool postProgress, CancellationToken uploadToken)
    {
        var useAlternativeUpload = _lightlessConfigService.Current.UseAlternativeFileUpload;
        var chunkSize = GetAscfUploadChunkSize();
        var useChunkedUpload = _orchestrator.SupportsAscfChunkUpload && ascfFile.Length > chunkSize;
        if (useAlternativeUpload)
        {
            await UploadAscfWithSelectedTransport(ascfFile, fileHash, chunkSize, useChunkedUpload, munged: true, postProgress, uploadToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await UploadAscfWithSelectedTransport(ascfFile, fileHash, chunkSize, useChunkedUpload, munged: false, postProgress, uploadToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ShouldFallbackToWrappedUpload(ex))
        {
            Logger.LogWarning("[{hash}] .ascf upload failed with {type}: {message}. Trying alternative .ascf upload",
                fileHash,
                ex.GetType().Name,
                ex.Message);
            await UploadAscfWithSelectedTransport(ascfFile, fileHash, chunkSize, useChunkedUpload, munged: true, postProgress, uploadToken).ConfigureAwait(false);
        }
    }

    private Task UploadAscfWithSelectedTransport(
        FileCacheManager.PreparedAscfUpload ascfFile,
        string fileHash,
        int chunkSize,
        bool useChunkedUpload,
        bool munged,
        bool postProgress,
        CancellationToken uploadToken)
        => useChunkedUpload
            ? UploadAscfFileChunked(ascfFile, fileHash, chunkSize, munged, postProgress, uploadToken)
            : UploadAscfFileStream(ascfFile, fileHash, munged, postProgress, uploadToken);

    private int GetAscfUploadChunkSize()
    {
        var advertised = _orchestrator.AscfUploadChunkSizeBytes;
        if (advertised <= 0)
        {
            advertised = _defaultAscfUploadChunkSize;
        }

        return Math.Clamp(advertised, _minAscfUploadChunkSize, _defaultAscfUploadChunkSize);
    }

    private async Task UploadAscfFileStream(FileCacheManager.PreparedAscfUpload ascfFile, string fileHash, bool munged, bool postProgress, CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(ascfFile.OpenRead(), fileHash, munged, postProgress);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadAscfMunged(_orchestrator.FilesCdnUri!, ascfFile.Blake3Hash)
            : LightlessFiles.ServerFilesUploadAscfFullPath(_orchestrator.FilesCdnUri!, ascfFile.Blake3Hash);

        await SendUploadContentAsync(uploadUri, streamContent, fileHash, "ASCF", uploadToken).ConfigureAwait(false);
    }

    private async Task UploadAscfFileChunked(FileCacheManager.PreparedAscfUpload ascfFile, string fileHash, int chunkSize, bool munged, bool postProgress, CancellationToken uploadToken)
    {
        for (var sessionAttempt = 1; sessionAttempt <= _maxChunkUploadSessionAttempts; sessionAttempt++)
        {
            var uploadId = Guid.NewGuid();
            try
            {
                await UploadAscfChunkSession(ascfFile, fileHash, uploadId, chunkSize, munged, postProgress, uploadToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (sessionAttempt < _maxChunkUploadSessionAttempts && ShouldRestartAscfChunkUpload(ex))
            {
                Logger.LogWarning("[{hash}] .ascf chunk upload session {uploadId} failed with {type}: {message}. Restarting session",
                    fileHash,
                    uploadId,
                    ex.GetType().Name,
                    ex.Message);
            }
        }
    }

    private async Task UploadAscfChunkSession(
        FileCacheManager.PreparedAscfUpload ascfFile,
        string fileHash,
        Guid uploadId,
        int chunkSize,
        bool munged,
        bool postProgress,
        CancellationToken uploadToken)
    {
        Logger.LogInformation("[{hash}] Uploading {size} as .ascf chunks (chunkSize={chunkSize}, uploadId={uploadId})",
            fileHash,
            UiSharedService.ByteToString(ascfFile.Length),
            UiSharedService.ByteToString(chunkSize),
            uploadId);

        long offset = 0;
        while (offset < ascfFile.Length)
        {
            var chunkLength = (int)Math.Min(chunkSize, ascfFile.Length - offset);
            await UploadAscfChunkWithRetry(ascfFile, fileHash, uploadId, offset, chunkLength, munged, postProgress, uploadToken).ConfigureAwait(false);
            offset += chunkLength;
        }
    }

    private async Task UploadAscfChunkWithRetry(
        FileCacheManager.PreparedAscfUpload ascfFile,
        string fileHash,
        Guid uploadId,
        long offset,
        int chunkLength,
        bool munged,
        bool postProgress,
        CancellationToken uploadToken)
    {
        for (var attempt = 1; attempt <= _maxChunkUploadChunkAttempts; attempt++)
        {
            try
            {
                await UploadAscfChunk(ascfFile, fileHash, uploadId, offset, chunkLength, munged, postProgress, uploadToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < _maxChunkUploadChunkAttempts && ShouldRetryAscfChunkUpload(ex))
            {
                Logger.LogWarning("[{hash}] .ascf chunk upload failed at {offset} with {type}: {message}. Retrying chunk",
                    fileHash,
                    offset,
                    ex.GetType().Name,
                    ex.Message);
            }
        }
    }

    private async Task UploadAscfChunk(
        FileCacheManager.PreparedAscfUpload ascfFile,
        string fileHash,
        Guid uploadId,
        long offset,
        int chunkLength,
        bool munged,
        bool postProgress,
        CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(
            new BoundedReadStream(ascfFile.OpenRead(offset), chunkLength),
            fileHash,
            munged,
            postProgress,
            offset,
            ascfFile.Length);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadAscfChunkMunged(_orchestrator.FilesCdnUri!, ascfFile.Blake3Hash, uploadId, offset, ascfFile.Length)
            : LightlessFiles.ServerFilesUploadAscfChunkFullPath(_orchestrator.FilesCdnUri!, ascfFile.Blake3Hash, uploadId, offset, ascfFile.Length);

        await SendUploadContentAsync(uploadUri, streamContent, fileHash, "ASCF chunk", uploadToken).ConfigureAwait(false);
    }

    private void UpdateTrackedUploadTotal(string fileHash, long total)
    {
        lock (_currentUploadsLock)
        {
            if (_currentUploadsByHash.TryGetValue(fileHash, out var trackedUpload))
            {
                trackedUpload.Total = total;
            }
        }
    }

    private async Task UploadWrappedFile(FileCacheManager.PreparedCompressedUpload compressedFile, string fileHash, bool postProgress, CancellationToken uploadToken)
    {
        var useAlternativeUpload = _lightlessConfigService.Current.UseAlternativeFileUpload;

        try
        {
            await UploadWrappedFileStream(compressedFile, fileHash, useAlternativeUpload, postProgress, uploadToken).ConfigureAwait(false);
            _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!useAlternativeUpload && IsOversizedUploadRejection(ex))
        {
            throw;
        }
        catch (Exception ex) when (!useAlternativeUpload)
        {
            Logger.LogWarning("[{hash}] Wrapped LZ4 upload failed with {type}: {message}. Trying alternative file upload",
                fileHash,
                ex.GetType().Name,
                ex.Message);
            await UploadAlternativeWrappedFileStream(compressedFile, fileHash, postProgress, uploadToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Wrapped LZ4 upload failed for {fileHash}.", ex);
        }
    }

    private async Task UploadAlternativeWrappedFileStream(FileCacheManager.PreparedCompressedUpload compressedFile, string fileHash, bool postProgress, CancellationToken uploadToken)
    {
        try
        {
            await UploadWrappedFileStream(compressedFile, fileHash, munged: true, postProgress, uploadToken).ConfigureAwait(false);
            _verifiedUploadedHashes[fileHash] = DateTime.UtcNow;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception fallbackException)
        {
            throw new InvalidOperationException($"Alternative file upload failed for {fileHash}.", fallbackException);
        }
    }

    private async Task UploadWrappedFileStream(FileCacheManager.PreparedCompressedUpload compressedFile, string fileHash, bool munged, bool postProgress, CancellationToken uploadToken)
    {
        using var streamContent = CreateUploadContent(compressedFile.OpenRead(), fileHash, munged, postProgress);

        var uploadUri = munged
            ? LightlessFiles.ServerFilesUploadMunged(_orchestrator.FilesCdnUri!, fileHash)
            : LightlessFiles.ServerFilesUploadFullPath(_orchestrator.FilesCdnUri!, fileHash);

        await SendUploadContentAsync(uploadUri, streamContent, fileHash, "wrapped LZ4", uploadToken).ConfigureAwait(false);
    }

    private ProgressableStreamContent CreateUploadContent(Stream uploadStream, string fileHash, bool munged, bool postProgress, long uploadedBase = 0, long? totalOverride = null)
    {
        try
        {
            if (munged)
            {
                uploadStream = new MungedReadStream(uploadStream);
            }

            var throttle = GetOrCreateUploadThrottle(out var maxChunkBytes);
            if (throttle != null)
            {
                uploadStream = new ThrottledReadStream(uploadStream, throttle, maxChunkBytes);
            }

            var streamContent = new ProgressableStreamContent(uploadStream, CreateUploadProgress(fileHash, postProgress, uploadedBase, totalOverride));
            streamContent.Headers.ContentType = new MediaTypeHeaderValue(_binaryContentType);
            return streamContent;
        }
        catch
        {
            uploadStream.Dispose();
            throw;
        }
    }

    private async Task SendUploadContentAsync(Uri uploadUri, ProgressableStreamContent streamContent, string fileHash, string formatName, CancellationToken uploadToken)
    {
        using var response = await _orchestrator.SendRequestStreamAsync(HttpMethod.Post, uploadUri, streamContent, uploadToken).ConfigureAwait(false);
        Logger.LogDebug("[{hash}] {format} upload Status: {status}", fileHash, formatName, response.StatusCode);

        await EnsureUploadSuccessAsync(response, fileHash, uploadToken).ConfigureAwait(false);
    }

    private static bool ShouldFallbackToWrappedUpload(Exception ex)
    {
        if (IsOversizedUploadRejection(ex))
        {
            return true;
        }

        if (ex is HttpRequestException
            {
                StatusCode: HttpStatusCode.NotFound
                    or HttpStatusCode.MethodNotAllowed
            })
        {
            return true;
        }

        return ex.InnerException != null && ShouldFallbackToWrappedUpload(ex.InnerException);
    }

    private static bool ShouldRestartAscfChunkUpload(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.Conflict })
        {
            return true;
        }

        return ex.InnerException != null && ShouldRestartAscfChunkUpload(ex.InnerException);
    }

    private static bool ShouldRetryAscfChunkUpload(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return false;
        }

        if (ex is IOException)
        {
            return true;
        }

        if (ex is HttpRequestException { StatusCode: null })
        {
            return true;
        }

        if (ex is HttpRequestException
            {
                StatusCode: HttpStatusCode.RequestTimeout
                    or HttpStatusCode.TooManyRequests
                    or HttpStatusCode.InternalServerError
                    or HttpStatusCode.BadGateway
                    or HttpStatusCode.ServiceUnavailable
                    or HttpStatusCode.GatewayTimeout
            })
        {
            return true;
        }

        return ex.InnerException != null && ShouldRetryAscfChunkUpload(ex.InnerException);
    }

    private static bool IsOversizedUploadRejection(Exception ex)
    {
        if (ex is HttpRequestException { StatusCode: HttpStatusCode.RequestEntityTooLarge })
        {
            return true;
        }

        if (ex is FileUploadHttpException
            {
                StatusCode: HttpStatusCode.BadRequest,
                ResponseBody: { } responseBody
            }
            && responseBody.Contains("totalSize is invalid", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ex.InnerException != null && IsOversizedUploadRejection(ex.InnerException);
    }

    private Progress<UploadProgress>? CreateUploadProgress(string fileHash, bool postProgress, long uploadedBase = 0, long? totalOverride = null)
    {
        if (!postProgress)
        {
            return null;
        }

        return new Progress<UploadProgress>((progress) =>
        {
            try
            {
                lock (_currentUploadsLock)
                {
                    if (_currentUploadsByHash.TryGetValue(fileHash, out var transfer))
                    {
                        var total = totalOverride ?? progress.Size;
                        transfer.Total = total;
                        transfer.Transferred = Math.Min(total, uploadedBase + progress.Uploaded);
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
    }

    private async Task EnsureUploadSuccessAsync(HttpResponseMessage response, string fileHash, CancellationToken uploadToken)
    {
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

            throw new FileUploadHttpException(response.StatusCode, responseBody);
        }
    }

    private async Task UploadUnverifiedFiles(HashSet<string> unverifiedUploadHashes, List<UserData> visiblePlayers, CancellationToken uploadToken, int uploadBatchId)
    {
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
            throw new MissingLocalUploadFilesException(missingRequestedLocalHashes);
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
                throw new MissingLocalUploadFilesException([file.Hash]);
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
                throw new InvalidOperationException($"Failed preparing requested upload {file.Hash}", ex);
            }
        }

        foreach (var file in filesToUpload.Where(c => c.IsForbidden))
        {
            if (AddForbiddenUploadTransfer(file))
            {
                await NotifyForbiddenUpload(file).ConfigureAwait(false);
            }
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
            lock (_currentUploadsLock)
            {
                compressedSize = CurrentUploads.Sum(c => c.Total);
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
                Logger.LogDebug("[{hash}] Preparing file upload", transfer.Hash);
                var cacheEntry = _fileDbManager.GetFileCacheByHash(transfer.Hash);
                if (cacheEntry != null)
                {
                    Logger.LogDebug("[{hash}] Starting upload for {filePath}", transfer.Hash, cacheEntry.ResolvedFilepath);
                }

                await UploadFile(transfer.Hash, true, token).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private enum UploadFileResult
    {
        Uploaded,
        Blocked,
    }

    private sealed class FileUploadHttpException : HttpRequestException
    {
        public FileUploadHttpException(HttpStatusCode statusCode, string? responseBody)
            : base(CreateMessage(statusCode, responseBody), null, statusCode)
        {
            ResponseBody = responseBody;
        }

        public string? ResponseBody { get; }

        private static string CreateMessage(HttpStatusCode statusCode, string? responseBody)
        {
            var message = $"Upload returned HTTP {statusCode}";
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return message;
            }

            return $"{message}: {(responseBody.Length > 512 ? responseBody[..512] : responseBody)}";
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

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _position;

        public BoundedReadStream(Stream inner, long length)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);

            _inner = inner;
            _length = length;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var readCount = GetReadCount(count);
            if (readCount == 0)
            {
                return 0;
            }

            var read = _inner.Read(buffer, offset, readCount);
            _position += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var readCount = GetReadCount(count);
            if (readCount == 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer.AsMemory(offset, readCount), cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var readCount = GetReadCount(buffer.Length);
            if (readCount == 0)
            {
                return 0;
            }

            var read = await _inner.ReadAsync(buffer[..readCount], cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }

        private int GetReadCount(int requested)
        {
            if (requested <= 0 || _position >= _length)
            {
                return 0;
            }

            return (int)Math.Min(requested, _length - _position);
        }
    }

    private sealed class MungedReadStream : Stream
    {
        private readonly Stream _inner;

        public MungedReadStream(Stream inner)
        {
            _inner = inner;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }

        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0)
            {
                FileDownloadManager.MungeBuffer(buffer.AsSpan(offset, read));
            }

            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                FileDownloadManager.MungeBuffer(buffer.AsSpan(offset, read));
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                FileDownloadManager.MungeBuffer(buffer.Span[..read]);
            }

            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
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

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

}
