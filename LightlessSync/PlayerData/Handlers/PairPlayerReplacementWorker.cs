namespace LightlessSync.PlayerData.Pairs
{
    /// <summary> owns one cleanup worker and binds the latest requested actor on the framework </summary>
    internal sealed class PairPlayerReplacementWorker(
        Func<CancellationToken, Task<bool>> cleanup,
        Func<Action, CancellationToken, Task> dispatch,
        Func<bool> bind,
        Action<bool> complete,
        Action<Exception> reportFailure,
        CancellationToken lifetimeToken)
    {
        private sealed record Request(nint Address);

        private readonly Lock _lock = new();
        private Request? _pending;
        private TaskCompletionSource? _completion;
        private bool _completing;
        private bool _stopped;

        /// <summary> includes cleanup, binding and the completion callback </summary>
        public bool IsRunning
        {
            get
            {
                lock (_lock)
                    return _completion is not null;
            }
        }

        public Task Completion
        {
            get
            {
                lock (_lock)
                    return _completion?.Task ?? Task.CompletedTask;
            }
        }

        /// <summary> blocks live apply until binding ends, while completion may request replay </summary>
        public bool IsReplacing
        {
            get
            {
                lock (_lock)
                    return _completion is not null && !_completing;
            }
        }

        public bool MatchesPending(nint address)
        {
            lock (_lock)
                return _pending?.Address == address;
        }

        public void RequestReplacement(nint address)
        {
            TaskCompletionSource completion;
            lock (_lock)
            {
                if (_stopped || lifetimeToken.IsCancellationRequested)
                    return;

                if (_pending?.Address == address)
                    return;

                _pending = new Request(address);
                _completing = false;
                if (_completion is not null)
                    return;

                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _completion = completion;
            }

            _ = RunAsync(completion);
        }

        /// <summary> withdraws the desired actor without abandoning cleanup already in progress </summary>
        public void Withdraw()
        {
            lock (_lock)
                _pending = null;
        }

        /// <summary> rejects new observations and drains cleanup and framework callbacks </summary>
        public Task StopAsync()
        {
            lock (_lock)
            {
                _stopped = true;
                _pending = null;
                return _completion?.Task ?? Task.CompletedTask;
            }
        }

        private async Task RunAsync(TaskCompletionSource completion)
        {
            try
            {
                var repeat = true;
                while (repeat)
                {
                    var cleaned = false;
                    try
                    {
                        lifetimeToken.ThrowIfCancellationRequested();
                        cleaned = await cleanup(lifetimeToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        reportFailure(exception);
                    }

                    lock (_lock)
                    {
                        if (_stopped)
                            return;
                    }

                    await dispatch(() => repeat = FinishOnFramework(cleaned, completion), lifetimeToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                reportFailure(exception);
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_completion, completion))
                    {
                        _pending = null;
                        _completion = null;
                        _completing = false;
                    }
                    completion.TrySetResult();
                }
            }
        }

        private bool FinishOnFramework(bool cleaned, TaskCompletionSource completion)
        {
            Request? request;
            lock (_lock)
            {
                lifetimeToken.ThrowIfCancellationRequested();
                request = _pending;
                if (_stopped || request is null)
                {
                    _completion = null;
                    completion.TrySetResult();
                    return false;
                }
            }

            var bound = false;
            try
            {
                bound = cleaned && bind();
            }
            catch (Exception exception)
            {
                reportFailure(exception);
            }

            lock (_lock)
            {
                if (!ReferenceEquals(request, _pending))
                {
                    if (!_stopped && _pending is not null)
                        return true;

                    _completion = null;
                    completion.TrySetResult();
                    return false;
                }

                _pending = null;
                _completing = true;
            }

            complete(bound);
            lock (_lock)
            {
                _completing = false;
                if (!_stopped && _pending is not null)
                    return true;

                _completion = null;
                completion.TrySetResult();
                return false;
            }
        }
    }
}
