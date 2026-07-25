using System.Runtime.ExceptionServices;

namespace LightlessSync.WebAPI.Files;

internal sealed class ProgressiveFileReadStream : Stream
{
    private readonly FileStream _stream;
    private readonly SemaphoreSlim _dataAvailable = new(0, 1);
    private long _availableLength;
    private ExceptionDispatchInfo? _failure;
    private int _completed;
    private bool _disposed;

    public ProgressiveFileReadStream(string path, long availableLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableLength);

        _stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        _availableLength = availableLength;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _stream.Position;
        set => throw new NotSupportedException();
    }

    public void AdvanceTo(long availableLength)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (availableLength <= Volatile.Read(ref _availableLength))
            return;

        Volatile.Write(ref _availableLength, availableLength);
        SignalReader();
    }

    public void Complete(Exception? failure = null)
    {
        if (failure is not null)
            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(failure), null);

        if (Interlocked.Exchange(ref _completed, 1) == 0)
            SignalReader();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBuffer(buffer, offset, count);
        if (count == 0)
            return 0;

        while (true)
        {
            var readable = GetReadableCount(count);
            if (readable > 0)
            {
                var read = _stream.Read(buffer, offset, readable);
                if (read > 0)
                    return read;
            }

            if (TryFinishRead())
                return 0;

            _dataAvailable.Wait();
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
            return 0;

        while (true)
        {
            var readable = GetReadableCount(buffer.Length);
            if (readable > 0)
            {
                var read = await _stream.ReadAsync(buffer[..readable], cancellationToken).ConfigureAwait(false);
                if (read > 0)
                    return read;
            }

            if (TryFinishRead())
                return 0;

            await _dataAvailable.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBuffer(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private int GetReadableCount(int requested)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var remaining = Volatile.Read(ref _availableLength) - _stream.Position;
        return remaining <= 0 ? 0 : (int)Math.Min(requested, remaining);
    }

    private bool TryFinishRead()
    {
        if (Volatile.Read(ref _completed) == 0)
            return false;

        _failure?.Throw();
        return true;
    }

    private void SignalReader()
    {
        try
        {
            _dataAvailable.Release();
        }
        catch (SemaphoreFullException)
        {
            // one pending signal already covers the latest available length
        }
    }

    private static void ValidateBuffer(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (buffer.Length - offset < count)
            throw new ArgumentException("The buffer range is invalid.", nameof(buffer));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _stream.Dispose();
            _dataAvailable.Dispose();
        }

        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;

        _disposed = true;
        _dataAvailable.Dispose();
        return _stream.DisposeAsync();
    }

    public override void Flush()
        => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();
}
