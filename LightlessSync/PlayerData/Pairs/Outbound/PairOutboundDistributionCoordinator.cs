using LightlessSync.API.Data;
using LightlessSync.Utils;
using LightlessSync.WebAPI;
using LightlessSync.WebAPI.Files;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> handles pending outbound recipients, upload reuse, and data distribution </summary>
internal sealed class PairOutboundDistributionCoordinator : IPairOutboundDistributionCoordinator, IDisposable
{
    private readonly ILogger<PairOutboundDistributionCoordinator> _logger;
    private readonly ApiController _apiController;
    private readonly FileUploadManager _fileTransferManager;
    private readonly IPairOutboundUpdateIngestor _outboundUpdateIngestor;
    private readonly Lock _stateLock = new();

    private CharacterData? _uploadingCharacterData;
    private Task<CharacterData>? _fileUploadTask;
    private readonly HashSet<UserData> _usersToPushDataTo = [];
    private readonly SemaphoreSlim _pushDataSemaphore = new(1, 1);
    private readonly CancellationTokenSource _runtimeCts = new();
    private bool _disposed;

    public PairOutboundDistributionCoordinator(
        ILogger<PairOutboundDistributionCoordinator> logger,
        ApiController apiController,
        FileUploadManager fileTransferManager,
        IPairOutboundUpdateIngestor outboundUpdateIngestor)
    {
        _logger = logger;
        _apiController = apiController;
        _fileTransferManager = fileTransferManager;
        _outboundUpdateIngestor = outboundUpdateIngestor;
    }

    public int PendingUserCount
    {
        get
        {
            lock (_stateLock)
            {
                return _usersToPushDataTo.Count;
            }
        }
    }

    public void QueueUsers(IEnumerable<UserData> users)
    {
        lock (_stateLock)
        {
            foreach (var user in users)
            {
                _usersToPushDataTo.Add(user);
            }
        }
    }

    public void ClearPendingUsers()
    {
        lock (_stateLock)
        {
            _usersToPushDataTo.Clear();
        }
    }

    public void PushCharacterData(bool forced = false)
    {
        if (_disposed)
        {
            return;
        }

        var currentData = _outboundUpdateIngestor.LastCreatedData;
        if (currentData is null)
        {
            return;
        }

        Task<CharacterData>? uploadTask;
        var capturedSessionVersion = _outboundUpdateIngestor.SessionVersion;
        lock (_stateLock)
        {
            if (_usersToPushDataTo.Count == 0)
            {
                return;
            }

            forced |= _uploadingCharacterData?.DataHash != currentData.DataHash;

            if (_fileUploadTask == null || _fileUploadTask.IsCompleted || forced)
            {
                _uploadingCharacterData = currentData.DeepClone();
                _logger.LogDebug("Starting UploadTask for {hash}, Reason: TaskIsNull: {task}, TaskIsCompleted: {taskCompleted}, Forced: {forced}",
                    currentData.DataHash,
                    _fileUploadTask == null,
                    _fileUploadTask?.IsCompleted ?? false,
                    forced);
                _fileUploadTask = _fileTransferManager.UploadFiles(_uploadingCharacterData, [.. _usersToPushDataTo]);
            }

            uploadTask = _fileUploadTask;
        }

        if (uploadTask is null)
        {
            return;
        }

        _ = Task.Run(() => PushCharacterDataInternalAsync(uploadTask, capturedSessionVersion));
    }

    private async Task PushCharacterDataInternalAsync(Task<CharacterData> uploadTask, int sessionVersion)
    {
        try
        {
            var dataToSend = await uploadTask.ConfigureAwait(false);
            await _pushDataSemaphore.WaitAsync(_runtimeCts.Token).ConfigureAwait(false);
            try
            {
                if (!_apiController.IsConnected)
                {
                    _logger.LogDebug("Skipping outbound push for {hash} because api is disconnected", dataToSend.DataHash);
                    return;
                }

                if (sessionVersion != _outboundUpdateIngestor.SessionVersion)
                {
                    _logger.LogDebug("Skipping outbound push for {hash} due to session version change ({captured}->{current})",
                        dataToSend.DataHash,
                        sessionVersion,
                        _outboundUpdateIngestor.SessionVersion);
                    return;
                }

                List<UserData> usersToPushDataTo;
                lock (_stateLock)
                {
                    if (_usersToPushDataTo.Count == 0)
                    {
                        return;
                    }

                    usersToPushDataTo = [.. _usersToPushDataTo];
                    _usersToPushDataTo.Clear();
                }

                _logger.LogDebug("Pushing {data} to {users}", dataToSend.DataHash, string.Join(", ", usersToPushDataTo.Select(k => k.AliasOrUID)));
                await _apiController.PushCharacterData(dataToSend, usersToPushDataTo).ConfigureAwait(false);
            }
            finally
            {
                _pushDataSemaphore.Release();
            }
        }
        catch (OperationCanceledException) when (_runtimeCts.IsCancellationRequested)
        {
            _logger.LogTrace("Stopping outbound push task due to runtime shutdown");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error while pushing outbound character data");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _runtimeCts.Cancel();
        _runtimeCts.Dispose();
    }
}
