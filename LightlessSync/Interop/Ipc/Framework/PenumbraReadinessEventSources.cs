namespace LightlessSync.Interop.Ipc.Framework;

internal enum PenumbraRuntimeOperationStatus
{
    Unspecified = 0,
    Completed = 1,
    SessionEnded = 2,
    Unavailable = 3
}

internal readonly record struct PenumbraRuntimeResult<T>(PenumbraRuntimeOperationStatus Status, T Value)
{
    public bool Completed => Status == PenumbraRuntimeOperationStatus.Completed;

    public static PenumbraRuntimeResult<T> Success(T value)
    {
        return new PenumbraRuntimeResult<T>(PenumbraRuntimeOperationStatus.Completed, value);
    }

    public static PenumbraRuntimeResult<T> SessionEnded()
    {
        return new PenumbraRuntimeResult<T>(PenumbraRuntimeOperationStatus.SessionEnded, default!);
    }

    public static PenumbraRuntimeResult<T> Unavailable()
    {
        return new PenumbraRuntimeResult<T>(PenumbraRuntimeOperationStatus.Unavailable, default!);
    }
}

/// <summary>
/// Represents one period in which Penumbra remains available.
/// </summary>
internal sealed class PenumbraRuntimeSession
{
    private readonly Lock _gate = new();
    private bool _active = true;

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return _active;
            }
        }
    }

    public bool TryRun(Action operation)
    {
        lock (_gate)
        {
            if (!_active)
            {
                return false;
            }

            operation();
            return true;
        }
    }

    internal void Invalidate()
    {
        lock (_gate)
        {
            _active = false;
        }
    }
}

/// <summary>
/// Creates and ends Penumbra sessions as the plugin becomes available or unavailable.
/// </summary>
internal sealed class PenumbraRuntimeLifetime(Func<bool> isAvailable) : IDisposable
{
    private readonly Lock _gate = new();
    private PenumbraRuntimeSession? _current;
    private bool _disposed;

    public PenumbraRuntimeSession? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public bool IsCurrent(PenumbraRuntimeSession session)
    {
        lock (_gate)
        {
            return ReferenceEquals(_current, session) && session.IsActive;
        }
    }

    public PenumbraRuntimeResult<T> Execute<T>(Func<PenumbraRuntimeSession, T> operation)
    {
        return ExecuteCore(null, operation);
    }

    public PenumbraRuntimeResult<T> Execute<T>(PenumbraRuntimeSession expectedSession,
        Func<PenumbraRuntimeSession, T> operation)
    {
        return ExecuteCore(expectedSession, operation);
    }

    private PenumbraRuntimeResult<T> ExecuteCore<T>(PenumbraRuntimeSession? expectedSession,
        Func<PenumbraRuntimeSession, T> operation)
    {
        lock (_gate)
        {
            if (_disposed ||
                _current is not { } current ||
                (expectedSession is not null && !ReferenceEquals(current, expectedSession)))
            {
                return PenumbraRuntimeResult<T>.SessionEnded();
            }

            return isAvailable()
                ? PenumbraRuntimeResult<T>.Success(operation(current))
                : PenumbraRuntimeResult<T>.Unavailable();
        }
    }

    public void ObserveAvailable()
    {
        lock (_gate)
        {
            if (!_disposed && _current is null)
            {
                _current = new PenumbraRuntimeSession();
            }
        }
    }

    public void Initialize(Action<PenumbraRuntimeSession> initialized)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _current?.Invalidate();
            var session = new PenumbraRuntimeSession();
            _current = session;
            initialized(session);
        }
    }

    public void Invalidate(Action<PenumbraRuntimeSession?> invalidated)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var session = _current;
            session?.Invalidate();
            _current = null;
            invalidated(session);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _current?.Invalidate();
            _current = null;
        }
    }
}
