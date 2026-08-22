namespace LightlessSync.PlayerData.Pairs
{
    /// <summary>
    /// Stops new pair mutations and provides a task that completes when work
    /// already inside the gate has finished. Multiple callers may close it; it
    /// reopens only after all of them release it. Terminal closure never reopens.
    /// </summary>
    internal sealed class PairCleanupQuiescenceGate
    {
        internal sealed class Admission(PairCleanupQuiescenceGate owner) : IDisposable
        {
            private PairCleanupQuiescenceGate? _owner = owner;

            public void Dispose()
            {
                Interlocked.Exchange(ref _owner, null)?.ReleaseAdmission();
            }
        }

        internal sealed class ClosureLease(PairCleanupQuiescenceGate owner, Task drain) : IDisposable
        {
            private PairCleanupQuiescenceGate? _owner = owner;

            public Task Drain { get; } = drain;

            public bool Release()
            {
                var gate = Interlocked.Exchange(ref _owner, null);
                return gate is not null && gate.ReleaseClosure();
            }

            public void Dispose()
            {
                Release();
            }
        }

        private readonly Lock _gate = new();
        private TaskCompletionSource? _drainCompletion;
        private int _activeAdmissions;
        private int _closures;
        private bool _terminal;

        public bool TryEnter(out Admission admission)
        {
            lock (_gate)
            {
                if (_terminal || _closures != 0 || _drainCompletion is not null)
                {
                    admission = null!;
                    return false;
                }

                _activeAdmissions++;
                admission = new Admission(this);
                return true;
            }
        }

        public ClosureLease Acquire()
        {
            lock (_gate)
            {
                _closures++;
                return new ClosureLease(this, GetDrainTaskUnsafe());
            }
        }

        public Task BeginTerminalQuiescence()
        {
            lock (_gate)
            {
                _terminal = true;
                return GetDrainTaskUnsafe();
            }
        }

        private Task GetDrainTaskUnsafe()
        {
            if (_activeAdmissions == 0)
            {
                return Task.CompletedTask;
            }

            _drainCompletion ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drainCompletion.Task;
        }

        private bool ReleaseClosure()
        {
            lock (_gate)
            {
                _closures--;
                var reopened = !_terminal && _closures == 0 && _activeAdmissions == 0;
                if (reopened)
                {
                    _drainCompletion = null;
                }

                return reopened;
            }
        }

        private void ReleaseAdmission()
        {
            TaskCompletionSource? completed = null;
            lock (_gate)
            {
                _activeAdmissions--;
                if (_activeAdmissions == 0 && _drainCompletion is { } drain)
                {
                    completed = drain;
                    if (!_terminal && _closures == 0)
                    {
                        _drainCompletion = null;
                    }
                }
            }

            completed?.TrySetResult();
        }
    }
}
