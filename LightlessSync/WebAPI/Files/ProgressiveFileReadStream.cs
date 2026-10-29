using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace LightlessSync.WebAPI.Files;

internal sealed class ProgressiveFileReadStream : Stream
{
    private readonly string _path;
    private FileStream? _stream;
    private readonly Channel<byte> _dataAvailable = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private long _availableLength;
    private long _position;
    private ExceptionDispatchInfo? _failure;
    private int _completed;
    private volatile bool _disposed;

    public ProgressiveFileReadStream(string path, long availableLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(availableLength);

        _path = path;
        _availableLength = availableLength;
    }

    private FileStream OpenStream()
        => _stream ??= new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public void AdvanceTo(long availableLength)
    {

        if (_disposed || availableLength <= Volatile.Read(ref _availableLength))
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

    public async ValueTask WaitForAvailableLengthAsync(long requiredLength, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(requiredLength);
        while (true)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            _failure?.Throw();
            if (Volatile.Read(ref _availableLength) >= requiredLength)
                return;
            if (Volatile.Read(ref _completed) != 0)
            {
                if (Volatile.Read(ref _availableLength) >= requiredLength)
                    return;
                _failure?.Throw();
                throw new EndOfStreamException("Download ended before the requested bytes arrived.");
            }
            await _dataAvailable.Reader.ReadAsync(token).ConfigureAwait(false);
        }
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
                var read = OpenStream().Read(buffer, offset, readable);
                if (read > 0)
                {
                    _position += read;
                    return read;
                }
                throw new EndOfStreamException("Download spool ended before its published length.");
            }

            if (TryFinishRead())
                return 0;

            _dataAvailable.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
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
                var read = await OpenStream().ReadAsync(buffer[..readable], cancellationToken).ConfigureAwait(false);
                if (read > 0)
                {
                    _position += read;
                    return read;
                }
                throw new EndOfStreamException("Download spool ended before its published length.");
            }

            if (TryFinishRead())
                return 0;

            await _dataAvailable.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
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
        var remaining = Volatile.Read(ref _availableLength) - _position;
        return remaining <= 0 ? 0 : (int)Math.Min(requested, remaining);
    }

    private bool TryFinishRead()
    {
        if (Volatile.Read(ref _completed) == 0)
            return false;

        _failure?.Throw();
        return _position >= Volatile.Read(ref _availableLength);
    }

    private void SignalReader()
        => _dataAvailable.Writer.TryWrite(0);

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
            SignalReader();
            _stream?.Dispose();
        }

        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;

        _disposed = true;
        SignalReader();
        return _stream?.DisposeAsync() ?? ValueTask.CompletedTask;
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
