using LightlessSync.API.Data;
using Microsoft.Extensions.Logging;

namespace LightlessSync.PlayerData.Pairs;

/// <summary> pair apply queue implementation </summary>
internal sealed class PairApplyQueue : IPairApplyQueue
{
    private readonly ILogger _logger;
    private readonly Func<string> _ident;
    private readonly Action _ensureInitialized;
    private readonly Func<bool> _isPaused;
    private readonly Func<bool> _blockApplyData;
    private readonly Action<CharacterData> _storeIncomingCharacterData;
    private readonly Func<CharacterData?> _getLastReceivedCharacterData;
    private readonly Func<CharacterData?> _cloneAndSanitizeLastReceived;
    private readonly Func<bool> _isVisible;
    private readonly Action<CharacterData> _cacheSanitizedData;
    private readonly Func<bool> _isHandlerUnavailable;
    private readonly Func<bool> _tryResolveActorOnDemand;
    private readonly Action<Guid, CharacterData, bool> _applyCharacterData;
    private readonly Action<CharacterData> _loadCachedCharacterData;

    private static TaskCompletionSource<bool> CreateIdleStateChangeSource()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private TaskCompletionSource<bool> _idleStateChanged = CreateIdleStateChangeSource();

    public PairApplyQueue(
        ILogger logger,
        Func<string> ident,
        Action ensureInitialized,
        Func<bool> isPaused,
        Func<bool> blockApplyData,
        Action<CharacterData> storeIncomingCharacterData,
        Func<CharacterData?> getLastReceivedCharacterData,
        Func<CharacterData?> cloneAndSanitizeLastReceived,
        Func<bool> isVisible,
        Action<CharacterData> cacheSanitizedData,
        Func<bool> isHandlerUnavailable,
        Func<bool> tryResolveActorOnDemand,
        Action<Guid, CharacterData, bool> applyCharacterData,
        Action<CharacterData> loadCachedCharacterData)
    {
        _logger = logger;
        _ident = ident;
        _ensureInitialized = ensureInitialized;
        _isPaused = isPaused;
        _blockApplyData = blockApplyData;
        _storeIncomingCharacterData = storeIncomingCharacterData;
        _getLastReceivedCharacterData = getLastReceivedCharacterData;
        _cloneAndSanitizeLastReceived = cloneAndSanitizeLastReceived;
        _isVisible = isVisible;
        _cacheSanitizedData = cacheSanitizedData;
        _isHandlerUnavailable = isHandlerUnavailable;
        _tryResolveActorOnDemand = tryResolveActorOnDemand;
        _applyCharacterData = applyCharacterData;
        _loadCachedCharacterData = loadCachedCharacterData;
    }

    public void SignalIdleStateChanged()
    {
        var previous = Interlocked.Exchange(ref _idleStateChanged, CreateIdleStateChangeSource());
        previous.TrySetResult(true);
    }

    private Task WaitForIdleStateChangeAsync(CancellationToken token)
        => _idleStateChanged.Task.WaitAsync(token);

    public async Task WaitForTaskOrIdleStateChangeAsync(Task task, CancellationToken token)
    {
        if (task.IsCompleted)
        {
            return;
        }

        await Task.WhenAny(task, WaitForIdleStateChangeAsync(token)).WaitAsync(token).ConfigureAwait(false);
    }

    public void ApplyData(CharacterData data)
    {
        if (_blockApplyData())
            return;

        _ensureInitialized();
        if (_isPaused())
        {
            _logger.LogTrace("Ignoring character data for {Ident}: paused.", _ident());
            return;
        }

        _storeIncomingCharacterData(data);
        ApplyLastReceivedData();
    }

    public void ApplyLastReceivedData(bool forced = false)
    {
        if (_blockApplyData())
            return;

        _ensureInitialized();
        if (_getLastReceivedCharacterData() is null)
        {
            return;
        }

        if (_isPaused())
        {
            _logger.LogTrace("Permissions paused for {Ident}, skipping reapply", _ident());
            return;
        }

        var sanitized = _cloneAndSanitizeLastReceived();
        if (sanitized is null)
        {
            _logger.LogTrace("Sanitized data null for {Ident}", _ident());
            return;
        }

        if (!_isVisible())
        {
            _logger.LogTrace("Handler for {Ident} not visible, caching sanitized data for later", _ident());
            _cacheSanitizedData(sanitized);
            if (_isHandlerUnavailable())
            {
                _ = _tryResolveActorOnDemand();
            }

            return;
        }

        _applyCharacterData(Guid.NewGuid(), sanitized, forced);
    }

    public void LoadCachedCharacterData(CharacterData data)
    {
        if (data == null)
        {
            return;
        }

        _loadCachedCharacterData(data);
    }
}
