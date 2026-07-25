using System.Runtime.ExceptionServices;

namespace LightlessSync.WebAPI.Files;

internal sealed class ProgressiveDownloadPipeline
{
    private readonly ProgressiveFileReadStream _stream;
    private readonly CancellationTokenSource _cancellationTokenSource;
    private readonly Task _consumerTask;
    private ExceptionDispatchInfo? _consumerFailure;
    private Exception? _producerFailure;
    private int _finished;

    public ProgressiveDownloadPipeline(
        string path,
        long availableLength,
        Func<Stream, CancellationToken, Task> consumer,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(consumer);

        var stream = new ProgressiveFileReadStream(path, availableLength);
        try
        {
            _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(token);
            _stream = stream;
            TransferToken = _cancellationTokenSource.Token;
            _consumerTask = ConsumeAsync(consumer);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public CancellationToken TransferToken { get; }

    public void Publish(long availableLength)
    {
        _consumerFailure?.Throw();
        if (_consumerTask.IsFaulted || _consumerTask.IsCanceled)
            _consumerTask.GetAwaiter().GetResult();

        _stream.AdvanceTo(availableLength);
    }

    public Task CompleteAsync()
    {
        BeginFinish();
        _stream.Complete();
        return FinishAsync();
    }

    public async Task AbortAsync(Exception producerFailure)
    {
        ArgumentNullException.ThrowIfNull(producerFailure);

        BeginFinish();
        Volatile.Write(ref _producerFailure, producerFailure);
        _stream.Complete(producerFailure);
        await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);

        try
        {
            await FinishAsync().ConfigureAwait(false);
        }
        catch
        {
            // consumer failures are restored below after resources are released
        }

        _consumerFailure?.Throw();
    }

    private async Task ConsumeAsync(Func<Stream, CancellationToken, Task> consumer)
    {
        try
        {
            await consumer(_stream, TransferToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var producerFailure = Volatile.Read(ref _producerFailure);
            if (producerFailure is null
                || (!ReferenceEquals(ex, producerFailure) && ex is not OperationCanceledException))
            {
                Interlocked.CompareExchange(
                    ref _consumerFailure,
                    ExceptionDispatchInfo.Capture(ex),
                    null);
            }

            await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task FinishAsync()
    {
        try
        {
            await _consumerTask.ConfigureAwait(false);
        }
        finally
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
            _cancellationTokenSource.Dispose();
        }
    }

    private void BeginFinish()
    {
        if (Interlocked.Exchange(ref _finished, 1) != 0)
            throw new InvalidOperationException("The progressive download pipeline is already complete.");
    }
}
