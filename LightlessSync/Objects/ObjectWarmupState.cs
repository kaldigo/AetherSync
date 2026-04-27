using Microsoft.Extensions.Logging;
using System.Diagnostics.CodeAnalysis;

namespace LightlessSync.Objects;

/// <summary> stores background warmup state for cached object data </summary>
internal sealed class ObjectWarmupState<TValue>
    where TValue : class
{
    private readonly ILogger _logger;
    private readonly Func<TValue> _buildValue;
    private readonly Lock _stateLock = new();
    private readonly string _loadingStatusText;
    private readonly string _readyStatusText;
    private readonly string _failedStatusText;
    private readonly string _failureLogMessage;

    private TValue? _value;
    private Task? _warmupTask;
    private string _statusText;
    private bool _hasFailed;
    private int _desiredVersion = 1;
    private int _completedVersion;
    private int _buildingVersion;

    public ObjectWarmupState(
        ILogger logger,
        Func<TValue> buildValue,
        string waitingStatusText,
        string loadingStatusText,
        string readyStatusText,
        string failedStatusText,
        string failureLogMessage)
    {
        _logger = logger;
        _buildValue = buildValue;
        _statusText = waitingStatusText;
        _loadingStatusText = loadingStatusText;
        _readyStatusText = readyStatusText;
        _failedStatusText = failedStatusText;
        _failureLogMessage = failureLogMessage;
    }

    public bool IsReady
        => _value is not null;

    public bool IsLoading
    {
        get
        {
            lock (_stateLock)
            {
                return _warmupTask is { IsCompleted: false };
            }
        }
    }

    public bool HasFailed
    {
        get
        {
            lock (_stateLock)
            {
                return _hasFailed;
            }
        }
    }

    public string StatusText
    {
        get
        {
            lock (_stateLock)
            {
                return _statusText;
            }
        }
    }

    public void EnsureWarmup()
    {
        lock (_stateLock)
        {
            EnsureWarmupLocked();
        }
    }

    public bool TryGetValue([NotNullWhen(true)] out TValue? value)
    {
        lock (_stateLock)
        {
            value = _value;
            return value is not null;
        }
    }

    public TValue GetValue()
    {
        EnsureWarmup();

        while (true)
        {
            if (_value is not null)
            {
                return _value;
            }

            Task? warmupTask;
            lock (_stateLock)
            {
                if (_value is not null)
                {
                    return _value;
                }

                EnsureWarmupLocked();
                warmupTask = _warmupTask;
            }

            warmupTask?.GetAwaiter().GetResult();
        }
    }

    public void Invalidate()
    {
        lock (_stateLock)
        {
            checked
            {
                _desiredVersion++;
            }

            EnsureWarmupLocked();
        }
    }

    private void EnsureWarmupLocked()
    {
        if (_completedVersion >= _desiredVersion && _value is not null)
        {
            return;
        }

        if (_warmupTask is { IsCompleted: false } && _buildingVersion >= _desiredVersion)
        {
            return;
        }

        _hasFailed = false;
        _statusText = _loadingStatusText;
        _buildingVersion = _desiredVersion;
        _warmupTask = Task.Run(() => WarmupValue(_buildingVersion));
    }

    private void WarmupValue(int buildVersion)
    {
        try
        {
            StoreReadyValue(_buildValue(), buildVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, _failureLogMessage);

            lock (_stateLock)
            {
                _hasFailed = true;
                _statusText = _failedStatusText;
                if (_buildingVersion == buildVersion)
                {
                    _warmupTask = null;
                    _buildingVersion = 0;
                }
            }
        }
    }

    private void StoreReadyValue(TValue value, int buildVersion)
    {
        lock (_stateLock)
        {
            _value = value;
            _hasFailed = false;
            _completedVersion = Math.Max(_completedVersion, buildVersion);

            if (_desiredVersion > buildVersion)
            {
                _statusText = _loadingStatusText;
                _buildingVersion = _desiredVersion;
                _warmupTask = Task.Run(() => WarmupValue(_buildingVersion));
                return;
            }

            _statusText = _readyStatusText;
            _warmupTask = null;
            _buildingVersion = 0;
        }
    }
}
