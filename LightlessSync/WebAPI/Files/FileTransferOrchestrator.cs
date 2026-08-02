using LightlessSync.API.Dto;
using LightlessSync.API.Routes;
using LightlessSync.LightlessConfiguration;
using LightlessSync.LightlessConfiguration.Configurations;
using LightlessSync.Services.Diagnostics;
using LightlessSync.Services.Mediator;
using LightlessSync.WebAPI.Files.Models;
using LightlessSync.WebAPI.SignalR;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;

namespace LightlessSync.WebAPI.Files;

public class FileTransferOrchestrator : DisposableMediatorSubscriberBase
{
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _downloadReady = new();
    private readonly HttpClient _httpClient;
    private readonly LightlessConfigService _lightlessConfig;
    private readonly List<FileTransfer> _forbiddenTransfers = [];
    private readonly Lock _forbiddenTransfersLock = new();
    private readonly TokenProvider _tokenProvider;
    private readonly ConcurrentDictionary<string, byte> _observedHttpProtocols = new(StringComparer.Ordinal);

    private readonly DownloadTransferScheduler _downloadScheduler;
    private readonly ConcurrencyMetrics _downloadSlotMetrics = new();

    private int CurrentlyUsedDownloadSlots => _downloadScheduler.UsedSlots;

    public FileTransferOrchestrator(
        ILogger<FileTransferOrchestrator> logger,
        LightlessConfigService lightlessConfig,
        LightlessMediator mediator,
        TokenProvider tokenProvider,
        HttpClient httpClient) : base(logger, mediator)
    {
        _lightlessConfig = lightlessConfig;
        _tokenProvider = tokenProvider;
        _httpClient = httpClient;

        Logger.LogInformation("QUIC/h3 supported by runtime: {supported}", System.Net.Quic.QuicConnection.IsSupported);

        _downloadScheduler = new DownloadTransferScheduler(ConfiguredParallelDownloads);

        Mediator.Subscribe<ConnectedMessage>(this, msg =>
        {
            FilesCdnUri = msg.Connection.ServerInfo.FileServerAddress;
            FileTransfers = msg.Connection.ServerCapabilities?.FileTransfers ?? new FileTransferCapabilitiesDto();
        });
        Mediator.Subscribe<DisconnectedMessage>(this, _ =>
        {
            FilesCdnUri = null;
            FileTransfers = new FileTransferCapabilitiesDto();
            _observedHttpProtocols.Clear();
            _downloadSlotMetrics.Reset();
        });
        Mediator.Subscribe<DownloadReadyMessage>(this, msg => GetDownloadReadySignal(msg.RequestId).TrySetResult());
    }

    /// <summary>
    /// Files CDN Uri from server
    /// </summary>
    public Uri? FilesCdnUri { private set; get; }
    public FileTransferCapabilitiesDto FileTransfers { get; private set; } = new();
    public bool SupportsAscfUpload => FileTransfers.SupportsAscfUpload;
    public bool SupportsAscfDownload => FileTransfers.SupportsAscfDownload;
    public bool SupportsAscfResume => FileTransfers.SupportsAscfResume;
    public bool SupportsAscfChunkUpload => FileTransfers.SupportsAscfChunkUpload;
    public int AscfUploadChunkSizeBytes => FileTransfers.AscfUploadChunkSizeBytes;
    public long MaxUploadSizeBytes => FileTransfers.MaxUploadSizeBytes;
    public bool SupportsXubc7DerivedDownload => FileTransfers.SupportsXubc7DerivedDownload;
    public string Xubc7DerivedProfile => string.IsNullOrWhiteSpace(FileTransfers.Xubc7DerivedProfile)
        ? LightlessFiles.DerivedXubc7DefaultProfile
        : FileTransfers.Xubc7DerivedProfile;

    public int ForbiddenTransferCount
    {
        get
        {
            lock (_forbiddenTransfersLock)
            {
                return _forbiddenTransfers.Count;
            }
        }
    }

    /// <summary>
    /// Is the FileTransferOrchestrator initialized
    /// </summary>
    public bool IsInitialized => FilesCdnUri != null;

    /// <summary>
    /// Configured parallel downloads in settings (ParallelDownloads)
    /// </summary>
    public int ConfiguredParallelDownloads
        => TransferConcurrencyLimits.ClampParallelDownloads(_lightlessConfig.Current.ParallelDownloads);

    public Dictionary<string, object?> GetDiagnosticInfo()
    {
        var slotMetrics = _downloadSlotMetrics.Snapshot(ConfiguredParallelDownloads);
        return new Dictionary<string, object?>
        {
            ["isInitialized"] = IsInitialized,
            ["filesCdnUri"] = FilesCdnUri?.ToString(),
            ["configuredParallelDownloads"] = ConfiguredParallelDownloads,
            ["currentlyUsedDownloadSlots"] = CurrentlyUsedDownloadSlots,
            ["downloadSlotMetrics"] = new
            {
                metricsSinceUtc = slotMetrics.MetricsSinceUtc.ToString("O"),
                waiting = slotMetrics.Waiting,
                peakWaiting = slotMetrics.PeakWaiting,
                peakUsed = slotMetrics.PeakActive,
                acquisitionCount = slotMetrics.AcquisitionCount,
                contendedAcquisitionCount = slotMetrics.ContendedAcquisitionCount,
                totalWaitMs = slotMetrics.TotalWaitMs,
                maxWaitMs = slotMetrics.MaxWaitMs,
            },
            ["observedHttpProtocols"] = _observedHttpProtocols.Keys.Order(StringComparer.Ordinal).ToArray(),
            ["forbiddenTransferCount"] = ForbiddenTransferCount,
            ["directDownloadsConfigEnabled"] = _lightlessConfig.Current.UseDirectDownloads,
            ["supportsAscfUpload"] = SupportsAscfUpload,
            ["supportsAscfDownload"] = SupportsAscfDownload,
            ["supportsAscfResume"] = SupportsAscfResume,
            ["supportsAscfChunkUpload"] = SupportsAscfChunkUpload,
            ["ascfUploadChunkSizeBytes"] = AscfUploadChunkSizeBytes,
            ["maxUploadSizeBytes"] = MaxUploadSizeBytes,
            ["supportsXubc7DerivedDownload"] = SupportsXubc7DerivedDownload,
            ["xubc7DerivedProfile"] = Xubc7DerivedProfile,
            ["downloadLimitPerSlotBytesPerSecond"] = DownloadLimitPerSlot(),
        };
    }

    public bool AddForbiddenTransfer(FileTransfer transfer)
    {
        if (string.IsNullOrWhiteSpace(transfer.Hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            if (_forbiddenTransfers.Exists(f => string.Equals(f.Hash, transfer.Hash, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            _forbiddenTransfers.Add(transfer);
            return true;
        }
    }

    public bool HasForbiddenTransfer(string hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return false;
        }

        lock (_forbiddenTransfersLock)
        {
            return _forbiddenTransfers.Exists(f => string.Equals(f.Hash, hash, StringComparison.OrdinalIgnoreCase));
        }
    }

    public HashSet<string> GetForbiddenTransferHashes()
    {
        lock (_forbiddenTransfersLock)
        {
            return _forbiddenTransfers
                .Select(static transfer => transfer.Hash)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    public List<FileTransfer> GetForbiddenTransfersSnapshot()
    {
        lock (_forbiddenTransfersLock)
        {
            return [.. _forbiddenTransfers];
        }
    }

    /// <summary>
    /// Clears the download request for the given guid
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    public void ClearDownloadRequest(Guid guid)
    {
        if (_downloadReady.Remove(guid, out var signal))
        {
            signal.TrySetCanceled();
        }
    }

    /// <summary>
    /// Is the download ready for the given guid
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    /// <returns>Completion of the download</returns>
    public bool IsDownloadReady(Guid guid)
        => _downloadReady.TryGetValue(guid, out var signal) && signal.Task.IsCompletedSuccessfully;

    /// <summary>
    /// Completes when the server signals the download request for the given guid is ready
    /// </summary>
    /// <param name="guid">Guid of download request</param>
    public Task WaitForDownloadReadyAsync(Guid guid, CancellationToken ct)
        => GetDownloadReadySignal(guid).Task.WaitAsync(ct);

    private TaskCompletionSource GetDownloadReadySignal(Guid guid)
        => _downloadReady.GetOrAdd(guid, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    /// <summary>
    /// Release a download slot after download is complete
    /// </summary>
    public void ReleaseDownloadSlot()
    {
        _downloadScheduler.Release();
        _downloadSlotMetrics.Released();
        Mediator.Publish(new DownloadLimitChangedMessage());
    }

    /// <summary> waits for a download slot with priority and fair session scheduling </summary>
    /// <param name="sessionId">stable identifier for the active download session</param>
    /// <param name="priority">priority assigned to the transfer</param>
    /// <param name="token">cancellation token</param>
    public async Task WaitForDownloadSlotAsync(Guid sessionId, DownloadPriority priority, CancellationToken token)
    {
        _downloadScheduler.SetMaxSlots(ConfiguredParallelDownloads);

        var waitStarted = Stopwatch.GetTimestamp();
        var wasContended = _downloadScheduler.AvailableSlots == 0;
        if (wasContended)
            _downloadSlotMetrics.EnterQueue();

        try
        {
            await _downloadScheduler.WaitAsync(sessionId, priority, token).ConfigureAwait(false);
        }
        finally
        {
            if (wasContended)
                _downloadSlotMetrics.LeaveQueue();
        }

        _downloadSlotMetrics.Acquired(waitStarted);
        OperationTimingProfile.Current?.RecordElapsed("download.http_slot_wait", waitStarted);

        Mediator.Publish(new DownloadLimitChangedMessage());
    }

    /// <summary>
    /// Download limit per slot in bytes
    /// </summary>
    /// <returns>Bytes of the download limit</returns>
    public long DownloadLimitPerSlot()
    {
        long limit = _lightlessConfig.Current.DownloadSpeedLimitInBytes;
        if (limit <= 0) return 0;

        limit = _lightlessConfig.Current.DownloadSpeedType switch
        {
            LightlessConfiguration.Models.DownloadSpeeds.Bps => limit,
            LightlessConfiguration.Models.DownloadSpeeds.KBps => limit * 1024,
            LightlessConfiguration.Models.DownloadSpeeds.MBps => limit * 1024 * 1024,
            _ => limit,
        };

        var usedSlots = CurrentlyUsedDownloadSlots;
        var divided = limit / (usedSlots <= 0 ? 1 : usedSlots);

        if (divided < 0)
        {
            Logger.LogWarning(
                "Calculated Bandwidth Limit is negative, returning Infinity: {value}, usedSlots={usedSlots}, limit={limit}, avail={avail}, currentCount={count}",
                divided, usedSlots, limit, _downloadScheduler.MaxSlots, _downloadScheduler.AvailableSlots);
            return long.MaxValue;
        }

        return Math.Clamp(divided, 1, long.MaxValue);
    }

    /// <summary>
    /// sends an HTTP request without content serialization
    /// </summary>
    /// <param name="method">HttpMethod for the request</param>
    /// <param name="uri">Uri for the request</param>
    /// <param name="ct">Cancellation Token</param>
    /// <param name="httpCompletionOption">Enum of HttpCollectionOption</param>
    /// <param name="withToken">Include Cancellation Token</param>
    /// <returns>Http response of the request</returns>
    public async Task<HttpResponseMessage> SendRequestAsync(
        HttpMethod method,
        Uri uri,
        CancellationToken? ct = null,
        HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead,
        bool withToken = true,
        Action<HttpRequestMessage>? configure = null)
    {
        return await SendRequestInternalAsync(
            () =>
            {
                var requestMessage = new HttpRequestMessage(method, uri);
                configure?.Invoke(requestMessage);
                return requestMessage;
            },
            ct,
            httpCompletionOption,
            withToken,
            allowRetry: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends an HTTP request with JSON content serialization
    /// </summary>
    /// <typeparam name="T">HttpResponseMessage</typeparam>
    /// <param name="method">Http method</param>
    /// <param name="uri">Url of the direct download link</param>
    /// <param name="content">content of the request</param>
    /// <param name="ct">cancellation token</param>
    /// <param name="withToken">include cancellation token</param>
    /// <returns></returns>
    public async Task<HttpResponseMessage> SendRequestAsync<T>(
        HttpMethod method,
        Uri uri,
        T content,
        CancellationToken ct,
        bool withToken = true) where T : class
    {
        return await SendRequestInternalAsync(() =>
        {
            var requestMessage = new HttpRequestMessage(method, uri);

            if (content is ByteArrayContent byteArrayContent)
            {
                var bytes = byteArrayContent.ReadAsByteArrayAsync(ct).GetAwaiter().GetResult();
                var cloned = new ByteArrayContent(bytes);
                foreach (var header in byteArrayContent.Headers)
                    cloned.Headers.TryAddWithoutValidation(header.Key, header.Value);

                requestMessage.Content = cloned;
            }
            else
            {
                requestMessage.Content = JsonContent.Create(content);
            }

            return requestMessage;
        }, ct, HttpCompletionOption.ResponseContentRead, withToken,
        allowRetry: content is not HttpContent || content is ByteArrayContent).ConfigureAwait(false);
    }

    public async Task<HttpResponseMessage> SendRequestStreamAsync(
        HttpMethod method,
        Uri uri,
        HttpContent content,
        CancellationToken ct,
        bool withToken = true)
    {
        return await SendRequestInternalAsync(() =>
        {
            return new HttpRequestMessage(method, uri) { Content = content };
        }, ct, HttpCompletionOption.ResponseContentRead, withToken, allowRetry: false).ConfigureAwait(false);
    }

    /// <summary>
    /// sends an HTTP request with optional retry logic for transient network errors
    /// </summary>
    /// <param name="requestFactory">Request factory</param>
    /// <param name="ct">Cancellation Token</param>
    /// <param name="httpCompletionOption">Http Options</param>
    /// <param name="withToken">With cancellation token</param>
    /// <param name="allowRetry">Allows retry of request</param>
    /// <returns>Response message of request</returns>
    private async Task<HttpResponseMessage> SendRequestInternalAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken? ct = null,
        HttpCompletionOption httpCompletionOption = HttpCompletionOption.ResponseContentRead,
        bool withToken = true,
        bool allowRetry = true)
    {
        const int maxAttempts = 2;
        var attempt = 0;

        while (true)
        {
            attempt++;
            using var requestMessage = requestFactory();

            // Manually set HTTP/3 here
            // as documented here: https://learn.microsoft.com/en-us/dotnet/api/system.net.http.httpclient.defaultrequestversion?view=net-10.0
            // "The DefaultRequestVersion property doesn't apply to the SendAsync method"
            requestMessage.Version = HttpVersion.Version30;
            requestMessage.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;

            if (withToken)
            {
                var token = await _tokenProvider.GetToken().ConfigureAwait(false);
                requestMessage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                if (requestMessage.Content is JsonContent jsonContent)
                {
                    var content = await jsonContent.ReadAsStringAsync().ConfigureAwait(false);
                    Logger.LogDebug("Sending {method} to {uri} (Content: {content})", requestMessage.Method, requestMessage.RequestUri, content);
                }
                else
                {
                    Logger.LogDebug("Sending {method} to {uri}", requestMessage.Method, requestMessage.RequestUri);
                }
            }

            try
            {
                // send request
                var response = ct != null
                    ? await _httpClient.SendAsync(requestMessage, httpCompletionOption, ct.Value).ConfigureAwait(false)
                    : await _httpClient.SendAsync(requestMessage, httpCompletionOption).ConfigureAwait(false);
                RecordNegotiatedProtocol(requestMessage, response);
                return response;
            }
            catch (TaskCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (allowRetry && attempt < maxAttempts && IsTransientNetworkException(ex))
            {
                Logger.LogWarning(ex, "Transient error during SendRequestInternal for {uri}, retrying attempt {attempt}/{maxAttempts}",
                    requestMessage.RequestUri, attempt, maxAttempts);

                if (ct.HasValue)
                    await Task.Delay(TimeSpan.FromMilliseconds(200), ct.Value).ConfigureAwait(false);
                else
                    await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new HttpRequestException($"Error during SendRequestInternal for {requestMessage.RequestUri}", ex);
            }
        }
    }

    private void RecordNegotiatedProtocol(HttpRequestMessage request, HttpResponseMessage response)
    {
        var authority = request.RequestUri?.GetLeftPart(UriPartial.Authority) ?? "unknown";
        var key = $"{authority}|HTTP/{response.Version}";
        if (!_observedHttpProtocols.TryAdd(key, 0))
            return;

        Logger.LogInformation(
            "HTTP protocol negotiated for {authority}: HTTP/{responseVersion} (requested HTTP/{requestVersion}, policy={versionPolicy})",
            authority,
            response.Version,
            request.Version,
            request.VersionPolicy);
    }

    /// <summary>
    /// Is the exception a transient network exception
    /// </summary>
    /// <param name="ex">expection</param>
    /// <returns>Is transient network expection</returns>
    private static bool IsTransientNetworkException(Exception ex)
    {
        var current = ex;
        while (current != null)
        {
            if (current is SocketException socketEx)
            {
                return socketEx.SocketErrorCode is
                    SocketError.ConnectionReset or
                    SocketError.ConnectionAborted or
                    SocketError.TimedOut;
            }
            current = current.InnerException;
        }
        return false;
    }

    /// <summary>
    /// Dispose the orchestrator and release resources
    /// </summary>
    /// <param name="disposing"></param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _downloadScheduler.Dispose();
        }

        base.Dispose(disposing);
    }
}
